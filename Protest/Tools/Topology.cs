using System.Collections.Generic;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Protest.Http;
using Protest.Protocols.Snmp;
using Lextm.SharpSnmpLib;

namespace Protest.Tools;

internal static class Topology {

    private static void Push<T>(this Dictionary<int, List<T>> dic, int key, T value) {
        if (dic.TryGetValue(key, out List<T> list)) {
            list.Add(value);
        }
        else {
            dic.Add(key, new List<T> { value });
        }
    }

    internal static async Task WebSocketHandler(HttpListenerContext ctx) {
        if (!Auth.IsAuthenticatedAndAuthorized(ctx, ctx.Request.Url.AbsolutePath)) {
            ctx.Response.Close();
            return;
        }

        WebSocket ws;
        try {
            HttpListenerWebSocketContext wsc = await ctx.AcceptWebSocketAsync(null);
            ws = wsc.WebSocket;
        }
        catch (WebSocketException ex) {
            ctx.Response.Close();
            Logger.Error(ex);
            return;
        }

        if (ws is null) return;

        //string origin = Auth.GetPrincipal(ctx);

        byte[] buffer = new byte[1024];
        WebSocketReceiveResult targetResult = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), CancellationToken.None);
        string[] options = Encoding.UTF8.GetString(buffer, 0, targetResult.Count).ToLower().Split(';');

        List<Database.Entry> candidates = new List<Database.Entry>();

        string[] types = ["firewall", "router", "switch"];

        foreach (KeyValuePair<string, Database.Entry> pair in DatabaseInstances.devices.dictionary) {
            Database.Entry device = pair.Value;

            if (!device.attributes.TryGetValue("type", out Database.Attribute typeAttr)) continue;
            string type = typeAttr.value.ToLower();
            if (!types.Contains(type)) continue;

            if (!device.attributes.TryGetValue("ip", out Database.Attribute ipAttr)) continue;
            if (!device.attributes.TryGetValue("snmp profile", out Database.Attribute profileAttr)) continue;
            if (!SnmpProfiles.FromGuid(profileAttr.value, out SnmpProfiles.Profile snmpProfile) || snmpProfile is null) continue;

            string ipString = ipAttr.value.Split(";")[0].Trim();
            if (!IPAddress.TryParse(ipString, out _)) continue;

            candidates.Add(device);
        }

        try {
            byte[] message = JsonSerializer.SerializeToUtf8Bytes(new {
                initial = candidates.Select(device => new {
                    file     = device.filename,
                    type     = device.attributes.TryGetValue("type", out Database.Attribute typeAttr) ? typeAttr.value : "N/A",
                    ip       = device.attributes.TryGetValue("ip", out Database.Attribute ipAttr) ? ipAttr.value : "N/A",
                    hostname = device.attributes.TryGetValue("hostname", out Database.Attribute hostnameAttr) ? hostnameAttr.value : "N/A",
                    location = device.attributes.TryGetValue("location", out Database.Attribute locationAttr) ? locationAttr.value : "N/A",
                })
            });

            await WebSocketHelper.WsWriteText(ws, message);

            using SemaphoreSlim writeSemaphore = new SemaphoreSlim(1, 1);

            Task[] tasks = candidates.Select(async candidate => {
                if (!candidate.attributes.TryGetValue("ip", out Database.Attribute ipAttr)) return;
                if (!candidate.attributes.TryGetValue("snmp profile", out Database.Attribute profileAttr)) return;
                if (!SnmpProfiles.FromGuid(profileAttr.value, out SnmpProfiles.Profile snmpProfile) || snmpProfile is null) return;

                string ipString = ipAttr.value.Split(';')[0].Trim();
                if (!IPAddress.TryParse(ipString, out IPAddress ipAddress)) return;

                await Task.Yield();

                try {
                    try {
                        await writeSemaphore.WaitAsync();
                        await WebSocketHelper.WsWriteText(ws, $"{{\"retrieve\":\"{Data.EscapeJsonText(candidate.filename)}\"}}");
                    }
                    finally {
                        writeSemaphore.Release();
                    }

                    IList<Variable> lldpLocal = Polling.SnmpQuery(ipAddress, snmpProfile, [Oid.LLDP_LOCAL_SYS_DATA], Polling.SnmpOperation.Walk);
                    IList<Variable> lldpRemote = Polling.SnmpQuery(ipAddress, snmpProfile, [Oid.LLDP_REMOTE_SYS_DATA], Polling.SnmpOperation.Walk);

                    bool snmpResponded = lldpLocal is not null || lldpRemote is not null;

                    if (lldpLocal is not null && lldpRemote is not null) {
                        byte[] response = ComputeLldpResponse(candidate.filename, lldpLocal, lldpRemote);
                        try  {
                            await writeSemaphore.WaitAsync();
                            await WebSocketHelper.WsWriteText(ws, response);
                        }
                        finally {
                            writeSemaphore.Release();
                        }
                    }
                    else {
                        try {
                            await writeSemaphore.WaitAsync();
                            await WebSocketHelper.WsWriteText(ws, $"{{\"nolldp\":\"{Data.EscapeJsonText(candidate.filename)}\"}}");
                            await WebSocketHelper.WsWriteText(ws, $"{{\"over\":\"{Data.EscapeJsonText(candidate.filename)}\"}}");
                        }
                        finally {
                            writeSemaphore.Release();
                        }
                        return;
                    }

                    if (options.Contains("mac")) {
                        IList<Variable> dot1TpFdb = Polling.SnmpQuery(ipAddress, snmpProfile, [Oid.DOT_1D_TP_FDB], Polling.SnmpOperation.Walk);
                        if (dot1TpFdb is not null && dot1TpFdb.Count > 0) {
                            snmpResponded = true;

                            byte[] response = ComputeDot1TpFdbResponse(candidate.filename, dot1TpFdb);
                            try {
                                await writeSemaphore.WaitAsync();
                                await WebSocketHelper.WsWriteText(ws, response);
                            }
                            finally {
                                writeSemaphore.Release();
                            }
                        }
                    }

                    if (options.Contains("stp")) {
                        IList<Variable> stp = Polling.SnmpQuery(ipAddress, snmpProfile, Oid.TOPOLOGY_STP, Polling.SnmpOperation.Walk);
                        if (stp is not null && stp.Count > 0) {
                            snmpResponded = true;

                            byte[] response = ComputeStpResponse(candidate.filename, stp);
                            try {
                                await writeSemaphore.WaitAsync();
                                await WebSocketHelper.WsWriteText(ws, response);
                            }
                            finally {
                                writeSemaphore.Release();
                            }
                        }
                    }

                    if (options.Contains("vlan")) {
                        IList<Variable> dot1q = Polling.SnmpQuery(ipAddress, snmpProfile, Oid.TOPOLOGY_DOT1Q, Polling.SnmpOperation.Walk);
                        if (dot1q is not null && dot1q.Count > 0) {
                            snmpResponded = true;

                            byte[] response = ComputeDot1QResponse(candidate.filename, dot1q);
                            try {
                                await writeSemaphore.WaitAsync();
                                await WebSocketHelper.WsWriteText(ws, response);
                            }
                            finally {
                                writeSemaphore.Release();
                            }
                        }
                    }

                    if (options.Contains("traffic")) {
                        IList<Variable> traffic = Polling.SnmpQuery(ipAddress, snmpProfile, Oid.TOPOLOGY_TRAFFIC, Polling.SnmpOperation.Walk);
                        if (traffic is not null && traffic.Count > 0) {
                            snmpResponded = true;

                            byte[] response = ComputeTrafficResponse(candidate.filename, traffic);
                            try {
                                await writeSemaphore.WaitAsync();
                                await WebSocketHelper.WsWriteText(ws, response);
                            }
                            finally {
                                writeSemaphore.Release();
                            }
                        }
                    }

                    if (options.Contains("error")) {
                        IList<Variable> error = Polling.SnmpQuery(ipAddress, snmpProfile, Oid.TOPOLOGY_ERROR, Polling.SnmpOperation.Walk);
                        if (error is not null && error.Count > 0) {
                            snmpResponded = true;

                            byte[] response = ComputeErrorResponse(candidate.filename, error);
                            try {
                                await writeSemaphore.WaitAsync();
                                await WebSocketHelper.WsWriteText(ws, response);
                            }
                            finally {
                                writeSemaphore.Release();
                            }
                        }
                    }

                    if (options.Contains("speed")) {
                        IList<Variable> speed = Polling.SnmpQuery(ipAddress, snmpProfile, [Oid.IF_HC_SPEED], Polling.SnmpOperation.Walk);
                        if (speed is not null && speed.Count > 0) {
                            snmpResponded = true;

                            byte[] response = ComputeSpeedResponse(candidate.filename, speed);
                            try {
                                await writeSemaphore.WaitAsync();
                                await WebSocketHelper.WsWriteText(ws, response);
                            }
                            finally {
                                writeSemaphore.Release();
                            }
                        }
                    }

                    if (!snmpResponded) {
                        try {
                            await writeSemaphore.WaitAsync();
                            await WebSocketHelper.WsWriteText(ws, $"{{\"nosnmp\":\"{Data.EscapeJsonText(candidate.filename)}\"}}");
                        }
                        finally {
                            writeSemaphore.Release();
                        }
                    }

                    try {
                        await writeSemaphore.WaitAsync();
                        await WebSocketHelper.WsWriteText(ws, $"{{\"over\":\"{Data.EscapeJsonText(candidate.filename)}\"}}");
                    }
                    finally {
                        writeSemaphore.Release();
                    }

                }
                catch (Exception ex) {
                    try {
                        await writeSemaphore.WaitAsync();
                        await WebSocketHelper.WsWriteText(ws, $"{{\"nosnmp\":\"{Data.EscapeJsonText(candidate.filename)}\"}}");
                        await WebSocketHelper.WsWriteText(ws, $"{{\"over\":\"{Data.EscapeJsonText(candidate.filename)}\"}}");
                    }
                    finally {
                        writeSemaphore.Release();
                    }
                    Logger.Error(ex);
                }
            }).ToArray();

            await Task.WhenAll(tasks);

            await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, String.Empty, CancellationToken.None);
        }
        catch (WebSocketException) {
            return;
        }
        catch (Exception ex) {
            Logger.Error(ex);
        }
    }

    private static byte[] ComputeLldpResponse(string file, IList<Variable> rawLocal, IList<Variable> rawRemote) {
        Dictionary<string, Variable> local  = rawLocal.ToDictionary(v => v.Id.ToString());
        Dictionary<string, Variable> remote = rawRemote.ToDictionary(v => v.Id.ToString());

        local.TryGetValue("1.0.8802.1.1.2.1.3.1.0", out Variable localChassisIdSubtype);
        local.TryGetValue("1.0.8802.1.1.2.1.3.2.0", out Variable localChassisId);
        local.TryGetValue("1.0.8802.1.1.2.1.3.3.0", out Variable localHostname);
        //local.TryGetValue("1.0.8802.1.1.2.1.3.4.0", out Variable localDescription);

        Dictionary<int, int>          localPortIdSubtype     = new Dictionary<int, int>();
        Dictionary<int, string>       localPortId            = new Dictionary<int, string>();
        Dictionary<int, string>       localPortName          = new Dictionary<int, string>();

        Dictionary<int, List<int>>    remoteChassisIdSubtype = new Dictionary<int, List<int>>();
        Dictionary<int, List<string>> remoteChassisId        = new Dictionary<int, List<string>>();
        Dictionary<int, List<int>>    remotePortIdSubtype    = new Dictionary<int, List<int>>();
        Dictionary<int, List<string>> remotePortId           = new Dictionary<int, List<string>>();
        Dictionary<int, List<string>> remoteSystemName       = new Dictionary<int, List<string>>();

        Dictionary<int, List<string>> dbEntry                = new Dictionary<int, List<string>>();

        foreach (KeyValuePair<string, Variable> pair in local) {
            if (!int.TryParse(pair.Key.Split('.')[^1], out int index)) continue;

            if (pair.Key.StartsWith("1.0.8802.1.1.2.1.3.7.1.2")) {
                localPortIdSubtype.Add(index, int.TryParse(pair.Value.Data.ToString(), out int portIdSubtype) ? portIdSubtype : -1);
            }
            else if (pair.Key.StartsWith("1.0.8802.1.1.2.1.3.7.1.3")) {
                string typeString = pair.Key.Replace("1.0.8802.1.1.2.1.3.7.1.3", "1.0.8802.1.1.2.1.3.7.1.2");
                if (local.TryGetValue(typeString, out Variable typeValue)) {
                    localPortId.Add(index, GetPortId(typeValue.Data.ToString(), pair.Value.Data));
                }
                else {
                    localPortId.Add(index, pair.Value.Data.ToString());
                }
            }
            else if (pair.Key.StartsWith("1.0.8802.1.1.2.1.3.7.1.4")) {
                localPortName.Add(index, pair.Value.Data.ToString());
            }
        }

        foreach (KeyValuePair<string, Variable> pair in remote) {
            if (!int.TryParse(pair.Key.Split('.')[^2], out int index)) continue;

            if (pair.Key.StartsWith("1.0.8802.1.1.2.1.4.1.1.4")) {
                remoteChassisIdSubtype.Push(index, int.TryParse(pair.Value.Data.ToString(), out int subtype) ? subtype : -1);
            }
            else if (pair.Key.StartsWith("1.0.8802.1.1.2.1.4.1.1.5")) {
                string typeString = pair.Key.Replace("1.0.8802.1.1.2.1.4.1.1.5", "1.0.8802.1.1.2.1.4.1.1.4");
                if (remote.TryGetValue(typeString, out Variable typeValue)) {
                    remoteChassisId.Push(index, GetChassisId(typeValue.Data.ToString(), pair.Value.Data));
                }
                else {
                    remoteChassisId.Push(index, pair.Value.Data.ToString());
                }
            }
            else if (pair.Key.StartsWith("1.0.8802.1.1.2.1.4.1.1.6")) {
                remotePortIdSubtype.Push(index, int.TryParse(pair.Value.Data.ToString(), out int subtype) ? subtype : -1);
            }
            else if (pair.Key.StartsWith("1.0.8802.1.1.2.1.4.1.1.7")) {
                string typeString = pair.Key.Replace("1.0.8802.1.1.2.1.4.1.1.7", "1.0.8802.1.1.2.1.4.1.1.6");
                if (remote.TryGetValue(typeString, out Variable typeValue)) {
                    remotePortId.Push(index, GetPortId(typeValue.Data.ToString(), pair.Value.Data));
                }
                else {
                    remotePortId.Push(index, pair.Value.Data.ToString());
                }
            }
            else if (pair.Key.StartsWith("1.0.8802.1.1.2.1.4.1.1.9")) {
                remoteSystemName.Push(index, pair.Value.Data.ToString());
            }
        }

        foreach (KeyValuePair<int, List<int>> pair in remoteChassisIdSubtype) {
            int index = pair.Key;

            List<int> chassisIdSubtype = pair.Value;

            if (!remoteChassisId.TryGetValue(index, out List<string> chassisId)) continue;
            if (chassisId.Count != chassisIdSubtype.Count) continue;

            if (!remotePortIdSubtype.TryGetValue(index, out List<int> portIdSubtype)) continue;
            if (portIdSubtype.Count != chassisIdSubtype.Count) continue;

            if (!remotePortId.TryGetValue(index, out List<string> portId)) continue;
            if (portId.Count != chassisIdSubtype.Count) continue;

            if (!remoteSystemName.TryGetValue(index, out List<string> systemName)) continue;
            if (systemName.Count != chassisIdSubtype.Count) continue;

            for (int i = 0; i < chassisIdSubtype.Count; i++) {
                string match = GetDatabaseEntryByLldp(
                    chassisIdSubtype[i],
                    chassisId[i].ToLower(),
                    portIdSubtype[i],
                    portId[i].ToLower(),
                    systemName[i].ToLower()
                );

                dbEntry.Push(index, match);
            }
        }

        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(new {
            lldp = new {
                file = file,

                localChassisIdSubtype  = int.TryParse(localChassisIdSubtype.Data?.ToString(), out int localChassisIdSubtypeInt) ? localChassisIdSubtypeInt : -1,
                localChassisId         = GetChassisId(localChassisIdSubtype.Data?.ToString(), localChassisId.Data),
                localHostname          = localHostname.Data?.ToString(),
                //localDescription       = localDescription.Data.ToString(),

                localPortCount         = localPortIdSubtype?.Count ?? 0,
                localPortIdSubtype     = localPortIdSubtype,
                localPortId            = localPortId,
                localPortName          = localPortName,

                remoteChassisIdSubtype = remoteChassisIdSubtype,
                remoteChassisId        = remoteChassisId,
                remotePortIdSubtype    = remotePortIdSubtype,
                remotePortId           = remotePortId,
                remoteSystemName       = remoteSystemName,

                entry                  = dbEntry,
            }
        });

        return payload;
    }

    private static byte[] ComputeDot1TpFdbResponse(string file, IList<Variable> dot1TpFdb) {
        Dictionary<string, string> parsedResult = Protocols.Snmp.Polling.ParseResponse(dot1TpFdb);

        Dictionary<int, List<string>> macTable = new Dictionary<int, List<string>>();
        foreach (KeyValuePair<string, string> pair in parsedResult) {
            if (!pair.Key.StartsWith(Oid.DOT_1D_TP_FDB)) continue;
            if (!int.TryParse(pair.Value, out int port)) continue;

            string mac = ExtractMacFromOid(pair.Key);

            if (!macTable.TryGetValue(port, out List<string> list)) {
                list = new List<string>();
                macTable[port] = list;
            }
            list.Add(mac);
        }

        Dictionary<int, string> dbEntry = new Dictionary<int, string>();
        foreach (KeyValuePair<int, List<string>> pair in macTable) {
            if (pair.Value.Count != 1) continue;

            int port = pair.Key;
            List<string> list = pair.Value;

            string match = GetDatabaseEntryByMac(list[0]);
            if (match is not null) {
                dbEntry[port] = match;
            }
        }

        return JsonSerializer.SerializeToUtf8Bytes(new {
            dot1tp = new {
                file,
                table = macTable,
                entry = dbEntry
            }
        });
    }

    private static string ExtractMacFromOid(string oid) {
        Span<char> mac = stackalloc char[12];
        int end = oid.Length;

        for (int part = 5; part >= 0; part--) {
            int dot = oid.LastIndexOf('.', end - 1);
            int start = dot + 1;

            int value = int.Parse(oid.AsSpan(start, end - start));
            mac[part * 2] = ToHex((value >> 4) & 0xF);
            mac[part * 2 + 1] = ToHex(value & 0xF);

            end = dot;
        }

        return new string(mac);
    }

    private static char ToHex(int value) {
        return (char)(value < 10 ? '0' + value : 'a' + (value - 10));
    }

    private static byte[] ComputeStpResponse(string file, IList<Variable> stp) {
        int priority = -1;
        string topologyChanges = "--";
        string lastTopologyChange = String.Empty;
        string designatedRoot     = String.Empty;
        int rootCost = -1;
        int rootPort = -1;

        List<int> blockedPorts = new List<int>();

        for (int i = 0; i < stp.Count; i++) {
            string oid = stp[i].Id.ToString();

            if (oid.StartsWith(Protocols.Snmp.Oid.DOT_1D_STP_PRIORITY) && stp[i].Data is Integer32 priorityValue) {
                priority = priorityValue.ToInt32();
            }
            else if (oid.StartsWith(Protocols.Snmp.Oid.DOT_1D_STP_TOPOLOGY_CHANGES) && stp[i].Data is Counter32 changesValue) {
                topologyChanges = changesValue.ToString();
            }
            else if (oid.StartsWith(Protocols.Snmp.Oid.DOT_1D_STP_LAST_TOPOLOGY_CHANGE)) {
                lastTopologyChange = stp[i].Data.ToString();
            }
            else if (oid.StartsWith(Protocols.Snmp.Oid.DOT_1D_STP_DESIGNATED_ROOT) && stp[i].Data is OctetString rootValue) {
                byte[] bytes = rootValue.ToBytes();
                if (bytes.Length > 2) {
                    designatedRoot = BytesToHex(bytes, bytes.Length - 6);
                }
            }
            else if (oid.StartsWith(Protocols.Snmp.Oid.DOT_1D_STP_PORT_STATE) && stp[i].Data is Integer32 portStateValue) {
                if (portStateValue.ToInt32() == 2 && int.TryParse(oid.Split('.')[^2], out int portIndex)) { //blocking
                    blockedPorts.Add(portIndex);
                }
            }
            else if (oid.StartsWith(Protocols.Snmp.Oid.DOT_1D_STP_ROOT_COST) && stp[i].Data is Integer32 rootCostValue) {
                rootCost = rootCostValue.ToInt32();
            }
            else if (oid.StartsWith(Protocols.Snmp.Oid.DOT_1D_STP_ROOT_PORT) && stp[i].Data is Integer32 rootPortValue) {
                rootPort = rootPortValue.ToInt32();
            }
        }

        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(new {
            stp = new {
                file               = file,
                topologyChanges    = topologyChanges,
                lastTopologyChange = lastTopologyChange,
                designatedRoot     = designatedRoot,
                priority           = priority,
                rootCost           = rootCost,
                rootPort           = rootPort,
                blockedPorts       = blockedPorts,
            }
        });

        return payload;
    }

    private static byte[] ComputeDot1QResponse(string file, IList<Variable> dot1q) {
        Dictionary<int, string> names = new Dictionary<int, string>();
        Dictionary<int, string> egress = new Dictionary<int, string>();
        Dictionary<int, string> untagged = new Dictionary<int, string>();

        for (int i = 0; i < dot1q.Count; i++) {
            string oid = dot1q[i].Id.ToString();
            if (!int.TryParse(oid.Split('.')[^1], out int vlan)) continue;

            if (oid.StartsWith(Protocols.Snmp.Oid.DOT_1Q_VLAN_STATIC_NAME)) {
                names.Add(vlan, dot1q[i].Data.ToString());
            }
            else if (oid.StartsWith(Protocols.Snmp.Oid.DOT_1Q_VLAN_EGRESS) || oid.StartsWith(Protocols.Snmp.Oid.DOT_1Q_VLAN_STATIC_UNTAGGED)) {
                byte[] raw = dot1q[i].Data.ToBytes();

                int startIndex = GetPortBitmapStart(raw);
                if (startIndex == -1) continue;

                int maxIndex = Math.Min(raw.Length, startIndex + GetPortBitmapLength(raw, startIndex));

                for (int j = maxIndex - 1; j >= 1; j--) {
                    if (raw[j] != 0) break;
                    maxIndex = j;
                }

                string hex = PortsToHex(raw, startIndex, maxIndex);

                if (oid.StartsWith(Protocols.Snmp.Oid.DOT_1Q_VLAN_EGRESS)) {
                    egress.Add(vlan, hex);
                }
                else if (oid.StartsWith(Protocols.Snmp.Oid.DOT_1Q_VLAN_STATIC_UNTAGGED)) {
                    untagged.Add(vlan, hex);
                }
            }
        }

        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(new {
            dot1q = new {
                file     = file,
                names    = names,
                egress   = egress,
                untagged = untagged,
            }
        });

        return payload;
    }

    private static byte[] ComputeTrafficResponse(string file, IList<Variable> traffic) {
        Dictionary<string, long> parsedResult = Protocols.Snmp.Polling.ParseLongResponse(traffic);

        Dictionary<int, long> bytesIn             = new Dictionary<int, long>();
        Dictionary<int, long> packetsInUnicast    = new Dictionary<int, long>();
        Dictionary<int, long> packetsInMulticast  = new Dictionary<int, long>();
        Dictionary<int, long> packetsInBroadcast  = new Dictionary<int, long>();
        Dictionary<int, long> bytesOut            = new Dictionary<int, long>();
        Dictionary<int, long> packetsOutUnicast   = new Dictionary<int, long>();
        Dictionary<int, long> packetsOutMulticast = new Dictionary<int, long>();
        Dictionary<int, long> packetsOutBroadcast = new Dictionary<int, long>();

        foreach (KeyValuePair<string, long> pair in parsedResult) {
            if (!int.TryParse(pair.Key.Split('.')[^1], out int index)) continue;

            if (pair.Key.StartsWith(Protocols.Snmp.Oid.IF_HC_IN_OCTETS)) {
                bytesIn.Add(index, pair.Value);
            }
            else if (pair.Key.StartsWith(Protocols.Snmp.Oid.IF_HC_IN_UCAST_PKTS)) {
                packetsInUnicast.Add(index, pair.Value);
            }
            else if (pair.Key.StartsWith(Protocols.Snmp.Oid.IF_HC_IN_MCAST_PKTS)) {
                packetsInMulticast.Add(index, pair.Value);
            }
            else if (pair.Key.StartsWith(Protocols.Snmp.Oid.IF_HC_IN_BCAST_PKTS)) {
                packetsInBroadcast.Add(index, pair.Value);
            }
            else if (pair.Key.StartsWith(Protocols.Snmp.Oid.IF_HC_OUT_OCTETS)) {
                bytesOut.Add(index, pair.Value);
            }
            else if (pair.Key.StartsWith(Protocols.Snmp.Oid.IF_HC_OUT_UCAST_PKTS)) {
                packetsOutUnicast.Add(index, pair.Value);
            }
            else if (pair.Key.StartsWith(Protocols.Snmp.Oid.IF_HC_OUT_MCAST_PKTS)) {
                packetsOutMulticast.Add(index, pair.Value);
            }
            else if (pair.Key.StartsWith(Protocols.Snmp.Oid.IF_HC_OUT_BCAST_PKTS)) {
                packetsOutBroadcast.Add(index, pair.Value);
            }
        }

        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(new {
            traffic = new {
                file     = file,
                bytesin  = bytesIn,
                pktsinu  = packetsInUnicast,
                pktsinm  = packetsInMulticast,
                pktsinb  = packetsInBroadcast,
                bytesout = bytesOut,
                pktsoutu = packetsOutUnicast,
                pktsoutm = packetsOutMulticast,
                pktsoutb = packetsOutBroadcast,
            }
        });

        return payload;
    }

    private static byte[] ComputeErrorResponse(string file, IList<Variable> error) {
        Dictionary<string, string> parsedResult = Protocols.Snmp.Polling.ParseResponse(error);

        Dictionary<int, int> errIn = new Dictionary<int, int>();
        Dictionary<int, int> errOut = new Dictionary<int, int>();

        foreach (KeyValuePair<string, string> pair in parsedResult) {
            if (!int.TryParse(pair.Key.Split('.')[^1], out int index)) continue;

            if (pair.Key.StartsWith(Protocols.Snmp.Oid.IF_IN_ERROR)) {
                errIn.Add(index, int.TryParse(pair.Value, out int errCount) ? errCount : 0);
            }
            else if (pair.Key.StartsWith(Protocols.Snmp.Oid.IF_OUT_ERROR)) {
                errOut.Add(index, int.TryParse(pair.Value, out int errCount) ? errCount : 0);
            }
        }

        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(new {
            error = new {
                file = file,
                @in  = errIn,
                @out = errOut
            }
        });

        return payload;
    }

    private static byte[] ComputeSpeedResponse(string file, IList<Variable> speed) {
        Dictionary<string, long> parsedResult = Protocols.Snmp.Polling.ParseLongResponse(speed);
        Dictionary<int, long> speeds = new Dictionary<int, long>();

        foreach (KeyValuePair<string, long> pair in parsedResult) {
            if (!int.TryParse(pair.Key.Split('.')[^1], out int index)) continue;
            speeds.Add(index, pair.Value);
        }

        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(new {
            speed = new {
                file  = file,
                value = speeds
            }
        });

        return payload;
    }

    private static string GetChassisId(string subtype, ISnmpData value) {
        if (value is null) return String.Empty;

        byte[] bytes = value.ToBytes();

        switch (subtype) {
        case "4": //mac address
            if (bytes.Length - 2 == 6) {
                return $"{(bytes[2]).ToString("x2")}{(bytes[3]).ToString("x2")}{(bytes[4]).ToString("x2")}{(bytes[5]).ToString("x2")}{(bytes[6]).ToString("x2")}{(bytes[7]).ToString("x2")}";
            }
            return value.ToString();

        case "5": //network address
            if (bytes.Length - 3 == 4) {
                return $"{bytes[3]}.{bytes[4]}.{bytes[5]}.{bytes[6]}";
            }
            else if (bytes.Length - 3 == 16) {
                return $"{bytes[3].ToString("x2")}{bytes[4].ToString("x2")}:{bytes[5].ToString("x2")}{bytes[6].ToString("x2")}:{bytes[7].ToString("x2")}{bytes[8].ToString("x2")}:{bytes[9].ToString("x2")}{bytes[10].ToString("x2")}:{bytes[11].ToString("x2")}{bytes[12].ToString("x2")}:{bytes[13].ToString("x2")}{bytes[14].ToString("x2")}:{bytes[15].ToString("x2")}{bytes[16].ToString("x2")}:{bytes[17].ToString("x2")}{bytes[18].ToString("x2")}";
            }
            return value.ToString();

        default: return value.ToString();
        }
    }

    private static string GetPortId(string subtype, ISnmpData value) {
        byte[] bytes = value.ToBytes();

        switch (subtype) {
        case "3": // mac address
            if (bytes.Length - 2 == 6) {
                return $"{(bytes[2]).ToString("x2")}{(bytes[3]).ToString("x2")}{(bytes[4]).ToString("x2")}{(bytes[5]).ToString("x2")}{(bytes[6]).ToString("x2")}{(bytes[7]).ToString("x2")}";
            }
            return value.ToString();

        case "4": //network address
            if (bytes.Length - 3 == 4) {
                return $"{bytes[3]}.{bytes[4]}.{bytes[5]}.{bytes[6]}";
            }
            else if (bytes.Length - 3 == 16) {
                return $"{bytes[3].ToString("x2")}{bytes[4].ToString("x2")}:{bytes[5].ToString("x2")}{bytes[6].ToString("x2")}:{bytes[7].ToString("x2")}{bytes[8].ToString("x2")}:{bytes[9].ToString("x2")}{bytes[10].ToString("x2")}:{bytes[11].ToString("x2")}{bytes[12].ToString("x2")}:{bytes[13].ToString("x2")}{bytes[14].ToString("x2")}:{bytes[15].ToString("x2")}{bytes[16].ToString("x2")}:{bytes[17].ToString("x2")}{bytes[18].ToString("x2")}";
            }
            return value.ToString();

        default:
            return value.ToString();
        }
    }

    private static string GetDatabaseEntryByLldp(int chassisIdSubtype, string chassisId, int portIdSubtype, string portId, string systemName) {
        switch (chassisIdSubtype) {
        case 4: //mac
            foreach (KeyValuePair<string, Database.Entry> device in DatabaseInstances.devices.dictionary) {
                if (MatchDatabaseAttribute(device.Value, "mac address", chassisId)) {
                    return device.Key;
                }
            }
            break;

        case 5: //ip address
            foreach (KeyValuePair<string, Database.Entry> device in DatabaseInstances.devices.dictionary) {
                if (MatchDatabaseAttribute(device.Value, "ip", chassisId)) {
                    return device.Key;
                }
            }
            break;

        case 7: //local
            foreach (KeyValuePair<string, Database.Entry> device in DatabaseInstances.devices.dictionary) {
                if (MatchDatabaseAttribute(device.Value, "hostname", chassisId)) {
                    return device.Key;
                }
            }
            break;
        }

        switch (portIdSubtype) {
        case 3: //mac
            foreach (KeyValuePair<string, Database.Entry> device in DatabaseInstances.devices.dictionary) {
                if (MatchDatabaseAttribute(device.Value, "mac address", portId)) {
                    return device.Key;
                }
            }
            break;

        case 4: //ip address
            foreach (KeyValuePair<string, Database.Entry> device in DatabaseInstances.devices.dictionary) {
                if (MatchDatabaseAttribute(device.Value, "ip", portId)) {
                    return device.Key;
                }
            }
            break;
        }

        foreach (KeyValuePair<string, Database.Entry> device in DatabaseInstances.devices.dictionary) {
            if (MatchDatabaseAttribute(device.Value, "hostname", systemName)) {
                return device.Key;
            }
        }

        return null;
    }

    private static string GetDatabaseEntryByMac(string mac) {
        foreach (KeyValuePair<string, Database.Entry> device in DatabaseInstances.devices.dictionary) {
            if (MatchDatabaseAttribute(device.Value, "mac address", mac)) {
                return device.Key;
            }
        }

        return null;
    }

    private static bool MatchDatabaseAttribute(Database.Entry entry, string attributeName, string compare) {
        if (!entry.attributes.TryGetValue(attributeName, out Database.Attribute attribute)) return false;

        string value = attribute.value.ToLower();
        if (String.IsNullOrEmpty(value)) return false;

        string[] split = attributeName == "mac address"
            ? value.Split(';').Select(o => o.Trim().Replace(":", String.Empty).Replace("-", String.Empty).Replace(".", String.Empty)).ToArray()
            : value.Split(';').Select(o => o.Trim()).ToArray();

        return split.Contains(compare);
    }

    internal static int GetPortBitmapStart(byte[] raw) {
        if (raw.Length > 4
            && raw[0] == 0x04
            && raw[2] == 0x02
            && raw[3] == 0x02) {
            return 4;
        }

        return raw.Length >= 3 ? 2 : 0;
    }

    internal static int GetPortBitmapLength(byte[] raw, int startIndex) {
        if (raw.Length > 1 && raw[0] == 0x04) return raw[1];
        return raw.Length - startIndex;
    }

    private static string BytesToHex(byte[] raw, int startIndex) {
        int size = raw.Length - startIndex;
        Span<char> hex = stackalloc char[size * 2];

        for (int i = 0; i < size; i++) {
            string a = raw[i + startIndex].ToString("x2");
            hex[i * 2] = a[0];
            hex[i * 2 + 1] = a[1];
        }

        return new String(hex);
    }

    private static string PortsToHex(byte[] raw, int startIndex, int maxIndex) {
        int size = maxIndex - startIndex;
        Span<char> hex = stackalloc char[size * 2];

        for (int i = 0; i < size; i++) {
            string a = raw[startIndex + i].ToString("x2");
            hex[i * 2] = a[0];
            hex[i * 2 + 1] = a[1];
        }

        return new String(hex);
    }

}