using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Protest.Http;
using Protest.Tasks;

namespace Protest.Tests;

using Ares = global::Protest.Ares.Core;

//A.R.E.S. reads what Pro-test records over time, as summaries: Lifeline's history of a device, when devices were last seen,
//the watchdog's monitors, the issues of the latest scan, and an entry's change history.
[NonParallelizable]
public class AresMonitoringTests {
    private const string LOAD_TOOLS = "{\"message\":{\"role\":\"assistant\",\"content\":\"\",\"tool_calls\":[{\"function\":{\"name\":\"tools\",\"arguments\":{}}}]},\"done\":true}";
    private const string ANSWER     = "{\"message\":{\"role\":\"assistant\",\"content\":\"Done.\"},\"done\":true}";

    private HttpListener listener = null!;
    private int port;
    private bool backdoor;
    private string sessionId = String.Empty;

    [OneTimeSetUp]
    public void StartListener() {
        port = FreePort();
        listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
    }

    [OneTimeTearDown]
    public void StopListener() => listener.Close();

    [SetUp]
    public void Setup() {
        backdoor = Configuration.backdoor;
        Configuration.backdoor = false;
        sessionId = $"unit-test-{Guid.NewGuid()}";
    }

    [TearDown]
    public void TearDown() {
        Configuration.backdoor = backdoor;
        Auth.sessions.TryRemove(sessionId, out _);
    }

    //The monitoring tools load as their own group, each with its route.
    [TestCase("manage hosts:write", new[] { "device_history", "last_seen", "wake_device", "create_report" })]
    [TestCase("watchdog:write", new[] { "watchdog", "create_report" })]
    [TestCase("issues:write", new[] { "issues", "create_report" })]
    [TestCase("devices:read", new[] { "search_devices", "change_history", "create_report" })]
    [TestCase("users:read", new[] { "search_users", "change_history", "create_report" })]
    public async Task EachPermissionOffersItsMonitoringTools(string permission, string[] tools) {
        SignIn(Auth.PopulateAccessPath(["ares:write", permission]));
        List<JsonDocument> payloads = await ChatAsync(LOAD_TOOLS, ANSWER);
        Assert.That(OfferedTools(payloads[^1]), Is.EquivalentTo(tools));
    }

    //Lifeline's samples become a summary: ping per address, CPU, GPU, memory, each disk with how fast it fills, and a printer's pages.
    [Test]
    public async Task DeviceHistoryIsASummary() {
        string file = $"unit-test-{Guid.NewGuid():N}";
        string host = $"unit-test-host-{Guid.NewGuid():N}";
        using Devices devices = new Devices();
        devices.Add(file, ("name", "server-1"), ("ip", host));

        DateTimeOffset now = DateTimeOffset.UtcNow;
        long At(double daysAgo) => now.AddDays(-daysAgo).ToUnixTimeMilliseconds();

        Lifeline lifeline = new Lifeline();
        try {
            //ten pings, two without a reply, the last one answered
            for (int i = 0; i < 10; i++) {
                lifeline.Write("rtt", host, At(9 - i), writer => writer.Write((short)(i is 2 or 5 ? -1 : 10 + i)));
            }

            foreach ((double ago, byte percent) in new[] { (3.0, (byte)20), (2.0, (byte)90), (1.0, (byte)10) }) {
                lifeline.Write("cpu", file, At(ago), writer => writer.Write(percent));
            }

            foreach ((double ago, byte percent) in new[] { (4.0, (byte)0), (3.0, (byte)75), (2.0, (byte)65), (1.0, (byte)30) }) {
                lifeline.Write("gpu", file, At(ago), writer => writer.Write(percent));
            }

            lifeline.Write("memory", file, At(1), writer => { writer.Write(12UL * 1024 * 1024); writer.Write(16UL * 1024 * 1024); });

            //C: grows by 1 GB a day, with 10 GB left; D: stays
            const ulong GB = 1024UL * 1024 * 1024;
            for (int day = 4; day >= 0; day--) {
                ulong used = (86 - (ulong)day) * GB;
                lifeline.Write("disk", file, At(day), writer => {
                    writer.Write(2);
                    writer.Write((byte)'C'); writer.Write(used); writer.Write(96 * GB);
                    writer.Write((byte)'D'); writer.Write(100 * GB); writer.Write(500 * GB);
                });
            }

            lifeline.Write("printcount", file, At(4), writer => writer.Write(1000u));
            lifeline.Write("printcount", file, At(0), writer => writer.Write(1400u));

            SignIn(Auth.PopulateAccessPath(["ares:write", "manage hosts:write", "devices:read"]));

            using JsonDocument result = JsonDocument.Parse(ToolResults((await ChatAsync(LOAD_TOOLS, ToolCall("device_history", new { device = "server-1", days = 30 }), ANSWER))[^1]).Single());
            JsonElement root = result.RootElement;
            JsonElement ping = root.GetProperty("ping")[0];
            JsonElement[] disks = root.GetProperty("disks").EnumerateArray().ToArray();

            Assert.Multiple(() => {
                Assert.That(root.GetProperty("device").GetString(), Is.EqualTo("server-1"));
                Assert.That(ping.GetProperty("samples").GetInt32(), Is.EqualTo(10));
                Assert.That(ping.GetProperty("availability").GetDouble(), Is.EqualTo(80));
                Assert.That(ping.GetProperty("rttMax").GetInt32(), Is.EqualTo(19));
                Assert.That(ping.GetProperty("last").GetString(), Does.StartWith("19 ms at "));
                Assert.That(root.GetProperty("cpu").GetProperty("last").GetInt32(), Is.EqualTo(10));
                Assert.That(root.GetProperty("cpu").GetProperty("max").GetInt32(), Is.EqualTo(90));
                Assert.That(root.GetProperty("cpu").GetProperty("average").GetDouble(), Is.EqualTo(40));
                Assert.That(root.GetProperty("gpu").GetProperty("last").GetInt32(), Is.EqualTo(30));
                Assert.That(root.GetProperty("gpu").GetProperty("max").GetInt32(), Is.EqualTo(75));
                Assert.That(root.GetProperty("gpu").GetProperty("average").GetDouble(), Is.EqualTo(42.5));
                Assert.That(root.GetProperty("gpu").GetProperty("overThreshold").GetString(), Does.StartWith("50% of samples"));
                Assert.That(root.GetProperty("memory").GetProperty("lastPercent").GetDouble(), Is.EqualTo(75));
                Assert.That(root.GetProperty("memory").GetProperty("totalGB").GetDouble(), Is.EqualTo(16));
                Assert.That(disks.Select(disk => disk.GetProperty("drive").GetString()), Is.EqualTo(new[] { "C:", "D:" }));
                Assert.That(disks[0].GetProperty("gbPerDay").GetDouble(), Is.EqualTo(1).Within(0.01));
                Assert.That(disks[0].GetProperty("daysUntilFull").GetInt32(), Is.EqualTo(10));
                Assert.That(disks[1].TryGetProperty("daysUntilFull", out _), Is.False, "not growing");
                Assert.That(root.GetProperty("printer").GetProperty("pages").GetInt32(), Is.EqualTo(400));
                Assert.That(root.GetProperty("printer").GetProperty("perDay").GetDouble(), Is.EqualTo(100));
                Assert.That(root.TryGetProperty("message", out _), Is.False);
            });
        }
        finally {
            lifeline.Dispose();
        }
    }

    [Test]
    public async Task DevicesWithoutHistorySaySo() {
        using Devices devices = new Devices();
        devices.Add("quiet", ("name", "quiet-1"), ("ip", $"unit-test-host-{Guid.NewGuid():N}"));
        SignIn(Auth.PopulateAccessPath(["ares:write", "manage hosts:write", "devices:read"]));

        string result = ToolResults((await ChatAsync(LOAD_TOOLS, ToolCall("device_history", new { device = "quiet-1" }), ANSWER))[^1]).Single();
        Assert.That(result, Does.Contain("Pro-test has no monitoring history of this device for the last 30 days"));
    }

    //When each address of a device last answered, in its order: how long ago and when, or never. A record that is not a time is dated by its file.
    [Test]
    public async Task LastSeenTellsEachAddress() {
        string recent = Host(), old = Host(), unknown = Host(), unreadable = Host();
        using Devices devices = new Devices();
        devices.Add("server", ("name", "last-seen-server"), ("ip", $"{recent}; {old}; {unknown}; {unreadable}"));

        using LastSeenRecords records = new LastSeenRecords();
        DateTime threeDaysAgo = DateTime.Now.AddDays(-3);
        records.Seen(recent);
        records.Write(old, threeDaysAgo);
        records.Write(unreadable, "not a time", DateTime.Now.AddDays(-5));

        SignIn(Auth.PopulateAccessPath(["ares:write", "manage hosts:write", "devices:read"]));
        using JsonDocument result = JsonDocument.Parse(ToolResults((await ChatAsync(LOAD_TOOLS, ToolCall("last_seen", new { device = "last-seen-server" }), ANSWER))[^1]).Single());
        JsonElement[] addresses = result.RootElement.GetProperty("addresses").EnumerateArray().ToArray();

        Assert.Multiple(() => {
            Assert.That(result.RootElement.GetProperty("device").GetString(), Is.EqualTo("last-seen-server"));
            Assert.That(addresses.Select(address => address.GetProperty("host").GetString()), Is.EqualTo(new[] { recent, old, unknown, unreadable }));
            Assert.That(addresses[0].GetProperty("ago").GetString(), Is.EqualTo("just now"));
            Assert.That(addresses[1].GetProperty("ago").GetString(), Is.EqualTo("3 days ago"));
            Assert.That(addresses[1].GetProperty("lastSeen").GetString(), Is.EqualTo(threeDaysAgo.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture)));
            Assert.That(addresses[2].GetProperty("lastSeen").GetString(), Is.EqualTo("never"));
            Assert.That(addresses[2].TryGetProperty("ago", out _), Is.False);
            Assert.That(addresses[3].GetProperty("ago").GetString(), Is.EqualTo("5 days ago"));
            Assert.That(result.RootElement.TryGetProperty("message", out _), Is.False);
        });
    }

    //Without a device, the devices none of whose addresses answered for days: those never seen first, then the oldest.
    //A device without an address is never pinged, so it is not listed.
    [Test]
    public async Task LastSeenListsTheDevicesNotSeenForDays() {
        string recent = Host(), stale = Host(), older = Host(), never = Host(), oneOld = Host(), oneRecent = Host();
        using Devices devices = new Devices();
        devices.Add("recent", ("name", "recent-1"), ("ip", recent));
        devices.Add("stale", ("name", "stale-1"), ("ip", stale));
        devices.Add("older", ("name", "older-1"), ("hostname", older));
        devices.Add("never", ("name", "never-1"), ("ip", never));
        devices.Add("both", ("name", "both-1"), ("ip", $"{oneOld}; {oneRecent}"));
        devices.Add("plain", ("name", "plain-1"), ("type", "Workstation"));

        using LastSeenRecords records = new LastSeenRecords();
        records.Seen(recent);
        records.Seen(oneRecent);
        records.Write(stale, DateTime.Now.AddDays(-40));
        records.Write(older, DateTime.Now.AddDays(-100));
        records.Write(oneOld, DateTime.Now.AddDays(-60));

        SignIn(Auth.PopulateAccessPath(["ares:write", "manage hosts:write", "devices:read"]));
        async Task<JsonElement> List(object arguments) =>
            JsonDocument.Parse(ToolResults((await ChatAsync(LOAD_TOOLS, ToolCall("last_seen", arguments), ANSWER))[^1]).Single()).RootElement;

        JsonElement month = await List(new { });
        JsonElement[] unseen = month.GetProperty("devices").EnumerateArray().ToArray();
        JsonElement quarter = await List(new { days = 90 });
        JsonElement all = await List(new { days = 3650 });

        Assert.Multiple(() => {
            Assert.That(month.GetProperty("days").GetInt32(), Is.EqualTo(30));
            Assert.That(unseen.Select(device => device.GetProperty("device").GetString()), Is.EqualTo(new[] { "never-1", "older-1", "stale-1" }));
            Assert.That(month.GetProperty("total").GetInt32(), Is.EqualTo(3));
            Assert.That(unseen[0].GetProperty("lastSeen").GetString(), Is.EqualTo("never"));
            Assert.That(unseen[1].GetProperty("ago").GetString(), Is.EqualTo("100 days ago"));
            Assert.That(quarter.GetProperty("devices").EnumerateArray().Select(device => device.GetProperty("device").GetString()), Is.EqualTo(new[] { "never-1", "older-1" }));
            Assert.That(all.GetProperty("total").GetInt32(), Is.EqualTo(1));
        });
    }

    //Without the devices database, a device is found by its file alone, and the devices are not listed.
    [Test]
    public async Task LastSeenListsTheDevicesOnlyWithTheirDatabase() {
        using Devices devices = new Devices();
        devices.Add("server", ("name", "server-1"), ("ip", Host()));
        SignIn(Auth.PopulateAccessPath(["ares:write", "manage hosts:write"]));

        using JsonDocument list = JsonDocument.Parse(ToolResults((await ChatAsync(LOAD_TOOLS, ToolCall("last_seen", new { }), ANSWER))[^1]).Single());
        using JsonDocument byFile = JsonDocument.Parse(ToolResults((await ChatAsync(LOAD_TOOLS, ToolCall("last_seen", new { device = "server" }), ANSWER))[^1]).Single());

        Assert.Multiple(() => {
            Assert.That(list.RootElement.GetProperty("error").GetString(), Is.EqualTo("Give the device. Listing the devices needs access to the devices database."));
            Assert.That(byFile.RootElement.GetProperty("addresses")[0].GetProperty("lastSeen").GetString(), Is.EqualTo("never"));
        });
    }

    private static string Host() => $"unit-test-host-{Guid.NewGuid():N}";

    //A monitor's uptime and outages over its results: an outage runs from its first failed check to the next good one.
    [Test]
    public void WatchdogMonitorsHaveUptimeAndOutages() {
        string file = $"unit-test-{Guid.NewGuid():N}";
        string dir = Path.Join(Data.DIR_WATCHDOG, $"{file}_");
        Directory.CreateDirectory(dir);

        DateTimeOffset now = DateTimeOffset.UtcNow;
        try {
            short[] results = [10, 12, -1, -1, 11];
            for (int i = 0; i < results.Length; i++) {
                DateTimeOffset time = now.AddMinutes((i - results.Length) * 5);
                using FileStream stream = new FileStream(Path.Join(dir, time.UtcDateTime.ToString(Data.DATE_FORMAT_FILE)), FileMode.Append);
                using BinaryWriter writer = new BinaryWriter(stream);
                writer.Write(time.ToUnixTimeMilliseconds());
                writer.Write(results[i]);
            }

            Watchdog.Watcher watcher = new Watchdog.Watcher { file = file, name = "Web", type = Watchdog.WatcherType.tcp, target = "10.0.0.1", port = 443, enable = true, lastStatus = 11, lastCheck = now.UtcTicks, mutex = new Lock() };
            DateTime from = now.UtcDateTime.AddDays(-7);
            using JsonDocument summary = JsonDocument.Parse(JsonSerializer.Serialize(Ares.WatcherSummary(watcher, from, new DateTimeOffset(from).ToUnixTimeMilliseconds())));
            JsonElement root = summary.RootElement;

            Assert.Multiple(() => {
                Assert.That(root.GetProperty("target").GetString(), Is.EqualTo("10.0.0.1:443"));
                Assert.That(root.GetProperty("status").GetString(), Is.EqualTo("up, 11 ms"));
                Assert.That(root.GetProperty("checks").GetInt32(), Is.EqualTo(5));
                Assert.That(root.GetProperty("uptime").GetDouble(), Is.EqualTo(60));
                Assert.That(root.GetProperty("outages").GetInt32(), Is.EqualTo(1));
                Assert.That(root.GetProperty("lastOutage").GetProperty("minutes").GetInt32(), Is.EqualTo(10));
                Assert.That(Ares.WatcherStatus(Watchdog.WatcherType.http, -503), Is.EqualTo("down, HTTP 503"));
                Assert.That(Ares.WatcherStatus(Watchdog.WatcherType.http, 0), Is.EqualTo("up"));
                Assert.That(Ares.WatcherStatus(Watchdog.WatcherType.tls, -3), Is.EqualTo("certificate expires within 7 days"));
                Assert.That(Ares.WatcherStatus(Watchdog.WatcherType.tls, -5), Is.EqualTo("certificate not trusted"));
                Assert.That(Ares.WatcherStatus(Watchdog.WatcherType.icmp, -1), Is.EqualTo("down"));
                Assert.That(Ares.WatcherStatus(Watchdog.WatcherType.dns, short.MinValue), Is.EqualTo("not checked yet"));
            });
        }
        finally {
            Directory.Delete(dir, true);
        }
    }

    //No monitors is an answer, not an error.
    [Test]
    public async Task WatchdogWithoutMonitorsSaysSo() {
        if (Watchdog.Snapshot().Length > 0) Assert.Ignore("This process has watchdog monitors.");
        SignIn(Auth.PopulateAccessPath(["ares:write", "watchdog:write"]));

        using JsonDocument result = JsonDocument.Parse(ToolResults((await ChatAsync(LOAD_TOOLS, ToolCall("watchdog", new { }), ANSWER))[^1]).Single());
        Assert.Multiple(() => {
            Assert.That(result.RootElement.TryGetProperty("error", out _), Is.False);
            Assert.That(result.RootElement.GetProperty("message").GetString(), Is.EqualTo("There are no watchdog monitors."));
            Assert.That(result.RootElement.GetProperty("monitors").GetArrayLength(), Is.Zero);
        });
    }

    //Issues of at least warning by default, the most severe first, of the entries a name or address matches.
    [Test]
    public void IssuesAreListedBySeverity() {
        Issues.Issue Issue(Issues.SeverityLevel severity, string name, string message) => new Issues.Issue { severity = severity, name = name, identifier = "10.0.0.9", message = message, category = "Test" };
        Issues.Issue[] latest = [
            Issue(Issues.SeverityLevel.warning, "pc-2", "Memory is at 85%"),
            Issue(Issues.SeverityLevel.info, "pc-1", "NIC at 100 Mbps"),
            Issue(Issues.SeverityLevel.critical, "pc-1", "Disk C: is 98% full"),
            Issue(Issues.SeverityLevel.error, "pc-1", "CPU is at 95%")
        ];

        JsonElement Summary(string? filter, string? severity) => JsonDocument.Parse(JsonSerializer.Serialize(Ares.IssuesSummary(latest, false, filter!, severity!))).RootElement;

        Assert.Multiple(() => {
            Assert.That(Summary(null, null).GetProperty("issues").EnumerateArray().Select(issue => issue.GetProperty("issue").GetString()),
                Is.EqualTo(new[] { "Disk C: is 98% full", "CPU is at 95%", "Memory is at 85%" }));
            Assert.That(Summary(null, "info").GetProperty("total").GetInt32(), Is.EqualTo(4));
            Assert.That(Summary("PC-1", "error").GetProperty("total").GetInt32(), Is.EqualTo(2));
            Assert.That(Summary(null, null).GetProperty("counts").GetProperty("critical").GetInt32(), Is.EqualTo(1));
        });
    }

    //Before any scan, the tool says how to start one.
    [Test]
    public async Task IssuesWithoutAScanSaySo() {
        if (Issues.Latest(out _) is not null) Assert.Ignore("A scan ran in this process.");
        SignIn(Auth.PopulateAccessPath(["ares:write", "issues:write"]));

        string result = ToolResults((await ChatAsync(LOAD_TOOLS, ToolCall("issues", new { }), ANSWER))[^1]).Single();
        Assert.That(result, Does.Contain("No issues scan ran since Pro-test started. Start one with scan set to true."));
    }

    //Each saved version against the next: what changed, by whom and when, without passwords. A removed attribute has no time.
    [Test]
    public async Task ChangesAreReadFromTheTimeline() {
        byte[]? key = Configuration.DB_KEY, iv = Configuration.DB_KEY_IV;
        Configuration.DB_KEY = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        Configuration.DB_KEY_IV = System.Security.Cryptography.RandomNumberGenerator.GetBytes(16);
        using Devices devices = new Devices();

        try {
            long t1 = DateTime.UtcNow.AddDays(-10).Ticks, t2 = DateTime.UtcNow.AddDays(-5).Ticks, t3 = DateTime.UtcNow.AddDays(-1).Ticks;
            devices.Add("pc1", t1, "alice", ("name", "pc-1"), ("ip", "10.0.0.5"), ("type", "Workstation"), ("password", "s3cret"));
            devices.Save("pc1", t2, "bob", ("name", "pc-1"), ("ip", "10.0.0.7"), ("type", "Workstation"), ("location", "Room 2"), ("password", "n3w"));
            devices.Save("pc1", t3, "carol", ("name", "pc-1"), ("ip", "10.0.0.7"), ("location", "Room 2"));

            SignIn(Auth.PopulateAccessPath(["ares:write", "devices:read"]));
            string json = ToolResults((await ChatAsync(LOAD_TOOLS, ToolCall("change_history", new { device = "pc-1" }), ANSWER))[^1]).Single();
            using JsonDocument result = JsonDocument.Parse(json);
            JsonElement[] changes = result.RootElement.GetProperty("changes").EnumerateArray().ToArray();
            JsonElement Change(string attribute) => changes.Single(change => change.GetProperty("attribute").GetString() == attribute);

            Assert.Multiple(() => {
                Assert.That(changes.Select(change => change.GetProperty("attribute").GetString()), Is.EquivalentTo(new[] { "ip", "location", "type" }));
                Assert.That(Change("ip").GetProperty("from").GetString(), Is.EqualTo("10.0.0.5"));
                Assert.That(Change("ip").GetProperty("to").GetString(), Is.EqualTo("10.0.0.7"));
                Assert.That(Change("ip").GetProperty("by").GetString(), Is.EqualTo("bob"));
                Assert.That(Change("location").TryGetProperty("from", out _), Is.False, "added");
                Assert.That(Change("type").GetProperty("removed").GetBoolean(), Is.True);
                Assert.That(Change("type").TryGetProperty("at", out _), Is.False);
                Assert.That(json, Does.Not.Contain("password").And.Not.Contain("s3cret").And.Not.Contain("n3w"));
            });
        }
        finally {
            Configuration.DB_KEY = key;
            Configuration.DB_KEY_IV = iv;
        }
    }

    [TestCase("{\"device\":\"pc-1\",\"user\":\"alice\"}", "Give a device or a user.")]
    [TestCase("{}", "Give a device or a user.")]
    [TestCase("{\"user\":\"alice\"}", "You are not authorized to read the users' change history.")]
    public async Task ChangeHistoryNeedsOneEntryAndItsRoute(string arguments, string error) {
        SignIn(Auth.PopulateAccessPath(["ares:write", "devices:read"]));
        string call = $"{{\"message\":{{\"role\":\"assistant\",\"content\":\"\",\"tool_calls\":[{{\"function\":{{\"name\":\"change_history\",\"arguments\":{arguments}}}}}]}},\"done\":true}}";
        using JsonDocument result = JsonDocument.Parse(ToolResults((await ChatAsync(LOAD_TOOLS, call, ANSWER))[^1]).Single());
        Assert.That(result.RootElement.GetProperty("error").GetString(), Is.EqualTo(error));
    }

    //Lifeline files for a test, removed after it.
    private sealed class Lifeline : IDisposable {
        private readonly List<string> dirs = new List<string>();

        public void Write(string type, string name, long time, Action<BinaryWriter> values) {
            string dir = Path.Join(Data.DIR_LIFELINE, type, name);
            if (!dirs.Contains(dir)) dirs.Add(dir);
            Directory.CreateDirectory(dir);

            using FileStream stream = new FileStream(Path.Join(dir, DateTimeOffset.FromUnixTimeMilliseconds(time).UtcDateTime.ToString("yyyyMM")), FileMode.Append);
            using BinaryWriter writer = new BinaryWriter(stream);
            writer.Write(time);
            values(writer);
        }

        public void Dispose() {
            foreach (string dir in dirs) {
                if (Directory.Exists(dir)) Directory.Delete(dir, true);
            }
        }
    }

    //Last seen records for a test, removed after it.
    private sealed class LastSeenRecords : IDisposable {
        private readonly List<string> hosts = new List<string>();

        public LastSeenRecords() => Directory.CreateDirectory(Data.DIR_LASTSEEN);

        public void Seen(string host) {
            hosts.Add(host);
            LastSeen.Seen(host);
        }

        //as LastSeen writes it
        public void Write(string host, DateTime time) => Write(host, time.ToString(Data.DATETIME_FORMAT_LONG), time);

        public void Write(string host, string text, DateTime written) {
            hosts.Add(host);
            File.WriteAllText(RecordOf(host), text);
            File.SetLastWriteTime(RecordOf(host), written);
        }

        private static string RecordOf(string host) => Path.Join(Data.DIR_LASTSEEN, $"{host.ToLower()}.txt");

        public void Dispose() {
            foreach (string host in hosts) File.Delete(RecordOf(host));
        }
    }

    //A devices database for a test, in place of the server's.
    private sealed class Devices : IDisposable {
        private readonly Database? previous = DatabaseInstances.devices;
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("ares-monitoring-devices-");
        private readonly Database devices;

        public Devices() {
            devices = new Database("device", directory.FullName);
            DatabaseInstances.devices = devices;
        }

        public void Add(string file, params (string name, string value)[] attributes) => Add(file, 0, null, attributes);

        public void Add(string file, long date, string? origin, params (string name, string value)[] attributes) =>
            devices.dictionary[file] = new Database.Entry { filename = file, attributes = Attributes(date, origin, attributes), mutex = new Lock() };

        //as the device's window saves it
        public void Save(string file, long date, string origin, params (string name, string value)[] attributes) =>
            devices.Save(file, Attributes(date, origin, attributes), Database.SaveMethod.overwrite, origin);

        private static ConcurrentDictionary<string, Database.Attribute> Attributes(long date, string? origin, (string name, string value)[] attributes) =>
            new ConcurrentDictionary<string, Database.Attribute>(attributes.Select(attribute => KeyValuePair.Create(attribute.name, new Database.Attribute { value = attribute.value, date = date, origin = origin! })));

        public void Dispose() {
            DatabaseInstances.devices = previous;
            directory.Delete(true);
        }
    }

    private void SignIn(HashSet<string> accessPath) {
        Auth.sessions[sessionId] = new Auth.Session {
            access    = new Auth.AccessControl { username = sessionId, authorization = [], accessPath = accessPath },
            ip        = IPAddress.Loopback,
            sessionId = sessionId,
            guid      = Guid.NewGuid(),
            loginDate = DateTime.UtcNow.Ticks,
            ttl       = TimeSpan.TicksPerHour
        };
    }

    //Sends a chat request with the session cookie, and answers each provider request with the next reply.
    private async Task<List<JsonDocument>> ChatAsync(params string[] replies) {
        using HttpClient browser = new HttpClient();
        using HttpRequestMessage chat = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{port}/ares/chat");
        chat.Headers.Add("Cookie", $"{Auth.SESSION_COOKIE}={sessionId}");
        Task<HttpResponseMessage> response = browser.SendAsync(chat);
        HttpListenerContext ctx = await listener.GetContextAsync();

        List<JsonDocument> payloads = new List<JsonDocument>();
        Queue<string> pending = new Queue<string>(replies);
        using HttpClient provider = new HttpClient(new ProviderHandler(body => {
            payloads.Add(JsonDocument.Parse(body));
            return pending.Dequeue();
        }));

        try {
            await Ares.FetchReplyAsync("ollama", "", "test-model", [new("user", "How is the server?")], provider, endpoint: "http://127.0.0.1:11434", ctx: ctx);
            return payloads;
        }
        finally {
            ctx.Response.Close();
            (await response).Dispose();
        }
    }

    private static string ToolCall(string name, object arguments) =>
        $"{{\"message\":{{\"role\":\"assistant\",\"content\":\"\",\"tool_calls\":[{{\"function\":{{\"name\":\"{name}\",\"arguments\":{JsonSerializer.Serialize(arguments)}}}}}]}},\"done\":true}}";

    private static string[] OfferedTools(JsonDocument payload) =>
        payload.RootElement.TryGetProperty("tools", out JsonElement tools)
            ? tools.EnumerateArray().Select(tool => tool.GetProperty("function").GetProperty("name").GetString()!).ToArray()
            : [];

    private static string[] ToolResults(JsonDocument payload) =>
        payload.RootElement.GetProperty("messages").EnumerateArray()
            .Where(message => message.GetProperty("role").GetString() == "tool")
            .Select(message => message.GetProperty("content").GetString()!).ToArray();

    private static int FreePort() {
        using TcpListener probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        return ((IPEndPoint)probe.LocalEndpoint).Port;
    }

    private sealed class ProviderHandler(Func<string, string> respond) : HttpMessageHandler {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) {
            string body = await request.Content!.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body.Length == 0 ? "" : respond(body), Encoding.UTF8) };
        }
    }
}
