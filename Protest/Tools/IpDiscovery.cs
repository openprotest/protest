using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Protest.Http;
using Protest.Protocols;

namespace Protest.Tools;

internal static class IpDiscovery {

    private readonly static FrozenDictionary<ushort, string> PORTS_TO_PROTOCOL = new Dictionary<ushort, string>() {
        { 22,   "SSH" },
        { 23,   "Telnet" },
        { 53,   "DNS" },
        { 67,   "DHCP" },
        { 80,   "HTTP" },
        { 443,  "HTTPS" },
        { 445,  "SMB" },
        { 3389, "RDP" },
        { 8080, "Alt-HTTP" },
        { 8443, "Alt-HTTPS" },
        { 9100, "Print service" },

    }.ToFrozenDictionary();

    internal struct HostEntry {
        internal string description;
        internal string name;
        internal string ip;
        internal string ipv6;
        internal string mac;
        internal string manufacturer;
        internal string services;
    }

    private static readonly JsonSerializerOptions hostSerializerOptions;

    static IpDiscovery() {
        hostSerializerOptions = new JsonSerializerOptions();
        hostSerializerOptions.Converters.Add(new HostJsonConverter());
    }

    //A network adapter a discovery can run on: one with an IPv4 address that is not loopback. Ip is the last IPv4 address it has, and Mask is its mask.
    internal sealed record Adapter(NetworkInterface Nic, IPAddress Ip, IPAddress Mask, int Cidr);

    internal static Adapter[] ListAdapters() {
        List<Adapter> adapters = new List<Adapter>();

        NetworkInterface[] nics = NetworkInterface.GetAllNetworkInterfaces();
        foreach (NetworkInterface nic in nics) {
            UnicastIPAddressInformationCollection unicast = nic.GetIPProperties().UnicastAddresses;
            //GatewayIPAddressInformationCollection gateway = nic.GetIPProperties().GatewayAddresses;

            if (unicast.Count == 0) continue;

            IPAddress localIpV4 = null;
            IPAddress subnetMask = null;

            foreach (UnicastIPAddressInformation address in unicast) {
                if (address.Address.AddressFamily == AddressFamily.InterNetwork) {
                    localIpV4 = address.Address;
                    subnetMask = address.IPv4Mask;
                }
            }

            if (localIpV4 is null || IPAddress.IsLoopback(localIpV4)) {
                continue;
            }

            adapters.Add(new Adapter(nic, localIpV4, subnetMask, IpTools.SubnetMaskToCidr(subnetMask)));
        }

        return adapters.ToArray();
    }

    public static byte[] ListNics() {
        return JsonSerializer.SerializeToUtf8Bytes(ListAdapters().Select(o => new {
            id   = o.Nic.Id,
            name = o.Nic.Name,
            cidr = o.Cidr.ToString(),
            ip   = o.Ip.ToString(),
        }));
    }

    public static NetworkInterface GetNic(string id) {
        NetworkInterface[] nics = NetworkInterface.GetAllNetworkInterfaces().Where(o=>o.Id == id).ToArray();
        if (nics.Length > 0) { return nics[0]; }
        return null;
    }

    public static async Task WebSocketHandler(HttpListenerContext ctx) {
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

        NetworkInterface nic = null;
        try {
            byte[] buff = new byte[256];
            WebSocketReceiveResult receiveResult = await ws.ReceiveAsync(new ArraySegment<byte>(buff), CancellationToken.None);
            string id = Encoding.UTF8.GetString(buff, 0, receiveResult.Count);
            nic = GetNic(id);
        }
        catch (Exception ex) {
            Logger.Debug(ex);
        }

        if (nic is null) {
            await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
            return;
        }

        await DiscoverAsync(nic, message => WebSocketHelper.WsWriteText(ws, message));

        if (ws.State == WebSocketState.Open) {
            try {
                await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
            }
            catch (Exception ex) {
                Logger.Debug(ex);
            }
        }
    }

    //Discovers the hosts on a network adapter's subnets, in two passes, as some answer only the second time. Report gets each host as a JSON
    //message as soon as one step finds it, then what later steps learn of it, such as its name or its services, keyed by its ip.
    private static async Task DiscoverAsync(NetworkInterface nic, Func<byte[], Task> report) {
        ConcurrentDictionary<string, HostEntry> dic = new ConcurrentDictionary<string, HostEntry>();

        for (int i = 0; i < 2; i++) {
            using CancellationTokenSource tokenSource = new CancellationTokenSource();

            try {
                Task[] phase1Tasks = new Task[] {
                    DiscoverAdapter(dic, nic, report),
                    DiscoverMdns(dic, nic, report, tokenSource.Token),
                    DiscoverSsdp(dic, nic, report, tokenSource.Token),
                    DiscoverIcmp(dic, nic, report, tokenSource.Token)
                };
                await Task.WhenAll(phase1Tasks);

                Task[] phase2Tasks = new Task[] {
                    DiscoverHostnameAsync(dic, nic, report, tokenSource.Token),
                    DiscoverServicesAsync(dic, nic, report, tokenSource.Token)
                };
                await Task.WhenAll(phase2Tasks);
            }
            catch (Exception ex) {
                Logger.Error(ex);
            }
            finally {
                tokenSource.Cancel();
            }
        }

        dic.Clear();
    }

    //The hosts a discovery finds, each merged from its messages as the IP discovery window merges them, see MergeHost.
    //A message that comes after the discovery ends, from an mDNS answer still parsing, is left out.
    internal static HostEntry[] DiscoverHosts(NetworkInterface nic) {
        Dictionary<string, HostEntry> hosts = new Dictionary<string, HostEntry>();
        Lock mutex = new Lock();
        bool done = false;

        DiscoverAsync(nic, message => {
            lock (mutex) {
                if (!done) {
                    MergeHost(hosts, message);
                }
            }
            return Task.CompletedTask;
        }).GetAwaiter().GetResult();

        lock (mutex) {
            done = true;
            return hosts.Values.ToArray();
        }
    }

    //Adds a discovery's message to the host of its ip: a field keeps the first value it gets, and services add up, comma-separated.
    private static void MergeHost(Dictionary<string, HostEntry> hosts, byte[] message) {
        try {
            using JsonDocument json = JsonDocument.Parse(message);
            JsonElement root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return;
            string Field(string name) => root.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

            string ip = Field("ip");
            if (String.IsNullOrEmpty(ip)) return;

            HostEntry host = hosts.GetValueOrDefault(ip);
            host.ip           = ip;
            host.name         = String.IsNullOrEmpty(host.name)         ? Field("name")         : host.name;
            host.ipv6         = String.IsNullOrEmpty(host.ipv6)         ? Field("ipv6")         : host.ipv6;
            host.mac          = String.IsNullOrEmpty(host.mac)          ? Field("mac")          : host.mac;
            host.manufacturer = String.IsNullOrEmpty(host.manufacturer) ? Field("manufacturer") : host.manufacturer;

            IEnumerable<string> Split(string services) => (services ?? String.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            host.services = String.Join(',', Split(host.services).Concat(Split(Field("services"))).Distinct());

            hosts[ip] = host;
        }
        catch (JsonException ex) {
            Logger.Debug(ex);
        }
    }

    private static async Task DiscoverAdapter(ConcurrentDictionary<string, HostEntry> dic, NetworkInterface nic, Func<byte[], Task> report) {
        UnicastIPAddressInformationCollection unicast = nic.GetIPProperties().UnicastAddresses;
        GatewayIPAddressInformationCollection gateway = nic.GetIPProperties().GatewayAddresses;

        if (unicast.Count == 0) return;

        IPAddress localIpV4 = null, localIpV6 = null;
        foreach (UnicastIPAddressInformation address in unicast) {
            if (address.Address.AddressFamily == AddressFamily.InterNetwork) {
                localIpV4 = address.Address;
            }
            else if (address.Address.AddressFamily == AddressFamily.InterNetworkV6) {
                localIpV6 = address.Address;
            }
        }

        if (localIpV4 is not null || localIpV6 is not null) {
            string ipv4String = localIpV4?.ToString();

            string hostname = String.IsNullOrEmpty(ipv4String) ? String.Empty : NetBios.GetBiosName(ipv4String, 200);
            string mac = String.Join(':', nic.GetPhysicalAddress().GetAddressBytes().Select(b => b.ToString("X2")));

            HostEntry host = new HostEntry() {
                description  = String.Empty,
                name         = hostname,
                ip           = localIpV4?.ToString() ?? String.Empty,
                ipv6         = localIpV6?.ToString().Split('%')[0] ?? String.Empty,
                mac          = mac,
                manufacturer = MacLookup.LookupToString(mac),
                services     = String.Empty,
            };

            dic.AddOrUpdate(ipv4String, host, (key, value) => value);

            await report(JsonSerializer.SerializeToUtf8Bytes<HostEntry>(host, hostSerializerOptions));
        }

        IPAddress gwIpV4 = null, gwIpV6 = null;
        foreach (GatewayIPAddressInformation address in gateway) {
            if (address.Address.AddressFamily == AddressFamily.InterNetwork) {
                gwIpV4 = address.Address;
            }
            else if (address.Address.AddressFamily == AddressFamily.InterNetworkV6) {
                gwIpV6 = address.Address;
            }
        }

        if (gwIpV4 is not null || gwIpV6 is not null) {
            string ipv4String = gwIpV4?.ToString();

            string hostname = ipv4String is null ? String.Empty : NetBios.GetBiosName(ipv4String, 200);
            string mac      = ipv4String is null ? String.Empty : Arp.ArpRequest(ipv4String);

            HostEntry gwHost = new HostEntry() {
                description  = String.Empty,
                name         = hostname,
                ip           = gwIpV4?.ToString() ?? String.Empty,
                ipv6         = gwIpV6?.ToString().Split("%")[0] ?? String.Empty,
                mac          = mac,
                manufacturer = MacLookup.LookupToString(mac),
                services     = String.Empty,
            };

            dic.AddOrUpdate(ipv4String, gwHost, (key, value) => value);

            await report(JsonSerializer.SerializeToUtf8Bytes<HostEntry>(gwHost, hostSerializerOptions));
        }
    }

    private static async Task DiscoverIcmp(ConcurrentDictionary<string, HostEntry> dic, NetworkInterface nic, Func<byte[], Task> report, CancellationToken token) {
        List<IPAddress> hosts = new List<IPAddress>();

        UnicastIPAddressInformationCollection addresses = nic.GetIPProperties().UnicastAddresses;
        if (addresses.Count == 0) return;

        foreach (UnicastIPAddressInformation address in addresses) {
            IPAddress networkAddress   = IpTools.GetNetworkAddress(address.Address, address.IPv4Mask);
            IPAddress broadcastAddress = IpTools.GetBroadcastAddress(address.Address, address.IPv4Mask);

            if (networkAddress.AddressFamily == AddressFamily.InterNetworkV6 ||
                networkAddress.IsApipa() ||
                IPAddress.IsLoopback(networkAddress)) {
                continue;
            }

            byte[] networkBytes = networkAddress.GetAddressBytes();
            byte[] broadcastBytes = broadcastAddress.GetAddressBytes();

            if (networkBytes.All(o => o == 0) || networkBytes.All(o => o == 255)) {
                continue;
            }

            uint start = BitConverter.ToUInt32(networkBytes.Reverse().ToArray(), 0);
            uint end = BitConverter.ToUInt32(broadcastBytes.Reverse().ToArray(), 0);

            for (uint i = start + 1; i < end; i++) {
                byte[] ipBytes = BitConverter.GetBytes(i).Reverse().ToArray();
                IPAddress ipaddr = new IPAddress(ipBytes);
                if (dic.ContainsKey(ipaddr.ToString())) {
                    continue;
                }
                hosts.Add(ipaddr);
            }
        }

        bool[] pingResults = await PingArrayAsync(hosts, 500);

        for (int i = 0; i < pingResults.Length; i++) {
            if (!pingResults[i]) continue;

            if (token.IsCancellationRequested) {
                return;
            }

            string ipString = hosts[i].ToString();
            string mac = Arp.ArpRequest(ipString);

            HostEntry gwHost = new HostEntry() {
                description  = String.Empty,
                name         = String.Empty,
                ip           = ipString ?? String.Empty,
                ipv6         = String.Empty,
                mac          = mac,
                manufacturer = MacLookup.LookupToString(mac),
                services     = String.Empty,
            };

            dic.AddOrUpdate(ipString, gwHost, (key, value) => value);

            await report(JsonSerializer.SerializeToUtf8Bytes<HostEntry>(gwHost, hostSerializerOptions));
        }
    }

    private static async Task DiscoverMdns(ConcurrentDictionary<string, HostEntry> dic, NetworkInterface nic, Func<byte[], Task> report, CancellationToken token) {
        const int timeout = 1000;
        const Protocols.Dns.RecordType type = Protocols.Dns.RecordType.ANY;

        UnicastIPAddressInformationCollection addresses = nic.GetIPProperties().UnicastAddresses;
        if (addresses.Count == 0) return;

        byte[] request = Mdns.ConstructQuery(Mdns.ANY_QUERY, type);

        foreach (UnicastIPAddressInformation address in addresses) {
            if (token.IsCancellationRequested) return;
            if (IPAddress.IsLoopback(address.Address)) continue;

            using Socket socket = Mdns.CreateAndBindSocket(address.Address, timeout, out IPEndPoint remoteEndPoint);
            if (socket is null) continue;

            try {
                socket.SendTo(request, remoteEndPoint);

                DateTime endTime = DateTime.Now.AddMilliseconds(timeout);
                while (DateTime.Now <= endTime) {
                    if (token.IsCancellationRequested) break;
                    ParseMdnsResponse(dic, report, type, socket);
                }
            }
            catch (Exception ex) {
                Logger.Debug(ex);
            }
        }
    }

    private static async Task DiscoverSsdp(ConcurrentDictionary<string, HostEntry> dic, NetworkInterface nic, Func<byte[], Task> report, CancellationToken token) {
        const int timeout = 1000;

        Ssdp.SsdpDevice[] devices = Ssdp.Discover(nic, timeout, token);

        for (int i = 0; i < devices.Length; i++) {
            if (!devices[i].ipv4Enabled) continue;
            if (devices[i].ipv4Address is null || devices[i].ipv4Address.Length == 0) continue;

            string ipv6 = null;
            if (devices[i].ipv4Address.Length == 1 && devices[i].ipv6Address?.Length == 1) {
                ipv6 = devices[i].ipv6Address[0];
            }

            StringBuilder services = new StringBuilder();
            for (int j = 0; j < devices[i].ipv4Protocols?.Length; j++) {
                if (!devices[i].ipv4Protocols[j].enabled) continue;

                if (services.Length > 0) {
                    services.Append(',');
                }

                if (PORTS_TO_PROTOCOL.TryGetValue((ushort)devices[i].ipv4Protocols[j].port, out string proto)) {
                    services.Append(proto);
                }
                else {
                    services.Append(devices[i].ipv4Protocols[j].port);
                }
            }


            for (int j = 0; j < devices[i].ipv4Address.Length; j++) {
                await report(JsonSerializer.SerializeToUtf8Bytes(new {
                    name         = devices[i].hostname,
                    ip           = devices[i].ipv4Address[j],
                    ipv6         = ipv6,
                    mac          = devices[i].mac,
                    manufacturer = devices[i].manufacturer,
                    services     = services.ToString()
                }));
            }

        }
    }

    private static async Task DiscoverHostnameAsync(ConcurrentDictionary<string, HostEntry> dic, NetworkInterface nic, Func<byte[], Task> report, CancellationToken token) {
        List<Task> tasks = new List<Task>();

        foreach (KeyValuePair<string, HostEntry> pair in dic) {
            if (token.IsCancellationRequested) {
                break;
            }

            HostEntry host = pair.Value;

            if (!String.IsNullOrEmpty(host.name) && String.IsNullOrEmpty(host.ipv6)) {
                continue;
            }

            tasks.Add(Task.Run(async () => {
                if (token.IsCancellationRequested) {
                    return;
                }

                string name = NetBios.GetBiosName(pair.Key, 200);

                if (name is not null) {
                    await report(JsonSerializer.SerializeToUtf8Bytes(new {
                        ip = pair.Key,
                        name = name,
                    }));
                }
                else {
                    IPHostEntry hostEntry;
                    try {
                        hostEntry = await System.Net.Dns.GetHostEntryAsync(host.ip);
                        name = hostEntry.HostName;
                    }
                    catch (Exception ex) {
                        Logger.Debug(ex);
                    }

                    if (!String.IsNullOrEmpty(name)) {
                        Mdns.Answer[] answer = Mdns.ResolveToArray($"{name}.local", 500, Protocols.Dns.RecordType.AAAA, false);
                        Mdns.Answer[] filtered = answer.Where(o=> o.type == Protocols.Dns.RecordType.AAAA).ToArray();

                        if (filtered.Length > 0 && !String.IsNullOrEmpty(filtered[0].answerString)) {
                            await report(JsonSerializer.SerializeToUtf8Bytes(new {
                                ip   = pair.Key,
                                ipv6 = filtered[0].answerString,
                                name = name,
                            }));
                        }
                        else {
                            await report(JsonSerializer.SerializeToUtf8Bytes(new {
                                ip   = pair.Key,
                                name = name,
                            }));
                        }
                    }
                }
            }, token));
        }

        try {
            await Task.WhenAll(tasks);
        }
        catch (Exception ex) {
            Logger.Debug(ex);
        }
    }

    private static async Task DiscoverServicesAsync(ConcurrentDictionary<string, HostEntry> dic, NetworkInterface nic, Func<byte[], Task> report, CancellationToken token) {
        short[] ports = { 22, 23, 53, 80, 443, 445, 3389, 9100 };
        Task[] tasks = dic
        .Where(o => o.Value.services is null || o.Value.services.Length == 0)
        .Select(async pair => {
            if (token.IsCancellationRequested) {
                return;
            }

            HostEntry host = pair.Value;

            bool[] result = await PortScan.PortsScanAsync(host.ip, ports, 500, token);

            if (result.Any(o => o)) {
                StringBuilder services = new StringBuilder();

                for (int i = 0; i < result.Length; i++) {
                    if (result[i]) {
                        if (services.Length > 0) {
                            services.Append(',');
                        }

                        if (PORTS_TO_PROTOCOL.TryGetValue((ushort)ports[i], out string proto)) {
                            services.Append(proto);
                        }
                        else {
                            services.Append(ports[i]);
                        }
                    }
                }

                await report(JsonSerializer.SerializeToUtf8Bytes(new {
                    ip = pair.Key,
                    services = services.ToString()
                }));
            }
        }).ToArray();

        await Task.WhenAll(tasks);
    }

    private static async Task<bool[]> PingArrayAsync(List<IPAddress> host, int timeout) {
        List<Task<bool>> tasks = new List<Task<bool>>(host.Count);
        for (int i = 0; i < host.Count; i++) tasks.Add(PingAsync(host[i], timeout));
        bool[] result = await Task.WhenAll(tasks);
        return result;
    }
    private static async Task<bool> PingAsync(IPAddress host, int timeout) {
        using Ping p = new Ping();

        try {
            PingReply reply = await p.SendPingAsync(host, timeout, Icmp.ICMP_PAYLOAD);
            return reply.Status == IPStatus.Success;
        }
        catch (ArgumentException) {
            return false;
        }
        catch (PingException) {
            return false;
        }
        catch (Exception) {
            return false;
        }
    }

    private static void ParseMdnsResponse(ConcurrentDictionary<string, HostEntry> dic, Func<byte[], Task> report, Protocols.Dns.RecordType type, Socket socket) {
        byte[] reply = new byte[1024];

        try {
            EndPoint remoteEP = new IPEndPoint(IPAddress.Any, 0);
            int length = socket.ReceiveFrom(reply, ref remoteEP);
            if (length == 0) return;

            Thread thread = new Thread(async () => {
                byte[] actualReply = new byte[length];
                Array.Copy(reply, actualReply, length);

                string hostname = String.Empty;
                IPAddress ipAddress = ((IPEndPoint)remoteEP).Address;
                string ipString = ipAddress.ToString();
                string ipv6 = String.Empty;
                string mac = Protocols.Arp.ArpRequest(ipString);
                StringBuilder services = new StringBuilder();

                Mdns.Answer[] answer = Mdns.ParseAnswers(actualReply, type, ipAddress, out _, out _, out _, true);
                for (int j = 0; j < answer.Length; j++) {
                    if (answer[j].type == Protocols.Dns.RecordType.AAAA) {
                        ipv6 = answer[j].answerString;
                    }
                    else if (answer[j].type == Protocols.Dns.RecordType.SRV) {
                        string[] split = answer[j].answerString.Split(':');
                        if (split.Length >= 2) {
                            hostname = split[0].EndsWith(".local") ? split[0][..^6] : split[0];

                            if (ushort.TryParse(split[1], out ushort port) && port > 0) {
                                if (services.Length > 0) services.Append(',');
                                if (PORTS_TO_PROTOCOL.TryGetValue(port, out string proto)) {
                                    services.Append(proto);
                                }
                                else {
                                    services.Append(split[1]);
                                }
                            }
                        }
                    }
                    else if (answer[j].type == Protocols.Dns.RecordType.PTR) {
                        if (answer[j].answerString.EndsWith("_ssh._tcp.local")) {
                            if (services.Length > 0) services.Append(',');
                            services.Append("SSH");
                        }
                        else if (answer[j].answerString.EndsWith("_http._tcp.local")) {
                            if (services.Length > 0) services.Append(',');
                            services.Append("HTTP");
                        }
                        else if (answer[j].answerString.EndsWith("_https._tcp.local")) {
                            if (services.Length > 0) services.Append(',');
                            services.Append("HTTP");
                        }
                        else if (answer[j].answerString.EndsWith("_udisks-ssh._tcp.local")) {
                            if (services.Length > 0) services.Append(',');
                            services.Append("U-DISK");
                        }
                        else if (answer[j].answerString.EndsWith("_smb._tcp.local")) {
                            if (services.Length > 0) services.Append(',');
                            services.Append("SMB");
                        }
                        else if (answer[j].answerString.EndsWith("_sftp-ssh._tcp.local")) {
                            if (services.Length > 0) services.Append(',');
                            services.Append("SFTP");
                        }
                        else if (answer[j].answerString.EndsWith("_http-alt._tcp.local")) {
                            if (services.Length > 0) services.Append(',');
                            services.Append("Alt-HTTP");
                        }
                        else if (answer[j].answerString.EndsWith("_printer._tcp.local")
                            || answer[j].answerString.EndsWith("_ipp._tcp.local")
                            || answer[j].answerString.EndsWith("_ipps._tcp.local")
                            || answer[j].answerString.EndsWith("_print-caps._tcp.local")) {
                            if (services.Length > 0) services.Append(',');
                            services.Append("Print service");
                        }
                        else if (answer[j].answerString.EndsWith("_scanner._tcp.local")
                            || answer[j].answerString.EndsWith("_uscan._tcp.local")
                            || answer[j].answerString.EndsWith("_uscans._tcp.local")) {
                            if (services.Length > 0) services.Append(',');
                            services.Append("Scan service");
                        }
                    }
                }

                HostEntry host = new HostEntry() {
                    description  = String.Empty,
                    name         = hostname,
                    ip           = ipString,
                    ipv6         = ipv6,
                    mac          = mac,
                    manufacturer = MacLookup.LookupToString(mac),
                    services     = services.ToString(),
                };

                dic.AddOrUpdate(ipString, host, (key, value) => value);

                await report(JsonSerializer.SerializeToUtf8Bytes<HostEntry>(host, hostSerializerOptions));

            });

            thread.Priority = ThreadPriority.BelowNormal;
            thread.Start();
        }
        catch (Exception ex) {
            Logger.Debug(ex);
        }
    }

}

file sealed class HostJsonConverter : JsonConverter<IpDiscovery.HostEntry> {
    public override IpDiscovery.HostEntry Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) {
        throw new NotImplementedException();
    }

    public override void Write(Utf8JsonWriter writer, IpDiscovery.HostEntry value, JsonSerializerOptions options) {
        ReadOnlySpan<byte> _name         = "name"u8;
        ReadOnlySpan<byte> _ip           = "ip"u8;
        ReadOnlySpan<byte> _ipv6         = "ipv6"u8;
        ReadOnlySpan<byte> _mac          = "mac"u8;
        ReadOnlySpan<byte> _manufacturer = "manufacturer"u8;
        ReadOnlySpan<byte> _services     = "services"u8;

        writer.WriteStartObject();
        writer.WriteString(_name,         value.name);
        writer.WriteString(_ip,           value.ip);
        writer.WriteString(_ipv6,         value.ipv6);
        writer.WriteString(_mac,          value.mac);
        writer.WriteString(_manufacturer, value.manufacturer);
        writer.WriteString(_services,     value.services);
        writer.WriteEndObject();
    }
}