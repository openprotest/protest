using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Management;
using System.Net;
using System.Net.NetworkInformation;
using System.Data;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Runtime.Versioning;
using Lextm.SharpSnmpLib;
using Protest.Tools;
using Protest.Http;

namespace Protest.Tasks;

internal static partial class Lifeline {
    private const long ONE_HOUR_IN_TICKS = TimeSpan.TicksPerHour;

    public static int intervalHours = 8;

    private static readonly ConcurrentDictionary<string, Lock> pingMutexes = new ConcurrentDictionary<string, Lock>();
    private static readonly ConcurrentDictionary<string, Lock> wmiMutexes = new ConcurrentDictionary<string, Lock>();
    private static readonly ConcurrentDictionary<string, Lock> snmpMutexes = new ConcurrentDictionary<string, Lock>();

    [GeneratedRegex("^(([a-zA-Z0-9]|[a-zA-Z0-9][a-zA-Z0-9\\-]*[a-zA-Z0-9])\\.)*([A-Za-z0-9]|[A-Za-z0-9][A-Za-z0-9\\-]*[A-Za-z0-9])$")]
    private static partial Regex ValidHostnameRegex();

    public static TaskWrapper task;

    public static void Initialize() => StartTask("system");

    public static bool StartTask(string origin) {
        if (task is not null) return false;

        Thread thread = new Thread(() => LifelineLoop());

        task = new TaskWrapper("Lifeline") {
            thread = thread,
            author = origin,
            TotalSteps = 0,
            CompletedSteps = 0
        };

        task.thread.Priority = ThreadPriority.BelowNormal;
        task.thread.Start();

        return true;
    }

    public static bool StopTask(string origin) {
        if (task is null) return false;
        task.RequestCancel(origin);
        return true;
    }

    private static void LifelineLoop() {
        Regex regex = ValidHostnameRegex();
        ConcurrentDictionary<string, Lock> mutex = new ConcurrentDictionary<string, Lock>();
        HashSet<string> ping = new HashSet<string>();
        HashSet<string[]> wmi = new HashSet<string[]>();
        HashSet<string[]> snmp = new HashSet<string[]>();

        long lastVersion = 0;

        //align time to the next hour boundary
        long alignGap = (ONE_HOUR_IN_TICKS - DateTime.UtcNow.Ticks % ONE_HOUR_IN_TICKS) / 10_000;
        task?.status = TaskWrapper.TaskStatus.Idle;
        task?.Sleep((int)alignGap);

        while (true) {
            task?.status = TaskWrapper.TaskStatus.Running;

            long startTimeStamp = DateTime.UtcNow.Ticks;

            if (lastVersion != DatabaseInstances.devices.version) {
                mutex.Clear();
                ping.Clear();
                wmi.Clear();
                snmp.Clear();

                foreach (Database.Entry entry in DatabaseInstances.devices.dictionary.Values) {
                    string[] remoteHost;
                    if (entry.attributes.TryGetValue("ip", out Database.Attribute ipAttr)) {
                        remoteHost = ipAttr.value.Split(';');
                    }
                    else if (entry.attributes.TryGetValue("hostname", out Database.Attribute hostnameAttr)) {
                        remoteHost = hostnameAttr.value.Split(';');
                    }
                    else {
                        continue;
                    }

                    string os = entry.attributes.TryGetValue("operating system", out Database.Attribute osAttr)
                        ? osAttr.value.ToLower()
                        : null;

                    bool wmiOnce = true, snmpOnce = true;

                    for (int i = 0; i < remoteHost.Length; i++) {
                        if (remoteHost[i].Length == 0) continue;
                        if (!regex.IsMatch(remoteHost[i])) continue;

                        ping.Add(remoteHost[i]);
                        mutex.TryAdd(remoteHost[i], new Lock());

                        if (wmiOnce && os is not null && os.Contains("windows")) {
                            wmiOnce = false;
                            wmi.Add(new string[] { entry.filename, remoteHost[i] });
                            mutex.TryAdd(entry.filename, new Lock());
                        }

                        if (snmpOnce && entry.attributes.TryGetValue("snmp profile", out Database.Attribute snmpProfile)) {
                            snmpOnce = false;
                            snmp.Add(new string[] { entry.filename, remoteHost[i], snmpProfile?.value });
                            mutex.TryAdd(entry.filename, new Lock());
                        }
                    }
                }

                lastVersion = DatabaseInstances.devices.version;
            }

            Thread pingThread = new Thread(() => { //icmp
                foreach (string host in ping) {
                    mutex.TryGetValue(host, out Lock obj);
                    try {
                        lock (obj) {
                            IcmpQuery(host);
                        }
                    }
                    catch (Exception ex) {
                        Logger.Debug(ex);
                    }
                }
            });

            Thread wmiThread = null, snmpThread = null;

            if (OperatingSystem.IsWindows()) { //wmi
                wmiThread = new Thread(() => {
                    if (!OperatingSystem.IsWindows()) {
                        return;
                    }

                    foreach (string[] data in wmi) {
                        mutex.TryGetValue(data[0], out Lock obj);
                        try {
                            lock (obj) {
                                bool p = IcmpQuery(data[1]);
                                if (!p) { continue; }
                                WmiQuery(data[0], data[1]);
                            }
                        }
                        catch (Exception ex) {
                            Logger.Debug(ex);
                        }
                    }
                });
            }

            if (snmp.Count > 0) { //snmp
                snmpThread = new Thread(() => {
                    Tools.SnmpProfiles.Profile[] profiles = Tools.SnmpProfiles.Load();

                    foreach (string[] data in snmp) {
                        if (!DatabaseInstances.devices.dictionary.TryGetValue(data[0], out Database.Entry entry)) { continue; }
                        if (!entry.attributes.TryGetValue("type", out Database.Attribute typeAttr)) { continue; }
                        string type = typeAttr.value.ToLower();
                        if (Data.PRINTER_TYPES.Contains(type)) {
                            mutex.TryGetValue(data[0], out Lock obj);
                            try {
                                lock (obj) {
                                    bool p = IcmpQuery(data[1]);
                                    if (!p) continue;
                                    SnmpPrinterQuery(data[0], data[1], data[2], profiles);
                                }
                            }
                            catch (OperationException ex) when (ex.Message.Contains("timed out", StringComparison.OrdinalIgnoreCase)) {
                                //do nothing
                            }
                            catch (Exception ex) {
                                Logger.Debug(ex);
                            }
                        }
                        else if (Data.SWITCH_TYPES.Contains(type)) {
                            try {
                                mutex.TryGetValue(data[0], out Lock obj);
                                lock (obj) {
                                    bool p = IcmpQuery(data[1]);
                                    if (!p) continue;
                                    SnmpSwitchQuery(data[0], data[1], data[2], profiles);
                                }
                            }
                            catch (Exception ex) {
                                Logger.Debug(ex);
                            }
                        }
                    }
                });
            }

            pingThread.Start();
            wmiThread?.Start();
            snmpThread?.Start();

            pingThread.Join();
            wmiThread?.Join();
            snmpThread?.Join();

            if (task is not null) {
                task.status = TaskWrapper.TaskStatus.Idle;
                long intervalTicks = intervalHours * ONE_HOUR_IN_TICKS;
                task.Sleep(Math.Max((int)((intervalTicks - (DateTime.UtcNow.Ticks - startTimeStamp)) / 10_000), 0));

                if (task.cancellationToken.IsCancellationRequested) {
                    task.status = TaskWrapper.TaskStatus.Canceling;
                    task.Dispose();
                    task = null;
                    return;
                }
            }
        }
    }

    private static bool IcmpQuery(string host) {
        DateTime now = DateTime.UtcNow;
        short rtt = -1;

        using Ping ping = new Ping();
        try {
            PingReply reply = ping.Send(host, 1000); //1st try
            if (reply.Status == IPStatus.Success) {
                LastSeen.Seen(host);
                rtt = (short)reply.RoundtripTime;
            }
            else {
                reply = ping.Send(host, 1000); //2nd try
                if (reply.Status == IPStatus.Success) {
                    LastSeen.Seen(host);
                    rtt = (short)reply.RoundtripTime;
                }
            }
        }
        catch {
            rtt = -1;
        }

        string dir = Path.Join(Data.DIR_LIFELINE, "rtt", host);
        if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);

        try {
            Lock mutex = pingMutexes.GetOrAdd(host, new Lock());

            lock (mutex) {
                string path = Path.Join(dir, $"{now:yyyyMM}");
                using FileStream stream = new FileStream(path, FileMode.Append);
                using BinaryWriter writer = new BinaryWriter(stream, Encoding.UTF8, false);
                writer.Write(((DateTimeOffset)now).ToUnixTimeMilliseconds()); //8 bytes
                writer.Write(rtt); //2 bytes
            }

            return rtt >= 0;
        }
        catch (IOException ex) {
            Logger.Error(ex);
            return false;
        }
        catch {
            return rtt >= 0;
        }
    }

    [SupportedOSPlatform("windows")]
    private static void WmiQuery(string file, string host) {
        byte cpuIdle = 255, gpuUsage = 255, diskIo = 255;
        ulong memoryFree = 0, memoryTotal = 0;

        List<byte> diskCaption = new List<byte>();
        List<ulong> diskFree   = new List<ulong>();
        List<ulong> diskTotal  = new List<ulong>();

        ManagementScope scope;
        try {
            scope = Protocols.Wmi.Scope(host);
            if (scope is null) { return; }
        }
        catch {
            return;
        }

        try {
            using ManagementObjectSearcher searcher = new ManagementObjectSearcher(scope, new SelectQuery("SELECT PercentIdleTime FROM Win32_PerfFormattedData_PerfOS_Processor WHERE Name = '_Total'"));
            using ManagementObjectCollection os = searcher.Get();
            foreach (ManagementObject o in os.Cast<ManagementObject>()) {
                if (o is null) continue;
                ulong idle = (ulong)o.GetPropertyValue("PercentIdleTime");
                cpuIdle = (byte)idle;
                break;
            }
        }
        catch (Exception ex) when (ex.Message.Contains("invalid query", StringComparison.OrdinalIgnoreCase)) { }
        catch (Exception ex) {
            Logger.Debug(ex);
        }

        try {
            using ManagementObjectSearcher searcher = new ManagementObjectSearcher(scope, new SelectQuery("SELECT Name, UtilizationPercentage FROM Win32_PerfFormattedData_GPUPerformanceCounters_GPUEngine WHERE UtilizationPercentage != 0"));
            using ManagementObjectCollection engines = searcher.Get();
            gpuUsage = GpuUsage(engines.Cast<ManagementObject>()
                .Where(o => o is not null)
                .Select(o => (o.GetPropertyValue("Name")?.ToString(), Convert.ToUInt64(o.GetPropertyValue("UtilizationPercentage")))));
        }
        catch (ManagementException ex) when (ex.ErrorCode is ManagementStatus.InvalidClass or ManagementStatus.InvalidQuery) { }
        catch (Exception ex) {
            Logger.Debug(ex);
        }

        try {
            using ManagementObjectSearcher searcher = new ManagementObjectSearcher(scope, new SelectQuery("SELECT PercentIdleTime FROM Win32_PerfFormattedData_PerfDisk_PhysicalDisk WHERE Name = '_Total'"));
            using ManagementObjectCollection os = searcher.Get();
            foreach (ManagementObject o in os.Cast<ManagementObject>()) {
                if (o is null) continue;
                ulong idle = (ulong)o.GetPropertyValue("PercentIdleTime");
                diskIo = (byte)idle;
                break;
            }
        }
        catch (Exception ex) when (ex.Message.Contains("invalid query", StringComparison.OrdinalIgnoreCase)) { }
        catch (Exception ex) {
            Logger.Debug(ex);
        }

        try {
            using ManagementObjectSearcher searcher = new ManagementObjectSearcher(scope, new SelectQuery("Win32_OperatingSystem"));
            using ManagementObjectCollection os = searcher.Get();
            foreach (ManagementObject o in os.Cast<ManagementObject>()) {
                if (o is null) continue;
                memoryFree += (ulong)o.GetPropertyValue("FreePhysicalMemory");
                memoryTotal += (ulong)o.GetPropertyValue("TotalVisibleMemorySize");
            }
        }
        catch (Exception ex) {
            Logger.Debug(ex);
        }

        try {
            using ManagementObjectSearcher searcher = new ManagementObjectSearcher(scope, new SelectQuery("SELECT Caption, FreeSpace, Size FROM Win32_LogicalDisk WHERE DriveType = 3"));
            using ManagementObjectCollection logicalDisk = searcher.Get();
            foreach (ManagementObject o in logicalDisk.Cast<ManagementObject>()) {
                if (o is null) continue;

                string caption = o.GetPropertyValue("Caption")?.ToString();
                object free = o.GetPropertyValue("FreeSpace");
                object size = o.GetPropertyValue("Size");

                if (String.IsNullOrEmpty(caption)) continue;
                if (free is null || size is null) continue;
                if ((ulong)size == 0) continue;

                diskCaption.Add(Convert.ToByte(caption[0]));
                diskFree.Add((ulong)free);
                diskTotal.Add((ulong)size);
            }
        }
        catch (Exception ex) {
            Logger.Debug(ex);
        }

        DateTime now = DateTime.UtcNow;

        Lock mutex = wmiMutexes.GetOrAdd(host, new Lock());

        lock (mutex) {
            if (cpuIdle != 255) {
                string dirCpu = Path.Join(Data.DIR_LIFELINE, "cpu", file);
                if (!Directory.Exists(dirCpu)) { Directory.CreateDirectory(dirCpu); }

                try {
                    using FileStream stream = new FileStream(Path.Join(dirCpu, $"{now:yyyyMM}"), FileMode.Append);
                    using BinaryWriter writer = new BinaryWriter(stream, Encoding.UTF8, false);
                    writer.Write(((DateTimeOffset)now).ToUnixTimeMilliseconds()); //8 bytes
                    writer.Write((byte)(100 - cpuIdle)); //1 byte
                }
                catch (Exception ex) {
                    Logger.Debug(ex);
                }
            }

            if (gpuUsage != 255) {
                string dirGpu = Path.Join(Data.DIR_LIFELINE, "gpu", file);
                if (!Directory.Exists(dirGpu)) { Directory.CreateDirectory(dirGpu); }

                try {
                    using FileStream stream = new FileStream(Path.Join(dirGpu, $"{now:yyyyMM}"), FileMode.Append);
                    using BinaryWriter writer = new BinaryWriter(stream, Encoding.UTF8, false);
                    writer.Write(((DateTimeOffset)now).ToUnixTimeMilliseconds()); //8 bytes
                    writer.Write(gpuUsage); //1 byte
                }
                catch (Exception ex) {
                    Logger.Debug(ex);
                }
            }

            if (diskIo != 255) {
                string dirDiskIo = Path.Join(Data.DIR_LIFELINE, "diskio", file);
                if (!Directory.Exists(dirDiskIo)) { Directory.CreateDirectory(dirDiskIo); }

                try {
                    using FileStream stream = new FileStream(Path.Join(dirDiskIo, $"{now:yyyyMM}"), FileMode.Append);
                    using BinaryWriter writer = new BinaryWriter(stream, Encoding.UTF8, false);
                    writer.Write(((DateTimeOffset)now).ToUnixTimeMilliseconds()); //8 bytes
                    writer.Write((byte)(100 - diskIo)); //1 byte
                }
                catch (Exception ex) {
                    Logger.Debug(ex);
                }
            }

            if (memoryTotal > 0) {
                string dirMemory = Path.Join(Data.DIR_LIFELINE, "memory", file);
                if (!Directory.Exists(dirMemory)) { Directory.CreateDirectory(dirMemory); }

                try {
                    using FileStream stream = new FileStream(Path.Join(dirMemory, $"{now:yyyyMM}"), FileMode.Append);
                    using BinaryWriter writer = new BinaryWriter(stream, Encoding.UTF8, false);
                    writer.Write(((DateTimeOffset)now).ToUnixTimeMilliseconds()); //8 bytes
                    writer.Write(memoryTotal - memoryFree); //8 bytes
                    writer.Write(memoryTotal); //8 bytes
                }
                catch (Exception ex) {
                    Logger.Debug(ex);
                }
            }

            if (diskCaption.Count > 0) {
                string dirDisk = Path.Join(Data.DIR_LIFELINE, "disk", file);
                if (!Directory.Exists(dirDisk)) Directory.CreateDirectory(dirDisk);

                try {
                    using FileStream stream = new FileStream(Path.Join(dirDisk, $"{now:yyyyMM}"), FileMode.Append);
                    using BinaryWriter writer = new BinaryWriter(stream, Encoding.UTF8, false);
                    writer.Write(((DateTimeOffset)now).ToUnixTimeMilliseconds()); //8 bytes
                    writer.Write(diskCaption.Count); //4 bytes

                    for (int i = 0; i < diskCaption.Count; i++) {
                        writer.Write(diskCaption[i]); //1 bytes
                        writer.Write(diskTotal[i] - diskFree[i]); //8 bytes
                        writer.Write(diskTotal[i]); //8 bytes
                    }
                }
                catch (Exception ex) {
                    Logger.Debug(ex);
                }
            }
        }
    }

    //The GPU usage as Task Manager tells it: each engine's utilization adds up over the processes that use it, and the busiest engine of any adapter is the usage.
    //An engine instance is named pid_{process}_luid_{adapter}_phys_{n}_eng_{n}_engtype_{type}, the part from luid on names the engine.
    internal static byte GpuUsage(IEnumerable<(string name, ulong percent)> engines) {
        Dictionary<string, ulong> perEngine = new Dictionary<string, ulong>(StringComparer.OrdinalIgnoreCase);

        foreach ((string name, ulong percent) in engines) {
            if (String.IsNullOrEmpty(name)) continue;
            int luid = name.IndexOf("luid_", StringComparison.OrdinalIgnoreCase);
            string engine = luid >= 0 ? name[luid..] : name;
            perEngine[engine] = perEngine.GetValueOrDefault(engine) + percent;
        }

        ulong busiest = perEngine.Count > 0 ? perEngine.Values.Max() : 0;
        return (byte)Math.Min(busiest, 100);
    }

    private static void SnmpPrinterQuery(string file, string host, string _profile, SnmpProfiles.Profile[] snmpProfiles) {
        if (!IPAddress.TryParse(host, out IPAddress ipAddress)) {
            try {
                ipAddress = System.Net.Dns.GetHostEntry(host).AddressList[0];
            }
            catch (Exception ex) {
                Logger.Debug(ex);
            }
        }

        if (!SnmpProfiles.FromGuid(_profile, out SnmpProfiles.Profile profile, snmpProfiles)) {
            return;
        }

        /*
        Dictionary<string, string> colorantEntity = Protocols.Snmp.Polling.ParseResponse(Protocols.Snmp.Polling.SnmpQuery(ipAddress, profile, new string[]{ Protocols.Snmp.Oid.PRINTER_MARKER_COLORANT_ENTRY }, Protocols.Snmp.Polling.SnmpOperation.Walk));
        if (colorantEntity is null || colorantEntity.Count == 0) {
            return;
        }
        bool isColor = colorantEntity.Count > 1;
        */

        Dictionary<string, string> printCounters = Protocols.Snmp.Polling.ParseResponse(Protocols.Snmp.Polling.SnmpQuery(ipAddress, profile, Protocols.Snmp.Oid.LIFELINE_PRINTER_OID, Protocols.Snmp.Polling.SnmpOperation.Get));
        if (printCounters is null || printCounters.Count == 0) {
            return;
        }

        uint blackCounter = 0;
        if (printCounters.TryGetValue(Protocols.Snmp.Oid.PRINTER_MARKER_COUNTER_LIFE, out string blackCountString)) {
            _ = uint.TryParse(blackCountString, out blackCounter);
        }

        Lock mutex = snmpMutexes.GetOrAdd(ipAddress.ToString(), new Lock());

        lock (mutex) {
            string dirPrintCounter = Path.Join(Data.DIR_LIFELINE, "printcount", file);
            if (!Directory.Exists(dirPrintCounter)) {
                Directory.CreateDirectory(dirPrintCounter);
            }

            DateTime now = DateTime.UtcNow;

            try {
                if (blackCounter > 0) {
                    using FileStream stream = new FileStream(Path.Join(dirPrintCounter, $"{now:yyyyMM}"), FileMode.Append);
                    using BinaryWriter writer = new BinaryWriter(stream, Encoding.UTF8, false);
                    writer.Write(((DateTimeOffset)now).ToUnixTimeMilliseconds()); //8 bytes
                    writer.Write(blackCounter); //4 bytes
                    //writer.Write((uint)0); //4 bytes, color placeholder
                    //writer.Write((uint)0); //4 bytes, duplex placeholder
                }
            }
            catch (Exception ex) {
                Logger.Debug(ex);
            }
        }
    }

    private static void SnmpSwitchQuery(string file, string host, string _profile, SnmpProfiles.Profile[] snmpProfiles) {
        if (!IPAddress.TryParse(host, out IPAddress ipAddress)) {
            try {
                ipAddress = System.Net.Dns.GetHostEntry(host).AddressList[0];
            }
            catch (Exception ex) {
                Logger.Debug(ex);
            }
        }

        if (!SnmpProfiles.FromGuid(_profile, out SnmpProfiles.Profile profile, snmpProfiles)) {
            return;
        }

        Lock mutex = snmpMutexes.GetOrAdd(ipAddress.ToString(), new Lock());

        Dictionary<string, string> switchCounters = Protocols.Snmp.Polling.ParseResponse(Protocols.Snmp.Polling.SnmpQuery(ipAddress, profile, Protocols.Snmp.Oid.LIFELINE_SWITCH_OID, Protocols.Snmp.Polling.SnmpOperation.Walk));

        DateTime now = DateTime.UtcNow;

        lock (mutex) {
            if (switchCounters is not null && switchCounters.Count > 0) {
                string dirSwitchCounter = Path.Join(Data.DIR_LIFELINE, "switchcount", file);
                if (!Directory.Exists(dirSwitchCounter)) {
                    Directory.CreateDirectory(dirSwitchCounter);
                }

                Dictionary<int, int> typeMap = new Dictionary<int, int>();
                foreach (KeyValuePair<string, string> pair in switchCounters) {
                    if (!int.TryParse(pair.Key.Split('.')[^1], out int index)) continue;

                    if (pair.Key.StartsWith(Protocols.Snmp.Oid.IF_TYPE)) {
                        int type = int.TryParse(pair.Value, out int v) ? v : -1;
                        typeMap.Add(index, type);
                    }
                }

                long traffic = 0, errors = 0;
                foreach (KeyValuePair<string, string> pair in switchCounters) {
                    if (!int.TryParse(pair.Key.Split('.')[^1], out int index)) continue;
                    if (!typeMap.TryGetValue(index, out int type) || type != 6) continue; //skip non-physical interfaces

                    if (pair.Key.StartsWith(Protocols.Snmp.Oid.IF_HC_IN_OCTETS)) {
                        traffic += long.TryParse(pair.Value, out long v) ? v : 0;
                    }
                    else if (pair.Key.StartsWith(Protocols.Snmp.Oid.IF_HC_OUT_OCTETS)) {
                        traffic += long.TryParse(pair.Value, out long v) ? v : 0;
                    }
                    else if (pair.Key.StartsWith(Protocols.Snmp.Oid.IF_IN_ERROR)) {
                        errors += int.TryParse(pair.Value, out int v) ? v : 0;
                    }
                    else if (pair.Key.StartsWith(Protocols.Snmp.Oid.IF_OUT_ERROR)) {
                        errors += int.TryParse(pair.Value, out int v) ? v : 0;
                    }
                }

                try {
                    using FileStream stream = new FileStream(Path.Join(dirSwitchCounter, $"{now:yyyyMM}"), FileMode.Append);
                    using BinaryWriter writer = new BinaryWriter(stream, Encoding.UTF8, false);
                    writer.Write(((DateTimeOffset)now).ToUnixTimeMilliseconds()); //8 bytes
                    writer.Write(traffic); //8 bytes
                    writer.Write(errors); //8 bytes
                }
                catch (Exception ex) {
                    Logger.Debug(ex);
                }
            }


            Dictionary<string, string> stpCounters = Protocols.Snmp.Polling.ParseResponse(Protocols.Snmp.Polling.SnmpQuery(ipAddress, profile, [Protocols.Snmp.Oid.DOT_1D_STP_TOPOLOGY_CHANGES], Protocols.Snmp.Polling.SnmpOperation.Get));

            if (stpCounters is not null && stpCounters.TryGetValue(Protocols.Snmp.Oid.DOT_1D_STP_TOPOLOGY_CHANGES, out string stpChanges)) {
                int stpChangeCount = int.TryParse(stpChanges, out int v) ? v : 0;

                string dirSwitchStpChanges = Path.Join(Data.DIR_LIFELINE, "switchstpchanges", file);
                bool dirExists = Directory.Exists(dirSwitchStpChanges);

                if (stpChangeCount == 0 && !dirExists) {
                    return;
                }

                if (!dirExists) {
                    Directory.CreateDirectory(dirSwitchStpChanges);
                }

                try {
                    using FileStream stream = new FileStream(Path.Join(dirSwitchStpChanges, $"{now:yyyyMM}"), FileMode.Append);
                    using BinaryWriter writer = new BinaryWriter(stream, Encoding.UTF8, false);
                    writer.Write(((DateTimeOffset)now).ToUnixTimeMilliseconds()); //8 bytes
                    writer.Write(stpChangeCount); //4 bytes
                }
                catch (Exception ex) {
                    Logger.Debug(ex);
                }
            }
        }

    }

    public static byte[] ViewFile(HttpListenerContext ctx, string type) {
        Dictionary<string, string> parameters = Listener.ParseQuery(ctx);

        if (parameters is null) { return null; }

        parameters.TryGetValue("file", out string file);
        if (String.IsNullOrEmpty(file)) { return null; }

        parameters.TryGetValue("date", out string date);

        return ViewFile(file, date, type);
    }
    public static byte[] ViewFile(string file, string date, string type) {
        if (String.IsNullOrEmpty(date)) {
            DateTime now = DateTime.Now;
            date = now.ToString("yyyyMM");
        }

        //both end up in the path
        if (!IsValidName(file) || !IsMonth(date)) return null;

        try {
            return File.ReadAllBytes(Path.Join(Data.DIR_LIFELINE, type, file, date));
        }
        catch {
            return null;
        }
    }

    public static byte[] ViewPing(HttpListenerContext ctx) {
        Dictionary<string, string> parameters = Listener.ParseQuery(ctx);

        if (parameters is null) { return null; }

        parameters.TryGetValue("host", out string host);
        parameters.TryGetValue("date", out string date);

        if (String.IsNullOrEmpty(host)) { return null; }

        return ViewPing(host, date);
    }
    public static byte[] ViewPing(string host, string date) {
        if (String.IsNullOrEmpty(date)) {
            DateTime now = DateTime.Now;
            date = now.ToString("yyyyMM");
        }

        //both end up in the path
        if (!IsValidName(host) || !IsMonth(date)) return null;

        try {
            return File.ReadAllBytes(Path.Join(Data.DIR_LIFELINE, "rtt", host, date));
        }
        catch {
            return null;
        }
    }

    private static readonly string[] FILE_TYPES = ["cpu", "memory", "gpu", "disk", "diskio", "printcount", "switchcount", "switchstpchanges"];

    //the months that hold data, per type, for a device file and its ping host
    public static byte[] ListMonths(HttpListenerContext ctx) {
        Dictionary<string, string> parameters = Listener.ParseQuery(ctx);
        if (parameters is null) return Data.CODE_INVALID_ARGUMENT.Array;

        parameters.TryGetValue("file", out string file);
        parameters.TryGetValue("host", out string host);

        using MemoryStream ms = new MemoryStream();
        using (Utf8JsonWriter writer = new Utf8JsonWriter(ms)) {
            writer.WriteStartObject();

            if (IsValidName(host)) {
                WriteMonths(writer, "rtt", host);
            }

            if (IsValidName(file)) {
                for (int i = 0; i < FILE_TYPES.Length; i++) {
                    WriteMonths(writer, FILE_TYPES[i], file);
                }
            }

            writer.WriteEndObject();
        }

        return ms.ToArray();
    }

    //device files and ping hosts that hold lifeline data
    public static byte[] ListDevices() {
        HashSet<string> files = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < FILE_TYPES.Length; i++) {
            CollectNames(FILE_TYPES[i], files);
        }

        HashSet<string> hosts = new HashSet<string>(StringComparer.Ordinal);
        CollectNames("rtt", hosts);

        using MemoryStream ms = new MemoryStream();
        using (Utf8JsonWriter writer = new Utf8JsonWriter(ms)) {
            writer.WriteStartObject();

            writer.WriteStartArray("files");
            foreach (string file in files.Order(StringComparer.Ordinal)) writer.WriteStringValue(file);
            writer.WriteEndArray();

            writer.WriteStartArray("hosts");
            foreach (string host in hosts.Order(StringComparer.Ordinal)) writer.WriteStringValue(host);
            writer.WriteEndArray();

            writer.WriteEndObject();
        }

        return ms.ToArray();
    }

    private static void CollectNames(string type, HashSet<string> names) {
        try {
            DirectoryInfo root = new DirectoryInfo(Path.Join(Data.DIR_LIFELINE, type));
            if (!root.Exists) return;

            foreach (DirectoryInfo dir in root.EnumerateDirectories()) {
                if (names.Contains(dir.Name)) continue;
                if (dir.EnumerateFiles().Any(o => o.Length > 0 && IsMonth(o.Name))) {
                    names.Add(dir.Name);
                }
            }
        }
        catch (Exception ex) {
            Logger.Error(ex);
        }
    }

    private static void WriteMonths(Utf8JsonWriter writer, string type, string name) {
        writer.WriteStartArray(type);

        try {
            DirectoryInfo dir = new DirectoryInfo(Path.Join(Data.DIR_LIFELINE, type, name));
            if (dir.Exists) {
                string[] months = dir.GetFiles()
                    .Where(o => o.Length > 0 && IsMonth(o.Name))
                    .Select(o => o.Name)
                    .Order(StringComparer.Ordinal)
                    .ToArray();

                for (int i = 0; i < months.Length; i++) writer.WriteStringValue(months[i]);
            }
        }
        catch (Exception ex) {
            Logger.Error(ex);
        }

        writer.WriteEndArray();
    }

    private static bool IsValidName(string name) {
        return !String.IsNullOrEmpty(name)
            && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0
            && name != "." && name != "..";
    }

    private static bool IsMonth(string value) {
        return value is not null && value.Length == 6 && value.All(char.IsAsciiDigit);
    }

    internal static int DeleteOlderThan(int days) {
        days = Math.Max(days, DataRetention.MIN_DAYS);
        int deletedCount = 0;

        try {
            DirectoryInfo root = new DirectoryInfo(Data.DIR_LIFELINE);
            if (!root.Exists) return 0;

            DateTime cutoff = DateTime.UtcNow.AddDays(-days);
            DateTime cutoffMonth = new DateTime(cutoff.Year, cutoff.Month, 1, 0, 0, 0, DateTimeKind.Utc);

            foreach (DirectoryInfo typeDir in root.GetDirectories()) {
                foreach (DirectoryInfo deviceDir in typeDir.GetDirectories()) {
                    foreach (FileInfo file in deviceDir.GetFiles()) {
                        if (!DateTime.TryParseExact(file.Name, "yyyyMM", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out DateTime fileMonth)) {
                            continue;
                        }

                        if (fileMonth >= cutoffMonth) continue;

                        try {
                            file.Delete();
                            deletedCount++;
                        }
                        catch (Exception ex) {
                            Logger.Error(ex);
                        }
                    }
                }
            }
        }
        catch (Exception ex) {
            Logger.Error(ex);
        }

        return deletedCount;
    }

    //The records of a type, of a device file or for rtt a host, from a time on: the months they span, oldest first.
    //A month's records may start before from, the reader skips them.
    internal static byte[] LoadSince(string type, string name, DateTime from) {
        if (!IsValidName(name)) return [];

        using MemoryStream records = new MemoryStream();
        for (DateTime month = new DateTime(from.Year, from.Month, 1); month <= DateTime.UtcNow; month = month.AddMonths(1)) {
            try {
                byte[] bytes = File.ReadAllBytes(Path.Join(Data.DIR_LIFELINE, type, name, month.ToString("yyyyMM")));
                records.Write(bytes);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return records.ToArray();
    }

    public static byte[] LoadFile(string file, int upToDays, string type) {
        DateTime now = DateTime.UtcNow;
        string date = now.ToString("yyyyMM");

        byte[] latest;
        try {
            latest = File.ReadAllBytes(Path.Join(Data.DIR_LIFELINE, type, file, date));
        }
        catch {
            latest = null;
        }

        long firstDateInstant = 0;

        if (latest is not null && latest.Length >= 8) {
            byte[] dateBuffer = new byte[8];
            Array.Copy(latest, 0, dateBuffer, 0, 8);
            long unixMilliseconds = BitConverter.ToInt64(dateBuffer, 0);
            firstDateInstant = DateTimeOffset.FromUnixTimeMilliseconds(unixMilliseconds).Ticks;
        }

        long thresholdTime = DateTime.UtcNow.AddDays(-upToDays).Ticks;

        if (firstDateInstant > thresholdTime) {
            DateTime lastMonth = now.AddMonths(-1);
            string previousMonthDate = lastMonth.ToString("yyyyMM");

            byte[] old;
            try {
                old = File.ReadAllBytes(Path.Join(Data.DIR_LIFELINE, type, file, previousMonthDate));
            }
            catch {
                old = null;
            }

            if (latest is null) {
                return old;
            }
            else if (old is not null) {
                return old.Concat(latest).ToArray();
            }
        }

        return latest;
    }
}