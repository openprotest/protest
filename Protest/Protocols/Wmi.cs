using System.Collections.Generic;
using System.IO;
using System.Management;
using System.Net;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Protest.Http;
using Lextm.SharpSnmpLib.Messaging;

namespace Protest.Protocols;

//https://msdn.microsoft.com/en-us/library/aa394388(v=vs.85).aspx
//https://docs.microsoft.com/en-us/windows/desktop/wmisdk/swbemsecurity-impersonationlevel
//https://docs.microsoft.com/en-us/windows/desktop/wmisdk/swbemsecurity-authenticationlevel

[SupportedOSPlatform("windows")]
internal static class Wmi {
    private static readonly ArraySegment<byte> CODE_ACCESS_DENIED          = new ArraySegment<byte>("{\"error\":\"access denied\"}"u8.ToArray());
    private static readonly ArraySegment<byte> CODE_INSUFFICIENT_PRIVILEGE = new ArraySegment<byte>("{\"error\":\"insufficient privilege\"}"u8.ToArray());
    private static readonly ArraySegment<byte> CODE_UNKNOWN                = new ArraySegment<byte>("{\"error\":\"unknown failure\"}"u8.ToArray());
    private static readonly ArraySegment<byte> CODE_PATH_NOT_FOUND         = new ArraySegment<byte>("{\"error\":\"path not found\"}"u8.ToArray());
    private static readonly ArraySegment<byte> CODE_AUTHENTICATION_FAILED  = new ArraySegment<byte>("{\"error\":\"authentication failed\"}"u8.ToArray());

    /*public static ManagementScope WmiScope(string host, string impersonation, string username, string password) {
        ImpersonationLevel impersonationLevel = impersonation.ToLower() switch {
            "an" => ImpersonationLevel.Anonymous,
            "id" => ImpersonationLevel.Identify,
            "im" => ImpersonationLevel.Impersonate,
            _ => ImpersonationLevel.Default
        };
        return Scope(host, impersonationLevel, username, password);
    }*/
    public static ManagementScope Scope(string host, string @namespace = "cimv2", int timeout = 0) {
        return Scope(host, @namespace, ImpersonationLevel.Impersonate, String.Empty, String.Empty, timeout);
    }
    public static ManagementScope Scope(string host, string @namespace, ImpersonationLevel impersonation, string username, string password, int timeout = 0) {
        ConnectionOptions options = new ConnectionOptions();
        if (username?.Length > 0) options.Username = username;
        if (password?.Length > 0) options.Password = password;

        options.Impersonation = impersonation;
        options.Authentication = AuthenticationLevel.PacketPrivacy;

        ManagementScope scope;
        try {
            scope = new ManagementScope($"\\\\{host}\\root\\{@namespace}", options);

            if (timeout > 0) {
                using CancellationTokenSource tokenSource = new CancellationTokenSource();
                tokenSource.CancelAfter(timeout);

                Task task = Task.Run(() => scope.Connect());
                //task.RunSynchronously();
                task.WaitAsync(tokenSource.Token).GetAwaiter().GetResult();
            }
            else {
                scope.Connect();
            }

            if (!scope.IsConnected) return null;
            return scope;
        }
        catch {
            return null;
        }
    }

    public delegate string FormatMethodPtr(string value);

    private static string ManagementObjectToString(ManagementObject obj, string property, FormatMethodPtr format) {
        try {
            string value = FormatProperty(obj.Properties[property], format);
            return value;
        }
        catch (Exception ex) {
            Logger.Debug(ex);
        }

        return String.Empty;
    }

    public static string FormatProperty(PropertyData property, FormatMethodPtr format = null) {
        if (property.IsArray) {
            object[] array = (object[])property.Value;

            if (array is null || array.Length == 0) return String.Empty;

            StringBuilder builder = new StringBuilder();
            for (int i = 0; i < array.Length; i++) {
                string stringValue = array[i].ToString();
                if (stringValue.Length > 0) {
                    builder.Append((builder.Length == 0) ? stringValue : $"; {stringValue}");
                }
            }

            return builder.ToString();
        }

        if (property.Type == CimType.DateTime) {
            return DateTimeToString(property.Value?.ToString() ?? String.Empty);
        }
        else if (property.Type == CimType.Object) {
            return "{}";
        }
        else {
            if (format != null && property.Value != null) return format.Invoke(property.Value.ToString());
            return property.Value?.ToString() ?? String.Empty;
        }
    }

    public static string WmiGet(string host, string @namespace, string className, string property, bool isArray, FormatMethodPtr format = null) {
        ManagementScope scope = Scope(host, @namespace);
        if (scope is null) return String.Empty;
        return WmiGet(scope, className, property, isArray, format);
    }
    public static string WmiGet(ManagementScope scope, string className, string property, bool isArray, FormatMethodPtr format = null) {
        try {
            using ManagementObjectSearcher searcher = new ManagementObjectSearcher(scope, new SelectQuery(className));
            using ManagementObjectCollection moc = searcher.Get();
            return WmiGet(moc, property, isArray, format);
        }
        catch (Exception ex) {
            Logger.Debug(ex);
        }

        return String.Empty;
    }
    public static string WmiGet(ManagementObjectCollection moc, string property, bool isArray, FormatMethodPtr format = null) {
        if (isArray) {

            StringBuilder builder = new StringBuilder();
            foreach (ManagementObject o in moc.Cast<ManagementObject>()) {
                string v = ManagementObjectToString(o, property, format);

                if (v.Contains(';')) {
                    string[] split = v.Split(';');
                    for (int i = 0; i < split.Length; i++) {
                        split[i] = split[i].Trim();

                        if (format != null) {
                            split[i] = format.Invoke(split[i]);
                        }

                        if (split[i].Length > 0) {
                            builder.Append((builder.Length == 0) ? $"{split[i]}" : $"; {split[i]}");
                        }
                    }
                }
                else {
                    if (!String.IsNullOrEmpty(v)) {
                        builder.Append((builder.Length == 0) ? $"{v}" : $"; {v}");
                    }
                }
            }

            if (builder.Length > 0) return builder.ToString().Trim();
        }
        else {
            foreach (ManagementObject o in moc.Cast<ManagementObject>()) {
                string value = ManagementObjectToString(o, property, format);
                if (value.Length > 0) return value.Trim();
            }
        }

        return String.Empty;
    }

    private static void ContentBuilderAddValue(ManagementObjectCollection moc, string property, string label, Dictionary<string, string> data, FormatMethodPtr format = null) {
        string value = WmiGet(moc, property, false, format);
        if (value != null && value.Length > 0) data.Add(label, value);
    }
    private static void ContentBuilderAddArray(ManagementObjectCollection moc, string property, string label, Dictionary<string, string> data, FormatMethodPtr format = null) {
        string value = WmiGet(moc, property, true, format);
        if (value != null && value.Length > 0) data.Add(label, value);
    }

    public static Dictionary<string, string> WmiFetch(string host, CancellationToken token, string @namespace = "cimv2") {
        Dictionary<string, string> data = new Dictionary<string, string>();

        string type = String.Empty;

        ManagementScope scope = Scope(host, @namespace);
        if (scope is not null) {
            try {
                using ManagementObjectSearcher searcher = new ManagementObjectSearcher(scope, new SelectQuery("Win32_SystemEnclosure"));
                using ManagementObjectCollection moc = searcher.Get();
                string chassis = String.Empty;
                foreach (ManagementObject o in moc.Cast<ManagementObject>()) {
                    ushort[] chassisTypes = (ushort[])o.GetPropertyValue("ChassisTypes");
                    chassis = ChassisToString(chassisTypes);
                    type = ChassisToType(chassisTypes);

                    if (chassis.Length > 0) {
                        data.Add("chassis type", chassis);
                        break;
                    }
                }
            }
            catch (Exception ex) {
                Logger.Debug(ex);
            }

            if (token.IsCancellationRequested) return data;

            try {
                using ManagementObjectSearcher searcher = new ManagementObjectSearcher(scope, new SelectQuery("SELECT * FROM Win32_NetworkAdapterConfiguration WHERE IPEnabled = True"));
                using ManagementObjectCollection moc = searcher.Get();
                //ContentBuilderAddArray(moc, "IPAddress", "ipv6", hash, new FormatMethodPtr(IPv6Filter));
                ContentBuilderAddArray(moc, "IPAddress", "ip", data, new FormatMethodPtr(IPv4Filter));
                ContentBuilderAddArray(moc, "MACAddress", "mac address", data);
                ContentBuilderAddArray(moc, "IPSubnet", "mask", data, new FormatMethodPtr(IPv4MaskFilter));
                ContentBuilderAddArray(moc, "DHCPEnabled", "dhcp enabled", data);
            }
            catch (Exception ex) {
                Logger.Debug(ex);
            }

            try {
                using ManagementObjectSearcher searcher = new ManagementObjectSearcher(scope, new SelectQuery("SELECT * FROM Win32_NetworkAdapter WHERE PhysicalAdapter = True"));
                using ManagementObjectCollection moc = searcher.Get();
                ContentBuilderAddArray(moc, "Speed", "network adapter speed", data, new FormatMethodPtr(TransferRateToString));
            }
            catch (Exception ex) {
                Logger.Debug(ex);
            }

            if (token.IsCancellationRequested) return data;

            try {
                using ManagementObjectSearcher searcher = new ManagementObjectSearcher(scope, new SelectQuery("Win32_ComputerSystem"));
                using ManagementObjectCollection moc = searcher.Get();
                ContentBuilderAddValue(moc, "Name", "name", data);
                ContentBuilderAddValue(moc, "DNSHostName", "hostname", data);
                ContentBuilderAddValue(moc, "Manufacturer", "manufacturer", data);
                ContentBuilderAddValue(moc, "UserName", "owner", data);
                ContentBuilderAddValue(moc, "Model", "model", data);
            }
            catch (Exception ex) {
                Logger.Debug(ex);
            }

            if (data.TryGetValue("model", out string model) && model.ToLower().Contains("virtual")) {
                type = "Virtual machine";
            }

            try {
                using ManagementObjectSearcher searcher = new ManagementObjectSearcher(scope, new SelectQuery("Win32_Baseboard"));
                using ManagementObjectCollection moc = searcher.Get();
                ContentBuilderAddValue(moc, "Manufacturer", "motherboard manufacturer", data);
                ContentBuilderAddValue(moc, "Product", "motherboard", data);
                ContentBuilderAddValue(moc, "SerialNumber", "motherboard serial number", data);
            }
            catch (Exception ex) {
                Logger.Debug(ex);
            }

            if (token.IsCancellationRequested) return data;

            try {
                using ManagementObjectSearcher searcher = new ManagementObjectSearcher(scope, new SelectQuery("Win32_BIOS"));
                using ManagementObjectCollection moc = searcher.Get();
                ContentBuilderAddValue(moc, "Name", "bios", data);
                ContentBuilderAddValue(moc, "SerialNumber", "serial number", data);
            }
            catch (Exception ex) {
                Logger.Debug(ex);
            }

            try {
                using ManagementObjectSearcher searcher = new ManagementObjectSearcher(scope, new SelectQuery("Win32_Processor"));
                using ManagementObjectCollection moc = searcher.Get();
                ContentBuilderAddArray(moc, "Name", "processor", data, new FormatMethodPtr(Data.ProcessorString));
                ContentBuilderAddValue(moc, "NumberOfCores", "cpu cores", data);
                ContentBuilderAddValue(moc, "CurrentClockSpeed", "cpu frequency", data, new FormatMethodPtr(ToMHz));
                ContentBuilderAddValue(moc, "AddressWidth", "cpu architecture", data, new FormatMethodPtr(ArchitectureString));
            }
            catch (Exception ex) {
                Logger.Debug(ex);
            }

            if (token.IsCancellationRequested) return data;

            try {

                using ManagementObjectSearcher searcher = new ManagementObjectSearcher(scope, new SelectQuery("SELECT BlockSize, NumberOfBlocks, Purpose FROM Win32_CacheMemory"));
                using ManagementObjectCollection collection = searcher.Get();

                UInt64 L1 = 0, L2 = 0, L3 = 0;

                foreach (ManagementObject o in collection.Cast<ManagementObject>()) {
                    string purpose = o.GetPropertyValue("Purpose")?.ToString() ?? String.Empty;
                    if (String.IsNullOrEmpty(purpose)) continue;

                    string numberOfBlocksValue = o.GetPropertyValue("NumberOfBlocks")?.ToString();
                    if (!UInt64.TryParse(numberOfBlocksValue, out UInt64 numberOfBlocks)) continue;

                    string blockSizeValue = o.GetPropertyValue("BlockSize")?.ToString();
                    if (!UInt64.TryParse(blockSizeValue, out UInt64 blockSize)) continue;

                    if (purpose.Contains("L1")) {
                        L1 += numberOfBlocks * blockSize;
                    }

                    if (purpose.Contains("L2")) {
                        L2 += numberOfBlocks * blockSize;
                    }

                    if (purpose.Contains("L3")) {
                        L3 += numberOfBlocks * blockSize;
                    }
                }

                if (L1 > 0 || L2 > 0 || L3 > 0) {
                    data.Add("cpu cache", $"{Data.SizeToString(L1)} / {Data.SizeToString(L2)} / {Data.SizeToString(L3)}");
                }
            }
            catch (Exception ex) {
                Logger.Debug(ex);
            }

            try {
                using ManagementObjectSearcher searcher = new ManagementObjectSearcher(scope, new SelectQuery("Win32_PhysicalMemory"));
                using ManagementObjectCollection moc = searcher.Get();

                ulong totalMemory = 0;
                string memoryType = String.Empty, smbiosType = String.Empty;
                foreach (ManagementObject o in moc.Cast<ManagementObject>()) {
                    if (ulong.TryParse(o.GetPropertyValue("Capacity")?.ToString(), out ulong capacity)) {
                        totalMemory += capacity;
                    }
                    memoryType = o.GetPropertyValue("MemoryType")?.ToString() ?? String.Empty;
                    smbiosType = o.GetPropertyValue("SMBIOSMemoryType")?.ToString() ?? String.Empty;
                }
                data.Add("total memory", Data.SizeToString(totalMemory));

                ContentBuilderAddArray(moc, "Capacity", "memory modules", data, new FormatMethodPtr(SizeToString));
                ContentBuilderAddValue(moc, "Speed", "ram speed", data, new FormatMethodPtr(ToMHz));
                //ContentBuilderAddValue(moc, "MemoryType", "ram type", hash, new FormatMethodPtr(RamType));
                ContentBuilderAddValue(moc, "FormFactor", "ram form factor", data, new FormatMethodPtr(RamFormFactor));

                string memoryTypeString = SMBIOSMemoryType(smbiosType);
                if (memoryTypeString == String.Empty || memoryTypeString == "Unknown") {
                    memoryTypeString = RamType(memoryType);
                }
                data.Add("ram type", memoryTypeString);

            }
            catch (Exception ex) {
                Logger.Debug(ex);
            }

            if (token.IsCancellationRequested) return data;

            try {
                using ManagementObjectSearcher searcher = new ManagementObjectSearcher(scope, new SelectQuery("Win32_PhysicalMemoryArray"));
                using ManagementObjectCollection moc = searcher.Get();
                ContentBuilderAddValue(moc, "MemoryDevices", "ram slot", data);
            }
            catch (Exception ex) {
                Logger.Debug(ex);
            }

            try {
                using ManagementObjectSearcher searcher = new ManagementObjectSearcher(scope, new SelectQuery("SELECT * FROM Win32_DiskDrive WHERE MediaType = \"Fixed hard disk media\""));
                using ManagementObjectCollection moc = searcher.Get();
                ContentBuilderAddArray(moc, "Size", "physical disk", data, new FormatMethodPtr(SizeToString));
            }
            catch (Exception ex) {
                Logger.Debug(ex);
            }

            if (token.IsCancellationRequested) return data;

            try {
                using ManagementObjectSearcher searcher = new ManagementObjectSearcher(scope, new SelectQuery("SELECT * FROM Win32_LogicalDisk WHERE DriveType = 3"));
                using ManagementObjectCollection moc = searcher.Get();
                ContentBuilderAddArray(moc, "Size", "logical disk", data, new FormatMethodPtr(SizeToString));
            }
            catch (Exception ex) {
                Logger.Debug(ex);
            }

            try {
                using ManagementObjectSearcher searcher = new ManagementObjectSearcher(scope, new SelectQuery("Win32_VideoController"));
                using ManagementObjectCollection moc = searcher.Get();
                ContentBuilderAddArray(moc, "Name", "video controller", data);
                ContentBuilderAddArray(moc, "DriverVersion", "video driver", data);
            }
            catch (Exception ex) {
                Logger.Debug(ex);
            }

            if (token.IsCancellationRequested) return data;

            try {
                using ManagementObjectSearcher searcher = new ManagementObjectSearcher(scope, new SelectQuery("Win32_OperatingSystem"));
                using ManagementObjectCollection moc = searcher.Get();
                ContentBuilderAddValue(moc, "Caption", "operating system", data);
                ContentBuilderAddValue(moc, "OSArchitecture", "os architecture", data);
                ContentBuilderAddValue(moc, "Version", "os version", data);
                //ContentBuilderAddValue(moc, "BuildNumber", "os build", data);
                ContentBuilderAddValue(moc, "InstallDate", "os install date", data, new FormatMethodPtr(DateToString));
                ContentBuilderAddValue(moc, "SerialNumber", "os serial no", data);

                foreach (ManagementObject o in moc.Cast<ManagementObject>()) {
                    string osName = o.GetPropertyValue("Caption").ToString();
                    if (osName.Contains("server", StringComparison.OrdinalIgnoreCase)) {
                        type = "Server";
                        break;
                    }
                }
            }
            catch (Exception ex) {
                Logger.Debug(ex);
            }
        }

        if (type.Length > 0) data.Add("type", $"{type}");

        return data;
    }

    public static byte[] Query(HttpListenerContext ctx) {
        Dictionary<string, string> parameters = Listener.ParseQuery(ctx);

        if (parameters is null) {
            return Data.CODE_INVALID_ARGUMENT.Array;
        }

        if (!parameters.TryGetValue("target", out string host)) {
            return null;
        }

        if (!parameters.TryGetValue("namespace", out string @namespace)) {
            @namespace = "cimv2";
        }

        using StreamReader reader = new StreamReader(ctx.Request.InputStream, ctx.Request.ContentEncoding);
        string query = reader.ReadToEnd().Trim();

        return Query(host, @namespace, query);
    }

    //The VMs of a Hyper-V host, for its consoles: their ids, names and states, as JSON. The host is listed with them, by
    //its computer name, a VM by its id.
    internal static byte[] VirtualMachines(HttpListenerContext ctx) {
        string host = ctx.Request.QueryString["host"]?.Trim();
        if (String.IsNullOrEmpty(host)) return Data.CODE_INVALID_ARGUMENT.Array;

        ManagementScope scope = Scope(host, "virtualization\\v2", 15_000);
        if (scope is null) return "[]"u8.ToArray();

        try {
            using ManagementObjectSearcher searcher = new ManagementObjectSearcher(scope, new ObjectQuery("SELECT Name, ElementName, EnabledState FROM Msvm_ComputerSystem"));
            using ManagementObjectCollection moc = searcher.Get();

            List<(string id, string name, string state)> machines = new List<(string, string, string)>();
            foreach (ManagementObject o in moc.Cast<ManagementObject>()) {
                using (o) {
                    if (!Guid.TryParse(o["Name"]?.ToString(), out Guid id)) continue;
                    string vm = id.ToString("D").ToUpperInvariant();
                    string name = o["ElementName"]?.ToString();
                    machines.Add((vm, String.IsNullOrEmpty(name) ? vm : name, VirtualMachineState(o["EnabledState"])));
                }
            }

            return JsonSerializer.SerializeToUtf8Bytes(machines
                .OrderBy(machine => machine.name, StringComparer.CurrentCultureIgnoreCase)
                .Select(machine => new { id = machine.id, name = machine.name, state = machine.state }));
        }
        catch {
            return "[]"u8.ToArray();
        }
    }

    //Msvm_ComputerSystem's EnabledState
    private static string VirtualMachineState(object value) => value is ushort state ? state switch {
        2 => "running",
        3 => "off",
        6 or 32769 => "saved",
        9 or 32768 => "paused",
        32770 => "starting",
        32773 => "saving",
        32774 => "stopping",
        32776 => "pausing",
        32777 => "resuming",
        _ => String.Empty
    } : String.Empty;

    public static byte[] Query(string host, string @namespace, string query) {
        ManagementScope scope = Scope(host, @namespace);
        if (scope is null) return null;

        try {
            using ManagementObjectSearcher searcher = new ManagementObjectSearcher(scope.Path.ToString(), query);
            using ManagementObjectCollection moc = searcher.Get();
            if (moc.Count == 0) return null;

            bool labelOnce = true;
            StringBuilder builder = new StringBuilder();

            foreach (ManagementObject o in moc.Cast<ManagementObject>()) {
                if (labelOnce) { //header
                    labelOnce = false;
                    builder.Append(o.Properties.Count);
                    builder.Append((char)127);

                    foreach (PropertyData p in o.Properties) {
                        builder.Append(p.Name.ToString() + (char)127);
                    }
                }

                foreach (PropertyData p in o.Properties) { //values
                    try {
                        string value = FormatProperty(p);
                        builder.Append(value + (char)127);
                    }
                    catch {
                        builder.Append((char)127);
                    }
                }
            }

            return Encoding.UTF8.GetBytes(builder.ToString());
        }
        catch {
            return null;
        }
    }

    //Ares runs the same queries as the WMI client and reads the objects as JSON rows: the property names once,
    //then the values of each object. Rows past maxRows are counted in total but left out.
    internal static byte[] Query(Dictionary<string, string> parameters, int maxRows) {
        if (parameters is null || !parameters.TryGetValue("target", out string host) || String.IsNullOrWhiteSpace(host)) {
            return null;
        }

        if (!parameters.TryGetValue("namespace", out string @namespace) || String.IsNullOrWhiteSpace(@namespace)) {
            @namespace = "cimv2";
        }

        if (!parameters.TryGetValue("query", out string query) || String.IsNullOrWhiteSpace(query)) {
            return null;
        }

        ManagementScope scope = Scope(host.Trim(), @namespace.Trim());
        if (scope is null) {
            return JsonSerializer.SerializeToUtf8Bytes(new { error = $"Could not connect to WMI on {host.Trim()}" });
        }

        try {
            using ManagementObjectSearcher searcher = new ManagementObjectSearcher(scope.Path.ToString(), query.Trim().ReplaceLineEndings(" "));
            using ManagementObjectCollection moc = searcher.Get();

            string[] columns = null;
            List<string[]> rows = new List<string[]>();
            int total = 0;

            foreach (ManagementObject o in moc.Cast<ManagementObject>()) {
                using (o) {
                    total++;
                    columns ??= o.Properties.Cast<PropertyData>().Select(p => p.Name).ToArray();
                    if (rows.Count >= maxRows) continue;

                    rows.Add(o.Properties.Cast<PropertyData>().Select(p => {
                        try {
                            return FormatProperty(p);
                        }
                        catch {
                            return null;
                        }
                    }).ToArray());
                }
            }

            return JsonSerializer.SerializeToUtf8Bytes(new { columns = columns ?? Array.Empty<string>(), rows, total });
        }
        catch (Exception ex) {
            return JsonSerializer.SerializeToUtf8Bytes(new { error = ex.Message });
        }
    }

    public static byte[] WmiKillProcess(HttpListenerContext ctx) {
        Dictionary<string, string> parameters = Listener.ParseQuery(ctx);

        if (parameters is null) {
            return Data.CODE_INVALID_ARGUMENT.Array;
        }

        if (!parameters.TryGetValue("target", out string host)) {
            return Data.CODE_INVALID_ARGUMENT.Array;
        }

        int pid;
        if (parameters.TryGetValue("pid", out string pidString)) {
            if (!int.TryParse(pidString, out pid)) {
                return Data.CODE_INVALID_ARGUMENT.Array;
            }
        }
        else {
            return Data.CODE_INVALID_ARGUMENT.Array;
        }
        if (pid == -1) return Data.CODE_INVALID_ARGUMENT.Array;

        ManagementScope scope = Scope(host);
        if (scope is null) return CODE_UNKNOWN.Array;

        try {
            using ManagementObjectSearcher searchable = new ManagementObjectSearcher(scope.Path.ToString(), "SELECT * FROM Win32_Process WHERE ProcessId = " + pid);
            using ManagementObjectCollection moc = searchable.Get();
            if (moc.Count == 0) return "{\"error\":\"no such process id\"}"u8.ToArray();

            foreach (ManagementObject o in moc.Cast<ManagementObject>()) {
                object exit = o.InvokeMethod("Terminate", null);

                return int.Parse(exit.ToString()) switch {
                    0 => Data.CODE_OK.Array,
                    2 => CODE_ACCESS_DENIED.Array,
                    3 => CODE_INSUFFICIENT_PRIVILEGE.Array,
                    8 => CODE_UNKNOWN.Array,
                    9 => CODE_PATH_NOT_FOUND.Array,
                    21 => Data.CODE_INVALID_ARGUMENT.Array,
                    _ => CODE_UNKNOWN.Array,
                };
            }
        }
        catch {
            return CODE_UNKNOWN.Array;
        }

        return CODE_UNKNOWN.Array;
    }

    //const LogOff          = 0
    //const Shutdown        = 1
    //const Reboot          = 2
    //const ForceLogOff     = 4  <-
    //const ForcedShutdown  = 5
    //const ForceReboot     = 6  <-
    //const PowerOff        = 8
    //const ForcePowerOff   = 12 <-
    public static byte[] Wmi_Win32PowerHandler(HttpListenerContext ctx, int flags) {
        Dictionary<string, string> parameters = Listener.ParseQuery(ctx);

        if (parameters is null) {
            return Data.CODE_INVALID_ARGUMENT.Array;
        }

        parameters.TryGetValue("file", out string file);
        string host = String.Empty;

        if (DatabaseInstances.devices.dictionary.TryGetValue(file, out Database.Entry entry)) {
            if (entry.attributes.TryGetValue("ip", out Database.Attribute ipValue)) {
                host = ipValue.value;
            }
            else if (entry.attributes.TryGetValue("hostname", out Database.Attribute hostnameValue)) {
                host = hostnameValue.value;
            }
        }

        if (host.Length == 0) return Data.CODE_INVALID_ARGUMENT.Array;

        return Wmi_Win32Shutdown(host, flags);
    }

    public static byte[] Wmi_Win32Shutdown(string host, int flags) {
        int semicolonIndex = host.IndexOf(';');
        if (semicolonIndex >= 0) host = host[..semicolonIndex].Trim();

        ManagementScope scope = Scope(host);
        if (scope is null) return Data.CODE_HOST_UNKNOWN.Array;

        using ManagementObjectSearcher searcher = new ManagementObjectSearcher(scope, new SelectQuery("Win32_OperatingSystem"));

        try {
            foreach (ManagementObject o in searcher.Get().Cast<ManagementObject>()) {
                ManagementBaseObject inParams = o.GetMethodParameters("Win32Shutdown");
                inParams["Flags"] = flags;
                o.InvokeMethod("Win32Shutdown", inParams, null);
            }
        }
        catch (ManagementException ex) {
            return Encoding.UTF8.GetBytes($"{{\"error\":\"{Data.EscapeJsonText(ex.Message)}\"}}");
        }
        catch (UnauthorizedAccessException ex) {
            return Encoding.UTF8.GetBytes($"{{\"error\":\"{Data.EscapeJsonText(ex.Message)}\"}}");
        }

        return Data.CODE_OK.Array;
    }

    private static string ChassisToString(ushort[] chassisTypes) {
        StringBuilder builder = new StringBuilder();
        for (int i = 0; i < chassisTypes.Length; i++) {
            string type = chassisTypes[i] switch {
                3 => "Desktop",
                4 => "Low profile desktop",
                5 => "Pizza box",
                6 => "Mini tower",
                7 => "Tower",
                8 => "Portable",
                9 => "Laptop",
                10 => "Notebook",
                11 => "Hand held",
                12 => "Docking station",
                13 => "All in one",
                14 => "Sub notebook",
                15 => "Space-saving",
                16 => "Lunch box",
                17 => "Main system chassis",
                18 => "Expansion chassis",
                19 => "Sub-chassis",
                20 => "Bus expansion chassis",
                21 => "Peripheral chassis",
                22 => "Storage chassis",
                23 => "Rack mount chassis",
                24 => "Sealed-case PC",
                25 => "Multi-system chassis",
                26 => "Compact PCI",
                27 => "Advanced TCA",
                28 => "Blade",
                29 => "Blade Enclosure",
                30 => "Tablet",
                31 => "Convertible",
                32 => "Detachable",
                33 => "IoT Gateway",
                34 => "Embedded PC",
                35 => "Mini PC",
                36 => "Stick PC",
                _ => String.Empty
            };

            if (!String.IsNullOrEmpty(type)) {
                builder.Append(builder.Length > 0 ? $" ;{type}" : type);
            }
        }

        return builder.ToString();
    }

    private static string ChassisToType(ushort[] chassisTypes) {
        StringBuilder builder = new StringBuilder();
        for (int i = 0; i < chassisTypes.Length; i++) {
            string type = chassisTypes[i] switch {
                //3 => "Workstation",
                //4 => "Workstation",
                //5 => "Workstation",
                //6 => "Workstation",
                //7 => "Workstation",

                8 => "Laptop",
                9 => "Laptop",
                10 => "Laptop",
                11 => "Laptop",

                //12 => "Workstation",
                13 => "All in one",
                14 => "Laptop",
                //15 => "Workstation",

                17 => "Server",
                18 => "Server",
                20 => "Server",
                22 => "Server",
                23 => "Server",

                //24 => "Workstation",

                _ => "Workstation"
            };

            if (!String.IsNullOrEmpty(type)) {
                builder.Append(builder.Length > 0 ? $" ;{type}" : type);
            }
        }

        return builder.ToString();
    }

    public static string SizeToString(string value) {
        if (long.TryParse(value, out long size)) {
            return Data.SizeToString(size);
        }

        return String.Empty;
    }

    private static string DateToString(string value) {
        if (value.Length == 25
         && short.TryParse(value[..4], out short year)
         && short.TryParse(value[4..6], out short month)
         && short.TryParse(value[6..8], out short day)) {
            return new DateTime(year, month, day).ToString("dddd dd-MMM-yyyy");
        }

        return value;
    }

    public static string DateTimeToString(string value) {
        if (value.Length == 25
         && short.TryParse(value[..4], out short year)
         && short.TryParse(value[4..6], out short month)
         && short.TryParse(value[6..8], out short day)
         && short.TryParse(value[8..10], out short hour)
         && short.TryParse(value[10..12], out short minute)
         && short.TryParse(value[12..14], out short second)) {
            return new DateTime(year, month, day, hour, minute, second).ToString("dddd dd-MMM-yyyy HH:mm:ss");
        }

        return value;
    }

    private static string TransferRateToString(string value) {
        if (!UInt64.TryParse(value, out UInt64 v)) return String.Empty;
        if (v < 1000) return $"{v} bps";

        double rate;
        string unit;

        if (v < 1_000_000) {
            rate = v / 1000d;
            unit = "Kbps";
        }
        else if (v < 1_000_000_000) {
            rate = v / 1_000_000d;
            unit = "Mbps";
        }
        else if (v < 1_000_000_000_000) {
            rate = v / 1_000_000_000d;
            unit = "Gbps";
        }
        else if (v < 1_000_000_000_000_000) {
            rate = v / 1_000_000_000_000d;
            unit = "Tbps";
        }
        else {
            rate = v / 1_000_000_000_000_000d;
            unit = "Pbps";
        }

        return $"{rate:0.##} {unit}";
    }

    private static string ToMHz(string value) {
        return $"{value} MHz";
    }

    private static string RamType(string value) {
        return value switch {
            "0" => "Unknown",

            "2" => "DRAM",
            "3" => "Synchronous DRAM",
            "4" => "Cache DRAM",
            "5" => "EDO",
            "6" => "EDRAM",
            "7" => "VRAM",
            "8" => "SRAM",
            "9" => "RAM",
            "10" => "ROM",
            "11" => "Flash",
            "12" => "EEPROM",
            "13" => "FEPROM",
            "14" => "EPROM",
            "15" => "CDRAM",
            "16" => "3DRAM",
            "17" => "SDRAM",
            "18" => "SGRAM",
            "19" => "RDRAM",
            "20" => "DDR",
            "21" => "DDR2",
            "22" => "DDR2 FB-DIMM",
            //"23" => String.Empty,
            "24" => "DDR3",
            "25" => "FBD2",
            "26" => "DDR4",
            _ => String.Empty
        };
    }

    private static string RamFormFactor(string value) {
        return value switch {
            "0" => "Unknown",

            "2" => "SIP",
            "3" => "DIP",
            "4" => "ZIP",
            "5" => "SOJ",
            "6" => "Proprietary",
            "7" => "SIMM",
            "8" => "DIMM",
            "9" => "TSOP",
            "10" => "PGA",
            "11" => "RIMM",
            "12" => "SODIMM",
            "13" => "SRIMM",
            "14" => "SMD",
            "15" => "SSMP",
            "16" => "QFP",
            "17" => "TQFP",
            "18" => "SOIC",
            "19" => "LCC",
            "20" => "PLCC",
            "21" => "BGA",
            "22" => "FPBGA",
            "23" => "LGA",
            _ => String.Empty
        };
    }

    private static string SMBIOSMemoryType(string value) {
        return value switch {
            "0" => "Unknown",

            "2" => "DRAM",
            "3" => "Synchronous DRAM",
            "4" => "Cache DRAM",
            "5" => "EDO",
            "6" => "EDRAM",
            "7" => "EDRAM ",
            "8" => "SRAM",
            "9" => "RAM",
            "10" => "ROM",
            "11" => "Flash",
            "12" => "EEPROM",
            "13" => "FEPROM",
            "14" => "EPROM",
            "15" => "CDRAM",
            "16" => "3DRAM",
            "17" => "SDRAM",
            "18" => "SGRAM",
            "19" => "RDRAM",
            "20" => "DDR",
            "21" => "DDR2",
            "22" => "DDR2 FB-DIMM",
            //"23" => String.Empty,
            "24" => "DDR3",
            "25" => "FBD2",
            "26" => "DDR4",
            "28" => "DDR5",
            "34" => "DDR5",
            _ => String.Empty
        };
    }

    private static string ArchitectureString(string value) {
        return value switch {
            "32" => "32-bit",
            "64" => "64-bit",
            _ => value
        };
    }

    private static string IPv4Filter(string value) {
        if (!value.Contains('.')) return String.Empty;
        return value;
    }

    private static string IPv4MaskFilter(string value) {
        if (!value.Contains('.')) return String.Empty;
        return value;
    }
}
