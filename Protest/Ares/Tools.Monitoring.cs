using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Protest.Http;
using Protest.Tasks;
using Protest.Tools;

namespace Protest.Ares;

//Monitoring: what Pro-test records over time, which a check right now can not tell. Lifeline's samples of each device, every few hours,
//when each device last answered, the watchdog's monitors, the issues of the latest scan, and each entry's change history. The tools return summaries, not series:
//a model reads a trend from a few numbers better than from a hundred, and the user has the windows for the charts.
internal static partial class Core {
    private const int DEFAULT_HISTORY_DAYS  = 30;
    private const int DEFAULT_WATCHDOG_DAYS = 7;
    private const int DEFAULT_CHANGE_DAYS   = 90;
    private const int DEFAULT_UNSEEN_DAYS   = 30;
    private const int MAX_ISSUES   = 100;
    private const int MAX_MONITORS = 50;
    private const int MAX_CHANGES  = 50;
    private const int MAX_UNSEEN   = 50;
    private const int MAX_CHANGE_VALUE = 200; //characters of a changed value, a long one is cut

    private const int CPU_THRESHOLD    = 60; //like the issues scan, the share of samples over it is reported
    private const int GPU_THRESHOLD    = 60;
    private const int DISK_IO_THRESHOLD = 60;

    private static readonly JsonSerializerOptions monitoringJson = new JsonSerializerOptions { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    private static string[] SEVERITIES => ["info", "warning", "error", "critical"];

    //Times as the server tells them, to the minute.
    private static string LocalTime(DateTimeOffset time) => time.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
    private static string UnixTime(long milliseconds) => LocalTime(DateTimeOffset.FromUnixTimeMilliseconds(milliseconds));
    private static string TicksTime(long ticks) => LocalTime(new DateTimeOffset(ticks, TimeSpan.Zero));

    private static double Round(double value, int digits = 1) => Math.Round(value, digits, MidpointRounding.AwayFromZero);
    private static double Gigabytes(double bytes) => Round(bytes / 1024 / 1024 / 1024, 1);

    //Lifeline's records of one size: [time in Unix milliseconds, 8 bytes] then the values, from a time on. Yields each one's time and where its values start.
    private static IEnumerable<(long time, int at)> LifelineRecords(byte[] data, int size, long from) {
        for (int i = 0; i + size <= data.Length; i += size) {
            long time = BitConverter.ToInt64(data, i);
            if (time >= from) yield return (time, i + 8);
        }
    }

    private static byte[] DeviceHistory(HttpListenerContext ctx, Dictionary<string, string> parameters) {
        string name = parameters.GetValueOrDefault("device")?.Trim();
        if (String.IsNullOrEmpty(name)) return ToolError("Give the device.");

        string file;
        Database.Entry entry;
        try {
            (file, entry) = RequireDevice(ctx, name);
        }
        catch (InvalidOperationException ex) {
            return ToolError(ex.Message);
        }

        int days = ReadNumber(parameters, "days", DEFAULT_HISTORY_DAYS, 1, 90);
        DateTime from = DateTime.UtcNow.AddDays(-days);
        long since = new DateTimeOffset(from).ToUnixTimeMilliseconds();

        //Lifeline pings every address of a device, the others it reads once per device
        object[] ping = PingedHosts(entry).Select(host => PingHistory(host, from, since)).Where(summary => summary is not null).ToArray();
        object cpu    = PercentHistory(Lifeline.LoadSince("cpu", file, from), since, CPU_THRESHOLD);
        object gpu    = PercentHistory(Lifeline.LoadSince("gpu", file, from), since, GPU_THRESHOLD);
        object diskIo = PercentHistory(Lifeline.LoadSince("diskio", file, from), since, DISK_IO_THRESHOLD);
        object memory = MemoryHistory(Lifeline.LoadSince("memory", file, from), since);
        object[] disks = DiskHistory(Lifeline.LoadSince("disk", file, from), since);
        object printer = PrinterHistory(Lifeline.LoadSince("printcount", file, from), since);
        object network = SwitchHistory(Lifeline.LoadSince("switchcount", file, from), Lifeline.LoadSince("switchstpchanges", file, from), since);

        bool any = ping.Length > 0 || cpu is not null || gpu is not null || diskIo is not null || memory is not null || disks.Length > 0 || printer is not null || network is not null;

        return JsonSerializer.SerializeToUtf8Bytes(new {
            device  = DeviceName(file),
            days,
            every   = $"{Lifeline.intervalHours} hours",
            ping    = ping.Length > 0 ? ping : null,
            cpu,
            gpu,
            memory,
            disks   = disks.Length > 0 ? disks : null,
            diskIo,
            printer,
            network,
            message = any ? null : $"Pro-test has no monitoring history of this device for the last {days} days. Lifeline pings each device, and reads Windows devices over WMI and printers and switches with an SNMP profile over SNMP."
        }, monitoringJson);
    }

    //The addresses Lifeline pings: a device's IPs, or its hostnames when it has no ip attribute.
    private static string[] PingedHosts(Database.Entry entry) =>
        (entry.attributes.GetValueOrDefault("ip") ?? entry.attributes.GetValueOrDefault("hostname"))?.value?
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? [];

    //When each address of a device last answered a ping, as its window tells when none answers now. Lifeline records each reply to its pings,
    //and so do the device's window and the Last seen job. Without a device, the devices none of whose addresses answered for days, the oldest first.
    private static byte[] DeviceLastSeen(HttpListenerContext ctx, Dictionary<string, string> parameters) {
        string name = parameters.GetValueOrDefault("device")?.Trim();
        DateTime now = DateTime.Now;

        if (!String.IsNullOrEmpty(name)) {
            string file;
            Database.Entry entry;
            try {
                (file, entry) = RequireDevice(ctx, name);
            }
            catch (InvalidOperationException ex) {
                return ToolError(ex.Message);
            }

            (string host, DateTime? seen)[] addresses = PingedHosts(entry).Select(host => (host, LastSeen.SeenAt(host))).ToArray();

            return JsonSerializer.SerializeToUtf8Bytes(new {
                device    = DeviceName(file),
                addresses = addresses.Select(address => new { address.host, lastSeen = SeenTime(address.seen), ago = Ago(address.seen, now) }),
                message   = addresses.Length == 0 ? "The device has no IP address or hostname to ping." : null
            }, monitoringJson);
        }

        if (!Auth.IsAuthorized(ctx, "/db/device/list")) return ToolError("Give the device. Listing the devices needs access to the devices database.");

        int days = ReadNumber(parameters, "days", DEFAULT_UNSEEN_DAYS, 1, 3650);
        DateTime before = now.AddDays(-days);

        (string file, DateTime? seen)[] unseen = (DatabaseInstances.devices?.dictionary ?? [])
            .Select(pair => (file: pair.Key, hosts: PingedHosts(pair.Value)))
            .Where(device => device.hosts.Length > 0)
            .Select(device => (device.file, seen: device.hosts.Select(LastSeen.SeenAt).Max()))
            .Where(device => device.seen is null || device.seen < before)
            .OrderBy(device => device.seen ?? DateTime.MinValue).ThenBy(device => DeviceName(device.file), StringComparer.OrdinalIgnoreCase).ToArray();

        return JsonSerializer.SerializeToUtf8Bytes(new {
            days,
            devices = unseen.Take(RowCap(parameters, MAX_UNSEEN)).Select(device => new { device = DeviceName(device.file), lastSeen = SeenTime(device.seen), ago = Ago(device.seen, now) }),
            total   = unseen.Length,
            message = unseen.Length > 0 ? null : $"Every device with an address answered in the last {days} days."
        }, monitoringJson);
    }

    private static string SeenTime(DateTime? time) => time is DateTime value ? LocalTime(value) : "never";

    //How long ago, in its largest whole unit: models do not know the time.
    private static string Ago(DateTime? time, DateTime now) {
        if (time is not DateTime value) return null;

        TimeSpan span = now - value;
        return span.TotalMinutes < 1 ? "just now"
            : span.TotalHours < 1 ? Count((int)span.TotalMinutes, "minute")
            : span.TotalDays < 1 ? Count((int)span.TotalHours, "hour")
            : Count((int)span.TotalDays, "day");

        static string Count(int count, string unit) => $"{count} {unit}{(count == 1 ? "" : "s")} ago";
    }

    //rtt: [time][round trip in ms, 2 bytes], -1 for no reply
    private static object PingHistory(string host, DateTime from, long since) {
        byte[] data = Lifeline.LoadSince("rtt", host, from);
        (long time, short rtt)[] samples = LifelineRecords(data, 10, since).Select(record => (record.time, BitConverter.ToInt16(data, record.at))).ToArray();
        if (samples.Length == 0) return null;

        short[] replies = samples.Where(sample => sample.rtt >= 0).Select(sample => sample.rtt).ToArray();
        (long time, short rtt) last = samples[^1];
        long? lastReply = samples.LastOrDefault(sample => sample.rtt >= 0).time is long time and > 0 ? time : null;

        return new {
            host,
            samples      = samples.Length,
            availability = Round(100.0 * replies.Length / samples.Length),
            rttAverage   = replies.Length > 0 ? Round(replies.Average(value => (double)value)) : (double?)null,
            rttMax       = replies.Length > 0 ? replies.Max() : (short?)null,
            last         = last.rtt >= 0 ? $"{last.rtt} ms at {UnixTime(last.time)}" : $"no reply at {UnixTime(last.time)}",
            lastReply    = last.rtt < 0 && lastReply is long reply ? UnixTime(reply) : null
        };
    }

    //cpu, gpu and diskio: [time][percent, 1 byte]. The GPU's is its busiest engine, as Task Manager tells it.
    private static object PercentHistory(byte[] data, long since, int threshold) {
        (long time, byte percent)[] samples = LifelineRecords(data, 9, since).Select(record => (record.time, data[record.at])).ToArray();
        if (samples.Length == 0) return null;

        (long time, byte percent) peak = samples.MaxBy(sample => sample.percent);
        return new {
            samples = samples.Length,
            last    = samples[^1].percent,
            lastAt  = UnixTime(samples[^1].time),
            average = Round(samples.Average(sample => (double)sample.percent)),
            max     = peak.percent,
            maxAt   = UnixTime(peak.time),
            overThreshold = $"{Round(100.0 * samples.Count(sample => sample.percent >= threshold) / samples.Length)}% of samples at {threshold}% or more"
        };
    }

    //memory: [time][used in KB, 8 bytes][total in KB, 8 bytes]
    private static object MemoryHistory(byte[] data, long since) {
        (long time, ulong used, ulong total)[] samples = LifelineRecords(data, 24, since)
            .Select(record => (record.time, BitConverter.ToUInt64(data, record.at), BitConverter.ToUInt64(data, record.at + 8)))
            .Where(sample => sample.Item3 > 0).ToArray();
        if (samples.Length == 0) return null;

        double Percent((long time, ulong used, ulong total) sample) => 100.0 * sample.used / sample.total;
        (long time, ulong used, ulong total) last = samples[^1];

        return new {
            samples        = samples.Length,
            lastUsedGB     = Gigabytes(last.used * 1024.0),
            totalGB        = Gigabytes(last.total * 1024.0),
            lastPercent    = Round(Percent(last)),
            lastAt         = UnixTime(last.time),
            averagePercent = Round(samples.Average(Percent)),
            maxPercent     = Round(samples.Max(Percent))
        };
    }

    //disk: [time][count, 4 bytes] then count times [drive letter, 1 byte][used in bytes, 8 bytes][total in bytes, 8 bytes].
    //Growth is the least squares slope of the used space, and a growing disk's days until full follow from it.
    private static object[] DiskHistory(byte[] data, long since) {
        Dictionary<char, List<(double day, ulong used, ulong total)>> drives = new Dictionary<char, List<(double, ulong, ulong)>>();

        for (int i = 0; i + 12 <= data.Length;) {
            long time = BitConverter.ToInt64(data, i);
            int count = BitConverter.ToInt32(data, i + 8);
            if (count < 0 || i + 12 + count * 17 > data.Length) break; //a record cut short
            i += 12;

            for (int d = 0; d < count; d++, i += 17) {
                if (time < since) continue;
                char drive = (char)data[i];
                ulong used = BitConverter.ToUInt64(data, i + 1), total = BitConverter.ToUInt64(data, i + 9);
                if (total == 0) continue;
                if (!drives.TryGetValue(drive, out List<(double, ulong, ulong)> samples)) drives[drive] = samples = new List<(double, ulong, ulong)>();
                samples.Add((time / 86_400_000.0, used, total));
            }
        }

        return drives.OrderBy(pair => pair.Key).Select(pair => {
            List<(double day, ulong used, ulong total)> samples = pair.Value;
            (double day, ulong used, ulong total) last = samples[^1];

            double? perDay = null;
            if (samples.Count >= 2 && samples[^1].day - samples[0].day >= 1) {
                double meanDay = samples.Average(sample => sample.day), meanUsed = samples.Average(sample => (double)sample.used);
                double spread = samples.Sum(sample => (sample.day - meanDay) * (sample.day - meanDay));
                if (spread > 0) perDay = samples.Sum(sample => (sample.day - meanDay) * (sample.used - meanUsed)) / spread;
            }

            double free = last.total - (double)last.used;
            return (object)new {
                drive        = $"{pair.Key}:",
                usedGB       = Gigabytes(last.used),
                totalGB      = Gigabytes(last.total),
                percent      = Round(100.0 * last.used / last.total),
                gbPerDay     = perDay is double growth ? Round(growth / 1024 / 1024 / 1024, 2) : (double?)null,
                daysUntilFull = perDay is double rate && rate > 0 ? (int)Math.Round(Math.Min(free / rate, 3650)) : (int?)null
            };
        }).ToArray();
    }

    //printcount: [time][pages printed, 4 bytes], a counter
    private static object PrinterHistory(byte[] data, long since) {
        (long time, uint pages)[] samples = LifelineRecords(data, 12, since).Select(record => (record.time, BitConverter.ToUInt32(data, record.at))).ToArray();
        if (samples.Length == 0) return null;

        double spanDays = (samples[^1].time - samples[0].time) / 86_400_000.0;
        long printed = (long)samples[^1].pages - samples[0].pages;

        return new {
            counter = samples[^1].pages,
            pages   = printed >= 0 ? printed : (long?)null,
            perDay  = printed >= 0 && spanDays >= 1 ? Round(printed / spanDays) : (double?)null
        };
    }

    //switchcount: [time][octets in and out of the physical ports, 8 bytes][their errors, 8 bytes], and switchstpchanges: [time][topology changes, 4 bytes], counters.
    //A counter that went down was reset, its change is unknown.
    private static object SwitchHistory(byte[] counts, byte[] changes, long since) {
        (long time, long traffic, long errors)[] samples = LifelineRecords(counts, 24, since)
            .Select(record => (record.time, BitConverter.ToInt64(counts, record.at), BitConverter.ToInt64(counts, record.at + 8))).ToArray();
        (long time, int count)[] topology = LifelineRecords(changes, 12, since).Select(record => (record.time, BitConverter.ToInt32(changes, record.at))).ToArray();
        if (samples.Length == 0 && topology.Length == 0) return null;

        long? Delta(long first, long last) => last >= first ? last - first : null;

        return new {
            trafficGB       = samples.Length >= 2 && Delta(samples[0].traffic, samples[^1].traffic) is long traffic ? Gigabytes(traffic) : (double?)null,
            errors          = samples.Length >= 2 ? Delta(samples[0].errors, samples[^1].errors) : null,
            topologyChanges = topology.Length >= 2 ? Delta(topology[0].count, topology[^1].count) : null,
            lastAt          = samples.Length > 0 ? UnixTime(samples[^1].time) : UnixTime(topology[^1].time)
        };
    }

    private static byte[] WatchdogStatus(HttpListenerContext ctx, Dictionary<string, string> parameters) {
        string filter = parameters.GetValueOrDefault("name")?.Trim();
        int days = ReadNumber(parameters, "days", DEFAULT_WATCHDOG_DAYS, 1, 30);
        DateTime from = DateTime.UtcNow.AddDays(-days);
        long since = new DateTimeOffset(from).ToUnixTimeMilliseconds();

        Watchdog.Watcher[] watchers = Watchdog.Snapshot()
            .Where(watcher => String.IsNullOrEmpty(filter)
                || watcher.name?.Contains(filter, StringComparison.OrdinalIgnoreCase) == true
                || watcher.target?.Contains(filter, StringComparison.OrdinalIgnoreCase) == true)
            .OrderBy(watcher => watcher.name, StringComparer.OrdinalIgnoreCase).ToArray();

        return JsonSerializer.SerializeToUtf8Bytes(new {
            days,
            monitors = watchers.Take(RowCap(parameters, MAX_MONITORS)).Select(watcher => WatcherSummary(watcher, from, since)),
            total    = watchers.Length,
            message  = watchers.Length > 0 ? null : String.IsNullOrEmpty(filter) ? "There are no watchdog monitors." : $"No watchdog monitor's name or target has {filter}."
        }, monitoringJson);
    }

    //A watcher's results are [time][status, 2 bytes]: a round trip in ms, or 0, when up, and below 0 when down.
    //An outage runs from its first failed check to the next good one.
    internal static object WatcherSummary(Watchdog.Watcher watcher, DateTime from, long since) {
        byte[] data = Watchdog.LoadSince(watcher.file, from);
        (long time, short status)[] checks = LifelineRecords(data, 10, since).Select(record => (record.time, BitConverter.ToInt16(data, record.at))).ToArray();

        List<(long start, long? end)> outages = new List<(long, long?)>();
        foreach ((long time, short status) in checks) {
            bool open = outages.Count > 0 && outages[^1].end is null;
            if (status < 0 && !open) outages.Add((time, null));
            else if (status >= 0 && open) outages[^1] = (outages[^1].start, time);
        }

        (long start, long? end) lastOutage = outages.Count > 0 ? outages[^1] : default;

        return new {
            name     = watcher.name,
            type     = watcher.type.ToString(),
            target   = watcher.type == Watchdog.WatcherType.tcp ? $"{watcher.target}:{watcher.port}" : watcher.target,
            enabled  = watcher.enable,
            status   = WatcherStatus(watcher.type, watcher.lastStatus),
            checkedAt = watcher.lastCheck > 0 ? TicksTime(watcher.lastCheck) : null,
            checks   = checks.Length,
            uptime   = checks.Length > 0 ? Round(100.0 * checks.Count(check => check.status >= 0) / checks.Length, 2) : (double?)null,
            outages  = outages.Count,
            lastOutage = outages.Count > 0 ? new {
                from    = UnixTime(lastOutage.start),
                to      = lastOutage.end is long over ? UnixTime(over) : "ongoing",
                minutes = (int)(((lastOutage.end ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) - lastOutage.start) / 60_000)
            } : null
        };
    }

    //What a status means for each kind of check: the watchdog's window tells them the same way.
    internal static string WatcherStatus(Watchdog.WatcherType type, short status) => status switch {
        short.MinValue => "not checked yet",
        >= 0 => type switch {
            Watchdog.WatcherType.http or Watchdog.WatcherType.httpKeyword => "up",
            Watchdog.WatcherType.tls => "valid certificate",
            _ => $"up, {status} ms"
        },
        _ => type switch {
            Watchdog.WatcherType.http or Watchdog.WatcherType.httpKeyword when status < -1 => $"down, HTTP {-status}",
            Watchdog.WatcherType.tls => status switch {
                -2 => "certificate expired",
                -3 => "certificate expires within 7 days",
                -4 => "certificate not valid yet",
                -5 => "certificate not trusted",
                _  => "unreachable"
            },
            _ => "down"
        }
    };

    //Starting a scan is a call to put to the user, listing is not.
    private static bool IssuesScans(Dictionary<string, string> parameters) => parameters.GetValueOrDefault("scan") == "true";

    private static byte[] IssuesList(HttpListenerContext ctx, Dictionary<string, string> parameters) {
        Issues.Issue[] latest = Issues.Latest(out bool scanning);

        if (IssuesScans(parameters)) {
            if (scanning) return JsonSerializer.SerializeToUtf8Bytes(new { scanning, message = "A scan is running already. List the issues again in a few minutes." });

            Issues.Start(RemoteSession.AresOrigin(Auth.GetPrincipal(ctx)));
            return JsonSerializer.SerializeToUtf8Bytes(new { scanning = true, message = "The scan started. It takes a few minutes: list the issues again later." });
        }

        if (latest is null) {
            return JsonSerializer.SerializeToUtf8Bytes(new { scanning, message = scanning ? "A scan is running and found nothing yet." : "No issues scan ran since Pro-test started. Start one with scan set to true." });
        }

        return JsonSerializer.SerializeToUtf8Bytes(IssuesSummary(latest, scanning, parameters.GetValueOrDefault("name")?.Trim(), parameters.GetValueOrDefault("severity"), RowCap(parameters, MAX_ISSUES)), monitoringJson);
    }

    //The issues of at least the severity, by default warning, of the entries a name or address matches, the most severe first.
    internal static object IssuesSummary(Issues.Issue[] latest, bool scanning, string filter, string severity, int max = MAX_ISSUES) {
        int minimum = Math.Max(0, Array.IndexOf(SEVERITIES, severity?.Trim().ToLowerInvariant() ?? "warning")) + 1;

        Issues.Issue[] matches = latest
            .Where(issue => (int)issue.severity >= minimum)
            .Where(issue => String.IsNullOrEmpty(filter)
                || issue.name?.Contains(filter, StringComparison.OrdinalIgnoreCase) == true
                || issue.identifier?.Contains(filter, StringComparison.OrdinalIgnoreCase) == true)
            .OrderByDescending(issue => issue.severity).ThenBy(issue => issue.name, StringComparer.OrdinalIgnoreCase).ToArray();

        return new {
            scanning,
            counts = matches.GroupBy(issue => issue.severity).OrderByDescending(group => group.Key).ToDictionary(group => group.Key.ToString(), group => group.Count()),
            issues = matches.Take(max).Select(issue => new {
                severity   = issue.severity.ToString(),
                issue      = issue.message,
                entry      = issue.name,
                identifier = issue.identifier,
                category   = issue.category,
                user       = issue.isUser ? true : (bool?)null
            }),
            total = matches.Length
        };
    }

    //A change history needs the route of its database, as in the entry's window.
    private static string PrepareChanges(HttpListenerContext ctx, Dictionary<string, string> parameters) {
        bool device = !String.IsNullOrWhiteSpace(parameters.GetValueOrDefault("device"));
        bool user = !String.IsNullOrWhiteSpace(parameters.GetValueOrDefault("user"));

        if (device == user) return "Give a device or a user.";
        if (device && !Auth.IsAuthorized(ctx, "/db/device/timeline")) return "You are not authorized to read the devices' change history.";
        if (user && !Auth.IsAuthorized(ctx, "/db/user/timeline")) return "You are not authorized to read the users' change history.";
        return null;
    }

    //A user by its file, or with access to the users, by username, name or e-mail.
    private static string FindUserFile(HttpListenerContext ctx, string user) {
        if (DatabaseInstances.users?.dictionary.ContainsKey(user) == true) return user;
        if (DatabaseInstances.users is null || !Auth.IsAuthorized(ctx, "/db/user/list")) return null;

        return DatabaseInstances.users.dictionary.FirstOrDefault(pair => new[] { "username", "name", "e-mail" }
            .Any(name => String.Equals(pair.Value.attributes.GetValueOrDefault(name)?.value?.Trim(), user, StringComparison.OrdinalIgnoreCase))).Key;
    }

    //Each saved version against the next, the newest being the entry as it is: what changed, as the newer version's attribute says when and by whom.
    //A removed attribute leaves neither: it is placed by the newer version's latest change, and shown without a time.
    private static byte[] ChangeHistory(HttpListenerContext ctx, Dictionary<string, string> parameters) {
        string deviceName = parameters.GetValueOrDefault("device")?.Trim();
        string userName = parameters.GetValueOrDefault("user")?.Trim();
        int days = ReadNumber(parameters, "days", DEFAULT_CHANGE_DAYS, 1, 3650);
        long since = DateTime.UtcNow.AddDays(-days).Ticks;

        Database database;
        string file;
        if (!String.IsNullOrEmpty(deviceName)) {
            database = DatabaseInstances.devices;
            try {
                file = RequireDevice(ctx, deviceName).file;
            }
            catch (InvalidOperationException ex) {
                return ToolError(ex.Message);
            }
        }
        else {
            database = DatabaseInstances.users;
            file = FindUserFile(ctx, userName);
            if (file is null) return ToolError($"No user in the users database matches {userName}.");
        }

        if (database?.dictionary.TryGetValue(file, out Database.Entry entry) != true) return ToolError("The entry is not in the database.");

        List<(long time, Dictionary<string, Database.Attribute> attributes)> versions = database.Timeline(file);
        versions.Add((DateTime.UtcNow.Ticks, new Dictionary<string, Database.Attribute>(entry.attributes)));

        Func<string, string, string> shown = ShownValue(ctx);
        string Shown(string attribute, string value) {
            if (value is null) return null;
            value = shown(attribute, value);
            return value.Length > MAX_CHANGE_VALUE ? value[..MAX_CHANGE_VALUE] + "..." : value;
        }

        List<(long at, bool timed, string by, string attribute, string from, string to)> changes = new List<(long, bool, string, string, string, string)>();
        for (int i = 1; i < versions.Count; i++) {
            Dictionary<string, Database.Attribute> older = versions[i - 1].attributes, newer = versions[i].attributes;
            long saved = newer.Values.Select(attribute => attribute?.date ?? 0).DefaultIfEmpty(versions[i].time).Max();

            foreach ((string attribute, Database.Attribute value) in newer) {
                if (IsPasswordAttribute(attribute) || value is null) continue;
                string before = older.GetValueOrDefault(attribute)?.value;
                if (before == value.value) continue;
                changes.Add((value.date, true, value.origin, attribute, Shown(attribute, before), Shown(attribute, value.value)));
            }

            foreach ((string attribute, Database.Attribute value) in older) {
                if (IsPasswordAttribute(attribute) || newer.ContainsKey(attribute)) continue;
                changes.Add((saved, false, null, attribute, Shown(attribute, value?.value), null));
            }
        }

        (long at, bool timed, string by, string attribute, string from, string to)[] recent = changes.Where(change => change.at >= since)
            .OrderByDescending(change => change.at).ThenBy(change => change.attribute, StringComparer.OrdinalIgnoreCase).ToArray();

        return JsonSerializer.SerializeToUtf8Bytes(new {
            device  = String.IsNullOrEmpty(deviceName) ? null : DeviceName(file),
            user    = String.IsNullOrEmpty(deviceName) ? file : null,
            days,
            changes = recent.Take(RowCap(parameters, MAX_CHANGES)).Select(change => new { at = change.timed ? TicksTime(change.at) : null, by = change.by, change.attribute, change.from, change.to, removed = change.timed ? (bool?)null : true }),
            total   = recent.Length,
            message = recent.Length == 0 ? $"Nothing changed in the last {days} days." : null
        }, monitoringJson);
    }

    private static object HistoryParameters => new {
        type = "object",
        properties = new {
            device = new { type = "string", description = "A device in Pro-test's devices database, by name, hostname or IP address." },
            days   = new { type = "integer", description = $"Days of history, 1 to 90. Defaults to {DEFAULT_HISTORY_DAYS}." }
        },
        required = new[] { "device" }
    };

    private static object LastSeenParameters => new {
        type = "object",
        properties = new {
            device = new { type = "string", description = "A device in Pro-test's devices database, by name, hostname or IP address. Leave it out to list the devices not seen for days." },
            days   = new { type = "integer", description = $"Without a device: list those with no answer for at least this many days, 1 to 3650. Defaults to {DEFAULT_UNSEEN_DAYS}." }
        }
    };

    private static object WatchdogParameters => new {
        type = "object",
        properties = new {
            name = new { type = "string", description = "Part of a monitor's name or target. Leave it out for all." },
            days = new { type = "integer", description = $"Days of uptime and outages, 1 to 30. Defaults to {DEFAULT_WATCHDOG_DAYS}." }
        }
    };

    private static object IssuesParameters => new {
        type = "object",
        properties = new {
            name     = new { type = "string", description = "Part of a device's or user's name, address or username, to list only its issues." },
            severity = new { type = "string", @enum = SEVERITIES, description = "The lowest severity to list. Defaults to warning." },
            scan     = new { type = "boolean", description = "True to start a new scan instead of listing. It takes a few minutes." }
        }
    };

    private static object ChangeParameters => new {
        type = "object",
        properties = new {
            device = new { type = "string", description = "A device in Pro-test's devices database, by name, hostname or IP address." },
            user   = new { type = "string", description = "A user in Pro-test's users database, by username, name or e-mail. Give a device or a user." },
            days   = new { type = "integer", description = $"Days of history, 1 to 3650. Defaults to {DEFAULT_CHANGE_DAYS}." }
        }
    };
}
