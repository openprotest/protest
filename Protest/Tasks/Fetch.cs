using System.Collections.Concurrent;
using System.Collections.Generic;
using System.DirectoryServices;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Text;
using System.Text.Json;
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

    public static TaskWrapper task;
    private static Result? result;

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
            wmi == "true",
            ldap == "true",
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

        return JsonSerializer.SerializeToUtf8Bytes(data);
    }

    public static async Task<ConcurrentDictionary<string, string[]>> SingleDeviceAsync(string target, bool useDns, bool useWmi, bool useLdap, SnmpProfiles.Profile[] snmpProfiles, string argPortScan, IntegrationSelectors integrations, bool asynchronous, CancellationToken token) {
        try {
            string address = target.Split(';')[0].Trim();

            using Ping ping = new Ping();
            PingReply reply = await ping.SendPingAsync(address, 1500);
            if (reply.Status != IPStatus.Success) {
                reply = await ping.SendPingAsync(address, 1500);
            }

            if (reply.Status != IPStatus.Success) return null;

            //it blocks: on a thread of its own, the thread pool is left to the port scans
            return await Task.Factory.StartNew(
                () => SingleDevice(target, useDns, useWmi, useLdap, snmpProfiles, argPortScan, integrations, asynchronous, token),
                token,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default
            );
        }
        catch (OperationCanceledException) { } //aborted
        catch (PingException ex) {
            Logger.Debug(ex);
        }
        catch (Exception ex) {
            Logger.Error(ex);
        }

        return null;
    }

    public static ConcurrentDictionary<string, string[]> SingleDevice(string target, bool useDns, bool useWmi, bool useLdap, SnmpProfiles.Profile[] snmpProfiles, string argPortScan, IntegrationSelectors integrations, bool asynchronous, CancellationToken token) {
        string esetSelector = integrations.Eset;
        string entraSelector = integrations.Entra;
        string unifiSelector = integrations.Unifi;

        string[] addresses = target.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (addresses.Length == 0) return null;

        target = addresses[0];

        string hostname = null;
        IPAddress[] ipList = Array.Empty<IPAddress>();

        if (IPAddress.TryParse(target, out _)) {
            ipList = addresses.Where(o => IPAddress.TryParse(o, out _)).Select(IPAddress.Parse).ToArray();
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
                ipList = Dns.GetHostAddresses(target)
                    .Where(o => !IPAddress.IsLoopback(o))
                    .OrderBy(o => o.AddressFamily != AddressFamily.InterNetwork) //the first is asked for its NetBIOS name and SNMP: IPv4, if there is one
                    .ToArray();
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
        string netBios = Protocols.NetBios.GetBiosName(ipList[0].ToString());

        Task tWmi = null, tAd = null;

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
            }, TaskCreationOptions.LongRunning);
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
            }, TaskCreationOptions.LongRunning);
        }

        int[] ports;

        if (asynchronous) {
            tWmi?.Start();
            tAd?.Start();
            Task<int[]> tPortScan = ScanPortsAsync(target, argPortScan, token);

            Task.WhenAll(tWmi ?? Task.CompletedTask, tAd ?? Task.CompletedTask, tPortScan).GetAwaiter().GetResult();
            ports = tPortScan.Result;
        }
        else {
            tWmi?.Start();
            tWmi?.Wait(token);
            if (token.IsCancellationRequested) return null;

            tAd?.Start();
            tAd?.Wait(token);
            if (token.IsCancellationRequested) return null;

            ports = ScanPortsAsync(target, argPortScan, token).GetAwaiter().GetResult();
            if (token.IsCancellationRequested) return null;
        }

        //in order of preference: an attribute that is already set is kept
        ConcurrentDictionary<string, string[]> data = new ConcurrentDictionary<string, string[]>();

        foreach (KeyValuePair<string, string> o in wmi) {
            data.TryAdd(o.Key, new string[] { o.Value, "WMI", String.Empty });
        }

        foreach (KeyValuePair<string, string> o in ad) {
            data.TryAdd(o.Key, new string[] { o.Value, "LDAP", String.Empty });
        }

        AddAttribute(data, "ports", String.Join("; ", ports), "Port-scan");

        if (wmi.TryGetValue("mac address", out string mac)) {
            mac = mac.Split(';')[0].Trim();
        }
        else {
            mac = Protocols.Arp.ArpRequest(target);
            AddAttribute(data, "mac address", mac, "ARP");
        }

        if (!wmi.ContainsKey("manufacturer") && !String.IsNullOrEmpty(mac)) {
            byte[] manufacturerArray = MacLookup.Lookup(mac);
            if (manufacturerArray is not null) {
                string manufacturer = Encoding.UTF8.GetString(manufacturerArray);
                if (manufacturer != "not found") {
                    AddAttribute(data, "manufacturer", manufacturer, "MAC lookup");
                }
            }
        }

        AddAttribute(data, "hostname", netBios, "NetBIOS");
        if (useDns) {
            AddAttribute(data, "hostname", hostname?.Split('.')[0], "DNS");
        }

        AddAttribute(data, "ip", String.Join("; ", ipList.Select(o => o.ToString())), "IP");

        if (data.TryGetValue("operating system", out string[] os) && os[0].Contains("server", StringComparison.OrdinalIgnoreCase)) { //if os is windows server, set type as server
            AddAttribute(data, "type", "Server", "LDAP");
        }

        if (token.IsCancellationRequested) return null;

        if ((ports.Contains(902) || ports.Contains(2179) || ports.Contains(8006)) //ESXi, Hyper-V, Proxmox
            && (!data.TryGetValue("type", out string[] knownType) || knownType[0] == "Server")) { //a workstation or a laptop can run VMs too
            data["type"] = new string[] { "Hypervisor", "Port-scan", String.Empty };
        }
        else if (ports.Contains(445) && ports.Contains(3389) && (ports.Contains(53) || ports.Contains(67) || ports.Contains(389) || ports.Contains(636) || ports.Contains(853))) { //SMB, RDP, DNS, DHCP, LDAP
            AddAttribute(data, "type", "Server", "Port-scan");
        }
        else if (ports.Contains(445) && ports.Contains(3389)) { //SMB, RDP
            AddAttribute(data, "type", "Workstation", "Port-scan");
        }
        else if (ports.Contains(515) || ports.Contains(631) || ports.Contains(9100)) { //LPD, IPP, Print-server
            AddAttribute(data, "type", "Printer", "Port-scan");
        }
        else if (ports.Contains(6789)) { //ap
            AddAttribute(data, "type", "Access point", "Port-scan");
        }
        else if (ports.Contains(7442) || ports.Contains(7550)) { //cam
            AddAttribute(data, "type", "Camera", "Port-scan");
        }

        if (wmi.Count > 0) {
            AddAttribute(data, "type", "Workstation", "WMI");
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
                snmpResult = Protocols.Snmp.Polling.SnmpQuery(ipList[0], snmpProfiles[0], Protocols.Snmp.Oid.GENERIC_OID, Protocols.Snmp.Polling.SnmpOperation.Get);
                profile = snmpProfiles[0];
            }
            else {
                (snmpResult, profile) = Protocols.Snmp.Polling.SnmpQueryTrialAndError(ipList[0], snmpProfiles, Protocols.Snmp.Oid.GENERIC_OID, token);
            }

            Dictionary<string, string> formatted = Protocols.Snmp.Polling.ParseResponse(snmpResult);
            if (formatted is not null) {
                AddAttribute(data, "descriptor", formatted.GetValueOrDefault(Protocols.Snmp.Oid.SYSTEM_DESCRIPTOR), "SNMP");
                AddAttribute(data, "hostname", formatted.GetValueOrDefault(Protocols.Snmp.Oid.SYSTEM_NAME)?.Split('.')[0], "SNMP");
                AddAttribute(data, "location", formatted.GetValueOrDefault(Protocols.Snmp.Oid.SYSTEM_LOCATION), "SNMP");
                AddAttribute(data, "contact", formatted.GetValueOrDefault(Protocols.Snmp.Oid.SYSTEM_CONTACT), "SNMP");
            }

            if (snmpResult is not null) {
                AddAttribute(data, "snmp profile", profile.guid.ToString(), "SNMP");
            }

            if (token.IsCancellationRequested) return null;

            if (!data.ContainsKey("mac address")) {
                IList<Variable> macAddressResult = Protocols.Snmp.Polling.SnmpQuery(ipList[0], profile, [Protocols.Snmp.Oid.LLDP_LOCAL_SYS_DATA], Protocols.Snmp.Polling.SnmpOperation.Walk);

                if (macAddressResult is not null) {
                    Dictionary<string, byte[]> parsed = Protocols.Snmp.Polling.ParseResponseBytes(macAddressResult);
                    if (parsed is not null && parsed.TryGetValue(Protocols.Snmp.Oid.LLDP_LOCAL_CHASSIS_ID_TYPE, out byte[] chassisIdType)
                        && chassisIdType.Length >= 3 && chassisIdType[2] == 4
                        && parsed.TryGetValue(Protocols.Snmp.Oid.LLDP_LOCAL_CHASSIS_ID, out byte[] chassisId)
                        && chassisId.Length == 8
                        && chassisId.Any(o => o != 0)) {

                        string macAddress = BitConverter.ToString(chassisId, 2).Replace('-', ':');
                        AddAttribute(data, "mac address", macAddress, "SNMP");
                    }
                }
            }

            if (!data.ContainsKey("type")) {
                if (token.IsCancellationRequested) return null;
                IList<Variable> dot1dBaseBridgeAddress = Protocols.Snmp.Polling.SnmpQuery(ipList[0], profile, ["1.3.6.1.2.1.17.1.1.0"], Protocols.Snmp.Polling.SnmpOperation.Get);
                if (Protocols.Snmp.Polling.ParseResponse(dot1dBaseBridgeAddress)?.Count > 0) { //"no such object" is not an address
                    AddAttribute(data, "type", "Switch", "SNMP");
                }
            }

            if (data.TryGetValue("type", out string[] type) && profile is not null) {
                if (token.IsCancellationRequested) return null;

                switch (type[0].ToLower().Trim()) {
                case "fax":
                case "multiprinter":
                case "ticket printer":
                case "printer":
                    IList<Variable> printerResult = Protocols.Snmp.Polling.SnmpQuery(ipList[0], profile, Protocols.Snmp.Oid.PRINTERS_OID, Protocols.Snmp.Polling.SnmpOperation.Get);
                    Dictionary<string, string> printerFormatted = Protocols.Snmp.Polling.ParseResponse(printerResult);
                    if (printerFormatted is not null) {
                        AddAttribute(data, "model", printerFormatted.GetValueOrDefault(Protocols.Snmp.Oid.PRINTER_MODEL), "SNMP");
                        AddAttribute(data, "serial number", printerFormatted.GetValueOrDefault(Protocols.Snmp.Oid.PRINTER_SERIAL_NO), "SNMP");
                    }
                    break;

                case "firewall":
                case "router":
                case "switch":
                    AddAttribute(data, ".interfaces", Protocols.Snmp.Polling.FetchInterfaces(ipList[0], profile), "SNMP");
                    break;
                }
            }
        }

        if (token.IsCancellationRequested) return null;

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
                AddAttribute(data, "eset uuid", esetEntry.uuid, esetSource);
                AddAttribute(data, "operating system", esetEntry.os, esetSource);
                AddAttribute(data, "os version", esetEntry.osVer, esetSource);
                AddAttribute(data, esetEntry.ip?.Contains(':') == true ? "ipv6" : "ip", esetEntry.ip, esetSource);
                AddAttribute(data, "mac address", esetEntry.mac, esetSource);
                AddAttribute(data, "manufacturer", esetEntry.manufacturer, esetSource);
                AddAttribute(data, "serial number", esetEntry.serialNumber, esetSource);

                if (esetEntry.processors is not null) {
                    AddAttribute(data, "processor", String.Join("; ", esetEntry.processors.Where(o => !String.IsNullOrEmpty(o)).Select(Data.ProcessorString)), esetSource);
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
                AddAttribute(data, "entra device id", entraEntry.deviceId, entraSource);
                AddAttribute(data, "operating system", entraEntry.os, entraSource);
                AddAttribute(data, "os version", entraEntry.osVer, entraSource);
                AddAttribute(data, "manufacturer", entraEntry.manufacturer, entraSource);
                AddAttribute(data, "model", entraEntry.model, entraSource);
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

    //The open ports, in order. None without a mode: the port scan was not asked for.
    private static async Task<int[]> ScanPortsAsync(string target, string mode, CancellationToken token) {
        if (String.IsNullOrEmpty(mode)) return [];

        (int from, int to) = mode switch {
            "wellknown"  => (1, 1023),
            "extended"   => (1, 8191),
            "registered" => (1024, 49151),
            "full"       => (1, 49151),
            "dynamic"    => (49152, 65535),
            _            => (0, 0)
        };

        if (to > 0) {
            return (await PortScan.ScanRangeAsync(PortScan.FindNmap(), target, from, to, 500, null, token)).ToArray();
        }

        bool[] open = await PortScan.PortsScanAsync(target, PortScan.BASIC_PORTS, 1000, token);
        return Enumerable.Range(0, open.Length).Where(i => open[i]).Select(i => (int)PortScan.BASIC_PORTS[i]).ToArray();
    }

    //Keeps the value an attribute already has.
    private static void AddAttribute(ConcurrentDictionary<string, string[]> data, string key, string value, string source) {
        if (String.IsNullOrWhiteSpace(value)) return;
        data.TryAdd(key, new string[] { value, source, String.Empty });
    }

    private static void ApplyUnifiDevice(ConcurrentDictionary<string, string[]> data, UniFi.DeviceEntry device, string source) {
        if (device.type is not null && (!data.TryGetValue("type", out string[] type) || type[1] == "Port-scan")) {
            data["type"] = new[] { device.type, source, String.Empty };
        }

        AddAttribute(data, "name", device.name, source);
        AddAttribute(data, "ip", device.ip, source);
        AddAttribute(data, "mac address", device.mac, source);
        AddAttribute(data, "manufacturer", "Ubiquiti", source);
        AddAttribute(data, "model", device.model, source);
        AddAttribute(data, "firmware version", device.firmware, source);
        AddAttribute(data, "serial number", device.serial, source);
        AddAttribute(data, "unifi id", device.id, source);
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

        return JsonSerializer.SerializeToUtf8Bytes(data);
    }
    public static ConcurrentDictionary<string, string[]> SingleUser(string target) {
        if (!OperatingSystem.IsWindows()) return null;

        Dictionary<string, string> fetch = Protocols.Ldap.AdFetch(target);
        if (fetch is null) return null;

        ConcurrentDictionary<string, string[]> data = new ConcurrentDictionary<string, string[]>();

        foreach (KeyValuePair<string, string> o in fetch) {
            data.TryAdd(o.Key, new string[] { o.Value, "LDAP", String.Empty });
        }

        return data;
    }

    //A "name=value" on each line.
    private static Dictionary<string, string> ReadOptions(HttpListenerContext ctx) {
        using StreamReader reader = new StreamReader(ctx.Request.InputStream, ctx.Request.ContentEncoding);

        Dictionary<string, string> options = new Dictionary<string, string>();
        foreach (string line in reader.ReadToEnd().Split('\n')) {
            int separator = line.IndexOf('=');
            if (separator < 1) continue;
            options[line[..separator]] = line[(separator + 1)..].Trim();
        }

        return options;
    }

    public static byte[] DevicesTask(HttpListenerContext ctx, string origin) {
        Dictionary<string, string> parameters = Listener.ParseQuery(ctx);

        if (parameters is null) return Data.CODE_INVALID_ARGUMENT.Array;

        parameters.TryGetValue("range", out string range);
        parameters.TryGetValue("domain", out string domain);

        Dictionary<string, string> options = ReadOptions(ctx);

        SnmpProfiles.Profile[] snmpProfiles = SnmpProfiles.Load();
        List<SnmpProfiles.Profile> filteredSnmpProfiles = new List<SnmpProfiles.Profile>();

        if (options.GetValueOrDefault("snmp2") == "true") {
            string[] selected = options.GetValueOrDefault("snmp2profiles")?.ToLower().Split(','); //all, when none is named
            filteredSnmpProfiles.AddRange(snmpProfiles.Where(o => o.version != 3 && (selected is null || selected.Contains(o.guid.ToString()))));
        }

        if (options.GetValueOrDefault("snmp3") == "true") {
            string[] selected = options.GetValueOrDefault("snmp3profiles")?.ToLower().Split(',');
            filteredSnmpProfiles.AddRange(snmpProfiles.Where(o => o.version == 3 && (selected is null || selected.Contains(o.guid.ToString()))));
        }

        float interval = options.GetValueOrDefault("interval") switch {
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
            List<string> gist = new List<string>();
            foreach (Database.Entry entry in values) {
                if (entry.attributes.TryGetValue("ip", out Database.Attribute ip) && !String.IsNullOrWhiteSpace(ip.value)) {
                    gist.Add(ip.value);
                }
                else if (entry.attributes.TryGetValue("hostname", out Database.Attribute hostname) && !String.IsNullOrWhiteSpace(hostname.value)) {
                    gist.Add(hostname.value);
                }
            }
            hosts = gist.ToArray();
        }
        else {
            return Data.CODE_INVALID_ARGUMENT.Array;
        }

        if (!int.TryParse(options.GetValueOrDefault("retries"), out int retries)) {
            retries = 0;
        }

        return DevicesTask(
            hosts,
            options.GetValueOrDefault("dns") == "true",
            options.GetValueOrDefault("wmi") == "true",
            options.GetValueOrDefault("ldap") == "true",
            filteredSnmpProfiles.ToArray(),
            options.GetValueOrDefault("portscan"),
            new IntegrationSelectors(
                Integration.Integration.NormalizeSelector(options.GetValueOrDefault("eset")),
                Integration.Integration.NormalizeSelector(options.GetValueOrDefault("entra")),
                Integration.Integration.NormalizeSelector(options.GetValueOrDefault("unifi"))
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
                    Remember(properties);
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

        Dictionary<string, string> options = ReadOptions(ctx);

        bool useLdap = !String.Equals(options.GetValueOrDefault("ldap"), "false", StringComparison.OrdinalIgnoreCase);
        string entraSelector = Integration.Integration.NormalizeSelector(options.GetValueOrDefault("entra"));

        if (!useLdap && entraSelector is null) {
            return Data.CODE_INVALID_ARGUMENT.Array;
        }

        if (entraSelector is not null && Integration.Integration.GetEnabledInstances("entra", entraSelector).Length == 0) {
            return "{\"error\":\"The selected Entra ID integration is not available.\"}"u8.ToArray();
        }

        string[] users = Array.Empty<string>();

        if (useLdap) {
            if (parameters is null) {
                return Data.CODE_INVALID_ARGUMENT.Array;
            }

            if (parameters.ContainsKey("update")) {
                IEnumerable<Database.Entry> values = DatabaseInstances.users.dictionary.Values;
                List<string> list = new List<string>();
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
                    return Data.CODE_INVALID_ARGUMENT.Array;
                }

                users = OperatingSystem.IsWindows() ? Protocols.Ldap.GetAllUsers(domain) : Array.Empty<string>();
                if (users is null) return Data.CODE_FAILED.Array;
            }
            else {
                return Data.CODE_INVALID_ARGUMENT.Array;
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

                if (hash is not null) dataset.TryAdd(users[i], hash); //null, when it is not found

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

                    if (!dataset.TryGetValue(datasetKey, out ConcurrentDictionary<string, string[]> properties)) {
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
            return JsonSerializer.SerializeToUtf8Bytes(new {
                name         = result.Value.name,
                type         = result.Value.type.ToString(),
                status       = "pending",
                started      = result.Value.started.ToString(),
                finished     = result.Value.finished.ToString(),
                successful   = result.Value.successful.ToString(),
                unsuccessful = result.Value.unsuccessful.ToString()
            });
        }

        if (task is not null) {
            return JsonSerializer.SerializeToUtf8Bytes(new {
                name      = task.name,
                status    = task.cancellationToken.IsCancellationRequested ? "canceling" : task.status.ToString(),
                started   = task.started.ToString(),
                completed = task.CompletedSteps.ToString(),
                total     = task.TotalSteps.ToString(),
                etc       = task.CalculateEtc()
            });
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

        if (!parameters.TryGetValue("condition", out string targetAttribute)) {
            return Data.CODE_INVALID_ARGUMENT.Array;
        }

        parameters.TryGetValue("action", out string action);

        Database.SaveMethod saveMethod = action switch {
            "0" => Database.SaveMethod.ignore,
            "2" => Database.SaveMethod.overwrite,
            "3" => Database.SaveMethod.append,
            "4" => Database.SaveMethod.merge,
            _   => Database.SaveMethod.createnew
        };

        return ApproveLastTask(targetAttribute, saveMethod, origin);
    }

    public static byte[] ApproveLastTask(string targetAttribute, Database.SaveMethod saveMethod, string origin) {
        if (result is null) return Data.CODE_TASK_DONT_EXIST.Array;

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

        Dictionary<string, string> conflicted = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (KeyValuePair<string, Database.Entry> entry in database.dictionary) {
            if (!entry.Value.attributes.TryGetValue(targetAttribute, out Database.Attribute attribute)) continue;

            foreach (string key in attribute.value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) {
                conflicted.TryAdd(key, entry.Value.filename);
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
                && conflicted.TryGetValue(targetValue[0].Split(';')[0].Trim(), out string file)
                && database.dictionary.TryGetValue(file, out Database.Entry oldEntry)) { //conflict triggered

                if (saveMethod == Database.SaveMethod.ignore) continue;

                //keep old name if exists
                if (oldEntry.attributes.TryGetValue("name", out Database.Attribute oldName) && !String.IsNullOrEmpty(oldName.value)) {
                    attributes.AddOrUpdate("name", oldName, (_, _) => oldName);
                }

                //keep old type if exists
                if (oldEntry.attributes.TryGetValue("type", out Database.Attribute oldType) && !String.IsNullOrEmpty(oldType.value)) {
                    attributes.AddOrUpdate("type", oldType, (_, _) => oldType);
                }

                if (saveMethod == Database.SaveMethod.createnew) {
                    file = null; //a new file, or it would replace the old one
                }

                database.Save(file, attributes, saveMethod, origin);
            }
            else {
                database.Save(null, attributes, saveMethod, origin);
            }
        }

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
        if (result is null) return Data.CODE_TASK_DONT_EXIST.Array;

        KeepAlive.Broadcast("{\"action\":\"discard-fetch\",\"type\":\"devices\"}"u8.ToArray(), "/fetch/status");
        Logger.Action(origin, "Fetch", "Discard fetched data");

        result = null;
        task = null;
        return Data.CODE_OK.Array;
    }
}
