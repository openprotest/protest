using System.Collections.Concurrent;
using System.Collections.Generic;
using System.DirectoryServices;
using System.Net;
using System.Net.WebSockets;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Protest.Http;
using Protest.Protocols;
using Protest.Tools;

namespace Protest.Tasks;

internal static class Issues {
    public const long UNIX_BASE_TICKS = 62135596800000;

    private const int    MIN_LIFELINE_ENTRIES              = 10;
    private const double WEAK_PASSWORD_ENTROPY_THRESHOLD   = 36.0;
    private const double RTT_STANDARD_DEVIATION_MULTIPLIER = 20.0;

    private const int CPU_UTILIZATION_THRESHOLD = 60;
    private const int GPU_UTILIZATION_THRESHOLD = 80; //rendering, video and CAD keep a workstation's GPU busy, so the bar is higher and the issue a warning
    private const int MEMORY_USAGE_THRESHOLD    = 80;
    private const int DISK_SPACE_THRESHOLD      = 85;
    private const int DISK_IO_THRESHOLD         = 60;

    public enum SeverityLevel : byte {
        info     = 1,
        warning  = 2,
        error    = 3,
        critical = 4
    }

    public struct Issue {
        public SeverityLevel severity;
        public string message;
        public string name;
        public string identifier;
        public string category;
        public string source;
        public string file;
        public bool   isUser;

        public readonly long timestamp;
        public Issue() {
            timestamp = DateTime.UtcNow.Ticks;
        }
    }

    public static TaskWrapper task;
    private static ConcurrentBag<Issue> issues;

    public static byte[] ToLiveStatsJsonBytes(this Issue issue) => JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, string> {
        { issue.severity.ToString(), issue.message },
        { "source", issue.source },
    });

    //The issues of the latest scan, so far while it runs, or null when none ran since the server started.
    internal static Issue[] Latest(out bool scanning) {
        scanning = task is not null;
        return issues?.ToArray();
    }

    public static byte[] Start(string origin) {
        if (task is not null) return Data.CODE_OTHER_TASK_IN_PROGRESS.Array;

        issues = new ConcurrentBag<Issue>();

        Thread thread = new Thread(() => Scan());

        task = new TaskWrapper("Issues") {
            thread         = thread,
            author         = origin,
            TotalSteps     = 0,
            CompletedSteps = 0
        };

        task.thread.Priority = ThreadPriority.BelowNormal;
        task.thread.Start();

        KeepAlive.Broadcast("{\"action\":\"issues\",\"scan\":\"started\"}", "/issues/start");

        Logger.Action(origin, "Issues", "Issues scan started");

        return "{\"status\":\"started\"}"u8.ToArray();
    }

    public static byte[] Stop(string origin) {
        if (task is null) return "{\"error\":\"Scanning task is not running\"}"u8.ToArray();
        task.RequestCancel(origin);

        Logger.Action(origin, "Issues", $"Issues scan stopped");

        return "{\"status\":\"stopped\"}"u8.ToArray();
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

        long lastTimestamp = -1;

        await Task.Delay(200);

        try {
            while (ws.State == WebSocketState.Open) {
                if (!Auth.IsAuthenticatedAndAuthorized(ctx, "/ws/issues")) {
                    ctx.Response.Close();
                    return;
                }

                List<Issue> filtered = issues?.Where(o => o.timestamp > lastTimestamp).ToList();

                if (filtered is null) {
                    break;
                }

                if (filtered.Count > 0) {
                    byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(filtered.Select(o => new {
                        timestamp  = o.timestamp / 10000 - UNIX_BASE_TICKS,
                        severity   = o.severity,
                        issue      = o.message,
                        name       = o.name,
                        identifier = o.identifier,
                        category   = o.category,
                        source     = o.source,
                        file       = o.file,
                        isUser     = o.isUser,
                    }));

                    await WebSocketHelper.WsWriteText(ws, bytes);

                    lastTimestamp = filtered.Max(o => o.timestamp);
                }

                if (task is null) {
                    break;
                }

                await Task.Delay(5_000);
            }
        }
        catch (Exception ex) {
            Logger.Debug(ex);
        }
        finally {
            if (ws.State == WebSocketState.Open) {
                try {
                    await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
                }
                catch (Exception ex) {
                    Logger.Debug(ex);
                }
            }
        }
    }

    private static void Scan() {
        task?.status = TaskWrapper.TaskStatus.Running;

        try {
            ScanUsers();
            ScanDevices();
        }
        catch (OperationCanceledException) { }
        finally {
            task?.Dispose();
            task = null;
        }
    }

    private static void ScanUsers() {
        foreach (KeyValuePair<string, Database.Entry> user in DatabaseInstances.users.dictionary) {
            if (task?.cancellationToken.IsCancellationRequested == true) break;
            ScanUser(user.Value);
        }
    }

    public static void ScanUser(Database.Entry user) {
        user.attributes.TryGetValue("type", out Database.Attribute typeAttribute);
        user.attributes.TryGetValue("username", out Database.Attribute usernameAttribute);

        if (CheckPasswordStrength(user, true, out Issue? issue) && issue.HasValue) {
            issues.Add(issue.Value);
        }

        if (OperatingSystem.IsWindows()
            && typeAttribute?.value.ToLower() == "domain user"
            && usernameAttribute is not null
            && !String.IsNullOrEmpty(usernameAttribute.value)) {
            CheckDomainUser(user, out Issue[] domainIssue, SeverityLevel.warning);
            if (domainIssue is not null) {
                for (int i = 0; i < domainIssue.Length; i++) {
                    issues.Add(domainIssue[i]);
                }
            }
        }
    }

    private static void ScanDevices() {
        CheckIpAddresses(out Dictionary<string, Database.Entry> ipAddresses);
        CheckMacAddresses();

        foreach (KeyValuePair<string, Database.Entry> host in ipAddresses) {
            if (CheckRtt(host.Value, host.Key, out Issue? issue) && issue.HasValue) {
                issues.Add(issue.Value);
            }
        }

        ipAddresses.Clear();

        if (task is null) return;

        Parallel.ForEach(
            DatabaseInstances.devices.dictionary.Values,
            new ParallelOptions { MaxDegreeOfParallelism = 32, CancellationToken = task.cancellationToken },
            device => ScanDevice(device)
        );
    }

    public static void ScanDevice(Database.Entry device) {
        device.attributes.TryGetValue("type", out Database.Attribute typeAttribute);
        device.attributes.TryGetValue("operating system", out Database.Attribute osAttribute);

        if (CheckPasswordStrength(device, false, out Issue? issue) && issue.HasValue) {
            issues.Add(issue.Value);
        }

        if (osAttribute?.value.Contains("windows", StringComparison.OrdinalIgnoreCase) == true) {
            string ipString = device.attributes.TryGetValue("ip", out Database.Attribute ip) && !String.IsNullOrEmpty(ip?.value)
                ? ip.value.Split(';').ToArray()[0].Trim()
                : String.Empty;

            if (CheckCpuLifeline(device, ipString, out Issue? cpuIssue) && cpuIssue.HasValue) {
                issues.Add(cpuIssue.Value);
            }

            if (CheckGpuLifeline(device, ipString, out Issue? gpuIssue) && gpuIssue.HasValue) {
                issues.Add(gpuIssue.Value);
            }

            if (CheckMemoryLifeline(device, ipString, out Issue? memoryIssue) && memoryIssue.HasValue) {
                issues.Add(memoryIssue.Value);
            }

            if (CheckDiskSpaceLifeline(device, ipString, out Issue[] diskIssues) && diskIssues is not null) {
                for (int i = 0; i < diskIssues.Length; i++) {
                    issues.Add(diskIssues[i]);
                }
            }

            if (CheckDiskIOLifeline(device, ipString, out Issue? diskIoIssue) && diskIoIssue.HasValue) {
                issues.Add(diskIoIssue.Value);
            }

            if (CheckNicSpeed(device, ipString, out Issue? nicSpeedIssue) && nicSpeedIssue.HasValue) {
                issues.Add(nicSpeedIssue.Value);
            }

            if (OperatingSystem.IsWindows()) {
                if (WindowsLifecycle.CheckEntry(device, ipString, out Issue? lifecycleIssue) && lifecycleIssue.HasValue) {
                    issues.Add(lifecycleIssue.Value);
                }

                if (WindowsUpdate.CheckEntry(device, ipString, out Issue? updateIssue) && updateIssue.HasValue) {
                    issues.Add(updateIssue.Value);
                }
            }

        }
        else if (Data.PRINTER_TYPES.Contains(typeAttribute?.value, StringComparer.OrdinalIgnoreCase)) {
            if (CheckPrinterComponent(device, out Issue[] printerIssues) && printerIssues is not null) {
                for (int i = 0; i < printerIssues.Length; i++) {
                    issues.Add(printerIssues[i]);
                }
            }
        }
        else if (Data.SWITCH_TYPES.Contains(typeAttribute?.value, StringComparer.OrdinalIgnoreCase)) {
            //TODO:
        }
    }

    public static void CheckIpAddresses(out Dictionary<string, Database.Entry> ipAddresses) {
        ipAddresses = new Dictionary<string, Database.Entry>();
        foreach (KeyValuePair<string, Database.Entry> device in DatabaseInstances.devices.dictionary) {
            if (device.Value.attributes.TryGetValue("ip", out Database.Attribute ipAttribute)) {
                device.Value.attributes.TryGetValue("name", out Database.Attribute nameAttribute);

                string[] ips = ipAttribute.value.Split(',').Select(o => o.Trim()).ToArray();
                for (int i = 0; i < ips.Length; i++) {
                    if (String.IsNullOrEmpty(ips[i])) { continue; }
                    if (ips[i].Contains("dhcp", StringComparison.OrdinalIgnoreCase)) { continue; }

                    if (ipAddresses.ContainsKey(ips[i])) {
                        issues.Add(new Issue {
                            severity   = SeverityLevel.info,
                            message    = "IP address is duplicated in various records",
                            name       = nameAttribute?.value ?? String.Empty,
                            identifier = ips[i],
                            category   = "Database",
                            source     = "Record",
                            file       = device.Value.filename,
                            isUser     = false,
                        });

                        continue;
                    }

                    ipAddresses.Add(ips[i], device.Value);
                }
            }
        }
    }

    public static void CheckMacAddresses() {
        Dictionary<string, Database.Entry> macAddresses = new Dictionary<string, Database.Entry>();

        foreach (KeyValuePair<string, Database.Entry> device in DatabaseInstances.devices.dictionary) {
            if (device.Value.attributes.TryGetValue("mac address", out Database.Attribute macAttribute)) {
                device.Value.attributes.TryGetValue("name", out Database.Attribute nameAttribute);

                string[] macs = macAttribute.value.Split(',').Select(o => o.Trim()).ToArray();
                for (int i = 0; i < macs.Length; i++) {
                    if (String.IsNullOrEmpty(macs[i])) { continue; }

                    macs[i] = macs[i].Replace(":", "").Replace("-", "").ToUpper();

                    if (String.IsNullOrEmpty(macs[i])) { continue; }

                    if (macAddresses.ContainsKey(macs[i])) {
                        issues.Add(new Issue {
                            severity   = SeverityLevel.info,
                            message    = "MAC address is duplicated in various records",
                            name       = nameAttribute?.value ?? String.Empty,
                            identifier = macs[i].Length == 12 ? Regex.Replace(macs[i], @"(\w{2})(?=\w)", "$1:") : macs[i],
                            category   = "Database",
                            source     = "Record",
                            file       = device.Value.filename,
                            isUser     = false,
                        });

                        continue;
                    }

                    macAddresses.Add(macs[i], device.Value);
                }
            }
        }
    }

    public static bool CheckRtt(Database.Entry device, string host, out Issue? deviceIssue) {
        byte[] lifeline = Lifeline.LoadFile(host, 7, "rtt");

        if (lifeline is null || lifeline.Length < 10 * MIN_LIFELINE_ENTRIES) {
            deviceIssue = null;
            return false;
        }

        List<int> rttValues = new List<int>(lifeline.Length / 10);

        long lastTimestamp = 0;
        int lastRtt = 0;

        long targetDate = DateTimeOffset.UtcNow.AddDays(-7).ToUnixTimeMilliseconds();

        for (int i = 0; i < lifeline.Length - 9; i += 10) {
            long timestamp = BitConverter.ToInt64(lifeline, i);

            if (timestamp < targetDate) { continue; }

            int rtt = (lifeline[i + 9] << 8) | lifeline[i + 8];

            bool isMinorVariation = i > 0 && Math.Abs(lastRtt - rtt) < 2 && timestamp - lastTimestamp < 300_000;
            if (isMinorVariation) { continue; }

            lastTimestamp = timestamp;
            lastRtt = rtt;

            if (rtt >= 32768) { continue; } //negative number

            rttValues.Add(rtt);
        }

        if (rttValues.Count < MIN_LIFELINE_ENTRIES) {
            deviceIssue = null;
            return false;
        }

        double mean = rttValues.Average();
        double variance = rttValues.Average(v => Math.Pow(v - mean, 2));
        double standardDeviation = Math.Sqrt(variance);

        int spike = 0;
        bool hasSpike = rttValues.Any(rtt => {
            double abs = Math.Abs(rtt - mean);
            if (abs <= 1) return false;
            if (abs <= standardDeviation * RTT_STANDARD_DEVIATION_MULTIPLIER) return false;
            spike = rtt;
            return true;
        });

        if (hasSpike) {
            device.attributes.TryGetValue("name", out Database.Attribute nameAttribute);

            deviceIssue = new Issue() {
                severity   = SeverityLevel.info,
                message    = $"RTT spike detected at {spike}ms",
                name       = nameAttribute?.value ?? String.Empty,
                identifier = host,
                category   = "Network",
                source     = "ICMP",
                file       = device.filename,
                isUser     = false,
            };
            return true;
        }

        deviceIssue = null;
        return false;
    }

    //The mean of a percent record, [time][percent, 1 byte], over the last 3 days. A sample that barely moved within 5 minutes of the one before is left out.
    private static bool LifelinePercentMean(string file, string type, out double mean) {
        mean = 0;
        byte[] lifeline = Lifeline.LoadFile(file, 3, type);

        if (lifeline is null || lifeline.Length < 9 * MIN_LIFELINE_ENTRIES) {
            return false;
        }

        long sum = 0;
        int count = 0;

        long lastTimestamp = 0;
        int lastValue = 0;

        long targetDate = DateTimeOffset.UtcNow.AddDays(-3).ToUnixTimeMilliseconds();

        for (int i = 0; i < lifeline.Length - 8; i += 9) {
            long timestamp = BitConverter.ToInt64(lifeline, i);

            if (timestamp < targetDate) { continue; }

            byte value = lifeline[i + 8];

            bool isMinorVariation = i > 0 && Math.Abs(lastValue - value) < 2 && timestamp - lastTimestamp < 300_000;
            if (isMinorVariation) { continue; }

            lastTimestamp = timestamp;
            lastValue = value;

            sum += value;
            count++;
        }

        if (count < MIN_LIFELINE_ENTRIES) {
            return false;
        }

        mean = (double)sum / count;
        return true;
    }

    public static bool CheckCpuLifeline(Database.Entry device, string host, out Issue? cpuIssue) {
        if (LifelinePercentMean(device.filename, "cpu", out double mean) && mean >= CPU_UTILIZATION_THRESHOLD) {
            device.attributes.TryGetValue("name", out Database.Attribute nameAttribute);

            cpuIssue = new Issue {
                severity   = SeverityLevel.error,
                message    = $"CPU utilization averaged {mean:F1}% over the last 3 days",
                name       = nameAttribute?.value ?? String.Empty,
                identifier = host,
                category   = "CPU utilization",
                source     = "Lifeline",
                file       = device.filename,
                isUser     = false,
            };
            return true;
        }

        cpuIssue = null;
        return false;
    }

    public static bool CheckGpuLifeline(Database.Entry device, string host, out Issue? gpuIssue) {
        if (LifelinePercentMean(device.filename, "gpu", out double mean) && mean >= GPU_UTILIZATION_THRESHOLD) {
            device.attributes.TryGetValue("name", out Database.Attribute nameAttribute);

            gpuIssue = new Issue {
                severity   = SeverityLevel.warning,
                message    = $"GPU utilization averaged {mean:F1}% over the last 3 days",
                name       = nameAttribute?.value ?? String.Empty,
                identifier = host,
                category   = "GPU utilization",
                source     = "Lifeline",
                file       = device.filename,
                isUser     = false,
            };
            return true;
        }

        gpuIssue = null;
        return false;
    }

    public static bool CheckMemoryLifeline(Database.Entry device, string host, out Issue? memoryIssue) {
        byte[] lifeline = Lifeline.LoadFile(device.filename, 3, "memory");

        if (lifeline is null || lifeline.Length < 24 * MIN_LIFELINE_ENTRIES) {
            memoryIssue = null;
            return false;
        }

        long sum = 0;
        int count = 0;

        long lastTimestamp = 0;
        int lastValue = 0;

        long targetDate = DateTimeOffset.UtcNow.AddDays(-3).ToUnixTimeMilliseconds();

        for (int i = 0; i < lifeline.Length - 23; i += 24) {
            long timestamp = BitConverter.ToInt64(lifeline, i);
            if (timestamp < targetDate) continue;

            ulong used = BitConverter.ToUInt64(lifeline, i + 8);
            ulong total = BitConverter.ToUInt64(lifeline, i + 16);

            if (total == 0) continue;

            int value = (int)(100 * used / total);

            bool isMinorVariation = i > 0 && Math.Abs(lastValue - value) < 2 && timestamp - lastTimestamp < 300_000;
            if (isMinorVariation) continue;

            lastTimestamp = timestamp;
            lastValue = value;

            sum += value;
            count++;
        }

        if (count < MIN_LIFELINE_ENTRIES) {
            memoryIssue = null;
            return false;
        }

        double mean = (double)sum / count;

        if (mean >= MEMORY_USAGE_THRESHOLD) {
            device.attributes.TryGetValue("name", out Database.Attribute nameAttribute);

            memoryIssue = new Issue {
                severity   = SeverityLevel.error,
                message    = $"Memory usage averaged {mean:F1}% over the last 3 days",
                name       = nameAttribute?.value ?? String.Empty,
                identifier = host,
                category   = "Memory usage",
                source     = "Lifeline",
                file       = device.filename,
                isUser     = false,
            };
            return true;
        }

        memoryIssue = null;
        return false;
    }

    public static bool CheckDiskSpaceLifeline(Database.Entry device, string host, out Issue[] diskIssues) {
        byte[] lifeline = Lifeline.ViewFile(device.filename, DateTime.UtcNow.ToString("yyyyMM"), "disk");

        if (lifeline is null || lifeline.Length <= 12 + 17 * MIN_LIFELINE_ENTRIES) {
            DateTime lastMonth = DateTime.UtcNow.AddMonths(-1);
            lifeline = Lifeline.ViewFile(device.filename, lastMonth.ToString("yyyyMM"), "disk");

            if (lifeline is null || lifeline.Length <= 12 + 17 * MIN_LIFELINE_ENTRIES) {
                diskIssues = null;
                return false;
            }
        }

        Dictionary<string, List<(long timestamp, double percentUsed)>> diskData = new Dictionary<string, List<(long, double)>>();

        int index = 0;
        while (index < lifeline.Length) {
            long timestamp = BitConverter.ToInt64(lifeline, index);
            int count = BitConverter.ToInt32(lifeline, index + 8);

            index += 12;

            for (int i = 0; i < count; i++) {
                char caption = (char)lifeline[index + i*17];
                ulong used = BitConverter.ToUInt64(lifeline, index + i*17 + 1);
                ulong total = BitConverter.ToUInt64(lifeline,  index + i*17 + 9);
                if (total == 0) continue;

                double percentUsed = (double)used / total * 100;

                string diskKey = caption.ToString();
                if (!diskData.ContainsKey(diskKey)) {
                    diskData[diskKey] = new List<(long timestamp, double percentUsed)>();
                }
                diskData[diskKey].Add((timestamp, percentUsed));
            }

            index += 17 * count;
        }

        List<Issue> issuesList = new List<Issue>();

        foreach (KeyValuePair<string, List<(long timestamp, double percentUsed)>> diskEntry in diskData) {
            List<(long timestamp, double percentUsed)> usageData = diskEntry.Value;

            if (usageData.Count == 0) { continue; }
            if (CheckDiskSpace(device.filename, host, 100 - usageData[^1].percentUsed, diskEntry.Key, out Issue? diskIssue) && diskIssue.HasValue) {
                issuesList.Add(diskIssue.Value);
                continue;
            }

            if (usageData.Count < MIN_LIFELINE_ENTRIES) { continue; }

            long firstTimestamp = usageData[0].timestamp;
            List<(double timestamp, double percentUsed)> normalizedData = usageData.Select(data => (
                timestamp: (double)(data.timestamp - firstTimestamp),
                percentUsed: data.percentUsed
            )).ToList();

            //linear regression to find the trend line
            double n     = normalizedData.Count;
            double sumX  = normalizedData.Sum(data => data.timestamp);
            double sumY  = normalizedData.Sum(data => data.percentUsed);
            double sumXY = normalizedData.Sum(data => data.timestamp * data.percentUsed);
            double sumX2 = normalizedData.Sum(data => data.timestamp * data.timestamp);

            double slope = (n * sumXY - sumX * sumY) / (n * sumX2 - sumX * sumX);
            double intercept = (sumY - slope * sumX) / n;

            //check if slope is close to 0
            if (Math.Abs(slope) < 1e-9) continue;

            double currentTime = (double)(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - firstTimestamp);
            double predictedTime = (DISK_SPACE_THRESHOLD - intercept) / slope;

            if (predictedTime > currentTime) {
                long predictedDateLong = (long)(predictedTime + firstTimestamp);
                if (predictedDateLong < 0 || predictedDateLong > 253402300799999) continue;

                DateTime predictedDate = DateTimeOffset.FromUnixTimeMilliseconds(predictedDateLong).DateTime;

                if (predictedDate > DateTime.UtcNow.Date.AddYears(1)) continue;

                device.attributes.TryGetValue("name", out Database.Attribute nameAttribute);

                issuesList.Add(new Issue {
                    severity   = SeverityLevel.info,
                    message    = $"Disk {diskEntry.Key}: free space is predicted to drop below {100 - DISK_SPACE_THRESHOLD}% on {predictedDate.ToString(Data.DATE_FORMAT_LONG)}",
                    name       = nameAttribute?.value ?? String.Empty,
                    identifier = host,
                    category   = "Disk space",
                    source     = "Lifeline",
                    file       = device.filename,
                    isUser     = false,
                });
            }
        }

        if (issuesList.Count > 0) {
            diskIssues = issuesList.ToArray();
            return true;
        }

        diskIssues = null;
        return false;
    }

    public static bool CheckDiskIOLifeline(Database.Entry device, string host, out Issue? diskIssue) {
        byte[] lifeline = Lifeline.LoadFile(device.filename, 3, "diskio");

        if (lifeline is null || lifeline.Length < 9 * MIN_LIFELINE_ENTRIES) {
            diskIssue = null;
            return false;
        }

        Dictionary<DateOnly, (long sum, int count)> dailyStats = new Dictionary<DateOnly, (long sum , int count)>();

        long lastTimestamp = 0;
        int lastValue = 0;

        for (int i = 0; i < lifeline.Length - 8; i += 9) {
            long timestamp = BitConverter.ToInt64(lifeline, i);

            byte value = lifeline[i + 8];

            bool isMinorVariation = i > 0 && Math.Abs(lastValue - value) < 2 && timestamp - lastTimestamp < 300_000;
            if (isMinorVariation) continue;

            lastTimestamp = timestamp;
            lastValue = value;

            DateOnly day = DateOnly.FromDateTime(DateTimeOffset.FromUnixTimeMilliseconds(timestamp).UtcDateTime);

            dailyStats[day] = dailyStats.TryGetValue(day, out (long sum, int count) stats)
                ? (stats.sum + value, stats.count + 1)
                : (value, 1);
        }

        foreach ((DateOnly day, (long Sum, int Count) stats) in dailyStats) {
            if (stats.Count < MIN_LIFELINE_ENTRIES) continue;

            double mean = (double)stats.Sum / stats.Count;

            if (mean >= DISK_IO_THRESHOLD) {
                device.attributes.TryGetValue("name", out Database.Attribute nameAttribute);

                diskIssue = new Issue {
                    severity   = SeverityLevel.error,
                    message    = $"Disk I/O averaged {mean:F1}% on {day:yyyy-MM-dd}",
                    name       = nameAttribute?.value ?? String.Empty,
                    identifier = host,
                    category   = "Disk I/O",
                    source     = "Lifeline",
                    file       = device.filename,
                    isUser     = false,
                };

                return true;
            }
        }

        diskIssue = null;
        return false;
    }

    public static bool CheckNicSpeed(Database.Entry device, string host, out Issue? nicIssue) {
        if (!device.attributes.TryGetValue("network adapter speed", out Database.Attribute speedAttr)) {
            nicIssue = null;
            return false;
        }

        string[] split = speedAttr.value
            .Split(';')
            .Select(o => o.Trim()).ToArray();

        for (int i = 0; i < split.Length; i++) {
            if (split[i] == "10 Mbps" || split[i] == "100 Mbps") {
                device.attributes.TryGetValue("name", out Database.Attribute nameAttribute);

                nicIssue = new Issue {
                    severity   = SeverityLevel.warning,
                    message    = $"Poor ethernet link speed: {split[i]}",
                    name       = nameAttribute?.value ?? String.Empty,
                    identifier = host,
                    category   = "Network",
                    source     = "Record",
                    file       = device.filename,
                    isUser     = false,
                };

                return true;
            }
        }

        nicIssue = null;
        return false;
    }

    [SupportedOSPlatform("windows")]
    public static bool CheckDomainUser(Database.Entry user, out Issue[] userIssues, SeverityLevel severityThreshold) {
        if (!user.attributes.TryGetValue("username", out Database.Attribute username)) {
            userIssues = null;
            return false;
        }

        try {
            SearchResult result = Ldap.GetUser(username.value);
            List<Issue> list = new List<Issue>();
            long lockedTime = 0;

            user.attributes.TryGetValue("title", out Database.Attribute titleAttribute);

            if (result is null && severityThreshold <= SeverityLevel.warning) {
                list.Add(new Issue {
                    severity   = SeverityLevel.warning,
                    message    = $"{username.value} is not a domain user",
                    name       = titleAttribute?.value ?? String.Empty,
                    identifier = username.value,
                    category   = "Directory",
                    source     = "LDAP",
                    file       = user.filename,
                    isUser     = true,
                });
            }

            if (result is not null) {
                bool isDisabled = false;
                if (severityThreshold <= SeverityLevel.info
                    && result.Properties["userAccountControl"].Count > 0
                    && Int32.TryParse(result.Properties["userAccountControl"][0].ToString(), out int userControl)
                    && (userControl & 0x0002) != 0) {

                    list.Add(new Issue {
                        severity   = SeverityLevel.info,
                        message    = $"User {username.value} is disabled",
                        name       = titleAttribute?.value ?? String.Empty,
                        identifier = username.value,
                        category   = "Directory",
                        source     = "LDAP",
                        file       = user.filename,
                        isUser     = true,
                    });
                    isDisabled = true;
                }

                if (!isDisabled && result.Properties["pwdLastSet"].Count > 0) {
                    long pwdLastSet = Convert.ToInt64(result.Properties["pwdLastSet"][0]);
                    DateTime lastPasswordChange = DateTime.FromFileTime(pwdLastSet);
                    DateTime oneYearAgo = DateTime.UtcNow.AddYears(-1);
                    DateTime sixMonthsAgo = DateTime.UtcNow.AddMonths(-6);

                    if (severityThreshold <= SeverityLevel.error && lastPasswordChange < oneYearAgo) {
                        list.Add(new Issue {
                            severity   = SeverityLevel.error,
                            message    = $"Password has not been changed since {lastPasswordChange.ToString(Data.DATE_FORMAT_SORTABLE)}",
                            name       = titleAttribute?.value ?? String.Empty,
                            identifier = username.value,
                            category   = "Password",
                            source     = "LDAP",
                            file       = user.filename,
                            isUser     = true,
                        });
                    }
                    else if (severityThreshold <= SeverityLevel.warning && lastPasswordChange < sixMonthsAgo) {
                        list.Add(new Issue {
                            severity   = SeverityLevel.warning,
                            message    = $"Password has not been changed since {lastPasswordChange.ToString(Data.DATE_FORMAT_SORTABLE)}",
                            name       = titleAttribute?.value ?? String.Empty,
                            identifier = username.value,
                            category   = "Password",
                            source     = "LDAP",
                            file       = user.filename,
                            isUser     = true,
                        });
                    }
                }

                if (severityThreshold <= SeverityLevel.warning
                    && result.Properties["lockoutTime"].Count > 0
                    && Int64.TryParse(result.Properties["lockoutTime"][0].ToString(), out lockedTime)
                    && lockedTime > 0
                    && DateTime.UtcNow < DateTime.FromFileTime(lockedTime).AddHours(1)) {
                    list.Add(new Issue {
                        severity   = SeverityLevel.warning,
                        message    = $"User {username.value} is locked out",
                        name       = titleAttribute?.value ?? String.Empty,
                        identifier = username.value,
                        category   = "Directory",
                        source     = "LDAP",
                        file       = user.filename,
                        isUser     = true,
                    });
                }

                if (severityThreshold <= SeverityLevel.info
                    && result.Properties["lastLogonTimestamp"].Count > 0
                    && Int64.TryParse(result.Properties["lastLogonTimestamp"][0].ToString(), out long lastLogonTimestamp)
                    && lastLogonTimestamp > 0) {
                    list.Add(new Issue {
                        severity   = SeverityLevel.info,
                        message    = $"Last logon: {DateTime.FromFileTime(lastLogonTimestamp)}",
                        name       = titleAttribute?.value ?? String.Empty,
                        identifier = username.value,
                        category   = "Directory",
                        source     = "LDAP",
                        file       = user.filename,
                        isUser     = true,
                    });
                }

                /*if (result.Properties["lastLogoff"].Count > 0
                    && Int64.TryParse(result.Properties["lastLogoff"][0].ToString(), out long lastLogOffTime)
                    && lastLogOffTime > 0) {
                    list.Add(new Issue {
                        severity = SeverityLevel.info,
                        message  = $"Last logoff: {DateTime.FromFileTime(lastLogOffTime)}",
                        name     = titleAttribute?.value ?? String.Empty,
                        entry    = username.value,
                        category = "Directory",
                        source   = "LDAP",
                        file     = user.filename,
                        isUser   = true,
                    });
                }*/

                if (severityThreshold <= SeverityLevel.info
                    && lockedTime > 0
                    && result.Properties["badPasswordTime"].Count > 0
                    && Int64.TryParse(result.Properties["badPasswordTime"][0].ToString(), out long badPasswordTime)
                    && badPasswordTime > 0) {
                    list.Add(new Issue {
                        severity   = SeverityLevel.info,
                        message    = $"Bad password time: {(DateTime.FromFileTime(badPasswordTime))}",
                        name       = titleAttribute?.value ?? String.Empty,
                        identifier = username.value,
                        category   = "Directory",
                        source     = "LDAP",
                        file       = user.filename,
                        isUser     = true,
                    });
                }
            }

            if (list.Count > 0) {
                userIssues = list.ToArray();
                return true;
            }
            else {
                userIssues = null;
                return false;
            }
        }
        catch (Exception ex) {
            Logger.Debug(ex);
        }

        userIssues = null;
        return false;
    }

    public static bool CheckPasswordStrength(Database.Entry entry, bool isUser, out Issue? passwordIssue) {
        if (entry.attributes.TryGetValue("password", out Database.Attribute password)) {
            string value = password.value;
            double entropy = PasswordStrength.Entropy(value);
            if (value.Length > 0 && entropy < WEAK_PASSWORD_ENTROPY_THRESHOLD) {
                string target;
                if (isUser) {
                    if (entry.attributes.TryGetValue("username", out Database.Attribute usernameAttr)) {
                        target = usernameAttr.value;
                    }
                    else if (entry.attributes.TryGetValue("e-mail", out Database.Attribute emailAttr)) {
                        target = emailAttr.value;
                    }
                    else {
                        target = String.Empty;
                    }
                }
                else {
                    if (entry.attributes.TryGetValue("ip", out Database.Attribute ipAttr)) {
                        target = ipAttr.value;
                    }
                    else if (entry.attributes.TryGetValue("hostname", out Database.Attribute hostnameAttr)) {
                        target = hostnameAttr.value;
                    }
                    else {
                        target = String.Empty;
                    }
                }

                double entropyRounded = Math.Round(entropy, 2);
                entry.attributes.TryGetValue("name", out Database.Attribute nameAttribute);

                if (nameAttribute is null) {
                    entry.attributes.TryGetValue("title", out nameAttribute);
                }

                passwordIssue = new Issue {
                    severity   = Issues.SeverityLevel.critical,
                    message    = $"Weak password with {entropyRounded} bit{(entropyRounded <= 1 ? "" : "s")} of entropy",
                    name       = nameAttribute?.value ?? String.Empty,
                    identifier = target,
                    category   = "Password",
                    source     = "Record",
                    file       = entry.filename,
                    isUser     = isUser,
                };
                return true;
            }
        }

        passwordIssue = null;
        return false;
    }

    public static bool CheckDiskSpace(string file, string target, double percent, string diskCaption, out Issue? diskIssue) {
        string message = $"{Math.Round(percent, 1)}% free space on disk {Data.EscapeJsonText(diskCaption)}:";

        if (percent <= 1) {
            Database.Entry device = DatabaseInstances.devices.GetEntry(file);
            device.attributes.TryGetValue("name", out Database.Attribute nameAttribute);

            diskIssue = new Issue {
                severity = SeverityLevel.critical,
                message    = message,
                identifier = target,
                name       = nameAttribute?.value ?? String.Empty,
                category   = "Disk space",
                source     = "WMI",
                file       = file,
                isUser     = false,
            };
            return true;
        }

        if (percent <= 5) {
            Database.Entry device = DatabaseInstances.devices.GetEntry(file);
            device.attributes.TryGetValue("name", out Database.Attribute nameAttribute);

            diskIssue = new Issue {
                severity   = SeverityLevel.error,
                message    = message,
                name       = nameAttribute?.value ?? String.Empty,
                identifier = target,
                category   = "Disk space",
                source     = "WMI",
                file       = file,
                isUser     = false,
            };
            return true;
        }

        if (percent < 15) {
            Database.Entry device = DatabaseInstances.devices.GetEntry(file);
            device.attributes.TryGetValue("name", out Database.Attribute nameAttribute);

            diskIssue = new Issue {
                severity   = SeverityLevel.warning,
                message    = message,
                name       = nameAttribute?.value ?? String.Empty,
                identifier = target,
                category   = "Disk space",
                source     = "WMI",
                file       = file,
                isUser     = false,
            };
            return true;
        }

        diskIssue = null;
        return false;
    }

    public static bool CheckPrinterComponent(Database.Entry entry, out Issue[] printerIssues) {
        if (!entry.attributes.TryGetValue("snmp profile", out Database.Attribute snmpGuidAttribute)) {
            printerIssues = null;
            return false;
        }

        if (!SnmpProfiles.FromGuid(snmpGuidAttribute.value, out SnmpProfiles.Profile profile)) {
            printerIssues = null;
            return false;
        }

        entry.attributes.TryGetValue("ip", out Database.Attribute _ip);
        entry.attributes.TryGetValue("hostname", out Database.Attribute _hostname);

        string[] targetsArray = Array.Empty<string>();
        if (_ip?.value?.Length > 0) {
            targetsArray = _ip.value.Split(';').Select(o => o.Trim()).ToArray();
        }
        else if (_hostname?.value?.Length > 0) {
            targetsArray = _hostname.value.Split(';').Select(o => o.Trim()).ToArray();
        }

        if (targetsArray.Length == 0) {
            printerIssues = null;
            return false;
        }

        if (!IPAddress.TryParse(targetsArray[0], out IPAddress ipAddress)) {
            printerIssues = null;
            return false;
        }

        return CheckPrinterComponent(entry.filename, ipAddress, profile, out printerIssues);
    }

    public static bool CheckPrinterComponent(string file, IPAddress ipAddress, SnmpProfiles.Profile profile, out Issue[] printerIssues) {
        Dictionary<string, string> componentName    = Protocols.Snmp.Polling.ParseResponse(Protocols.Snmp.Polling.SnmpQuery(ipAddress, profile, new string[] { Protocols.Snmp.Oid.PRINTER_TONERS }, Protocols.Snmp.Polling.SnmpOperation.Walk));
        Dictionary<string, string> componentMax     = Protocols.Snmp.Polling.ParseResponse(Protocols.Snmp.Polling.SnmpQuery(ipAddress, profile, new string[] { Protocols.Snmp.Oid.PRINTER_TONERS_MAX }, Protocols.Snmp.Polling.SnmpOperation.Walk));
        Dictionary<string, string> componentCurrent = Protocols.Snmp.Polling.ParseResponse(Protocols.Snmp.Polling.SnmpQuery(ipAddress, profile, new string[] { Protocols.Snmp.Oid.PRINTER_TONER_CURRENT }, Protocols.Snmp.Polling.SnmpOperation.Walk));

        if (componentName is not null && componentCurrent is not null && componentMax is not null &&
            componentName.Count == componentCurrent.Count && componentCurrent.Count == componentMax.Count) {

            string[][] componentNameArray    = componentName.Select(pair=> new string[] { pair.Key, pair.Value }).ToArray();
            string[][] componentMaxArray     = componentMax.Select(pair=> new string[] { pair.Key, pair.Value }).ToArray();
            string[][] componentCurrentArray = componentCurrent.Select(pair=> new string[] { pair.Key, pair.Value }).ToArray();

            Array.Sort(componentNameArray, (x, y)    => String.Compare(x[0], y[0]));
            Array.Sort(componentMaxArray, (x, y)     => String.Compare(x[0], y[0]));
            Array.Sort(componentCurrentArray, (x, y) => String.Compare(x[0], y[0]));

            Database.Entry device = DatabaseInstances.devices.GetEntry(file);
            device.attributes.TryGetValue("name", out Database.Attribute nameAttribute);

            List<Issue> list = new List<Issue>();

            for (int i = 0; i < componentNameArray.Length; i++) {
                if (!int.TryParse(componentMaxArray[i][1], out int max)) { continue; }
                if (!int.TryParse(componentCurrentArray[i][1], out int current)) { continue; }

                if (current == -2 || max == -2) { continue; } //undefined
                if (current == -3) { current = max; } //full

                componentNameArray[i][1] = componentNameArray[i][1].TrimStart(' ', '!', '\"', '#', '$', '%', '&', '\'', '(', ')', '*', '+', ',', '-', '.', '/', ':', ';', '<', '=', '>', '?', '@', '[', '\\', ']', '^', '_', '{', '|', '}', '~');

                int used = (int)(100.0 * current / max);

                if (used < 10) {
                    list.Add(new Issue {
                        severity   = used < 5 ? SeverityLevel.error : SeverityLevel.warning,
                        message    = $"{used}% {componentNameArray[i][1]}",
                        name       = nameAttribute?.value ?? String.Empty,
                        identifier = ipAddress.ToString(),
                        category   = "Printer component",
                        source     = "SNMP",
                        file       = file,
                        isUser     = false,
                    });
                }
            }

            if (list.Count > 0) {
                printerIssues = list.ToArray();
                return true;
            }
        }

        printerIssues = null;
        return false;
    }
}
