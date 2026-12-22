using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data;
using System.DirectoryServices;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Protest.Http;
using Protest.Tools;
using Protest.Integration;
using Lextm.SharpSnmpLib;
using System.Net.Sockets;

namespace Protest.Tasks;

internal static class Fetch {

    enum FetchType : byte {
        none    = 0,
        devices = 1,
        users   = 2,
    }

    struct Result {
        public string name;
        public FetchType type;
        public long      started;
        public long      finished;
        public int       successful;
        public int       unsuccessful;
        public ConcurrentDictionary<string, ConcurrentDictionary<string, string[]>> dataset;
    }

    public readonly record struct IntegrationSelectors(string Eset, string Entra, string Unifi);

    private static readonly JsonSerializerOptions fetchSerializerOptions;

    public static TaskWrapper task;
    private static Result? result;

    static Fetch() {
        fetchSerializerOptions = new JsonSerializerOptions();
        fetchSerializerOptions.Converters.Add(new FetchedDataJsonConverter());
    }

    public static byte[] SingleDeviceSerialize(HttpListenerContext ctx, bool asynchronous = false) {
        Dictionary<string, string> parameters = Listener.ParseQuery(ctx);

        if (parameters is null) {
            return Data.CODE_INVALID_ARGUMENT.Array;
        }

        parameters.TryGetValue("target", out string target);
        parameters.TryGetValue("wmi", out string wmi);
        parameters.TryGetValue("ldap", out string ldap);
        parameters.TryGetValue("snmp", out string snmpProfileGuid);
        parameters.TryGetValue("portscan", out string portScan);
        parameters.TryGetValue("eset", out string esetApi);
        parameters.TryGetValue("entra", out string entraApi);
        parameters.TryGetValue("unifi", out string unifiApi);

        if (target is null) {
            return Data.CODE_INVALID_ARGUMENT.Array;
        }

        SnmpProfiles.Profile[] snmpProfiles = null;
        if (SnmpProfiles.FromGuid(snmpProfileGuid, out SnmpProfiles.Profile snmpProfile)) {
            snmpProfiles = new SnmpProfiles.Profile[] { snmpProfile };
        }

        ConcurrentDictionary<string, string[]> data = SingleDevice(
            target,
            true,
            wmi?.Equals("true") ?? false,
            ldap?.Equals("true") ?? false,
            snmpProfiles,
            portScan,
            new IntegrationSelectors(
                Integration.Integration.NormalizeSelector(esetApi),
                Integration.Integration.NormalizeSelector(entraApi),
                Integration.Integration.NormalizeSelector(unifiApi)
            ),
            asynchronous,
            CancellationToken.None
        );

        if (data is null || data.IsEmpty) {
            return "{\"error\":\"Failed to fetch data.\"}"u8.ToArray();
        }

        return JsonSerializer.SerializeToUtf8Bytes(data, fetchSerializerOptions);
    }

    public static async Task<ConcurrentDictionary<string, string[]>> SingleDeviceAsync(string target, bool useDns, bool useWmi, bool useLdap, SnmpProfiles.Profile[] snmpProfiles, string argPortScan, IntegrationSelectors integrations, bool asynchronous, CancellationToken token) {
        PingReply reply = null;
        try {
            using Ping ping = new Ping();
            reply = await ping.SendPingAsync(target, 1500);
            if (reply.Status != IPStatus.Success) {
                reply = await ping.SendPingAsync(target, 1500);
            }
        }
        catch (Exception ex) {
            Logger.Debug(ex);
        }

        if (reply?.Status == IPStatus.Success) {
            ConcurrentDictionary<string, string[]> data = SingleDevice(target, useDns, useWmi, useLdap, snmpProfiles, argPortScan, integrations, asynchronous, token);
            return data;
        }

        return null;
    }
    public static ConcurrentDictionary<string, string[]> SingleDevice(string target, bool useDns, bool useWmi, bool useLdap, SnmpProfiles.Profile[] snmpProfiles, string argPortScan, IntegrationSelectors integrations, bool asynchronous, CancellationToken token) {
        string esetSelector = integrations.Eset;
        string entraSelector = integrations.Entra;
        string unifiSelector = integrations.Unifi;

        if (target.Contains(';')) {
            target = target.Split(';')[0].Trim();
        }

        bool isIp = IPAddress.TryParse(target, out IPAddress ipAddress);

        string hostname = null;
        IPAddress[] ipList = Array.Empty<IPAddress>();

        if (isIp) {
            ipList = new IPAddress[] { ipAddress };
            try {
                hostname = Dns.GetHostEntry(target).HostName;
            }
            catch (SocketException) { }
            catch (Exception ex) {
                Logger.Debug(ex);
            }
        }
        else {
            hostname = target;
            try {
                ipList = Dns.GetHostAddresses(target).Where(o => !IPAddress.IsLoopback(o)).ToArray();
            }
            catch (Exception ex) {
                Logger.Debug(ex);
            }
        }

        if (ipList.Length == 0) {
            return null;
        }

        Dictionary<string, string> wmi = new Dictionary<string, string>();
        Dictionary<string, string> ad = new Dictionary<string, string>();
        string netBios = Protocols.NetBios.GetBiosName(ipList.First()?.ToString());

        Task tWmi = null, tAd = null, tPortScan = null;

        if (useWmi) {
            tWmi = new Task(() => {
                if (!OperatingSystem.IsWindows()) return;
                wmi = Protocols.Wmi.WmiFetch(target, token);

                if (wmi.TryGetValue("owner", out string owner)) {
                    if (owner.IndexOf('\\') > -1) {
                        owner = owner.Split('\\')[1];
                    }
                    SearchResult user = Protocols.Ldap.GetUser(owner);
                    string fn = String.Empty, sn = String.Empty;

                    if (user is not null && user.Properties["givenName"].Count > 0)
                        fn = user.Properties["givenName"][0].ToString();

                    if (user is not null && user.Properties["sn"].Count > 0)
                        sn = user.Properties["sn"][0].ToString();

                    string fullname = $"{fn} {sn}".Trim();
                    if (!String.IsNullOrEmpty(fullname)) {
                        wmi.Add("owner name", fullname);
                    }
                }
            });
        }

        if (useLdap) {
            tAd = new Task(() => {
                if (!OperatingSystem.IsWindows()) return;
                if (hostname is null) return;

                SearchResult result = Protocols.Ldap.GetWorkstation(hostname);
                if (result is null) return;

                if (result.Properties["description"].Count > 0) {
                    string value = result.Properties["description"][0].ToString();
                    if (value.Length > 0) ad.Add("description", value);
                }

                if (result.Properties["distinguishedName"].Count > 0) {
                    string value = result.Properties["distinguishedName"][0].ToString();
                    if (value.Length > 0) ad.Add("distinguished name", value);
                }

                if (result.Properties["dNSHostName"].Count > 0) {
                    string value = result.Properties["dNSHostName"][0].ToString();
                    if (value.Length > 0) ad.Add("fqdn", value);
                }

                if (result.Properties["operatingSystem"].Count > 0) {
                    string value = result.Properties["operatingSystem"][0].ToString();
                    if (value.Length > 0) ad.Add("operating system", value);
                }

                if (result.Properties["whenCreated"].Count > 0) {
                    string value = result.Properties["whenCreated"][0].ToString();
                    if (value.Length > 0) ad.Add("created on dc", value);
                }

                /*if (result.Properties["whenChanged"].Count > 0) {
                    string value = result.Properties["whenChanged"][0].ToString();
                    if (value.Length > 0) ad.Add("CHANGED ON DC", value);
                }*/

                ad.Add("object guid", new Guid((byte[])result.Properties["objectGuid"][0]).ToString());
            });
        }

        StringBuilder portsBuilder = new StringBuilder();
        if (argPortScan is not null) {
            tPortScan = new Task(() => { //not async, its caller would not wait for the ports

                switch (argPortScan) {

                case "wellknown": {
                    bool[] ports = PortScan.PortsScanAsync(target, 1, 1023, 500, token).GetAwaiter().GetResult();
                    for (int i = 0; i < ports.Length; i++) {
                        if (!ports[i]) continue;
                        portsBuilder.Append(portsBuilder.Length == 0 ? i + 1 : $"; {i + 1}");
                    }
                    break;
                }

                case "extended": {
                    bool[] ports = PortScan.PortsScanAsync(target, 1, 8191, 500, token).GetAwaiter().GetResult();
                    for (int i = 0; i < ports.Length; i++) {
                        if (!ports[i]) continue;
                        portsBuilder.Append(portsBuilder.Length == 0 ? i + 1 : $"; {i + 1}");
                    }
                    break;
                }

                default: {
                    short[] portsPool = PortScan.BASIC_PORTS;
                    bool[] ports = PortScan.PortsScanAsync(target, portsPool, 1000, token).GetAwaiter().GetResult();
                    for (int i = 0; i < ports.Length; i++) {
                        if (!ports[i]) continue;
                        portsBuilder.Append(portsBuilder.Length == 0 ? portsPool[i] : $"; {portsPool[i]}");
                    }
                    break;
                }
                }
            });
        }

        if (asynchronous) {
            List<Task> tasks = new List<Task>();
            if (tWmi is not null) tasks.Add(tWmi);
            if (tAd is not null) tasks.Add(tAd);
            if (tPortScan is not null) tasks.Add(tPortScan);


            for (int i = 0; i < tasks.Count; i++) {
                tasks[i].Start();
            }

            Task.WhenAll(tasks).GetAwaiter().GetResult();
        }
        else {
            tWmi?.Start();
            tWmi?.Wait(token);
            if (token.IsCancellationRequested) return null;

            tAd?.Start();
            tAd?.Wait(token);
            if (token.IsCancellationRequested) return null;


            tPortScan?.Start();
            tPortScan?.Wait(token);
            if (token.IsCancellationRequested) return null;
        }

        ConcurrentDictionary<string, string[]> data = new ConcurrentDictionary<string, string[]>();

        foreach (KeyValuePair<string, string> o in wmi) {
            data.TryAdd(o.Key, new string[] { o.Value, "WMI", String.Empty });
        }

        foreach (KeyValuePair<string, string> o in ad) {
            string key = o.Key;
            if (key == "operating system") { //os not found in ad, use wmi
                if (!wmi.ContainsKey("operating system")) {
                    data.TryAdd(key, new string[] { o.Value, "LDAP", String.Empty });
                }
            }
            else {
                data.TryAdd(key, new string[] { o.Value, "LDAP", String.Empty });
            }
        }

        string portsString = portsBuilder.ToString();
        if (!String.IsNullOrEmpty(portsString)) {
            data.TryAdd("ports", new string[] { portsString, "Port-scan", String.Empty });
        }

        if (wmi.TryGetValue("mac address", out string mac)) {
            mac = mac.Split(';')[0].Trim();
        }
        else {
            mac = Protocols.Arp.ArpRequest(target);
            if (mac is not null && mac.Length > 0) {
                data.TryAdd("mac address", new string[] { mac, "ARP", String.Empty });
            }
        }

        if (!wmi.ContainsKey("manufacturer") && !String.IsNullOrEmpty(mac)) {
            byte[] manufacturerArray = MacLookup.Lookup(mac);
            if (manufacturerArray is not null) {
                string manufacturer = Encoding.UTF8.GetString(manufacturerArray);
                if (manufacturer.Length > 0 && manufacturer != "not found") {
                    data.TryAdd("manufacturer", new string[] { manufacturer, "MAC lookup", String.Empty });
                }
            }
        }

        if (!wmi.ContainsKey("hostname")) {
            if (netBios is not null && netBios.Length > 0) { //use netbios
                data.TryAdd("hostname", new string[] { netBios, "NetBIOS", String.Empty });
            }
            else if (useDns && hostname is not null && hostname.Length > 0) { //use dns
                if (hostname.Contains('.')) {
                    hostname = hostname.Split('.')[0];
                }
                data.TryAdd("hostname", new string[] { hostname, "DNS", String.Empty });
            }
        }

        if (!data.ContainsKey("ip") && ipList is not null) {
            data.TryAdd("ip", new string[] { String.Join("; ", ipList.Select(o => o.ToString())), "IP", String.Empty });
        }

        if (!data.ContainsKey("type") && data.TryGetValue("operating system", out string[] value)) {
            string os = value[0];
            if (os.Contains("server", StringComparison.CurrentCultureIgnoreCase)) { //if os is windows server, set type as server
                data.TryAdd("type", new string[] { "Server", "LDAP", String.Empty });
            }
        }

        if (token.IsCancellationRequested) return null;

        if (!data.ContainsKey("type") && !String.IsNullOrEmpty(portsString)) {
            int[] ports = portsString.Split(';').Select(o => int.Parse(o.Trim())).ToArray();

            if (ports.Contains(445) && ports.Contains(3389) && (ports.Contains(53) || ports.Contains(67) || ports.Contains(389) || ports.Contains(636) || ports.Contains(853))) { //SMB, RDP, DNS, DHCP, LDAP
                data.TryAdd("type", new string[] { "Server", "Port-scan", String.Empty });
            }
            else if (ports.Contains(445) && ports.Contains(3389)) { //SMB, RDP
                data.TryAdd("type", new string[] { "Workstation", "Port-scan", String.Empty });
            }
            else if (ports.Contains(515) || ports.Contains(631) || ports.Contains(9100)) { //LPD, IPP, Print-server
                data.TryAdd("type", new string[] { "Printer", "Port-scan", String.Empty });
            }
            else if (ports.Contains(6789)) { //ap
                data.TryAdd("type", new string[] { "Access point", "Port-scan", String.Empty });
            }
            else if (ports.Contains(7442) || ports.Contains(7550)) { //cam
                data.TryAdd("type", new string[] { "Camera", "Port-scan", String.Empty });
            }
        }

        if (!data.ContainsKey("type") && wmi.Count > 0) {
            data.TryAdd("type", new string[] { "Workstation", "WMI", String.Empty });
        }

        if (token.IsCancellationRequested) return null;

        if (snmpProfiles is not null) {
            IList<Variable> snmpResult;
            SnmpProfiles.Profile profile;

            if (snmpProfiles.Length == 0) {
                snmpResult = null;
                profile = null;
            }
            else if (snmpProfiles.Length == 1) {
                snmpResult = Protocols.Snmp.Polling.SnmpQuery(ipAddress, snmpProfiles[0], Protocols.Snmp.Oid.GENERIC_OID, Protocols.Snmp.Polling.SnmpOperation.Get);
                profile = snmpProfiles[0];
            }
            else {
                (snmpResult, profile) = Protocols.Snmp.Polling.SnmpQueryTrialAndError(ipAddress, snmpProfiles, Protocols.Snmp.Oid.GENERIC_OID, token);
            }

            Dictionary<string, string> formatted = Protocols.Snmp.Polling.ParseResponse(snmpResult);
            if (formatted is not null && formatted.TryGetValue(Protocols.Snmp.Oid.SYSTEM_DESCRIPTOR, out string snmpDescription)) {
                data.TryAdd("descriptor", new string[] { snmpDescription, "SNMP", String.Empty });
            }
            if (formatted is not null && formatted.TryGetValue(Protocols.Snmp.Oid.SYSTEM_NAME, out string snmpHostname) && !String.IsNullOrEmpty(snmpHostname)) {
                data.TryAdd("hostname", new string[] { snmpHostname.Split(".")[0], "SNMP", String.Empty });
            }
            if (formatted is not null && formatted.TryGetValue(Protocols.Snmp.Oid.SYSTEM_LOCATION, out string snmpLocation) && !String.IsNullOrEmpty(snmpLocation)) {
                data.TryAdd("location", new string[] { snmpLocation, "SNMP", String.Empty });
            }
            if (formatted is not null && formatted.TryGetValue(Protocols.Snmp.Oid.SYSTEM_CONTACT, out string snmpContact) && !String.IsNullOrEmpty(snmpContact)) {
                data.TryAdd("contact", new string[] { snmpContact, "SNMP", String.Empty });
            }

            if (snmpResult is not null) {
                data.TryAdd("snmp profile", new string[] { profile.guid.ToString(), "SNMP", String.Empty });
            }

            if (token.IsCancellationRequested) return null;

            if (!data.ContainsKey("mac address")) {
                IList<Variable> macAddressResult = Protocols.Snmp.Polling.SnmpQuery(ipAddress, profile, [Protocols.Snmp.Oid.LLDP_LOCAL_SYS_DATA], Protocols.Snmp.Polling.SnmpOperation.Walk);

                if (macAddressResult is not null) {
                    Dictionary<string, byte[]> parsed = Protocols.Snmp.Polling.ParseResponseBytes(macAddressResult);
                    if (parsed is not null && parsed.TryGetValue(Protocols.Snmp.Oid.LLDP_LOCAL_CHASSIS_ID_TYPE, out byte[] chassisIdType)
                        && chassisIdType.Length >= 3 && chassisIdType[2] == 4
                        && parsed.TryGetValue(Protocols.Snmp.Oid.LLDP_LOCAL_CHASSIS_ID, out byte[] chassisId)
                        && chassisId.Length == 8
                        && chassisId.Any(o => o != 0)) {

                        string macAddress = BitConverter.ToString(chassisId, 2).Replace('-', ':');
                        data.TryAdd("mac address", new string[] { String.Join("; ", macAddress), "SNMP", String.Empty });
                    }
                }
            }

            if (!data.ContainsKey("type")) {
                if (token.IsCancellationRequested) return null;
                IList<Variable> dot1dBaseBridgeAddress = Protocols.Snmp.Polling.SnmpQuery(ipAddress, profile, ["1.3.6.1.2.1.17.1.1.0"], Protocols.Snmp.Polling.SnmpOperation.Get);
                if (dot1dBaseBridgeAddress?.Count > 0) {
                    data.TryAdd("type", new string[] { "Switch", "SNMP", String.Empty });
                }
            }

            if (data.TryGetValue("type", out string[] type) && profile is not null) {
                if (token.IsCancellationRequested) return null;

                switch (type[0].ToLower().Trim()) {
                case "fax":
                case "multiprinter":
                case "ticket printer":
                case "printer":
                    IList<Variable> printerResult = Protocols.Snmp.Polling.SnmpQuery(ipAddress, profile, Protocols.Snmp.Oid.PRINTERS_OID, Protocols.Snmp.Polling.SnmpOperation.Get);
                    Dictionary<string, string> printerFormatted = Protocols.Snmp.Polling.ParseResponse(printerResult);
                    if (printerFormatted is not null && printerFormatted.TryGetValue(Protocols.Snmp.Oid.PRINTER_MODEL, out string snmpModel)) {
                        data.TryAdd("model", new string[] { snmpModel, "SNMP", String.Empty });
                    }
                    if (printerFormatted is not null && printerFormatted.TryGetValue(Protocols.Snmp.Oid.PRINTER_SERIAL_NO, out string snmpSerialNo)) {
                        data.TryAdd("serial number", new string[] { snmpSerialNo, "SNMP", String.Empty });
                    }
                    break;

                case "firewall":
                case "router":
                case "switch":
                    string interfaces = Protocols.Snmp.Polling.FetchInterfaces(ipList[0], profile);
                    if (interfaces is null) break;
                    data.TryAdd(".interfaces", new string[] { interfaces, "SNMP", String.Empty });
                    break;
                }
            }
        }

        if (token.IsCancellationRequested) {
            return null;
        }

        data.TryGetValue("fqdn", out string[] dataFqdn);
        data.TryGetValue("hostname", out string[] dataHostname);

        if (esetSelector is not null) {
            Eset.FetchAllAsync(esetSelector).GetAwaiter().GetResult();

            Eset.DeviceEntry esetEntry = default;
            string esetSource = null;
            bool esetMatch =
                (dataFqdn?.Length > 0 && Eset.TryResolveDevice(dataFqdn[0], out esetEntry, out esetSource, esetSelector)) ||
                (dataHostname?.Length > 0 && Eset.TryResolveDevice(dataHostname[0], out esetEntry, out esetSource, esetSelector));

            if (esetMatch) {
                data.TryAdd("eset uuid", new[] { esetEntry.uuid, esetSource, string.Empty });

                if (!data.ContainsKey("operating system") && esetEntry.os is not null) {
                    data.TryAdd("operating system", new[] { esetEntry.os, esetSource, string.Empty });
                }

                if (!data.ContainsKey("os version") && esetEntry.osVer is not null) {
                    data.TryAdd("os version", new[] { esetEntry.osVer, esetSource, string.Empty });
                }

                if (esetEntry.ip is not null) {
                    if (esetEntry.ip.Contains('.') && !data.ContainsKey("ip")) {
                        data.TryAdd("ip", new[] { esetEntry.ip, esetSource, string.Empty });
                    }
                    else if (esetEntry.ip.Contains(':') && !data.ContainsKey("ipv6")) {
                        data.TryAdd("ipv6", new[] { esetEntry.ip, esetSource, string.Empty });
                    }
                }

                if (!data.ContainsKey("mac address") && esetEntry.mac is not null) {
                    data.TryAdd("mac address", new[] { esetEntry.mac, esetSource, string.Empty });
                }

                if (!data.ContainsKey("manufacturer") && esetEntry.manufacturer is not null) {
                    data.TryAdd("manufacturer", new[] { esetEntry.manufacturer, esetSource, string.Empty });
                }

                if (!data.ContainsKey("serial number") && esetEntry.serialNumber is not null) {
                    data.TryAdd("serial number", new[] { esetEntry.serialNumber, esetSource, string.Empty });
                }

                if (!data.ContainsKey("processor") && esetEntry.processors is not null) {
                    StringBuilder cpuString = new StringBuilder();
                    for (int i = 0; i < esetEntry.processors.Length; i++) {
                        if (String.IsNullOrEmpty(esetEntry.processors[i])) continue;
                        if (cpuString.Length > 0) cpuString.Append("; ");
                        string name = Data.ProcessorString(esetEntry.processors[i]);
                        cpuString.Append(name);
                    }
                    data.TryAdd("processor", new[] { cpuString.ToString(), esetSource, string.Empty });
                }
            }
        }

        if (entraSelector is not null) {
            EntraId.FetchDevicesAsync(entraSelector, false, token).GetAwaiter().GetResult();

            EntraId.DeviceEntry entraEntry = default;
            string entraSource = null;
            bool entraMatch = (dataFqdn?.Length > 0 && EntraId.TryResolveDevice(dataFqdn[0], entraSelector, out entraEntry, out entraSource)) ||
                (dataHostname?.Length > 0 && EntraId.TryResolveDevice(dataHostname[0], entraSelector, out entraEntry, out entraSource));

            if (entraMatch) {
                if (!String.IsNullOrEmpty(entraEntry.deviceId)) {
                    data.TryAdd("entra device id", new[] { entraEntry.deviceId, entraSource, string.Empty });
                }

                if (!data.ContainsKey("operating system") && entraEntry.os is not null) {
                    data.TryAdd("operating system", new[] { entraEntry.os, entraSource, string.Empty });
                }

                if (!data.ContainsKey("os version") && entraEntry.osVer is not null) {
                    data.TryAdd("os version", new[] { entraEntry.osVer, entraSource, string.Empty });
                }

                if (!data.ContainsKey("manufacturer") && entraEntry.manufacturer is not null) {
                    data.TryAdd("manufacturer", new[] { entraEntry.manufacturer, entraSource, string.Empty });
                }

                if (!data.ContainsKey("model") && entraEntry.model is not null) {
                    data.TryAdd("model", new[] { entraEntry.model, entraSource, string.Empty });
                }
            }
        }

        if (unifiSelector is not null) {
            UniFi.RefreshAllAsync(unifiSelector, false, token).GetAwaiter().GetResult();

            string[] dataMacs = data.TryGetValue("mac address", out string[] macValue) ? macValue[0].Split(';') : [];
            string[] dataIps = data.TryGetValue("ip", out string[] ipValue) ? ipValue[0].Split(';') : [];

            if (UniFi.TryResolveDevice(dataMacs, dataIps, unifiSelector, out UniFi.DeviceEntry unifiEntry, out string unifiSource)) {
                ApplyUnifiDevice(data, unifiEntry, unifiSource);
            }
        }

        return data;
    }

    private static void ApplyUnifiDevice(ConcurrentDictionary<string, string[]> data, UniFi.DeviceEntry device, string source) {
        if (device.type is not null && (!data.TryGetValue("type", out string[] type) || type[1] == "Port-scan")) {
            data["type"] = new[] { device.type, source, String.Empty };
        }

        void Add(string key, string value) {
            if (!String.IsNullOrWhiteSpace(value)) {
                data.TryAdd(key, new[] { value, source, String.Empty });
            }
        }

        Add("name", device.name);
        Add("ip", device.ip);
        Add("mac address", device.mac);
        Add("manufacturer", "Ubiquiti");
        Add("model", device.model);
        Add("firmware version", device.firmware);
        Add("serial number", device.serial);
        Add("unifi id", device.id);
    }

    public static byte[] SingleUserSerialize(HttpListenerContext ctx) {
        Dictionary<string, string> parameters = Listener.ParseQuery(ctx);

        if (parameters is null) {
            return Data.CODE_INVALID_ARGUMENT.Array;
        }

        parameters.TryGetValue("target", out string target);

        if (target is null) {
            return Data.CODE_INVALID_ARGUMENT.Array;
        }

        ConcurrentDictionary<string, string[]> data = SingleUser(target);

        if (data is null || data.IsEmpty) {
            return "{\"error\":\"Failed to fetch data.\"}"u8.ToArray();
        }

        return JsonSerializer.SerializeToUtf8Bytes(data, fetchSerializerOptions);
    }
    public static ConcurrentDictionary<string, string[]> SingleUser(string target) {
        if (!OperatingSystem.IsWindows()) return null;

        Dictionary<string, string> fetch = Protocols.Ldap.AdFetch(target);
        if (fetch is null) return null;

        ConcurrentDictionary<string, string[]> data = new ConcurrentDictionary<string, string[]>();

        foreach (KeyValuePair<string, string> o in fetch) {
            data.TryAdd(o.Key, new string[] { o.Value.ToString(), "LDAP", String.Empty });
        }

        return data;
    }

    public static byte[] DevicesTask(HttpListenerContext ctx, string origin) {
        Dictionary<string, string> parameters = Listener.ParseQuery(ctx);

        if (parameters is null) return Data.CODE_INVALID_ARGUMENT.Array;

        parameters.TryGetValue("range", out string range);
        parameters.TryGetValue("domain", out string domain);

        using StreamReader reader = new StreamReader(ctx.Request.InputStream, ctx.Request.ContentEncoding);
        string payload = reader.ReadToEnd();
        string[] payloadLines = payload.Split("\n");

        string dns = null;
        string wmi = null;
        string ldap = null;
        string portScan = null;
        string esetApi = null;
        string entraApi = null;
        string unifiApi = null;
        string retriesStr = null;
        string intervalStr = null;

        string snmp2 = null;
        string[] snmp2Profiles = null;

        string snmp3 = null;
        string[] snmp3Profiles = null;

        for (int i = 0; i < payloadLines.Length; i++) {
            if (payloadLines[i].StartsWith("dns=")) {
                dns = payloadLines[i][4..].Trim();
            }
            else if (payloadLines[i].StartsWith("wmi=")) {
                wmi = payloadLines[i][4..].Trim();
            }
            else if (payloadLines[i].StartsWith("ldap=")) {
                ldap = payloadLines[i][5..].Trim();
            }
            else if (payloadLines[i].StartsWith("portscan=")) {
                portScan = payloadLines[i][9..].Trim();
            }
            else if (payloadLines[i].StartsWith("eset=")) {
                esetApi = payloadLines[i][5..].Trim();
            }
            else if (payloadLines[i].StartsWith("entra=")) {
                entraApi = payloadLines[i][6..].Trim();
            }
            else if (payloadLines[i].StartsWith("unifi=")) {
                unifiApi = payloadLines[i][6..].Trim();
            }
            else if (payloadLines[i].StartsWith("retries=")) {
                retriesStr = payloadLines[i][8..].Trim();
            }
            else if (payloadLines[i].StartsWith("interval=")) {
                intervalStr = payloadLines[i][9..].Trim();
            }
            else if (payloadLines[i].StartsWith("snmp2=")) {
                snmp2 = payloadLines[i][6..].Trim();
            }
            else if (payloadLines[i].StartsWith("snmp3=")) {
                snmp3 = payloadLines[i][6..].Trim();
            }
            else if (payloadLines[i].StartsWith("snmp2profiles=")) {
                snmp2Profiles = payloadLines[i][14..].ToLower().Trim().Split(',');
            }
            else if (payloadLines[i].StartsWith("snmp3profiles=")) {
                snmp3Profiles = payloadLines[i][14..].ToLower().Trim().Split(',');
            }
        }

        dns         ??= "false";
        wmi         ??= "false";
        ldap        ??= "false";
        snmp2       ??= "false";
        snmp3       ??= "false";
        portScan    ??= "false";
        retriesStr  ??= "0";
        intervalStr ??= "-1";

        SnmpProfiles.Profile[] snmpProfiles = SnmpProfiles.Load();
        List<SnmpProfiles.Profile> filteredSnmpProfiles = new List<SnmpProfiles.Profile>();

        if (snmp2.Equals("true")) {
            snmp2Profiles ??= snmpProfiles.Where(o=>o.version != 3).Select(o=>o.guid.ToString()).ToArray();

            filteredSnmpProfiles.AddRange(
                snmpProfiles.Where(o => o.version != 3 && snmp2Profiles.Contains(o.guid.ToString().ToLower()))
            );
        }

        if (snmp3.Equals("true")) {
            snmp3Profiles ??= snmpProfiles.Where(o=>o.version == 3).Select(o=>o.guid.ToString()).ToArray();

            filteredSnmpProfiles.AddRange(
                snmpProfiles.Where(o => o.version == 3 && snmp3Profiles.Contains(o.guid.ToString().ToLower()))
            );
        }

        float interval = intervalStr switch {
            "0" => .5f,
            "1" => 1,
            "2" => 2,
            "3" => 4,
            "4" => 6,
            "5" => 8,
            "6" => 12,
            "7" => 24,
            "8" => 48,
            _ => 0
        };

        string[] hosts;

        if (!String.IsNullOrEmpty(range)) {
            string[] split = range.Split('-');
            if (split.Length != 2) return Data.CODE_INVALID_ARGUMENT.Array;
            if (split[0] is null || split[1] is null) return Data.CODE_INVALID_ARGUMENT.Array;

            byte[] arrFrom = IPAddress.Parse(split[0]).GetAddressBytes();
            byte[] arrTo = IPAddress.Parse(split[1]).GetAddressBytes();
            Array.Reverse(arrFrom);
            Array.Reverse(arrTo);

            uint intFrom = BitConverter.ToUInt32(arrFrom, 0);
            uint intTo = BitConverter.ToUInt32(arrTo, 0);
            if (intFrom > intTo) return Data.CODE_INVALID_ARGUMENT.Array;

            hosts = new string[intTo - intFrom + 1];

            for (uint i = intFrom; i < intTo + 1 && i < uint.MaxValue - 1; i++) {
                byte[] bytes = BitConverter.GetBytes(i);
                Array.Reverse(bytes);
                hosts[i - intFrom] = String.Join(".", bytes);
            }
        }
        else if (!String.IsNullOrEmpty(domain)) {
            hosts = OperatingSystem.IsWindows() ? Protocols.Ldap.GetAllWorkstations(domain) : Array.Empty<string>();
            if (hosts is null) return Data.CODE_FAILED.Array;
        }
        else if (parameters.ContainsKey("update")) {
            IEnumerable<Database.Entry> values = DatabaseInstances.devices.dictionary.Values;
            List<string> gist = new List<string>(values.Count());
            foreach (Database.Entry entry in values) {
                entry.attributes.TryGetValue("ip", out Database.Attribute ip);
                entry.attributes.TryGetValue("hostname", out Database.Attribute hostname);
                if (ip is not null) {
                    gist.Add(ip.value);
                    continue;
                }
                else if (hostname is not null) {
                    gist.Add(hostname.value);
                    continue;
                }
            }
            hosts = gist.ToArray();
        }
        else {
            return Data.CODE_INVALID_ARGUMENT.Array;
        }

        if (!int.TryParse(retriesStr, out int retries)) {
            retries = 0;
        }

        return DevicesTask(
            hosts,
            dns?.Equals("true") ?? false,
            wmi?.Equals("true") ?? false,
            ldap?.Equals("true") ?? false,
            filteredSnmpProfiles.ToArray(),
            portScan,
            new IntegrationSelectors(
                Integration.Integration.NormalizeSelector(esetApi),
                Integration.Integration.NormalizeSelector(entraApi),
                Integration.Integration.NormalizeSelector(unifiApi)
            ),
            retries,
            interval,
            origin
        );
    }

    public static byte[] DevicesTask(string[] hosts, bool dns, bool wmi, bool ldap, SnmpProfiles.Profile[] snmpProfiles, string portScan, IntegrationSelectors integrations, int retries, float interval, string origin) {
        if (task is not null) return Data.CODE_OTHER_TASK_IN_PROGRESS.Array;
        if (result is not null) return Data.CODE_OTHER_TASK_IN_PROGRESS.Array;

        const int WINDOW = 32;

        int totalFetched = 0;
        int totalRetries = 0;

        string esetSelector = integrations.Eset;
        string entraSelector = integrations.Entra;
        string unifiSelector = integrations.Unifi;

        Thread thread = new Thread(async () => {
            task?.status = TaskWrapper.TaskStatus.Running;

            if (esetSelector is not null) {
                await Eset.FetchAllAsync(esetSelector);
            }

            if (entraSelector is not null) {
                await EntraId.FetchDevicesAsync(entraSelector, true, task.cancellationToken); //the user asked for fresh data
            }

            List<(UniFi.DeviceEntry device, string source)> unifiDevices = new List<(UniFi.DeviceEntry, string)>();
            if (unifiSelector is not null) {
                unifiDevices = await UniFi.FetchDevicesAsync(unifiSelector, task.cancellationToken);
            }

            ConcurrentDictionary<string, ConcurrentDictionary<string, string[]>> dataset = new ConcurrentDictionary<string, ConcurrentDictionary<string, string[]>>();

            List<string> queue = new List<string>(hosts);
            List<string> redo = new List<string>();

            while (task is not null && !task.cancellationToken.IsCancellationRequested) {

                while (queue.Count > 0) {
                    int size = Math.Min(WINDOW, queue.Count);

                    List<Task<ConcurrentDictionary<string, string[]>>> tasks = new List<Task<ConcurrentDictionary<string, string[]>>>(size);
                    for (int i = 0; i < size; i++) {
                        tasks.Add(SingleDeviceAsync(queue[i], dns, wmi, ldap, snmpProfiles, portScan, integrations, false, task.cancellationToken));
                    }

                    ConcurrentDictionary<string, string[]>[] result = await Task.WhenAll(tasks);

                    if (task.cancellationToken.IsCancellationRequested) break;

                    for (int i = 0; i < size; i++) {
                        if (result[i] is null) { //unreachable
                            redo.Add(queue[i]);
                        }
                        else if (!result[i].IsEmpty) {
                            task.CompletedSteps = ++totalFetched;
                            if (dataset.ContainsKey(queue[i])) continue;
                            dataset.TryAdd(queue[i], result[i]);
                        }
                    }

                    queue.RemoveRange(0, size);
                }

                if (task.cancellationToken.IsCancellationRequested) break;

                (redo, queue) = (queue, redo);

                if (retries > totalRetries++ && queue.Count > 0) {
                    task.status = TaskWrapper.TaskStatus.Idle;

                    KeepAlive.Broadcast($"{{\"action\":\"update-fetch\",\"type\":\"devices\",\"task\":{Encoding.UTF8.GetString(Status())}}}", "/fetch/status");

                    await task.SleepAsync((int)(interval * 3_600_000), 60_000);
                    if (task.cancellationToken.IsCancellationRequested) break;

                    task.status = TaskWrapper.TaskStatus.Running;

                    KeepAlive.Broadcast($"{{\"action\":\"update-fetch\",\"type\":\"devices\",\"task\":{Encoding.UTF8.GetString(Status())}}}", "/fetch/status");
                }
                else {
                    break;
                }
            }

            if (unifiDevices.Count > 0 && task is not null && !task.cancellationToken.IsCancellationRequested) {
                HashSet<string> knownMacs = new HashSet<string>();
                HashSet<string> knownIps = new HashSet<string>();

                void Remember(ConcurrentDictionary<string, string[]> properties) {
                    if (properties.TryGetValue("mac address", out string[] macs)) {
                        foreach (string mac in macs[0].Split(';')) {
                            string key = UniFi.MacKey(mac);
                            if (key is not null) knownMacs.Add(key);
                        }
                    }

                    if (properties.TryGetValue("ip", out string[] ips)) {
                        foreach (string ip in ips[0].Split(';')) knownIps.Add(ip.Trim());
                    }
                }

                foreach (ConcurrentDictionary<string, string[]> properties in dataset.Values) {
                    if (properties is not null) Remember(properties);
                }

                int added = 0;

                foreach ((UniFi.DeviceEntry device, string source) in unifiDevices) {
                    string macKey = UniFi.MacKey(device.mac);
                    if (macKey is not null && knownMacs.Contains(macKey)) continue;
                    if (!String.IsNullOrEmpty(device.ip) && knownIps.Contains(device.ip)) continue;

                    ConcurrentDictionary<string, string[]> properties = new ConcurrentDictionary<string, string[]>();
                    ApplyUnifiDevice(properties, device, source);

                    if (dataset.TryAdd(device.ip ?? $"unifi:{device.mac ?? device.id}", properties)) {
                        Remember(properties);
                        added++;
                    }
                }

                task.TotalSteps += added;
                task.CompletedSteps += added;
            }

            if (task is not null) {
                if (task.cancellationToken.IsCancellationRequested) {
                    KeepAlive.Broadcast("{\"action\":\"abort-fetch\",\"type\":\"devices\"}"u8.ToArray(), "/fetch/status");
                    Logger.Action(origin, "Fetch", "Devices fetch task aborted");

                    task.Dispose();
                    task = null;
                    return;
                }

                result = new Result() {
                    name         = task.name,
                    type         = FetchType.devices,
                    started      = task.started,
                    finished     = DateTime.UtcNow.Ticks,
                    dataset      = dataset,
                    successful   = task.CompletedSteps,
                    unsuccessful = task.TotalSteps - task.CompletedSteps,
                };
            }

            KeepAlive.Broadcast($"{{\"action\":\"finish-fetch\",\"type\":\"devices\",\"task\":{Encoding.UTF8.GetString(Status())}}}", "/fetch/status");
            Logger.Action(origin, "Fetch", "Fetch task finished");
        });

        KeepAlive.Broadcast("{\"action\":\"start-fetch\",\"type\":\"devices\"}"u8.ToArray(), "/fetch/status");
        Logger.Action(origin, "Fetch", "Devices fetch task started");

        task = new TaskWrapper("Fetch devices") {
            thread = thread,
            author = origin,
            TotalSteps = hosts.Length,
            CompletedSteps = 0
        };

        task.thread.Priority = ThreadPriority.BelowNormal;
        task.thread.Start();

        return Data.CODE_OK.Array;
    }

    public static byte[] UsersTask(HttpListenerContext ctx, string origin) {
        Dictionary<string, string> parameters = Listener.ParseQuery(ctx);

        using StreamReader reader = new StreamReader(ctx.Request.InputStream, ctx.Request.ContentEncoding);
        string[] payloadLines = reader.ReadToEnd().Split('\n');

        string ldap = null;
        string entra = null;

        for (int i = 0; i < payloadLines.Length; i++) {
            if (payloadLines[i].StartsWith("ldap=")) {
                ldap = payloadLines[i][5..].Trim();
            }
            else if (payloadLines[i].StartsWith("entra=")) {
                entra = payloadLines[i][6..].Trim();
            }
        }

        bool useLdap = !String.Equals(ldap, "false", StringComparison.OrdinalIgnoreCase);
        string entraSelector = Integration.Integration.NormalizeSelector(entra);

        if (!useLdap && entraSelector is null) {
            return Data.CODE_INVALID_ARGUMENT.ToArray();
        }

        if (entraSelector is not null && Integration.Integration.GetEnabledInstances("entra", entraSelector).Length == 0) {
            return "{\"error\":\"The selected Entra ID integration is not available.\"}"u8.ToArray();
        }

        string[] users = Array.Empty<string>();

        if (useLdap) {
            if (parameters is null) {
                return Data.CODE_INVALID_ARGUMENT.ToArray();
            }

            if (parameters.ContainsKey("update")) {
                IEnumerable<Database.Entry> values = DatabaseInstances.users.dictionary.Values;
                List<string> list = new List<string>(values.Count());
                foreach (Database.Entry entry in values) {
                    if (!entry.attributes.TryGetValue("type", out Database.Attribute type)) continue;
                    if (!entry.attributes.TryGetValue("username", out Database.Attribute username)) continue;
                    if (type.value != "Domain user") continue;
                    if (username.value is null) continue;
                    list.Add(username.value);
                }

                users = list.ToArray();
            }
            else if (parameters.TryGetValue("domain", out string domain)) {
                if (domain is null) {
                    return Data.CODE_INVALID_ARGUMENT.ToArray();
                }

                users = OperatingSystem.IsWindows() ? Protocols.Ldap.GetAllUsers(domain) : Array.Empty<string>();
                if (users is null) return Data.CODE_FAILED.Array;
            }
            else {
                return Data.CODE_INVALID_ARGUMENT.ToArray();
            }
        }

        return UsersTask(users, entraSelector, origin);
    }

    public static byte[] UsersTask(string[] users, string entraSelector, string origin) {
        if (task is not null) return Data.CODE_OTHER_TASK_IN_PROGRESS.Array;
        if (result is not null) return Data.CODE_OTHER_TASK_IN_PROGRESS.Array;

        Thread thread = new Thread(() => {
            long lastBroadcast = DateTime.UtcNow.Ticks;
            ConcurrentDictionary<string, ConcurrentDictionary<string, string[]>> dataset = new ConcurrentDictionary<string, ConcurrentDictionary<string, string[]>>();

            task.status = TaskWrapper.TaskStatus.Running;

            List<(EntraId.UserEntry user, string source)> entraUsers = new List<(EntraId.UserEntry, string)>();
            if (entraSelector is not null) {
                try {
                    entraUsers = EntraId.FetchUsersAsync(entraSelector, task.cancellationToken).GetAwaiter().GetResult();
                }
                catch (Exception ex) {
                    Logger.Error(ex);
                }

                task.TotalSteps = users.Length + entraUsers.Count;
            }

            for (int i = 0; i < users.Length; i++) {
                ConcurrentDictionary<string, string[]> hash = SingleUser(users[i]);
                task.CompletedSteps++;

                dataset.TryAdd(users[i], hash);

                if (task.cancellationToken.IsCancellationRequested) {
                    break;
                }

                if (DateTime.UtcNow.Ticks - lastBroadcast > 30_000_000) { //after 3 seconds
                    KeepAlive.Broadcast($"{{\"action\":\"update-fetch\",\"type\":\"users\",\"task\":{Encoding.UTF8.GetString(Status())}}}", "/fetch/status");
                    lastBroadcast = DateTime.UtcNow.Ticks;
                }
            }

            if (entraUsers.Count > 0 && !task.cancellationToken.IsCancellationRequested) {
                Dictionary<string, string> keys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (string key in dataset.Keys) {
                    keys.TryAdd(key, key);
                }

                foreach ((EntraId.UserEntry user, string source) in entraUsers) {
                    task.CompletedSteps++;

                    if (!keys.TryGetValue(user.username, out string datasetKey)) {
                        datasetKey = user.username;
                        keys.Add(datasetKey, datasetKey);
                    }

                    if (!dataset.TryGetValue(datasetKey, out ConcurrentDictionary<string, string[]> properties) || properties is null) {
                        properties = new ConcurrentDictionary<string, string[]>();
                        dataset[datasetKey] = properties;
                    }

                    foreach (KeyValuePair<string, string> attribute in user.attributes) {
                        properties.TryAdd(attribute.Key, new[] { attribute.Value, source, String.Empty });
                    }
                }
            }

            result = new Result() {
                name = task.name,
                type = FetchType.users,
                started = task.started,
                finished = DateTime.UtcNow.Ticks,
                dataset = dataset,
                successful = task.CompletedSteps,
                unsuccessful = task.TotalSteps - task.CompletedSteps,
            };

            KeepAlive.Broadcast($"{{\"action\":\"finish-fetch\",\"type\":\"users\",\"task\":{Encoding.UTF8.GetString(Status())}}}", "/fetch/status");
            Logger.Action(origin, "Fetch", "Users fetch task finished");
        });

        KeepAlive.Broadcast("{\"action\":\"start-fetch\",\"type\":\"users\"}"u8.ToArray(), "/fetch/status");
        Logger.Action(origin, "Fetch", "Users fetch task started");

        task = new TaskWrapper("Fetch users") {
            thread = thread,
            author = origin,
            TotalSteps = users.Length,
            CompletedSteps = 0
        };

        task.thread.Priority = ThreadPriority.BelowNormal;
        task.thread.Start();

        return Data.CODE_OK.Array;
    }

    public static byte[] Status() {
        if (result is not null) {
            StringBuilder response = new StringBuilder();

            response.Append('{');
            response.Append($"\"name\":\"{Data.EscapeJsonText(result.Value.name)}\",");
            response.Append($"\"type\":\"{result.Value.type}\",");
            response.Append($"\"status\":\"pending\",");
            response.Append($"\"started\":\"{result.Value.started}\",");
            response.Append($"\"finished\":\"{result.Value.finished}\",");
            response.Append($"\"successful\":\"{result.Value.successful}\",");
            response.Append($"\"unsuccessful\":\"{result.Value.unsuccessful}\"");
            response.Append('}');

            return Encoding.UTF8.GetBytes(response.ToString());
        }

        if (task is not null) {
            StringBuilder response = new StringBuilder();

            if (task.cancellationToken.IsCancellationRequested) {
                response.Append('{');
                response.Append($"\"name\":\"{Data.EscapeJsonText(task.name)}\",");
                response.Append($"\"status\":\"canceling\",");
                response.Append($"\"started\":\"{task.started}\",");
                response.Append($"\"completed\":\"{task.CompletedSteps}\",");
                response.Append($"\"total\":\"{task.TotalSteps}\",");
                response.Append($"\"etc\":\"{task.CalculateEtc()}\"");
                response.Append('}');
                return Encoding.UTF8.GetBytes(response.ToString());
            }
            else {
                response.Append('{');
                response.Append($"\"name\":\"{Data.EscapeJsonText(task.name)}\",");
                response.Append($"\"status\":\"{task.status}\",");
                response.Append($"\"started\":\"{task.started}\",");
                response.Append($"\"completed\":\"{task.CompletedSteps}\",");
                response.Append($"\"total\":\"{task.TotalSteps}\",");
                response.Append($"\"etc\":\"{task.CalculateEtc()}\"");
                response.Append('}');
                return Encoding.UTF8.GetBytes(response.ToString());
            }
        }

        return "{\"status\":\"none\"}"u8.ToArray();
    }

    public static byte[] CancelTask(string origin) {
        if (task is null) return Data.CODE_TASK_DONT_EXIST.Array;

        KeepAlive.Broadcast("{\"action\":\"cancel-fetch\",\"type\":\"devices\"}"u8.ToArray(), "/fetch/status");
        task.RequestCancel(origin);
        //wrapper = null;

        return Data.CODE_OK.Array;
    }

    public static byte[] ApproveLastTask(HttpListenerContext ctx, string origin) {
        if (result is null) return Data.CODE_TASK_DONT_EXIST.Array;

        Dictionary<string, string> parameters = Listener.ParseQuery(ctx);

        if (parameters is null) {
            return Data.CODE_INVALID_ARGUMENT.Array;
        }

        parameters.TryGetValue("condition", out string targetAttribute);
        parameters.TryGetValue("action", out string action);

        Database.SaveMethod saveMethod = action switch {
            "0" => Database.SaveMethod.ignore,
            "2" => Database.SaveMethod.overwrite,
            "3" => Database.SaveMethod.append,
            "4" => Database.SaveMethod.merge,
            _   => Database.SaveMethod.createnew
        };

        Database database;

        if (result.Value.type == FetchType.devices) {
            Logger.Action(origin, "Fetch", "Approve fetched devices");
            KeepAlive.Broadcast("{\"action\":\"approve-fetch\",\"type\":\"devices\"}"u8.ToArray(), "/fetch/status");

            database = DatabaseInstances.devices;
        }
        else if (result.Value.type == FetchType.users) {
            Logger.Action(origin, "Fetch", "Approve fetched users");
            KeepAlive.Broadcast("{\"action\":\"approve-fetch\",\"type\":\"users\"}"u8.ToArray(), "/fetch/status");

            database = DatabaseInstances.users;
        }
        else {
            return Data.CODE_INVALID_ARGUMENT.Array;
        }

        Dictionary<string, string> conflicted = new Dictionary<string, string>();

        foreach (KeyValuePair<string, Database.Entry> entry in database.dictionary) {
            if (!entry.Value.attributes.TryGetValue(targetAttribute, out Database.Attribute attribute)) continue;

            string[] key = attribute.value.Split(';').Select(o => o.Trim().ToLower()).ToArray();

            for (int i = 0; i < key.Length; i++) {
                if (key[i].Length == 0) continue;
                if (conflicted.ContainsKey(key[i])) continue;
                conflicted.Add(key[i], entry.Value.filename);
            }
        }

        long date = DateTime.UtcNow.Ticks;

        foreach (KeyValuePair<string, ConcurrentDictionary<string, string[]>> pair in result.Value.dataset) {
            ConcurrentDictionary<string, Database.Attribute> attributes = new ConcurrentDictionary<string, Database.Attribute>();
            foreach (KeyValuePair<string, string[]> attr in pair.Value) {
                attributes.TryAdd(attr.Key, new Database.Attribute() {
                    value  = attr.Value[0],
                    date   = date,
                    origin = origin
                });
            }

            if (pair.Value.TryGetValue(targetAttribute, out string[] targetValue)
                && conflicted.TryGetValue(targetValue[0], out string file)
                && database.dictionary.TryGetValue(file, out Database.Entry oldEntry)) { //conflict triggered

                //keep old name if exists
                if (oldEntry.attributes.TryGetValue("name", out Database.Attribute oldName) && !String.IsNullOrEmpty(oldName.value)) {
                    attributes.AddOrUpdate("name", oldName, (_, _) => oldName);
                }

                //keep old type if exists
                if (oldEntry.attributes.TryGetValue("type", out Database.Attribute oldType) && !String.IsNullOrEmpty(oldType.value)) {
                    attributes.AddOrUpdate("type", oldType, (_, _) => oldType);
                }

                database.Save(file, attributes, saveMethod, origin);
            }
            else {
                database.Save(null, attributes, saveMethod, origin);
            }
        }

        conflicted.Clear();

        if (result.Value.type == FetchType.devices) {
            KeepAlive.Broadcast("{\"action\":\"approve-fetch\",\"type\":\"devices\"}"u8.ToArray(), "/fetch/status");
            Logger.Action(origin, "Fetch", "Devices fetched data approved");
        }
        else if (result.Value.type == FetchType.users) {
            KeepAlive.Broadcast("{\"action\":\"approve-fetch\",\"type\":\"users\"}"u8.ToArray(), "/fetch/status");
            Logger.Action(origin, "Fetch", "Users fetched data approved");
        }

        result = null;
        task = null;
        return Data.CODE_OK.Array;
    }

    public static byte[] DiscardLastTask(string origin) {
        KeepAlive.Broadcast("{\"action\":\"discard-fetch\",\"type\":\"devices\"}"u8.ToArray(), "/fetch/status");
        Logger.Action(origin, "Fetch", "Discard fetched data");

        result = null;
        task = null;
        return Data.CODE_OK.Array;
    }
}

file sealed class FetchedDataJsonConverter : JsonConverter<Dictionary<string, string>> {
    public override Dictionary<string, string> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) {
        return null;
    }

    public override void Write(Utf8JsonWriter writer, Dictionary<string, string> value, JsonSerializerOptions options) {
        writer.WriteStartObject();

        foreach (KeyValuePair<string, string> pair in value) {
            writer.WritePropertyName(pair.Key);
            writer.WriteStringValue(pair.Value);
        }

        writer.WriteEndObject();
    }
}