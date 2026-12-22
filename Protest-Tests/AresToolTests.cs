using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Protest.Http;
using Protest.Tools;
using System.Net.WebSockets;

namespace Protest.Tests;

using Ares = global::Protest.Ares.Core;

//Ares offers and runs only the tools the signed-in user could also reach through their routes.
[NonParallelizable]
public class AresToolTests {
    //A call to a loader that does not exist, as models make up: it loads every group.
    private const string LOAD_TOOLS = "{\"message\":{\"role\":\"assistant\",\"content\":\"\",\"tool_calls\":[{\"function\":{\"name\":\"tools\",\"arguments\":{}}}]},\"done\":true}";
    private const string PORT_SCAN  = "{\"message\":{\"role\":\"assistant\",\"content\":\"\",\"tool_calls\":[{\"function\":{\"name\":\"port_scan\",\"arguments\":{\"host\":\"127.0.0.1\"}}}]},\"done\":true}";
    private const string ANSWER     = "{\"message\":{\"role\":\"assistant\",\"content\":\"Done.\"},\"done\":true}";
    private const string SNMP_GET   = "{\"message\":{\"role\":\"assistant\",\"content\":\"\",\"tool_calls\":[{\"function\":{\"name\":\"snmp_get\",\"arguments\":{\"target\":\"127.0.0.1\",\"oid\":\"1.3.6.1.2.1.1.5.0\",\"profile\":\"Core switches\"}}}]},\"done\":true}";

    private static readonly string[] NETWORK_TOOLS = ["dns_lookup", "ping", "arp_ping", "mdns_lookup", "traceroute", "port_scan", "ip_discovery", "mac_lookup", "ntp"];

    //The ones that load with the shells, and the loader of the others.
    private static readonly string[] SHELL_CHECKS = ["dns_lookup", "ping", "traceroute", "port_scan", "load_network"];

    private HttpListener listener = null!;
    private int port;
    private Func<Protest.Ares.TokenUsage, Task>? onUsage; //for the next chat
    private Func<Ares.ToolResult, Task>? onTool;          //for the next chat
    private bool backdoor;
    private string sessionId = String.Empty;
    private string userText = "Ping 127.0.0.1"; //the user's message

    //The tool checks need a real request context. Starting a listener is slow, so the tests share one.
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
        //The chat request comes from loopback, the backdoor would let it through without a session.
        backdoor = Configuration.backdoor;
        Configuration.backdoor = false;
        sessionId = $"unit-test-{Guid.NewGuid()}";
        userText = "Ping 127.0.0.1";
    }

    [TearDown]
    public void TearDown() {
        Configuration.backdoor = backdoor;
        Auth.sessions.TryRemove(sessionId, out _);
    }

    [Test]
    public async Task NetworkUtilitiesAccessOffersEveryTool() {
        SignIn(Auth.PopulateAccessPath(["ares:write", "network utilities:write"]));
        List<JsonDocument> payloads = await ChatAsync(LOAD_TOOLS, ANSWER);

        Assert.Multiple(() => {
            Assert.That(payloads, Has.Count.EqualTo(2));
            Assert.That(OfferedTools(payloads[0]), Is.EqualTo(new[] { "load_network" }));
            Assert.That(GatewayDescription(payloads[0]), Does.Contain(String.Join(", ", NETWORK_TOOLS)));
            Assert.That(OfferedTools(payloads[1]), Is.EquivalentTo(NETWORK_TOOLS));
        });
    }

    //Every API call of a response is counted on its own: the one that only asked for tools, each round of tools, and the answer.
    [Test]
    public async Task UsageIsCountedForEveryCall() {
        SignIn(Auth.PopulateAccessPath(["ares:write", "network utilities:write"]));
        List<Protest.Ares.TokenUsage> usages = [];
        onUsage = usage => { usages.Add(usage); return Task.CompletedTask; };

        static string Counted(string reply, int input, int output) => reply[..^1] + $",\"prompt_eval_count\":{input},\"eval_count\":{output}}}";
        try {
            await ChatAsync(Counted(LOAD_TOOLS, 120, 8), Counted(ToolCall("dns_lookup", "{\"query\":\"localhost\"}"), 300, 15), ANSWER);
        }
        finally {
            onUsage = null;
        }

        Assert.Multiple(() => {
            Assert.That(usages, Has.Count.EqualTo(3), "one for each call");
            Assert.That(usages[0], Is.EqualTo(new Protest.Ares.TokenUsage(120, 8)));
            Assert.That(usages[1], Is.EqualTo(new Protest.Ares.TokenUsage(300, 15)));
            Assert.That(usages[2].Estimated, Is.True, "the answer reported no usage");
            Assert.That(usages[2].Input, Is.GreaterThan(300), "the request carries the tool round");
        });
    }

    [Test]
    public async Task EachToolFollowsItsOwnRoute() {
        SignIn(["/ares/chat", "/tools/bulkping", "/ws/traceroute"]);
        List<JsonDocument> payloads = await ChatAsync(LOAD_TOOLS, ANSWER);
        string[] denied = NETWORK_TOOLS.Except(["ping", "traceroute"]).ToArray();

        Assert.Multiple(() => {
            Assert.That(payloads, Has.Count.EqualTo(2));
            Assert.That(OfferedTools(payloads[0]), Is.EqualTo(new[] { "load_network" }));
            foreach (string tool in denied) {
                Assert.That(GatewayDescription(payloads[0]), Does.Not.Contain(tool));
            }
            Assert.That(OfferedTools(payloads[1]), Is.EquivalentTo(new[] { "ping", "traceroute" }));
        });
    }

    //Each group is a loader until a request needs it, and loading one leaves the others as they are.
    [Test]
    public async Task GroupsLoadOnlyWhenNeeded() {
        SignIn(Auth.PopulateAccessPath(["ares:write", "network utilities:write", "devices:read"]));
        List<JsonDocument> payloads = await ChatAsync(ToolCall("load_database", "{}"), ANSWER);

        Assert.Multiple(() => {
            Assert.That(OfferedTools(payloads[0]), Is.EqualTo(new[] { "load_network", "load_database", "load_monitoring", "load_reports" }));
            Assert.That(OfferedTools(payloads[1]), Is.EqualTo(new[] { "load_network", "search_devices", "load_monitoring", "load_reports" }));
        });
    }

    //The groups of tools used earlier in the conversation start loaded, the others are loaders.
    [Test]
    public async Task UsedGroupsStartLoaded() {
        SignIn(Auth.PopulateAccessPath(["ares:write", "network utilities:write", "devices:read"]));
        List<JsonDocument> payloads = await ChatAsync(null, ["ping"], ANSWER);

        Assert.That(OfferedTools(payloads[0]), Is.EqualTo((string[])[.. SHELL_CHECKS, "load_database", "load_monitoring", "load_reports"]));
    }

    //A shell can also ping, so the network checks load with the shells, whether these start loaded or load during the request.
    [Test]
    public async Task NetworkToolsLoadWithTheShells() {
        SignIn(Auth.PopulateAccessPath(["ares:write", "network utilities:write", "devices:read", "terminal:write"]));
        List<JsonDocument> earlier = await ChatAsync(null, ["terminal_session"], ANSWER);
        List<JsonDocument> loading = await ChatAsync(ToolCall("load_remote_access", "{}"), ANSWER);

        string[] expected = [.. SHELL_CHECKS, "load_database", "terminal_command", "terminal_session", "load_monitoring", "load_reports"];
        Assert.Multiple(() => {
            Assert.That(OfferedTools(earlier[0]), Is.EqualTo(expected));
            Assert.That(OfferedTools(loading[0]), Is.EqualTo(new[] { "load_network", "load_database", "load_remote_access", "load_monitoring", "load_reports" }));
            Assert.That(OfferedTools(loading[1]), Is.EqualTo(expected));
        });
    }

    [Test]
    public async Task RemoteAccessLoadsByType() {
        SignIn(Auth.PopulateAccessPath(["ares:write", "network utilities:write", "terminal:write", "secure shell:write", "telnet:write", "vnc:write"]));
        List<JsonDocument> payloads = await ChatAsync(ToolCall("load_remote_access", "{\"types\":[\"ssh\"]}"), ToolCall("load_remote_access", "{\"types\":\"telnet, terminal\"}"), ToolCall("load_remote_access", "{}"), ANSWER);
        JsonDocument later = (await ChatAsync(null, ["ssh_session"], ANSWER))[0];

        string[] ssh = ["ssh_command", "ssh_session"], telnet = ["telnet_command", "telnet_session"], terminal = ["terminal_command", "terminal_session"];
        string loader = ToolDescription(payloads[0], "load_remote_access");

        Assert.Multiple(() => {
            Assert.That(OfferedTools(payloads[0]), Is.EqualTo(new[] { "load_network", "load_remote_access" }));
            Assert.That(LoaderTypes(payloads[0]), Is.EqualTo(new[] { "terminal", "ssh", "telnet", "desktop" }));
            Assert.That(loader, Does.Contain("ssh, for Linux, Unix and network devices (ssh_command, ssh_session)").And.Contain("remote_desktop opens a device's RDP"));
            Assert.That(loader.Split("never ask the user for a username or password"), Has.Length.EqualTo(2), "told once for all the types");

            Assert.That(OfferedTools(payloads[1]), Is.EqualTo((string[])[.. SHELL_CHECKS, .. ssh, "load_remote_access"]));
            Assert.That(LoaderTypes(payloads[1]), Is.EqualTo(new[] { "terminal", "telnet", "desktop" }), "the ones left");
            Assert.That(ToolDescription(payloads[1], "load_remote_access"), Does.Not.Contain("ssh_session"));

            Assert.That(OfferedTools(payloads[2]), Is.EqualTo((string[])[.. SHELL_CHECKS, .. terminal, .. ssh, .. telnet, "load_remote_access"]), "as text too");
            Assert.That(LoaderTypes(payloads[2]), Is.Empty, "one left needs no type");
            Assert.That(OfferedTools(payloads[3]), Is.EqualTo((string[])[.. SHELL_CHECKS, .. terminal, .. ssh, .. telnet, "remote_desktop"]));

            Assert.That(OfferedTools(later), Is.EqualTo(OfferedTools(payloads[1])), "a later request starts with the types used before, not with all");
        });
    }

    //A loader call that names no type left to load is not left without tools: it loads the others.
    [TestCase("{}")]
    [TestCase("{\"types\":[]}")]
    [TestCase("{\"types\":[\"rlogin\"]}")]
    [TestCase("{\"types\":[\"ssh\"]}")] //loaded already
    [TestCase("{\"types\":7}")]
    public async Task AnUnclearRemoteAccessTypeLoadsTheOthers(string arguments) {
        SignIn(Auth.PopulateAccessPath(["ares:write", "terminal:write", "secure shell:write", "telnet:write"]));
        List<JsonDocument> payloads = await ChatAsync(null, ["ssh_session"], ToolCall("load_remote_access", arguments), ANSWER);

        Assert.Multiple(() => {
            Assert.That(OfferedTools(payloads[0]), Is.EqualTo(new[] { "ssh_command", "ssh_session", "load_remote_access" }));
            Assert.That(OfferedTools(payloads[1]), Is.EqualTo(new[] { "terminal_command", "terminal_session", "ssh_command", "ssh_session", "telnet_command", "telnet_session" }));
        });
    }

    //Models load a group by its name: one named for tools in general was loaded for requests that had nothing to do with it.
    [Test]
    public async Task LoadersAreNamedForWhatTheyLoad() {
        SignIn(Auth.PopulateAccessPath(["ares:write", "snmp polling:write"]));
        List<JsonDocument> payloads = await ChatAsync(ANSWER);
        Assert.That(OfferedTools(payloads[0]), Is.EqualTo(new[] { "load_snmp_logs" }));
    }

    //The network checks the shells do not point to stay with their loader, which then lists only them.
    [Test]
    public async Task TheOtherNetworkToolsLoadWhenAskedFor() {
        SignIn(Auth.PopulateAccessPath(["ares:write", "network utilities:write", "secure shell:write"]));
        List<JsonDocument> payloads = await ChatAsync(null, ["ssh_session"], ToolCall("load_network", "{}"), ANSWER);

        Assert.Multiple(() => {
            Assert.That(OfferedTools(payloads[0]), Is.EqualTo((string[])[.. SHELL_CHECKS, "ssh_command", "ssh_session"]));
            Assert.That(ToolDescription(payloads[0], "load_network"), Does.Contain("callable: arp_ping, mdns_lookup, ip_discovery, mac_lookup, ntp."));
            Assert.That(OfferedTools(payloads[1]), Is.EqualTo((string[])[.. NETWORK_TOOLS, "ssh_command", "ssh_session"]));
        });
    }

    //A shell could do the network checks too, so their loader asks for them first. The others ask to be called only when the request needs them.
    [Test]
    public async Task OnlyTheNetworkLoaderComesBeforeOtherTools() {
        SignIn(Auth.PopulateAccessPath(["ares:write", "network utilities:write", "devices:read", "snmp polling:write", "secure shell:write", "infrastructure:write"]));
        JsonDocument payload = (await ChatAsync(ANSWER))[0];
        string[] loaders = OfferedTools(payload);

        Assert.Multiple(() => {
            Assert.That(loaders, Is.EqualTo(new[] { "load_network", "load_database", "load_snmp_logs", "load_remote_access", "load_monitoring", "load_infrastructure", "load_reports" }));
            Assert.That(loaders.Where(name => ToolDescription(payload, name).Contains("even if another tool could do it too")), Is.EqualTo(new[] { "load_network" }));
            Assert.That(loaders.Where(name => ToolDescription(payload, name).Contains("only when the request needs one of these tools")), Is.EqualTo(loaders.Skip(1)));
        });
    }

    //WMI is one more way into a Windows host: it loads with WinRM, and not with SNMP and the logs.
    [Test]
    [Platform("Win")]
    public async Task WmiLoadsWithWinRm() {
        SignIn(Auth.PopulateAccessPath(["ares:write", "wmi:write", "snmp polling:write", "remote shell:write", "secure shell:write"]));
        List<JsonDocument> payloads = await ChatAsync(ToolCall("load_remote_access", "{\"types\":[\"winrm\"]}"), ANSWER);

        Assert.Multiple(() => {
            Assert.That(ToolDescription(payloads[0], "load_remote_access"), Does.Contain("winrm, for Windows hosts (winrm_command, winrm_session, wmi_query)"));
            Assert.That(ToolDescription(payloads[0], "load_snmp_logs"), Does.Not.Contain("wmi").IgnoreCase);
            Assert.That(OfferedTools(payloads[1]), Is.EqualTo(new[] { "load_snmp_logs", "winrm_command", "winrm_session", "wmi_query", "load_remote_access" }));
        });
    }

    //A model that calls a tool it has in the same reply as a loader is not asked again for it: the call runs, and the next round has the loaded tools.
    //Each provider gets a result for every call, the loader's too.
    [TestCase("openai")]
    [TestCase("anthropic")]
    [TestCase("xai")]
    [TestCase("google")]
    [TestCase("ollama")]
    public async Task CallsNextToALoaderRun(string type) {
        SignIn(Auth.PopulateAccessPath(["ares:write", "network utilities:write", "terminal:write", "secure shell:write"]));
        const string TYPES = "{\"types\":[\"ssh\"]}", MAC = "{\"query\":\"00:1A:2B:3C:4D:5E\"}";
        string text(string json) => JsonSerializer.Serialize(json);
        string both = type switch {
            "openai"    => $"{{\"output\":[{{\"type\":\"function_call\",\"call_id\":\"load_1\",\"name\":\"load_remote_access\",\"arguments\":{text(TYPES)}}},{{\"type\":\"function_call\",\"call_id\":\"mac_1\",\"name\":\"mac_lookup\",\"arguments\":{text(MAC)}}}]}}",
            "anthropic" => $"{{\"content\":[{{\"type\":\"tool_use\",\"id\":\"load_1\",\"name\":\"load_remote_access\",\"input\":{TYPES}}},{{\"type\":\"tool_use\",\"id\":\"mac_1\",\"name\":\"mac_lookup\",\"input\":{MAC}}}]}}",
            "ollama"    => ToolCalls(("load_remote_access", TYPES), ("mac_lookup", MAC)),
            _           => $"{{\"choices\":[{{\"message\":{{\"role\":\"assistant\",\"content\":null,\"tool_calls\":[{{\"id\":\"load_1\",\"type\":\"function\",\"function\":{{\"name\":\"load_remote_access\",\"arguments\":{text(TYPES)}}}}},{{\"id\":\"mac_1\",\"type\":\"function\",\"function\":{{\"name\":\"mac_lookup\",\"arguments\":{text(MAC)}}}}}]}}}}]}}"
        };
        string answer = type is "xai" or "google" ? "{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"Done.\"}}]}" : Answer(type, "Done.");

        (List<JsonDocument> payloads, string reply) = await RoundsAsync(type, null, both, answer);
        JsonElement next = payloads[^1].RootElement;

        //the results, in the order of the calls, and the calls they answer where the provider names them
        (string? id, string result)[] results = type switch {
            "openai"    => next.GetProperty("input").EnumerateArray().Where(item => item.TryGetProperty("type", out JsonElement kind) && kind.GetString() == "function_call_output")
                .Select(item => (item.GetProperty("call_id").GetString(), item.GetProperty("output").GetString()!)).ToArray(),
            "anthropic" => next.GetProperty("messages").EnumerateArray().Last().GetProperty("content").EnumerateArray()
                .Select(item => (item.GetProperty("tool_use_id").GetString(), item.GetProperty("content").GetString()!)).ToArray(),
            _           => next.GetProperty("messages").EnumerateArray().Where(message => message.GetProperty("role").GetString() == "tool")
                .Select(message => (message.TryGetProperty("tool_call_id", out JsonElement id) ? id.GetString() : null, message.GetProperty("content").GetString()!)).ToArray()
        };
        string tools = next.GetProperty("tools").GetRawText();

        Assert.Multiple(() => {
            Assert.That(payloads, Has.Count.EqualTo(2), "no round is spent on asking again");
            Assert.That(reply, Is.EqualTo("Done."));
            Assert.That(results, Has.Length.EqualTo(2));
            Assert.That(results[0].result, Does.Contain("can be called now"));
            Assert.That(results[1].result, Does.Not.Contain("can be called now").And.Not.Contain("error"));
            if (type != "ollama") Assert.That(results.Select(result => result.id), Is.EqualTo(new[] { "load_1", "mac_1" }));
            Assert.That(tools, Does.Contain("\"ssh_session\""), "the loaded type is ready");
        });
    }

    //A call to a tool the model only knows by name, next to its loader, waits: asked again, the model has read how the tool works.
    [Test]
    public async Task CallsToToolsNotLoadedYetAreAskedAgain() {
        SignIn(Auth.PopulateAccessPath(["ares:write", "network utilities:write", "devices:read"]));
        List<JsonDocument> payloads = await ChatAsync(ToolCalls(("load_database", "{}"), ("search_devices", "{\"keyword\":\"pc\"}")), ANSWER);

        Assert.Multiple(() => {
            Assert.That(payloads, Has.Count.EqualTo(2));
            Assert.That(ToolResults(payloads[1]), Is.Empty);
            Assert.That(OfferedTools(payloads[1]), Does.Contain("search_devices"));
        });
    }

    //One called next to another group's loader loads too: the model was not given its description, and has no loader left to call for it.
    [Test]
    public async Task ToolsCalledNextToAnotherLoaderLoadToo() {
        SignIn(Auth.PopulateAccessPath(["ares:write", "devices:read", "secure shell:write"]));
        List<JsonDocument> payloads = await ChatAsync(ToolCalls(("load_remote_access", "{}"), ("search_devices", "{\"keyword\":\"pc\"}")), ANSWER);

        Assert.Multiple(() => {
            Assert.That(payloads, Has.Count.EqualTo(2));
            Assert.That(ToolResults(payloads[1]), Is.Empty);
            Assert.That(OfferedTools(payloads[1]), Does.Contain("search_devices").And.Contain("ssh_session"));
        });
    }

    //A loader called again once its tools are there says so, and the response goes on.
    [Test]
    public async Task LoadersCalledAgainDoNotFailTheResponse() {
        SignIn(Auth.PopulateAccessPath(["ares:write", "network utilities:write"]));
        List<JsonDocument> payloads = await ChatAsync(null, ["ping", "mac_lookup"], ToolCall("load_network", "{}"), ANSWER);

        Assert.Multiple(() => {
            Assert.That(payloads, Has.Count.EqualTo(2));
            Assert.That(ToolResults(payloads[1]).Single(), Does.Contain("can be called now"));
        });
    }

    //Loading one group at a time takes a round for each: the loaders ask for all the request needs at once.
    [Test]
    public async Task LoadersAskToBeCalledTogether() {
        SignIn(Auth.PopulateAccessPath(["ares:write", "network utilities:write", "secure shell:write"]));
        List<JsonDocument> payloads = await ChatAsync(ToolCalls(("load_network", "{}"), ("load_remote_access", "{}")), ANSWER);

        Assert.Multiple(() => {
            Assert.That(ToolDescription(payloads[0], "load_remote_access"), Does.Contain("in the same reply as the other loaders and ready tools the request needs"));
            Assert.That(OfferedTools(payloads[1]), Is.EqualTo((string[])[.. NETWORK_TOOLS, "ssh_command", "ssh_session"]));
        });
    }

    //The types the remote access loader takes.
    private static string[] LoaderTypes(JsonDocument payload) => payload.RootElement.GetProperty("tools").EnumerateArray().Select(tool => tool.GetProperty("function"))
        .First(tool => tool.GetProperty("name").GetString() == "load_remote_access").GetProperty("parameters").GetProperty("properties") is JsonElement properties
            && properties.TryGetProperty("types", out JsonElement types)
                ? types.GetProperty("items").GetProperty("enum").EnumerateArray().Select(type => type.GetString()!).ToArray()
                : [];

    //The shells point to the network tools that do what a command could, only to the ones the user has: a call to another tool fails the response.
    [Test]
    public async Task ShellsPointToTheUsersNetworkTools() {
        SignIn(Auth.PopulateAccessPath(["ares:write", "network utilities:write", "terminal:write"]));
        string with = ToolDescription((await ChatAsync(null, ["terminal_command"], ANSWER))[0], "terminal_command");

        SignIn(Auth.PopulateAccessPath(["ares:write", "terminal:write"]));
        string without = ToolDescription((await ChatAsync(null, ["terminal_command"], ANSWER))[0], "terminal_command");

        Assert.Multiple(() => {
            Assert.That(with, Does.Contain("For a check Pro-test has a tool for (ping, dns_lookup, traceroute, port_scan)"));
            Assert.That(without, Does.Not.Contain("For a check Pro-test has a tool for"));
        });
    }

    //Pro-test's resolvers put an answer's data in its name, and models read that as the owner: they get it as data.
    //DNS over HTTPS answers name the owner and have their data already.
    [Test]
    public void DnsAnswersGiveTheirData() {
        static string Shape(string json) => Encoding.UTF8.GetString(Ares.DnsAnswers(Encoding.UTF8.GetBytes(json)));

        Assert.Multiple(() => {
            Assert.That(Shape("{\"req\":[1],\"res\":[2],\"answer\":[{\"type\":\"A\",\"name\":\"192.0.2.1\",\"ttl\":\"299\"}]}"),
                Is.EqualTo("{\"answer\":[{\"type\":\"A\",\"ttl\":\"299\",\"data\":\"192.0.2.1\"}]}"));
            Assert.That(Shape("{\"answer\":[{\"name\":\"example.com.\",\"type\":1,\"data\":\"192.0.2.1\"}]}"),
                Is.EqualTo("{\"answer\":[{\"name\":\"example.com.\",\"type\":1,\"data\":\"192.0.2.1\"}]}"));
        });
    }

    //WMI and Active Directory are Windows APIs, other servers do not offer them to anyone.
    [TestCase("snmp polling:write", new[] { "snmp_get", "snmp_walk" })]
    [TestCase("wmi:write", new[] { "wmi_query" })]
    [TestCase("syslog:write", new[] { "syslog", "create_report" })]
    [TestCase("snmp traps:write", new[] { "snmp_traps", "create_report" })]
    [TestCase("windows events:write", new[] { "windows_events", "create_report" })]
    [TestCase("devices:read", new[] { "search_devices", "change_history", "create_report" })]
    [TestCase("users:read", new[] { "search_users", "change_history", "create_report" })]
    [TestCase("terminal:write", new[] { "terminal_command", "terminal_session" })]
    [TestCase("secure shell:write", new[] { "ssh_command", "ssh_session" })]
    [TestCase("telnet:write", new[] { "telnet_command", "telnet_session" })]
    [TestCase("serial console:write", new[] { "serial_command", "serial_session" })]
    [TestCase("remote shell:write", new[] { "winrm_command", "winrm_session" })]
    [TestCase("rdp:write", new[] { "remote_desktop" })]
    [TestCase("vnc:write", new[] { "remote_desktop" })]
    [TestCase("rustdesk:write", new[] { "remote_desktop" })]
    [TestCase("manage hosts:write", new[] { "device_history", "last_seen", "wake_device", "create_report" })]
    [TestCase("manage users:write", new[] { "user_lockout" })]
    [TestCase("infrastructure:write", new[] { "network_zones", "dhcp_ranges", "create_report" })]
    public async Task EachPermissionOffersItsTools(string permission, string[] tools) {
        string[] expected = tools.Where(tool => !(tool is "wmi_query" or "user_lockout" || tool.StartsWith("winrm_")) || OperatingSystem.IsWindows()).ToArray();
        SignIn(Auth.PopulateAccessPath(["ares:write", permission]));

        List<JsonDocument> payloads = await ChatAsync(expected.Length > 0 ? [LOAD_TOOLS, ANSWER] : [ANSWER]);

        Assert.That(OfferedTools(payloads[^1]), Is.EquivalentTo(expected));
    }

    //Saved SNMP profiles hold credentials. The SNMP polling window lists them only to users who can read the profiles.
    [TestCase(false, "You are not authorized to use the saved SNMP profiles.")]
    [TestCase(true, "No SNMP profile is named Core switches")]
    public async Task SnmpProfilesFollowTheirOwnRoute(bool readProfiles, string expected) {
        //a device's address, as a profile's credentials go to one without asking
        using Devices devices = new Devices();
        devices.Add("local", ("name", "local"), ("ip", "127.0.0.1"));

        HashSet<string> access = Auth.PopulateAccessPath(["ares:write", "snmp polling:write"]);
        if (readProfiles) {
            access.Add("/config/snmpprofiles/list");
        }
        SignIn(access);

        List<JsonDocument> payloads = await ChatAsync(LOAD_TOOLS, SNMP_GET, ANSWER);
        string[] results = ToolResults(payloads[^1]);

        Assert.Multiple(() => {
            Assert.That(results, Has.Length.EqualTo(1));
            Assert.That(results.FirstOrDefault(), Does.Contain(expected));
        });
    }

    //30 warnings and 5 notices, a second apart. Like the syslog window, notices are left out unless asked for.
    [TestCase("{}", 20, true, "Warning")]
    [TestCase("{\"limit\":40}", 30, false, "Warning")]
    [TestCase("{\"severity\":\"notice\"}", 5, false, "Notice")]
    public async Task LogsReadTheNewestEntries(string arguments, int count, bool more, string severity) {
        string device = $"unit-test-{Guid.NewGuid()}";
        string date = DateTime.UtcNow.ToString(Data.DATE_FORMAT_FILE);
        string day = DateTime.UtcNow.ToString("yyyy-MM-dd");
        IEnumerable<string> lines = Enumerable.Range(0, 35).Select(i =>
            $"{day} 00:{i / 60:00}:{i % 60:00}.000\t{(i < 30 ? 4 : 5)}\t1\t10.0.0.9\tcore-sw1\tapp\t-\t-\t-\tMessage {i}");

        Directory.CreateDirectory(Path.Join(Data.DIR_SYSLOG, device));
        File.WriteAllLines(Path.Join(Data.DIR_SYSLOG, device, $"{date}.log"), lines);

        try {
            SignIn(Auth.PopulateAccessPath(["ares:write", "syslog:write"]));
            string call = ToolCall("syslog", arguments.Insert(1, $"\"device\":\"{device}\"{(arguments == "{}" ? "" : ",")}"));

            using JsonDocument result = JsonDocument.Parse(ToolResults((await ChatAsync(LOAD_TOOLS, call, ANSWER))[^1]).Single());
            JsonElement[] entries = result.RootElement.GetProperty("entries").EnumerateArray().ToArray();
            string[] times = entries.Select(entry => entry.GetProperty("time").GetString()!).ToArray();

            Assert.Multiple(() => {
                Assert.That(entries, Has.Length.EqualTo(count));
                Assert.That(times, Is.EqualTo(times.OrderDescending(StringComparer.Ordinal)), "newest first");
                Assert.That(entries.Select(entry => entry.GetProperty("severity").GetString()), Is.All.EqualTo(severity));
                Assert.That(entries.Select(entry => entry.GetProperty("device").GetString()), Is.All.EqualTo(device), "named by its folder without access to the devices");
                Assert.That(result.RootElement.GetProperty("more").GetBoolean(), Is.EqualTo(more));
            });
        }
        finally {
            Directory.Delete(Path.Join(Data.DIR_SYSLOG, device), true);
        }
    }

    [Test]
    public async Task LogsReportDevicesWithoutEntries() {
        SignIn(Auth.PopulateAccessPath(["ares:write", "syslog:write"]));
        string results = ToolResults((await ChatAsync(LOAD_TOOLS, ToolCall("syslog", "{\"device\":\"no-such-device\"}"), ANSWER))[^1]).Single();
        Assert.That(results, Does.Contain("no entries stored for no-such-device"));
    }

    //One line of each log, as its listener writes it, and some of the fields Ares reads from it.
    [TestCase("syslog", "3\t4\t10.0.0.9\tcore-sw1\tsshd\t-\t-\t-\tFailed password\\tfor root",
        "{\"severity\":\"Error\",\"facility\":\"auth\",\"source\":\"10.0.0.9\",\"hostname\":\"core-sw1\",\"app\":\"sshd\",\"message\":\"Failed password\\tfor root\"}")]
    [TestCase("snmp_traps", "1\t2c\t10.0.0.9\ttrap\t\t1.3.6.1.6.3.1.1.5.3\t12345600\t\t[[\"1.3.6.1.2.1.2.2.1.1.3\",\"Integer32\",\"3\"]]",
        "{\"severity\":\"Major\",\"version\":\"2c\",\"pdu\":\"trap\",\"oid\":\"1.3.6.1.6.3.1.1.5.3\",\"uptime\":\"1.10:17:36\",\"variables\":[{\"oid\":\"1.3.6.1.2.1.2.2.1.1.3\",\"type\":\"Integer32\",\"value\":\"3\"}]}")]
    [TestCase("windows_events", "1\tSystem\t4242\tService Control Manager\t7031\tNone\tThe Spooler service terminated unexpectedly.",
        "{\"severity\":\"Error\",\"log\":\"System\",\"record\":\"4242\",\"source\":\"Service Control Manager\",\"eventId\":\"7031\",\"message\":\"The Spooler service terminated unexpectedly.\"}")]
    public async Task EachLogReadsItsFields(string tool, string fields, string expected) {
        (string root, string permission) = tool switch {
            "syslog"     => (Data.DIR_SYSLOG, "syslog:write"),
            "snmp_traps" => (Data.DIR_SNMP_TRAPS, "snmp traps:write"),
            _            => (Data.DIR_WIN_EVENTS, "windows events:write")
        };

        string device = $"unit-test-{Guid.NewGuid()}";
        DateTime now = DateTime.UtcNow;
        Directory.CreateDirectory(Path.Join(root, device));
        File.WriteAllText(Path.Join(root, device, $"{now.ToString(Data.DATE_FORMAT_FILE)}.log"), $"{now:yyyy-MM-dd HH:mm:ss.fff}\t{fields}\n");

        try {
            SignIn(Auth.PopulateAccessPath(["ares:write", permission]));
            string results = ToolResults((await ChatAsync(LOAD_TOOLS, ToolCall(tool, $"{{\"device\":\"{device}\"}}"), ANSWER))[^1]).Single();

            using JsonDocument result = JsonDocument.Parse(results);
            JsonElement entry = result.RootElement.GetProperty("entries").EnumerateArray().Single();
            using JsonDocument wanted = JsonDocument.Parse(expected);

            Assert.Multiple(() => {
                Assert.That(entry.GetProperty("time").GetString(), Is.EqualTo($"{now:yyyy-MM-ddTHH:mm:ss.fff}Z"));
                foreach (JsonProperty property in wanted.RootElement.EnumerateObject()) {
                    Assert.That(entry.TryGetProperty(property.Name, out JsonElement value) ? value.GetRawText() : null, Is.EqualTo(property.Value.GetRawText()), property.Name);
                }
            });
        }
        finally {
            Directory.Delete(Path.Join(root, device), true);
        }
    }

    //Like the find box of the Devices window: each word in one of the attributes, and the type filter is the whole value.
    //Passwords are neither searched nor returned.
    [TestCase("{\"keyword\":\"core 10.0.0\"}", new[] { "core-sw1" }, 1)]
    [TestCase("{\"keyword\":\"CORE\"}", new[] { "core-sw1", "printer-3" }, 2)]
    [TestCase("{\"keyword\":\"s3cret\"}", new string[0], 0)]
    [TestCase("{\"type\":\"firewall\"}", new[] { "fw-edge" }, 1)]
    [TestCase("{\"limit\":2}", new[] { "core-sw1", "fw-edge" }, 3)]
    public async Task DevicesAreSearchedLikeTheirWindow(string arguments, string[] names, int total) {
        Database? previous = DatabaseInstances.devices;
        DirectoryInfo directory = Directory.CreateTempSubdirectory("ares-devices-");
        Database devices = new Database("device", directory.FullName);
        void Add(string file, params (string name, string value)[] attributes) =>
            devices.dictionary[file] = new Database.Entry {
                filename   = file,
                attributes = new ConcurrentDictionary<string, Database.Attribute>(attributes.Select(attribute => KeyValuePair.Create(attribute.name, new Database.Attribute { value = attribute.value }))),
                mutex      = new Lock()
            };

        Add("1", ("name", "core-sw1"), ("type", "Switch"), ("ip", "10.0.0.2"), ("password", "s3cret"), ("ssh password", "s3cret"));
        Add("2", ("name", "fw-edge"), ("type", "Firewall"), ("ip", "10.0.0.1"));
        Add("3", ("name", "printer-3"), ("type", "Printer"), ("ip", "10.0.1.3"), ("location", "Core room"));

        try {
            DatabaseInstances.devices = devices;
            SignIn(Auth.PopulateAccessPath(["ares:write", "devices:read"]));

            string results = ToolResults((await ChatAsync(LOAD_TOOLS, ToolCall("search_devices", arguments), ANSWER))[^1]).Single();
            using JsonDocument result = JsonDocument.Parse(results);
            JsonElement[] entries = result.RootElement.GetProperty("entries").EnumerateArray().ToArray();

            Assert.Multiple(() => {
                Assert.That(entries.Select(entry => entry.GetProperty("attributes").GetProperty("name").GetString()), Is.EqualTo(names));
                Assert.That(result.RootElement.GetProperty("total").GetInt32(), Is.EqualTo(total));
                Assert.That(results, Does.Not.Contain("password").And.Not.Contain("s3cret"));
            });
        }
        finally {
            DatabaseInstances.devices = previous;
            directory.Delete(true);
        }
    }

    [Test]
    public async Task DatabaseSearchReturnsTheAttributesAskedFor() {
        Database? previous = DatabaseInstances.users;
        DirectoryInfo directory = Directory.CreateTempSubdirectory("ares-users-");
        Database users = new Database("user", directory.FullName);
        users.dictionary["1"] = new Database.Entry {
            filename   = "1",
            attributes = new ConcurrentDictionary<string, Database.Attribute>(new Dictionary<string, Database.Attribute> {
                ["first name"] = new Database.Attribute { value = "Ada" },
                ["username"]   = new Database.Attribute { value = "ada" },
                ["e-mail"]     = new Database.Attribute { value = "ada@example.com" },
                ["password"]   = new Database.Attribute { value = "s3cret" }
            }),
            mutex = new Lock()
        };

        try {
            DatabaseInstances.users = users;
            SignIn(Auth.PopulateAccessPath(["ares:write", "users:read"]));

            string results = ToolResults((await ChatAsync(LOAD_TOOLS, ToolCall("search_users", "{\"keyword\":\"ada\",\"attributes\":\"username, E-mail, password\"}"), ANSWER))[^1]).Single();
            using JsonDocument result = JsonDocument.Parse(results);

            Assert.That(result.RootElement.GetProperty("entries")[0].GetProperty("attributes").EnumerateObject().Select(attribute => attribute.Name),
                Is.EquivalentTo(new[] { "username", "e-mail" }));
        }
        finally {
            DatabaseInstances.users = previous;
            directory.Delete(true);
        }
    }

    //A report has all its source's entries, more than a call returns, in the columns asked for, up to as many characters as it keeps.
    //Its rows go to the card, the model reads how many there are and the first few.
    [Test]
    public async Task ReportsListEveryEntryForTheCardOnly() {
        Database? previous = DatabaseInstances.devices;
        DirectoryInfo directory = Directory.CreateTempSubdirectory("ares-devices-");
        Database devices = new Database("device", directory.FullName);
        for (int i = 0; i < 250; i++) {
            devices.dictionary[$"{i:D3}"] = new Database.Entry {
                filename   = $"{i:D3}",
                attributes = new ConcurrentDictionary<string, Database.Attribute>(new Dictionary<string, Database.Attribute> {
                    ["name"]     = new Database.Attribute { value = $"switch-{i:D3}" },
                    ["type"]     = new Database.Attribute { value = "Switch" },
                    ["ip"]       = new Database.Attribute { value = $"10.0.{i / 100}.{i % 100}" },
                    ["notes"]    = new Database.Attribute { value = new string('n', 10_000) },
                    ["password"] = new Database.Attribute { value = "s3cret" }
                }),
                mutex = new Lock()
            };
        }

        List<Ares.ToolResult> results = [];
        onTool = tool => { results.Add(tool); return Task.CompletedTask; };
        try {
            DatabaseInstances.devices = devices;
            SignIn(Auth.PopulateAccessPath(["ares:write", "devices:read"]));

            string arguments = "{\"title\":\"Switches\",\"source\":\"search_devices\",\"arguments\":{\"type\":\"switch\"},\"columns\":\"IP, name, password, vendor\"}";
            string summary = ToolResults((await ChatAsync(LOAD_TOOLS, ToolCall("create_report", arguments), ANSWER))[^1]).Single();
            Ares.ToolReport report = results.Single().Report!;

            string notesArguments = "{\"title\":\"Notes\",\"source\":\"search_devices\",\"columns\":\"name, notes\"}";
            string notesSummary = ToolResults((await ChatAsync(LOAD_TOOLS, ToolCall("create_report", notesArguments), ANSWER))[^1]).Single();
            Ares.ToolReport notes = results.Last().Report!;

            Assert.Multiple(() => {
                Assert.That(report.Title, Is.EqualTo("Switches"));
                Assert.That(report.Columns, Is.EqualTo(new[] { "ip", "name", "password", "vendor" }));
                Assert.That(report.Rows, Has.Length.EqualTo(250), "the notes the report leaves out do not count");
                Assert.That(report.Rows.Select(row => row[1]), Is.Unique.And.All.StartsWith("switch-"));
                Assert.That(report.Rows.SelectMany(row => row.Skip(2)), Is.All.Empty, "passwords are not read, and no device has a vendor");

                Assert.That(summary, Does.Contain("\"rows\":250").And.Contain("switch-").And.Contain("password, vendor"));
                Assert.That(Enumerable.Range(0, 250).Count(i => summary.Contains($"switch-{i:D3}")), Is.EqualTo(5), "the model reads the first rows only");
                Assert.That(summary, Does.Not.Contain("s3cret").And.Not.Contain("leftOut"));

                Assert.That(notes.Rows, Has.Length.InRange(1, 249), "250 notes of 10,000 characters are more than a report keeps");
                Assert.That(notesSummary, Does.Contain($"\"rows\":{notes.Rows.Length},\"total\":250").And.Contain($"the first {notes.Rows.Length} of 250 entries"));
            });
        }
        finally {
            onTool = null;
            DatabaseInstances.devices = previous;
            directory.Delete(true);
        }
    }

    //A report's source is called as the model would call it: with its own arguments only, by a user who has that tool, and to read alone.
    [TestCase("devices:read", "{\"title\":\"Users\",\"source\":\"search_users\"}", "not authorized to use the search_users tool")]
    [TestCase("devices:read", "{\"title\":\"Devices\",\"source\":\"search_devices\",\"arguments\":{\"report rows\":\"true\"}}", "no parameter named report rows")]
    [TestCase("devices:read", "{\"title\":\"Devices\",\"source\":\"search_devices\",\"arguments\":\"[\\\"switch\\\"]\"}", "as an object")]
    [TestCase("devices:read", "{\"title\":\"Devices\",\"source\":\"ping\",\"arguments\":{}}", "source is one of")]
    [TestCase("devices:read", "{\"title\":\" \",\"source\":\"search_devices\"}", "title")]
    [TestCase("issues:write", "{\"title\":\"Issues\",\"source\":\"issues\",\"arguments\":{\"scan\":true}}", "A report only reads")]
    public async Task ReportsCallTheirSourceAsTheModelWould(string permission, string arguments, string refusal) {
        List<Ares.ToolResult> results = [];
        onTool = tool => { results.Add(tool); return Task.CompletedTask; };
        try {
            SignIn(Auth.PopulateAccessPath(["ares:write", permission]));
            string result = ToolResults((await ChatAsync(LOAD_TOOLS, ToolCall("create_report", arguments), ANSWER))[^1]).Single();

            Assert.Multiple(() => {
                Assert.That(result, Does.Contain(refusal));
                Assert.That(results.Single().Report, Is.Null);
            });
        }
        finally {
            onTool = null;
        }
    }

    [TestCase("echo hello", 0, false, "hello")]
    [TestCase("echo oops; exit 3", 3, false, "oops")]
    [TestCase("sleep 5", null, true, "")]
    [Platform(Exclude = "Win")]
    public async Task TerminalCommandsReturnOutputAndExitCode(string command, int? exitCode, bool timedOut, string output) {
        SignIn(Auth.PopulateAccessPath(["ares:write", "terminal:write"]));
        string arguments = JsonSerializer.Serialize(new { command, timeout = 1 });

        using JsonDocument result = JsonDocument.Parse(ToolResults((await ChatAsync(LOAD_TOOLS, ToolCall("terminal_command", arguments), ANSWER))[^1]).Single());

        Assert.Multiple(() => {
            Assert.That(result.RootElement.GetProperty("exitCode").ValueKind == JsonValueKind.Null ? (int?)null : result.RootElement.GetProperty("exitCode").GetInt32(), Is.EqualTo(exitCode));
            Assert.That(result.RootElement.GetProperty("timedOut").GetBoolean(), Is.EqualTo(timedOut));
            Assert.That(result.RootElement.GetProperty("output").GetString()!.Trim(), Is.EqualTo(output));
        });
    }

    //A session keeps its shell between calls. Calls that send nothing are not put to the user, and only the owner reaches the session.
    [Test]
    [Platform(Exclude = "Win")]
    public async Task TerminalSessionsKeepTheirShell() {
        SignIn(Auth.PopulateAccessPath(["ares:write", "terminal:write"]));
        List<string> asked = new List<string>();
        Task<bool?[]> Approve(Ares.ToolApproval[] approvals) {
            asked.AddRange(approvals.Select(approval => approval.Arguments));
            return Task.FromResult(approvals.Select(_ => (bool?)true).ToArray());
        }

        async Task<JsonElement> Call(object arguments) =>
            JsonDocument.Parse(ToolResults((await ChatAsync(Approve, LOAD_TOOLS, ToolCall("terminal_session", JsonSerializer.Serialize(arguments)), ANSWER))[^1]).Single()).RootElement;

        string session = (await Call(new { })).GetProperty("session").GetString()!;
        try {
            await Call(new { session, input = "ARES_TEST=forty-two" });
            JsonElement echoed = await Call(new { session, input = "echo value-$ARES_TEST" });
            JsonElement read = await Call(new { session });

            string owner = sessionId;
            sessionId = $"unit-test-{Guid.NewGuid()}";
            SignIn(Auth.PopulateAccessPath(["ares:write", "terminal:write"]));
            JsonElement stranger = await Call(new { session, input = "echo hi" });

            Assert.Multiple(() => {
                Assert.That(echoed.GetProperty("output").GetString(), Does.Contain("value-forty-two"), "the shell keeps its state between calls");
                Assert.That(read.GetProperty("closed").GetBoolean(), Is.False);
                Assert.That(asked, Has.Count.EqualTo(3), "opening and typing are asked, reading is not");
                Assert.That(stranger.GetProperty("error").GetString(), Does.Contain("No open session"));
            });

            Auth.sessions.TryRemove(sessionId, out _);
            sessionId = owner;
            JsonElement closed = await Call(new { session, close = true });
            JsonElement after = await Call(new { session, input = "echo again" });
            Assert.Multiple(() => {
                Assert.That(closed.GetProperty("closed").GetBoolean(), Is.True);
                Assert.That(after.GetProperty("error").GetString(), Does.Contain("No open session"));
            });
        }
        finally {
            if (RemoteSession.Find(session, sessionId) is RemoteSession.Session open) RemoteSession.End(open);
        }
    }

    //The Terminal window takes the shell over as it is, with what it printed so far. A.R.E.S. keeps using it, and reads what the user typed.
    [Test]
    [Platform(Exclude = "Win")]
    public async Task TakingOverSharesTheShell() {
        SignIn(Auth.PopulateAccessPath(["ares:write", "terminal:write"]));
        RemoteSession.Session session = await Terminal.OpenSessionAsync(sessionId);
        int appPort = FreePort();
        Listener app = new Listener("127.0.0.1", (ushort)appPort, Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../Protest/Front")));
        _ = app.StartAsync();

        try {
            await RemoteSession.SendAsync(session, "echo before-take-over", false);
            await RemoteSession.ReadAsync(session, TimeSpan.FromSeconds(5));

            using ClientWebSocket window = new ClientWebSocket();
            window.Options.SetRequestHeader("Cookie", $"{Auth.SESSION_COOKIE}={sessionId}");
            window.Options.SetRequestHeader("Origin", $"http://127.0.0.1:{appPort}");
            await window.ConnectAsync(new Uri($"ws://127.0.0.1:{appPort}/ws/terminal"), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
            await window.SendAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { attach = session.Id })), WebSocketMessageType.Text, true, CancellationToken.None);

            async Task<string> ReadUntil(string text) {
                StringBuilder received = new StringBuilder();
                byte[] buffer = new byte[8192];
                using CancellationTokenSource timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                while (!received.ToString().Contains(text)) {
                    WebSocketReceiveResult result = await window.ReceiveAsync(buffer, timeout.Token);
                    received.Append(Encoding.UTF8.GetString(buffer, 0, result.Count));
                }
                return received.ToString();
            }

            string replay = await ReadUntil("before-take-over");
            await window.SendAsync(Encoding.UTF8.GetBytes("echo after-$((6*7))\r"), WebSocketMessageType.Text, true, CancellationToken.None);
            string typed = await ReadUntil("after-42");

            string shared = ToolResults((await ChatAsync(LOAD_TOOLS, ToolCall("terminal_session", JsonSerializer.Serialize(new { session = session.Id, input = "echo ares-$((7*6))", wait = 5 })), ANSWER))[^1]).Single();
            string seen = await ReadUntil("ares-42");

            Assert.Multiple(() => {
                Assert.That(replay, Does.Contain("\"connected\":true"));
                Assert.That(typed, Does.Contain("after-42"));
                Assert.That(session.CurrentState, Is.EqualTo(RemoteSession.State.TakenOver));
                Assert.That(shared, Does.Contain("after-42").And.Contain("ares-42"), "A.R.E.S. reads what the user typed, and its own command");
                Assert.That(seen, Does.Contain("ares-42"), "the window shows what A.R.E.S. typed");
            });

            await window.CloseAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
            for (int i = 0; i < 50 && session.CurrentState != RemoteSession.State.Closed; i++) await Task.Delay(100);
            Assert.That(session.CurrentState, Is.EqualTo(RemoteSession.State.Closed), "closing the window closes the shell");
        }
        finally {
            app.Stop();
            RemoteSession.End(session);
        }
    }

    //Credentials stay on the server: SSH needs a device's saved login or a vault credential, each with the vault permission,
    //and finding a device by name needs the devices permission.
    [TestCase(new[] { "secure shell:write" }, "{\"host\":\"127.0.0.1\",\"command\":\"uptime\"}", "SSH needs a saved login")]
    [TestCase(new[] { "secure shell:write" }, "{\"host\":\"127.0.0.1\",\"credential\":\"admins\",\"command\":\"uptime\"}", "not authorized to use the vault")]
    [TestCase(new[] { "secure shell:write", "vault:read" }, "{\"host\":\"127.0.0.1\",\"credential\":\"no-such-credential\",\"command\":\"uptime\"}", "No credential in the vault is named no-such-credential")]
    [TestCase(new[] { "secure shell:write", "devices:read" }, "{\"device\":\"no-such-device\",\"command\":\"uptime\"}", "No device in the devices database matches no-such-device")]
    [TestCase(new[] { "secure shell:write" }, "{\"command\":\"uptime\"}", "Give a device, or a host")]
    public async Task SshNeedsASavedLogin(string[] permissions, string arguments, string error) {
        SignIn(Auth.PopulateAccessPath(["ares:write", .. permissions]));
        string result = ToolResults((await ChatAsync(LOAD_TOOLS, ToolCall("ssh_command", arguments), ANSWER))[^1]).Single();
        Assert.That(result, Does.Contain(error));
    }

    [Test]
    public async Task SerialPortsThatDoNotExistAreReported() {
        SignIn(Auth.PopulateAccessPath(["ares:write", "serial console:write"]));
        string result = ToolResults((await ChatAsync(LOAD_TOOLS, ToolCall("serial_command", "{\"port\":\"/dev/no-such-port\",\"command\":\"show version\"}"), ANSWER))[^1]).Single();
        Assert.That(result, Does.Contain("\"error\""));
    }

    [Test]
    public async Task ConsoleServersNeedAPort() {
        SignIn(Auth.PopulateAccessPath(["ares:write", "serial console:write"]));
        string result = ToolResults((await ChatAsync(LOAD_TOOLS, ToolCall("serial_command", "{\"host\":\"127.0.0.1\",\"command\":\"show version\"}"), ANSWER))[^1]).Single();
        Assert.That(result, Does.Contain("Give the console server's port"));
    }

    //A console server's raw TCP port with a device on it: the device echoes what is typed, and answers each line with its prompt.
    private sealed class FakeConsoleServer : IDisposable {
        private readonly TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
        public readonly List<byte> Received = new List<byte>();
        public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;

        public FakeConsoleServer() {
            listener.Start();
            _ = Task.Run(async () => {
                while (true) {
                    TcpClient client;
                    try { client = await listener.AcceptTcpClientAsync(); } catch { return; }
                    _ = Task.Run(() => Serve(client));
                }
            });
        }

        private async Task Serve(TcpClient client) {
            using (client) {
                NetworkStream stream = client.GetStream();
                byte[] buffer = new byte[1024];
                StringBuilder line = new StringBuilder();

                try {
                    while (true) {
                        int count = await stream.ReadAsync(buffer);
                        if (count == 0) return;
                        lock (Received) Received.AddRange(new ArraySegment<byte>(buffer, 0, count));

                        for (int i = 0; i < count; i++) {
                            if (buffer[i] == '\r') {
                                await stream.WriteAsync(Encoding.ASCII.GetBytes($"\r\nreply to {line}\r\nswitch> "));
                                line.Clear();
                            }
                            else {
                                line.Append((char)buffer[i]);
                                await stream.WriteAsync(new[] { buffer[i] });
                            }
                        }
                    }
                }
                catch { }
            }
        }

        public void Dispose() => listener.Stop();
    }

    //A console server's port, through the network, works like a port of the Pro-test server's own: what is typed reaches it as it is.
    [Test]
    public async Task SerialCommandsReachAConsoleServer() {
        using FakeConsoleServer server = new FakeConsoleServer();
        SignIn(Auth.PopulateAccessPath(["ares:write", "serial console:write"]));

        string result = ToolResults((await ChatAsync(LOAD_TOOLS, ToolCall("serial_command", JsonSerializer.Serialize(new { host = $"127.0.0.1:{server.Port}", command = "show version", timeout = 3 })), ANSWER))[^1]).Single();
        string received;
        lock (server.Received) received = Encoding.ASCII.GetString(server.Received.ToArray());

        Assert.Multiple(() => {
            Assert.That(result, Does.Contain("reply to show version"));
            Assert.That(received, Is.EqualTo("show version\r"));
        });
    }

    //The RS-232 console window reaches a console server's port through its own route, as the user's session that A.R.E.S. can find.
    [Test]
    public async Task TheConsoleWindowReachesAConsoleServer() {
        using FakeConsoleServer server = new FakeConsoleServer();
        int appPort = FreePort();
        Listener app = new Listener("127.0.0.1", (ushort)appPort, Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../Protest/Front")));
        _ = app.StartAsync();
        using ClientWebSocket window = new ClientWebSocket();

        try {
            SignIn(Auth.PopulateAccessPath(["ares:write", "serial console:write"]));
            window.Options.SetRequestHeader("Cookie", $"{Auth.SESSION_COOKIE}={sessionId}");
            window.Options.SetRequestHeader("Origin", $"http://127.0.0.1:{appPort}");
            await window.ConnectAsync(new Uri($"ws://127.0.0.1:{appPort}/ws/serial"), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));

            string handshake = JsonSerializer.Serialize(new { host = "127.0.0.1", tcpPort = server.Port, mode = "raw", baudRate = 9600, dataBits = 8, stopBits = 1, parity = "none", flowControl = "none" });
            await window.SendAsync(Encoding.UTF8.GetBytes(handshake), WebSocketMessageType.Text, true, CancellationToken.None);

            StringBuilder shown = new StringBuilder();
            byte[] buffer = new byte[8192];
            async Task Until(Func<bool> done) {
                using CancellationTokenSource timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                while (!done()) {
                    WebSocketReceiveResult result = await window.ReceiveAsync(buffer, timeout.Token);
                    if (result.MessageType == WebSocketMessageType.Close) return;
                    if (result.MessageType == WebSocketMessageType.Text) shown.Append(Encoding.UTF8.GetString(buffer, 0, result.Count));
                }
            }

            await Until(() => shown.ToString().Contains("\"connected\":true"));
            await window.SendAsync("show clock\r"u8.ToArray(), WebSocketMessageType.Text, true, CancellationToken.None);
            await Until(() => shown.ToString().Contains("reply to show clock"));

            RemoteSession.Session session = RemoteSession.List(sessionId, "serial").Single();
            Assert.Multiple(() => {
                Assert.That(session.Window, Is.True);
                Assert.That(session.Target, Is.EqualTo($"serial over TCP 127.0.0.1:{server.Port} (raw)"));
            });

            await window.CloseAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
            for (int i = 0; i < 50 && session.CurrentState != RemoteSession.State.Closed; i++) {
                await Task.Delay(100);
            }
            Assert.That(session.CurrentState, Is.EqualTo(RemoteSession.State.Closed), "closing the window closes the session");
        }
        finally {
            app.Stop();
            foreach (RemoteSession.Session open in RemoteSession.List(sessionId, "serial")) RemoteSession.End(open);
        }
    }

    //A telnet server that negotiates options and asks for a login, then answers echo commands.
    private sealed class FakeTelnetServer : IDisposable {
        private readonly TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
        public readonly List<string> Received = new List<string>();
        public readonly List<byte> Negotiation = new List<byte>();
        public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;

        public FakeTelnetServer() {
            listener.Start();
            _ = Task.Run(async () => {
                while (true) {
                    TcpClient client;
                    try { client = await listener.AcceptTcpClientAsync(); } catch { return; }
                    _ = Task.Run(() => Serve(client));
                }
            });
        }

        private async Task Serve(TcpClient client) {
            using (client) {
                NetworkStream stream = client.GetStream();
                async Task Send(string text) => await stream.WriteAsync(Encoding.ASCII.GetBytes(text));

                //IAC DO NAWS, IAC WILL ECHO, then the login
                await stream.WriteAsync(new byte[] { 255, 253, 31, 255, 251, 1 });
                await Send("Fake switch\r\nUsername: ");

                byte[] buffer = new byte[1024];
                StringBuilder line = new StringBuilder();
                string stage = "username";
                try {
                    while (true) {
                        int count = await stream.ReadAsync(buffer);
                        if (count == 0) return;
                        for (int i = 0; i < count; i++) {
                            if (buffer[i] == 255 && i + 2 < count) {
                                lock (Negotiation) Negotiation.AddRange(buffer.AsSpan(i, 3).ToArray());
                                i += 2;
                                continue;
                            }
                            if (buffer[i] == '\n') continue;
                            if (buffer[i] != '\r') { line.Append((char)buffer[i]); continue; }

                            string text = line.ToString();
                            line.Clear();
                            lock (Received) Received.Add(text);

                            if (stage == "username") { stage = "password"; await Send($"{text}\r\nPassword: "); }
                            else if (stage == "password") { stage = "shell"; await Send(text == "s3cret" ? "\r\nWelcome\r\nswitch# " : "\r\nLogin failed\r\n"); }
                            else if (text.StartsWith("echo ")) await Send($"{text}\r\n{text[5..]}\r\nswitch# ");
                            else await Send($"{text}\r\nswitch# ");
                        }
                    }
                }
                catch { }
            }
        }

        public void Dispose() => listener.Stop();
    }

    //With the device's saved login, Pro-test logs in itself: the password reaches the server, never the model.
    //The session keeps its connection between calls, and the Telnet window takes it over through its own route.
    [Test]
    public async Task TelnetLogsInWithTheSavedLogin() {
        using FakeTelnetServer server = new FakeTelnetServer();
        Database? previous = DatabaseInstances.devices;
        DirectoryInfo directory = Directory.CreateTempSubdirectory("ares-telnet-");
        Database devices = new Database("device", directory.FullName);
        devices.dictionary["switch1"] = new Database.Entry {
            filename   = "switch1",
            attributes = new ConcurrentDictionary<string, Database.Attribute>(new Dictionary<string, Database.Attribute> {
                ["name"]               = new Database.Attribute { value = "core-sw1" },
                ["ip"]                 = new Database.Attribute { value = "127.0.0.1" },
                [".overwriteprotocol"] = new Database.Attribute { value = $"telnet:{server.Port}" },
                ["username"]           = new Database.Attribute { value = "admin" },
                ["password"]           = new Database.Attribute { value = "s3cret" }
            }),
            mutex = new Lock()
        };

        int appPort = FreePort();
        Listener app = new Listener("127.0.0.1", (ushort)appPort, Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../Protest/Front")));
        string? session = null;

        try {
            DatabaseInstances.devices = devices;
            SignIn(Auth.PopulateAccessPath(["ares:write", "telnet:write", "devices:read", "vault:read"]));

            async Task<string> Call(string tool, object arguments) =>
                ToolResults((await ChatAsync(LOAD_TOOLS, ToolCall(tool, JsonSerializer.Serialize(arguments)), ANSWER))[^1]).Single();

            string single = await Call("telnet_command", new { device = "core-sw1", command = "echo one-off", timeout = 3 });
            using JsonDocument opened = JsonDocument.Parse(await Call("telnet_session", new { device = "core-sw1", wait = 3 }));
            session = opened.RootElement.GetProperty("session").GetString()!;
            string echoed = await Call("telnet_session", new { session, input = "echo in-session", wait = 3 });

            Assert.Multiple(() => {
                Assert.That(single, Does.Contain("one-off").And.Not.Contain("s3cret").And.Not.Contain("Username"), "a single command returns only its own output");
                Assert.That(opened.RootElement.GetProperty("output").GetString(), Does.Contain("Welcome").And.Not.Contain("s3cret"));
                Assert.That(echoed, Does.Contain("in-session"));
                Assert.That(server.Received, Does.Contain("admin").And.Contain("s3cret"), "the server logged in with the saved login");
                lock (server.Negotiation) Assert.That(server.Negotiation, Is.SupersetOf(new byte[] { 255, 252, 31, 255, 253, 1 }), "refuses NAWS, accepts echo");
            });

            _ = app.StartAsync();
            using ClientWebSocket window = new ClientWebSocket();
            window.Options.SetRequestHeader("Cookie", $"{Auth.SESSION_COOKIE}={sessionId}");
            window.Options.SetRequestHeader("Origin", $"http://127.0.0.1:{appPort}");
            await window.ConnectAsync(new Uri($"ws://127.0.0.1:{appPort}/ws/telnet"), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
            await window.SendAsync(Encoding.UTF8.GetBytes($"attach={session}"), WebSocketMessageType.Text, true, CancellationToken.None);

            StringBuilder received = new StringBuilder();
            byte[] buffer = new byte[8192];
            using CancellationTokenSource timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (!received.ToString().Contains("in-session")) {
                WebSocketReceiveResult result = await window.ReceiveAsync(buffer, timeout.Token);
                received.Append(Encoding.UTF8.GetString(buffer, 0, result.Count));
            }

            Assert.That(await Call("telnet_session", new { session, input = "echo again", wait = 3 }), Does.Contain("again"), "A.R.E.S. keeps using the session it shares");
            await window.CloseAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally {
            app.Stop();
            if (session is not null && RemoteSession.Find(session, sessionId) is RemoteSession.Session open) RemoteSession.End(open);
            DatabaseInstances.devices = previous;
            directory.Delete(true);
        }
    }

    //A Telnet window the user opened is a session of theirs that A.R.E.S. finds and uses, as the user sees: the loader names it, the session
    //tool lists it as the user's own, and only the user closes it. Its window is told when A.R.E.S. controls it, apart from the output.
    [Test]
    public async Task TheUsersTelnetWindowIsASessionToUse() {
        using FakeTelnetServer server = new FakeTelnetServer();
        int appPort = FreePort();
        Listener app = new Listener("127.0.0.1", (ushort)appPort, Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../Protest/Front")));
        _ = app.StartAsync();
        using ClientWebSocket window = new ClientWebSocket();

        try {
            SignIn(Auth.PopulateAccessPath(["ares:write", "telnet:write"]));
            window.Options.SetRequestHeader("Cookie", $"{Auth.SESSION_COOKIE}={sessionId}");
            window.Options.SetRequestHeader("Origin", $"http://127.0.0.1:{appPort}");
            await window.ConnectAsync(new Uri($"ws://127.0.0.1:{appPort}/ws/telnet"), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
            await window.SendAsync(Encoding.UTF8.GetBytes($"127.0.0.1:{server.Port}"), WebSocketMessageType.Text, true, CancellationToken.None);

            StringBuilder shown = new StringBuilder();
            List<string> told = new List<string>();
            byte[] buffer = new byte[8192];
            async Task Until(Func<bool> done) {
                using CancellationTokenSource timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                while (!done()) {
                    WebSocketReceiveResult result = await window.ReceiveAsync(buffer, timeout.Token);
                    if (result.MessageType == WebSocketMessageType.Close) return;
                    string text = Encoding.UTF8.GetString(buffer, 0, result.Count);
                    if (result.MessageType == WebSocketMessageType.Binary) told.Add(text); else shown.Append(text);
                }
            }
            async Task Type(string text) => await window.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, CancellationToken.None);

            //the user logs in by hand
            await Until(() => shown.ToString().Contains("Username: "));
            await Type("admin\r");
            await Until(() => shown.ToString().Contains("Password: "));
            await Type("s3cret\r");
            await Until(() => shown.ToString().Contains("switch# "));

            RemoteSession.Session session = RemoteSession.List(sessionId, "telnet").Single();
            string target = $"telnet 127.0.0.1:{server.Port}";

            List<JsonDocument> payloads = await ChatAsync(LOAD_TOOLS, ToolCall("telnet_session", JsonSerializer.Serialize(new { session = session.Id, input = "echo from-ares", wait = 3 })), ANSWER);
            using JsonDocument used = JsonDocument.Parse(ToolResults(payloads[^1]).Single());
            await Until(() => shown.ToString().Contains("from-ares\r\n") && told.Count > 0);

            string closing = ToolResults((await ChatAsync(LOAD_TOOLS, ToolCall("telnet_session", JsonSerializer.Serialize(new { session = session.Id, close = true })), ANSWER))[^1]).Single();

            Assert.Multiple(() => {
                Assert.That(session.Window, Is.True);
                Assert.That(session.Target, Is.EqualTo(target));
                Assert.That(UserMessage(payloads[0]), Does.EndWith($"[Open now, to reuse by session id: telnet_session {session.Id} ({target}, the user's own, open in their window). Before you type in a session that the user has in a window, read its output, with no input: they may have typed in it, and they see what you type.]"), "the request names the window");
                Assert.That(ToolDescription(payloads[1], "telnet_session"), Does.Not.Contain(session.Id), "the tools stay the same, for the providers' caches");
                Assert.That(used.RootElement.GetProperty("output").GetString(), Does.Contain("from-ares"));
                Assert.That(used.RootElement.GetProperty("window").GetBoolean(), Is.True);
                Assert.That(used.RootElement.GetProperty("takenOver").GetBoolean(), Is.True);
                Assert.That(shown.ToString(), Does.Contain("echo from-ares"), "the user sees what A.R.E.S. typed");
                Assert.That(told, Does.Contain("{\"ares\":\"control\",\"controlled\":true}"), "the window shows that A.R.E.S. controls it");
                Assert.That(closing, Does.Contain("only they close it"));
                Assert.That(session.CurrentState, Is.EqualTo(RemoteSession.State.TakenOver), "the window stays connected");
            });

            //the response's end releases it
            RemoteSession.Control(session, false);
            await Until(() => told.Contains("{\"ares\":\"control\",\"controlled\":false}"));

            await window.CloseAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
            for (int i = 0; i < 50 && session.CurrentState != RemoteSession.State.Closed; i++) {
                await Task.Delay(100);
            }
            Assert.That(session.CurrentState, Is.EqualTo(RemoteSession.State.Closed), "closing the window closes the session");
        }
        finally {
            app.Stop();
            foreach (RemoteSession.Session open in RemoteSession.List(sessionId, "telnet")) RemoteSession.End(open);
        }
    }

    //A device that names a vault credential logs in with it, before its saved username and password, like its page. With more than one,
    //the model is told their names and names the one to use. A credential that left the vault is reported. The login never reaches the model.
    [Test]
    public async Task TelnetLogsInWithTheDevicesVaultCredential() {
        using FakeTelnetServer server = new FakeTelnetServer();
        Vault.CredentialEntry login = new Vault.CredentialEntry { guid = Guid.NewGuid(), name = "Switch login", username = "admin", password = "s3cret" };
        Vault.CredentialEntry old = new Vault.CredentialEntry { guid = Guid.NewGuid(), name = "Old login", username = "old-admin", password = "old-secret" };
        using SavedVault vault = new SavedVault(login, old);
        using Devices devices = new Devices();

        (string, string)[] Switch(string name, string credentials) => [
            ("name", name), ("ip", "127.0.0.1"), (".overwriteprotocol", $"telnet:{server.Port}"),
            ("username", "plain-admin"), ("password", "plain-secret"), ("credentials", credentials)
        ];
        devices.Add("switch1", Switch("core-sw1", login.guid.ToString()));
        devices.Add("switch2", Switch("core-sw2", $"{old.guid}; {login.guid}"));
        devices.Add("switch3", Switch("core-sw3", Guid.NewGuid().ToString()));

        SignIn(Auth.PopulateAccessPath(["ares:write", "telnet:write", "devices:read", "vault:read"]));
        async Task<string> Call(object arguments) =>
            ToolResults((await ChatAsync(LOAD_TOOLS, ToolCall("telnet_command", JsonSerializer.Serialize(arguments)), ANSWER))[^1]).Single();

        string vaulted = await Call(new { device = "core-sw1", command = "echo vaulted", timeout = 3 });
        string ambiguous = await Call(new { device = "core-sw2", command = "echo which", timeout = 3 });
        string named = await Call(new { device = "core-sw2", credential = "switch login", command = "echo named", timeout = 3 });
        string removed = await Call(new { device = "core-sw3", command = "echo removed", timeout = 3 });

        Assert.Multiple(() => {
            Assert.That(vaulted, Does.Contain("vaulted").And.Not.Contain("s3cret").And.Not.Contain("admin"));
            Assert.That(ambiguous, Does.Contain("more than one saved credential for Telnet: Old login, Switch login").And.Contain("ask the user which to use"));
            Assert.That(named, Does.Contain("named"));
            Assert.That(removed, Does.Contain("is not a username and password in the vault"));
            lock (server.Received) {
                Assert.That(server.Received, Does.Contain("admin").And.Contain("s3cret"), "the vault credential's login");
                Assert.That(server.Received, Does.Not.Contain("plain-admin").And.Not.Contain("old-admin"), "before the saved username, and only the credential named");
            }
        });
    }

    //With more than one saved credential, the user picks, like on the device's page: a call that names none is refused before
    //it is put to the user, the model is told to ask them which, and the user approves the call that names it.
    [TestCase("ssh_command")]
    [TestCase("ssh_session")]
    [TestCase("telnet_command")]
    [TestCase("telnet_session")]
    public async Task MoreThanOneCredentialIsChosenBeforeApproval(string tool) {
        Vault.CredentialEntry login = new Vault.CredentialEntry { guid = Guid.NewGuid(), name = "Switch login", username = "admin", password = "s3cret" };
        Vault.CredentialEntry old = new Vault.CredentialEntry { guid = Guid.NewGuid(), name = "Old login", username = "old-admin", password = "old-secret" };
        using SavedVault vault = new SavedVault(login, old);
        using Devices devices = new Devices();
        devices.Add("switch1", ("name", "core-sw1"), ("ip", "127.0.0.1"), ("credentials", $"{old.guid};{login.guid}"));

        SignIn(Auth.PopulateAccessPath(["ares:write", "secure shell:write", "telnet:write", "devices:read", "vault:read"]));
        List<string> asked = new List<string>();
        Task<bool?[]> Approve(Ares.ToolApproval[] approvals) {
            asked.AddRange(approvals.Select(approval => approval.Arguments));
            return Task.FromResult(approvals.Select(_ => (bool?)false).ToArray());
        }

        bool command = tool.EndsWith("_command");
        string unnamed = command ? JsonSerializer.Serialize(new { device = "core-sw1", command = "uptime" }) : JsonSerializer.Serialize(new { device = "core-sw1", input = "uptime" });
        string named = command ? JsonSerializer.Serialize(new { device = "core-sw1", credential = "Switch login", command = "uptime" }) : JsonSerializer.Serialize(new { device = "core-sw1", credential = "Switch login", input = "uptime" });

        string refused = ToolResults((await ChatAsync(Approve, LOAD_TOOLS, ToolCall(tool, unnamed), ANSWER))[^1]).Single();
        string denied = ToolResults((await ChatAsync(Approve, LOAD_TOOLS, ToolCall(tool, named), ANSWER))[^1]).Single();

        Assert.Multiple(() => {
            Assert.That(asked, Is.EqualTo(new[] { named }), "only the call that names the credential is put to the user");
            Assert.That(refused, Does.Contain($"more than one saved credential for {(tool.StartsWith("ssh") ? "SSH" : "Telnet")}: Old login, Switch login")
                .And.Contain("ask the user which to use").And.Contain("Do not pick one yourself"));
            Assert.That(denied, Does.Contain("denied"));
        });
    }

    //SSH takes a device's vault credential too: without a username and password of its own, the device still has a login,
    //and the call goes on to connect.
    [Test]
    public async Task SshUsesTheDevicesVaultCredential() {
        Vault.CredentialEntry login = new Vault.CredentialEntry { guid = Guid.NewGuid(), name = "Server login", username = "admin", password = "s3cret" };
        using SavedVault vault = new SavedVault(login);
        using Devices devices = new Devices();
        int closed = FreePort();
        devices.Add("server1", ("name", "srv-1"), ("ip", "127.0.0.1"), (".overwriteprotocol", $"ssh:{closed}"), ("ssh credentials", login.guid.ToString()));
        devices.Add("server2", ("name", "srv-2"), ("ip", "127.0.0.1"), (".overwriteprotocol", $"ssh:{closed}"));

        SignIn(Auth.PopulateAccessPath(["ares:write", "secure shell:write", "devices:read", "vault:read"]));
        async Task<string> Call(string device) =>
            ToolResults((await ChatAsync(LOAD_TOOLS, ToolCall("ssh_command", JsonSerializer.Serialize(new { device, command = "uptime", timeout = 3 })), ANSWER))[^1]).Single();

        string vaulted = await Call("srv-1");
        string none = await Call("srv-2");

        Assert.Multiple(() => {
            Assert.That(vaulted, Does.Contain("\"error\"").And.Not.Contain("SSH needs a saved login").And.Not.Contain("s3cret"), "it got as far as connecting");
            Assert.That(none, Does.Contain("SSH needs a saved login"));
        });
    }

    //The model reads a device's vault credentials by name, which it can give back, and never their logins.
    //Without the vault permission, their ids stay as the device's list shows them.
    [TestCase(true)]
    [TestCase(false)]
    public async Task DeviceSearchNamesTheVaultCredentials(bool canReadVault) {
        Vault.CredentialEntry login = new Vault.CredentialEntry { guid = Guid.NewGuid(), name = "Switch login", username = "admin", password = "s3cret" };
        using SavedVault vault = new SavedVault(login);
        using Devices devices = new Devices();
        Guid removed = Guid.NewGuid();
        devices.Add("switch1", ("name", "core-sw1"), ("credentials", $"{login.guid}; {removed}"), ("ssh key", login.guid.ToString()));

        SignIn(Auth.PopulateAccessPath(["ares:write", "devices:read", .. canReadVault ? new[] { "vault:read" } : []]));
        string results = ToolResults((await ChatAsync(LOAD_TOOLS, ToolCall("search_devices", "{\"keyword\":\"core-sw1\"}"), ANSWER))[^1]).Single();
        using JsonDocument result = JsonDocument.Parse(results);
        JsonElement attributes = result.RootElement.GetProperty("entries")[0].GetProperty("attributes");

        Assert.Multiple(() => {
            Assert.That(attributes.GetProperty("credentials").GetString(), Is.EqualTo(canReadVault ? $"Switch login; {removed}" : $"{login.guid}; {removed}"));
            Assert.That(attributes.GetProperty("ssh key").GetString(), Is.EqualTo(canReadVault ? "Switch login" : login.guid.ToString()));
            Assert.That(results, Does.Not.Contain("s3cret").And.Not.Contain("admin"));
        });
    }

    //Before it loads them, the model knows the remote tools log in by themselves, so it does not ask the user for a login.
    [Test]
    public async Task TheRemoteAccessLoaderSaysTheToolsLogInThemselves() {
        SignIn(Auth.PopulateAccessPath(["ares:write", "secure shell:write"]));
        string loader = ToolDescription((await ChatAsync(ANSWER))[0], "load_remote_access");
        Assert.That(loader, Does.Contain("saved credentials on the server").And.Contain("never ask the user for a username or password"));
    }

    //Saves the vault's credentials for a test, and puts the vault back after it.
    private sealed class SavedVault : IDisposable {
        private readonly byte[]? previous = File.Exists(Data.FILE_VAULT) ? File.ReadAllBytes(Data.FILE_VAULT) : null;

        public SavedVault(params Vault.CredentialEntry[] entries) {
            Directory.CreateDirectory(Path.GetDirectoryName(Data.FILE_VAULT)!);
            Vault.PersistAll(entries.ToList());
        }

        public void Dispose() {
            if (previous is null) File.Delete(Data.FILE_VAULT);
            else File.WriteAllBytes(Data.FILE_VAULT, previous);
        }
    }

    //A devices database for a test, in place of the loaded one.
    private sealed class Devices : IDisposable {
        private readonly Database? previous = DatabaseInstances.devices;
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("ares-tool-devices-");
        private readonly Database devices;

        public Devices() {
            devices = new Database("device", directory.FullName);
            DatabaseInstances.devices = devices;
        }

        public void Add(string file, params (string name, string value)[] attributes) =>
            devices.dictionary[file] = new Database.Entry {
                filename   = file,
                attributes = new ConcurrentDictionary<string, Database.Attribute>(attributes.Select(attribute => KeyValuePair.Create(attribute.name, new Database.Attribute { value = attribute.value }))),
                mutex      = new Lock()
            };

        public void Dispose() {
            DatabaseInstances.devices = previous;
            directory.Delete(true);
        }
    }

    //Models often leave the session id out when they mean the open session: a call without an id or a target uses the only one,
    //open starts another, and with more than one open the model is told which there are.
    [Test]
    [Platform(Exclude = "Win")]
    public async Task CallsWithoutAnIdUseTheOnlyOpenSession() {
        SignIn(Auth.PopulateAccessPath(["ares:write", "terminal:write", "secure shell:write"]));
        async Task<JsonElement> Call(string tool, object arguments) =>
            JsonDocument.Parse(ToolResults((await ChatAsync(LOAD_TOOLS, ToolCall(tool, JsonSerializer.Serialize(arguments)), ANSWER))[^1]).Single()).RootElement;

        string first = (await Call("terminal_session", new { input = "ARES_REUSE=forty-two", wait = 3 })).GetProperty("session").GetString()!;
        try {
            JsonElement reused = await Call("terminal_session", new { input = "echo again-$ARES_REUSE", wait = 3 });
            string second = (await Call("terminal_session", new { open = true, wait = 3 })).GetProperty("session").GetString()!;
            JsonElement ambiguous = await Call("terminal_session", new { input = "echo which" });
            JsonElement none = await Call("ssh_session", new { input = "uptime" });

            Assert.Multiple(() => {
                Assert.That(reused.GetProperty("session").GetString(), Is.EqualTo(first));
                Assert.That(reused.GetProperty("output").GetString(), Does.Contain("again-forty-two"), "the same shell");
                Assert.That(second, Is.Not.EqualTo(first));
                Assert.That(ambiguous.GetProperty("error").GetString(), Does.Contain("More than one session").And.Contain(first).And.Contain(second));
                Assert.That(none.GetProperty("error").GetString(), Does.Contain("No session of this kind is open. Give the device or host to open one."));
            });
        }
        finally {
            foreach (RemoteSession.Session open in RemoteSession.List(sessionId, "terminal")) RemoteSession.End(open);
        }
    }

    //A read ends soon only at a prompt: after an echo, or mid-line, a command may still print. Two-character escapes, such as save and restore cursor, are not text.
    [TestCase("veni@host ~ % ", true)]
    [TestCase("user@host:~$ ", true)]
    [TestCase("Router#", true)]
    [TestCase("Password:", true)]
    [TestCase("Type HELP for a list.\r\n.\u001b7\u001b8", true)]
    [TestCase("veni@host ~ % ls ~/Desktop\r\n", false)]
    [TestCase("zork\r\n", false)]
    [TestCase("Loading", false)]
    [TestCase("", false)]
    public void PromptsEndReads(string tail, bool prompt) => Assert.That(RemoteSession.EndsAtPrompt(tail), Is.EqualTo(prompt));

    //Only a shell's own prompt lets an idle session close: a command may still run behind anything else.
    [TestCase("user@host:~$ ", true)]
    [TestCase("[root@host ~]# ", true)]
    [TestCase("veni@host ~ % ", true)]
    [TestCase("PS C:\\Users\\it.assistant> ", true)]
    [TestCase("[SRV1]: PS C:\\> ", true)]
    [TestCase("Router#", true)]
    [TestCase("<ASW01-SERVER>", true)]
    [TestCase("[ASW01-SERVER-GE1/0/2]", true)]
    [TestCase("Downloading 50%", false)]
    [TestCase("Downloading 50 %", false)]
    [TestCase("[=====>", false)]
    [TestCase("Preparing ########", false)]
    [TestCase("Copying files...", false)]
    [TestCase("Continue? [Y/n]", false)]
    [TestCase(">>> ", false)]
    [TestCase("Password:", false)]
    [TestCase("user@host:~$ sleep 3600\r\n", false)]
    [TestCase("", false)]
    public void ShellPromptsAreToldFromProgress(string tail, bool prompt) => Assert.That(RemoteSession.IsShellPrompt(tail), Is.EqualTo(prompt));

    //A session with a connection the test prints to.
    private static (RemoteSession.Session session, Func<string, Task> print) OpenFakeSession(string owner) {
        System.IO.Pipelines.Pipe pipe = new System.IO.Pipelines.Pipe();
        RemoteSession.Session session = RemoteSession.Open("ssh", "SSH admin@192.0.2.1:22", owner, new RemoteSession.Channel {
            Output = pipe.Reader.AsStream(),
            Write  = _ => Task.CompletedTask,
            Close  = () => pipe.Writer.Complete()
        }, null);

        return (session, async text => {
            await pipe.Writer.WriteAsync(Encoding.UTF8.GetBytes(text));
            await RemoteSession.WaitForAsync(session, new System.Text.RegularExpressions.Regex(System.Text.RegularExpressions.Regex.Escape(text.Split('\n')[^1].TrimEnd()) + "$"), TimeSpan.FromSeconds(5));
        });
    }

    //A session left at its prompt closes once it was not used for a while: not before, not while a response works in it, nor while a
    //command may still run in it.
    [Test]
    public async Task SessionsLeftAtTheirPromptCloseOnTheirOwn() {
        const long IDLE = RemoteSession.IDLE_MINUTES * 60_000L;
        (RemoteSession.Session session, Func<string, Task> print) = OpenFakeSession(sessionId);

        RemoteSession.State After(long milliseconds) {
            RemoteSession.EndIdle(session, Environment.TickCount64 + milliseconds);
            return session.CurrentState;
        }

        try {
            await print("switch#");
            Assert.That(After(IDLE - 5_000), Is.EqualTo(RemoteSession.State.Open), "used a moment ago");

            RemoteSession.Control(session, true);
            Assert.That(After(IDLE * 2), Is.EqualTo(RemoteSession.State.Open), "a response works in it");
            RemoteSession.Control(session, false);

            await print(" copy image\r\nCopying 50%");
            Assert.That(After(IDLE * 2), Is.EqualTo(RemoteSession.State.Open), "a command runs in it");

            await print("\r\nswitch#");
            Assert.Multiple(() => {
                Assert.That(After(IDLE + 1_000), Is.EqualTo(RemoteSession.State.Closed));
                Assert.That(RemoteSession.Find(session.Id, sessionId), Is.Null);
            });
        }
        finally {
            RemoteSession.End(session);
        }
    }

    //A read of a session that waits at its prompt, with nothing new, has nothing to wait for. One whose command prints nothing yet still runs,
    //even while the last prompt shows, as on a host that does not echo.
    [Test]
    public async Task IdleSessionsReadAtOnce() {
        SignIn(Auth.PopulateAccessPath(["ares:write", "secure shell:write"]));
        (RemoteSession.Session session, Func<string, Task> print) = OpenFakeSession(sessionId);

        async Task<(JsonElement result, TimeSpan took, string open)> Read(object arguments) {
            System.Diagnostics.Stopwatch watch = System.Diagnostics.Stopwatch.StartNew();
            List<JsonDocument> payloads = await ChatAsync(null, ["ssh_session"], ToolCall("ssh_session", JsonSerializer.Serialize(arguments)), ANSWER);
            return (JsonDocument.Parse(ToolResults(payloads[^1]).Single()).RootElement, watch.Elapsed, UserMessage(payloads[0]));
        }

        try {
            await print("welcome\r\nadmin@host:~$ ");
            (JsonElement result, TimeSpan took, string open) first = await Read(new { session = session.Id });
            (JsonElement result, TimeSpan took, string open) idle = await Read(new { session = session.Id });
            (JsonElement result, TimeSpan took, string open) waiting = await Read(new { session = session.Id, wait = 2 });

            await RemoteSession.SendAsync(session, "true", false);
            await print("true\r\nadmin@host:~$ "); //at once, in the same step of the clock
            (JsonElement result, TimeSpan took, string open) printed = await Read(new { session = session.Id });
            (JsonElement result, TimeSpan took, string open) after = await Read(new { session = session.Id });

            await RemoteSession.SendAsync(session, "sleep 60", false);
            (JsonElement result, TimeSpan took, string open) busy = await Read(new { session = session.Id, wait = 1 });

            Assert.Multiple(() => {
                Assert.That(first.open, Does.Contain(session.Id).And.Not.Contain("nothing new to read"));
                Assert.That(first.result.GetProperty("output").GetString(), Does.Contain("welcome"));
                Assert.That(first.result.TryGetProperty("note", out _), Is.False);

                Assert.That(idle.open, Does.Contain("at its prompt with nothing new to read"), "the model has no reason to read it");
                Assert.That(idle.result.GetProperty("running").GetBoolean(), Is.False);
                Assert.That(idle.result.GetProperty("output").GetString(), Is.Empty);
                Assert.That(idle.result.GetProperty("note").GetString(), Does.Contain("Nothing new"));
                Assert.That(idle.took, Is.LessThan(TimeSpan.FromSeconds(5)), "not the 10 seconds a read waits by default");

                Assert.That(waiting.took, Is.GreaterThan(TimeSpan.FromSeconds(1.8)), "a call that says how long to wait does, such as for a console's log");
                Assert.That(waiting.result.GetProperty("running").GetBoolean(), Is.False);

                Assert.That(printed.result.GetProperty("output").GetString(), Does.Contain("true"));
                Assert.That(after.result.GetProperty("note").GetString(), Does.Contain("Nothing new"), "at rest again after a quick command");
                Assert.That(after.took, Is.LessThan(TimeSpan.FromSeconds(5)));

                Assert.That(busy.open, Does.Not.Contain("nothing new to read"));
                Assert.That(busy.result.GetProperty("running").GetBoolean(), Is.True, "typed, and nothing printed since");
            });
        }
        finally {
            RemoteSession.End(session);
        }
    }

    //A.R.E.S. reads before it types only where the user can type too: the rule goes with a session in a window, not with every session.
    //Such a session never reads as having nothing new, as the user can type at any time.
    [Test]
    public async Task OnlySessionsInAWindowAreReadBeforeTyping() {
        SignIn(Auth.PopulateAccessPath(["ares:write", "secure shell:write"]));
        (RemoteSession.Session session, Func<string, Task> print) = OpenFakeSession(sessionId);

        const string RULE = "Before you type in a session";
        try {
            await print("admin@host:~$ ");
            await ChatAsync(null, ["ssh_session"], ToolCall("ssh_session", JsonSerializer.Serialize(new { session = session.Id })), ANSWER);

            JsonDocument own = (await ChatAsync(null, ["ssh_session"], ANSWER))[0];
            session.State = RemoteSession.State.TakenOver;
            JsonDocument taken = (await ChatAsync(null, ["ssh_session"], ANSWER))[0];

            Assert.Multiple(() => {
                Assert.That(UserMessage(own), Does.EndWith(", at its prompt with nothing new to read)]"));
                Assert.That(UserMessage(taken), Does.Contain("the user has it open in a window too). " + RULE).And.Not.Contain("nothing new to read"));
                Assert.That(ToolDescription(own, "ssh_session"), Does.Not.Contain(RULE));
                Assert.That(ToolDescription(taken, "ssh_session"), Is.EqualTo(ToolDescription(own, "ssh_session")), "the tools stay the same, for the providers' caches");
            });
        }
        finally {
            session.State = RemoteSession.State.Open;
            RemoteSession.End(session);
        }
    }

    //The call that opens a session can type its first command: once the host shows its prompt, so a question, such as a login, never takes it.
    [Test]
    public async Task TheFirstCommandGoesWithTheCallThatOpensTheSession() {
        using FakeTelnetServer server = new FakeTelnetServer();
        using Devices devices = new Devices();
        devices.Add("switch1", ("name", "core-sw1"), ("ip", "127.0.0.1"), (".overwriteprotocol", $"telnet:{server.Port}"), ("username", "admin"), ("password", "s3cret"));
        devices.Add("switch2", ("name", "core-sw2"), ("ip", "127.0.0.1"), (".overwriteprotocol", $"telnet:{server.Port}"));
        SignIn(Auth.PopulateAccessPath(["ares:write", "telnet:write", "devices:read", "vault:read"]));

        async Task<JsonElement> Open(string device, string input) =>
            JsonDocument.Parse(ToolResults((await ChatAsync(LOAD_TOOLS, ToolCall("telnet_session", JsonSerializer.Serialize(new { device, open = true, input, wait = 3 })), ANSWER))[^1]).Single()).RootElement;

        try {
            JsonElement opened = await Open("core-sw1", "echo pager-off\necho first-command");
            string output = opened.GetProperty("output").GetString()!;
            JsonElement asking = await Open("core-sw2", "echo too-early");

            Assert.Multiple(() => {
                Assert.That(output, Does.Contain("Welcome").And.Contain("pager-off").And.Contain("first-command").And.Not.Contain("s3cret"), "what it printed before the command, and after");
                Assert.That(opened.GetProperty("running").GetBoolean(), Is.False);
                Assert.That(opened.TryGetProperty("note", out _), Is.False);

                Assert.That(asking.GetProperty("output").GetString(), Does.Contain("Username:"));
                Assert.That(asking.GetProperty("note").GetString(), Does.Contain("not typed"));
                Assert.That(asking.GetProperty("session").GetString(), Is.Not.Empty, "the session stays open, to answer");
                lock (server.Received) Assert.That(server.Received, Does.Contain("echo first-command").And.Not.Contain("echo too-early"));
            });
        }
        finally {
            foreach (RemoteSession.Session open in RemoteSession.List(sessionId, "telnet")) RemoteSession.End(open);
        }
    }

    //Every request sends the tools again: how sessions work is told by the first session tool of the request, and the others point to it.
    [Test]
    public async Task HowSessionsWorkIsToldOnce() {
        const string GUIDANCE = "To keep working in a session, pass its session id";

        SignIn(Auth.PopulateAccessPath(["ares:write", "terminal:write", "secure shell:write", "telnet:write", "serial console:write"]));
        JsonDocument all = (await ChatAsync(null, ["terminal_session", "ssh_session", "telnet_session", "serial_session"], ANSWER))[0];
        JsonDocument part = (await ChatAsync(null, ["ssh_command", "serial_session"], ANSWER))[0];
        SignIn(Auth.PopulateAccessPath(["ares:write", "secure shell:write", "telnet:write"]));
        JsonDocument some = (await ChatAsync(null, ["ssh_session", "telnet_session"], ANSWER))[0];

        Assert.Multiple(() => {
            Assert.That(ToolDescription(all, "terminal_session"), Does.Contain(GUIDANCE).And.Contain($"after {RemoteSession.IDLE_MINUTES} minutes without use"));
            foreach (string tool in new[] { "ssh_session", "telnet_session", "serial_session" }) {
                Assert.That(ToolDescription(all, tool), Does.Not.Contain(GUIDANCE).And.Contain("as the description of terminal_session says"), tool);
            }
            Assert.That(ToolDescription(all, "ssh_command"), Does.Not.Contain(GUIDANCE).And.Not.Contain("as the description of"));

            Assert.That(ToolDescription(part, "ssh_session"), Does.Contain(GUIDANCE), "the terminal is not loaded, so it can not tell it");
            Assert.That(ToolDescription(part, "serial_session"), Does.Contain("as the description of ssh_session says"));
            Assert.That(ToolDescription(some, "ssh_session"), Does.Contain(GUIDANCE), "without the terminal, the next one tells it");
            Assert.That(ToolDescription(some, "telnet_session"), Does.Contain("as the description of ssh_session says"));
        });
    }

    //A switch's ports are thousands of tokens, which every later call sends again: the model gets them when it names them.
    [Test]
    public async Task DeviceSearchReturnsThePortsOnlyByName() {
        const string PORTS = "{\"i\":[{\"n\":\"GE1/0/1\",\"i\":\"Ethernet\",\"s\":\"1 Gbps\"}]}";
        using Devices devices = new Devices();
        devices.Add("switch1", ("name", "core-sw1"), ("location", "Sam's <rack>"), (".interfaces", PORTS));
        SignIn(Auth.PopulateAccessPath(["ares:write", "devices:read"]));

        async Task<(string raw, JsonElement attributes)> Search(object arguments) {
            string raw = ToolResults((await ChatAsync(LOAD_TOOLS, ToolCall("search_devices", JsonSerializer.Serialize(arguments)), ANSWER))[^1]).Single();
            return (raw, JsonDocument.Parse(raw).RootElement.GetProperty("entries")[0].GetProperty("attributes"));
        }

        (string raw, JsonElement attributes) every = await Search(new { keyword = "core-sw1" });
        (string raw, JsonElement attributes) found = await Search(new { keyword = "GE1/0/1" });
        (string raw, JsonElement attributes) named = await Search(new { keyword = "core-sw1", attributes = "name, .Interfaces" });

        Assert.Multiple(() => {
            Assert.That(every.attributes.TryGetProperty(".interfaces", out _), Is.False);
            Assert.That(every.attributes.GetProperty("location").GetString(), Is.EqualTo("Sam's <rack>"));
            Assert.That(every.raw, Does.Contain("Sam's <rack>"), "its text as it is, not as \\u0027");
            Assert.That(found.attributes.GetProperty("name").GetString(), Is.EqualTo("core-sw1"), "the ports are still searched");
            Assert.That(named.attributes.EnumerateObject().Select(attribute => attribute.Name), Is.EquivalentTo(new[] { "name", ".interfaces" }));
            Assert.That(named.attributes.GetProperty(".interfaces").GetString(), Is.EqualTo(PORTS));
            Assert.That(named.raw, Does.Not.Contain("\\u0022"));
        });
    }

    //A device's commands depend on its manufacturer: a search tells it whichever attributes the model names, when the database has it.
    [Test]
    public async Task DeviceSearchesTellTheManufacturer() {
        using Devices devices = new Devices();
        devices.Add("switch1", ("name", "core-sw1"), ("ip", "192.0.2.4"), ("location", "Lab"), ("manufacturer", "Huawei"), ("model", "S5735"), ("operating system", "VRP"));
        devices.Add("switch2", ("name", "core-sw2"), ("location", "Lab"));
        SignIn(Auth.PopulateAccessPath(["ares:write", "devices:read", "users:read"]));

        List<JsonDocument> payloads = await ChatAsync(ToolCall("load_database", "{}"), ToolCall("search_devices", "{\"keyword\":\"core-sw\",\"attributes\":\"name,ip\"}"), ANSWER);
        JsonElement entries = JsonDocument.Parse(ToolResults(payloads[^1]).Single()).RootElement.GetProperty("entries");
        string[] Named(int i) => entries[i].GetProperty("attributes").EnumerateObject().Select(attribute => attribute.Name).ToArray();
        string Parameters(string tool) => payloads[^1].RootElement.GetProperty("tools").EnumerateArray().Select(offered => offered.GetProperty("function"))
            .First(offered => offered.GetProperty("name").GetString() == tool).GetProperty("parameters").GetRawText();

        Assert.Multiple(() => {
            Assert.That(Named(0), Is.EquivalentTo(new[] { "name", "ip", "manufacturer", "model", "operating system" }));
            Assert.That(Named(1), Is.EqualTo(new[] { "name" }), "nothing to tell");
            Assert.That(Parameters("search_devices"), Does.Contain("come manufacturer, model, operating system, when set"));
            Assert.That(Parameters("search_users"), Does.Not.Contain("manufacturer"));
        });
    }

    //A device's uplinks keep the switch by its file id, which a model can not use: they name it, and a search by the id finds it before the devices on it.
    [Test]
    public async Task UplinksNameTheirSwitch() {
        using Devices devices = new Devices();
        devices.Add("8dbeb3a4c99b2f6", ("name", "PC-1"), ("uplink", "[{\"device\":\"8dd41e46e4d8766\",\"port\":\"GE1/0/22\"}]"));
        devices.Add("8dbeb3a4c99b2f7", ("name", "PC-2"), ("uplink", "[{\"device\":\"8dd41e46e4d8766\",\"port\":\"GE1/0/2\"},{\"device\":\"gone\",\"port\":\"1\"}]"));
        devices.Add("8dbeb3a4c99b2f8", ("name", "PC-3"), ("uplink", "the one in the attic"));
        devices.Add("8dbeb3a4c99b2f9", ("name", "PC-4"), ("uplink", "[{\"device\":null,\"port\":7}]"));
        devices.Add("8dbeb3a4c99b2fa", ("name", "PC-5"), ("uplink", "[{\"device\":null,\"port\":\"1\"}]"));
        devices.Add("8dd41e46e4d8766", ("name", "Switch 04"), ("ip", "192.0.2.4"));
        SignIn(Auth.PopulateAccessPath(["ares:write", "devices:read"]));

        async Task<JsonElement[]> Search(object arguments) => JsonDocument.Parse(ToolResults(
            (await ChatAsync(LOAD_TOOLS, ToolCall("search_devices", JsonSerializer.Serialize(arguments)), ANSWER))[^1]).Single()).RootElement.GetProperty("entries").EnumerateArray().ToArray();
        static string? Attribute(JsonElement entry, string name) => entry.GetProperty("attributes").GetProperty(name).GetString();

        JsonElement[] computers = await Search(new { keyword = "PC-", attributes = "name,uplink" });
        JsonElement[] byId = await Search(new { keyword = "8DD41E46E4D8766", attributes = "name" });
        JsonElement[] first = await Search(new { keyword = "8dd41e46e4d8766", attributes = "name", limit = 1 });
        JsonElement[] byAddress = await Search(new { keyword = "192.0.2.4", attributes = "name" });

        Assert.Multiple(() => {
            Assert.That(computers.Select(entry => Attribute(entry, "uplink")), Is.EqualTo(new[] {
                "Switch 04 (192.0.2.4), port GE1/0/22",
                "Switch 04 (192.0.2.4), port GE1/0/2; gone, port 1",
                "the one in the attic",
                "[{\"device\":null,\"port\":7}]",
                "[{\"device\":null,\"port\":\"1\"}]"
            }));
            Assert.That(byId.Select(entry => Attribute(entry, "name")), Is.EqualTo(new[] { "Switch 04", "PC-1", "PC-2" }));
            Assert.That(first.Select(entry => Attribute(entry, "name")), Is.EqualTo(new[] { "Switch 04" }));
            Assert.That(byAddress.Select(entry => Attribute(entry, "name")), Is.EqualTo(new[] { "Switch 04" }), "not the devices on it");
        });
    }

    //A model that does not know a switch's manufacturer guesses its commands. The SSH and telnet tools and their loader say where to find it, to users who can.
    [Test]
    public async Task LoginToolsAskForTheManufacturerFirst() {
        const string MANUFACTURER = "find it and the model with search_devices";
        string[] tools = ["ssh_command", "ssh_session", "telnet_command", "telnet_session"];

        SignIn(Auth.PopulateAccessPath(["ares:write", "devices:read", "terminal:write", "secure shell:write", "telnet:write"]));
        List<JsonDocument> payloads = await ChatAsync(ToolCall("load_remote_access", "{\"types\":[\"ssh\",\"telnet\"]}"), ANSWER);
        SignIn(Auth.PopulateAccessPath(["ares:write", "terminal:write", "secure shell:write", "telnet:write"]));
        List<JsonDocument> without = await ChatAsync(ToolCall("load_remote_access", "{\"types\":[\"ssh\",\"telnet\"]}"), ANSWER);

        Assert.Multiple(() => {
            Assert.That(ToolDescription(payloads[0], "load_remote_access").Split(MANUFACTURER), Has.Length.EqualTo(2), "once for both types");
            Assert.That(ToolDescription(payloads[1], "load_remote_access"), Does.Not.Contain(MANUFACTURER), "the terminal is what it still loads");
            Assert.That(tools.Where(tool => ToolDescription(payloads[1], tool).Contains(MANUFACTURER)), Is.EqualTo(tools));

            Assert.That(ToolDescription(without[0], "load_remote_access"), Does.Not.Contain("search_devices"));
            Assert.That(tools.Where(tool => ToolDescription(without[1], tool).Contains("search_devices")), Is.Empty, "no access to the devices");
        });
    }

    //A result's text as it is, and its values the same. What is not JSON stays as it was.
    [TestCase("{\"a\":\"\\u0022x\\u0022 \\u003Ch1\\u003E it\\u0027s \\u03B1\",\"n\":1.50,\"l\":[true,null]}", "{\"a\":\"\\\"x\\\" <h1> it's α\",\"n\":1.50,\"l\":[true,null]}")]
    [TestCase("{\"a\": \"plain\"}", "{\"a\": \"plain\"}")]
    [TestCase("{\"path\":\"C:\\\\users\"}", "{\"path\":\"C:\\\\users\"}")]
    [TestCase("{\"a\":\"\\u001B[0m\"}", "{\"a\":\"\\u001B[0m\"}")]
    [TestCase("not json \\u0022", "not json \\u0022")]
    [TestCase("{\"a\":\"\\uD800\"}", "{\"a\":\"\\uD800\"}")]
    public void ResultsReachTheModelWithoutEscapes(string json, string expected) => Assert.That(Ares.PlainJson(json), Is.EqualTo(expected));

    //Every later call of the response sends a result again: a long one loses its last items, says how many, and still reads as JSON.
    [Test]
    public void LongResultsLoseTheirLastItems() {
        string Entries(int count, int length) => JsonSerializer.Serialize(new {
            entries = Enumerable.Range(0, count).Select(i => new { n = i, message = new string('x', length) }), more = false
        });

        string log = Ares.FitResult(Entries(200, 500));
        using JsonDocument cut = JsonDocument.Parse(log);
        int kept = cut.RootElement.GetProperty("entries").GetArrayLength();

        //a firewall can answer on every port, and the list is inside the host's
        string ports = Ares.FitResult(JsonSerializer.Serialize(new[] { new { host = "10.0.0.1", open = Enumerable.Range(1, 65535).ToArray() }, new { host = "10.0.0.2", open = new[] { 22, 443 } } }));
        using JsonDocument scan = JsonDocument.Parse(ports);

        string rows = Ares.FitResult(JsonSerializer.Serialize(new { columns = new[] { "Name", "Path" }, rows = Enumerable.Range(0, 200).Select(i => new[] { $"p{i}", new string('y', 300) }), total = 450 }));
        using JsonDocument wmi = JsonDocument.Parse(rows);

        Assert.Multiple(() => {
            Assert.That(log, Has.Length.LessThanOrEqualTo(Ares.MAX_RESULT_LENGTH).And.Length.GreaterThan(Ares.MAX_RESULT_LENGTH - 1_000), "no more than needed");
            Assert.That(cut.RootElement.GetProperty("entries").EnumerateArray().Select(entry => entry.GetProperty("n").GetInt32()), Is.EqualTo(Enumerable.Range(0, kept)), "the first stay, in order");
            Assert.That(cut.RootElement.GetProperty("leftOut").GetString(), Does.StartWith($"The last {200 - kept} of the 200 entries are left out"));
            Assert.That(cut.RootElement.GetProperty("more").GetBoolean(), Is.True);

            Assert.That(ports, Has.Length.LessThanOrEqualTo(Ares.MAX_RESULT_LENGTH));
            Assert.That(scan.RootElement[0].GetProperty("leftOut").GetString(), Does.Contain("of the 65535 open are left out"));
            Assert.That(scan.RootElement[1].TryGetProperty("leftOut", out _), Is.False);
            Assert.That(scan.RootElement[1].GetProperty("open").GetArrayLength(), Is.EqualTo(2));

            Assert.That(rows, Has.Length.LessThanOrEqualTo(Ares.MAX_RESULT_LENGTH));
            Assert.That(wmi.RootElement.GetProperty("columns").GetArrayLength(), Is.EqualTo(2));
            Assert.That(wmi.RootElement.GetProperty("total").GetInt32(), Is.EqualTo(450), "its card shows how many of these it has");
        });
    }

    //A list with one item has nothing to lose, but one inside that item can.
    [Test]
    public void LongListsInsideASingleItemAreShortened() {
        string result = Ares.FitResult(JsonSerializer.Serialize(new { entries = new[] { new { name = "pc", rows = Enumerable.Repeat(new string('x', 100), 1_000) } } }));
        using JsonDocument document = JsonDocument.Parse(result);

        Assert.Multiple(() => {
            Assert.That(result, Has.Length.LessThanOrEqualTo(Ares.MAX_RESULT_LENGTH));
            Assert.That(document.RootElement.GetProperty("entries")[0].GetProperty("leftOut").GetString(), Does.Contain("of the 1000 rows are left out"));
        });
    }

    //What has nothing to lose, or fits, stays as it was.
    [Test]
    public void ResultsThatCanNotLoseItemsStayWhole() {
        string session = JsonSerializer.Serialize(new { session = "1", output = new string('"', 16_000), running = false }); //escaped, longer than the limit
        string one = JsonSerializer.Serialize(new { columns = new[] { "Name", "Path" }, rows = new[] { new[] { "p", new string('y', 30_000) } }, total = 1 });
        string device = JsonSerializer.Serialize(new { entries = new[] { new { file = "1", attributes = new Dictionary<string, string> { [".interfaces"] = new string('p', 30_000) } } }, total = 1 });
        string pings = JsonSerializer.Serialize(Enumerable.Repeat(-1, 10_000)); //a value for each host, in order
        string text = new string('t', 30_000);
        string fits = JsonSerializer.Serialize(new { entries = Enumerable.Repeat("e", 200), more = false });

        Assert.Multiple(() => {
            foreach (string result in new[] { session, one, device, pings, text, fits }) {
                Assert.That(JsonEquals(Ares.FitResult(result), result), Is.True, result[..40]);
            }
        });

        static bool JsonEquals(string a, string b) => a == b || JsonElement.DeepEquals(JsonDocument.Parse(a).RootElement, JsonDocument.Parse(b).RootElement);
    }

    //A search of many devices with all their attributes returns the ones that fit, and one for a few attributes returns them all.
    [Test]
    public async Task LongDeviceSearchesAreCut() {
        using Devices devices = new Devices();
        for (int i = 0; i < 60; i++) devices.Add($"pc{i:D2}", ("name", $"PC-{i:D2}"), ("ip", $"10.0.0.{i}"), ("notes", new string('n', 1_000)));
        SignIn(Auth.PopulateAccessPath(["ares:write", "devices:read"]));

        async Task<(string raw, JsonElement root)> Search(object arguments) {
            string raw = ToolResults((await ChatAsync(LOAD_TOOLS, ToolCall("search_devices", JsonSerializer.Serialize(arguments)), ANSWER))[^1]).Single();
            return (raw, JsonDocument.Parse(raw).RootElement);
        }

        (string raw, JsonElement root) every = await Search(new { keyword = "pc-", limit = 60 });
        (string raw, JsonElement root) few = await Search(new { keyword = "pc-", limit = 60, attributes = "name, ip" });

        Assert.Multiple(() => {
            Assert.That(every.raw, Has.Length.LessThanOrEqualTo(Ares.MAX_RESULT_LENGTH));
            Assert.That(every.root.GetProperty("entries").GetArrayLength(), Is.InRange(15, 25));
            Assert.That(every.root.GetProperty("total").GetInt32(), Is.EqualTo(60));
            Assert.That(every.root.GetProperty("leftOut").GetString(), Does.Contain("of the 60 entries are left out").And.Contain("ask for fewer fields"));
            Assert.That(few.root.GetProperty("entries").GetArrayLength(), Is.EqualTo(60));
            Assert.That(few.root.TryGetProperty("leftOut", out _), Is.False);
        });
    }

    //Output reads as the terminal shows it: a line drawn again over itself is one line, as PSReadLine draws the input of a remote shell
    //once for every piece of its echo, and so is a line that runs on past the edge of the screen.
    [Test]
    public void RedrawnLinesReadOnce() {
        const string E = "\u001b";
        string Redraw(string input, int end) => $"{E}[?25l{E}[9;27H{E}[93m{input}{E}[39;49m{E}[0m{E}[9;{end}H{E}[?25h";
        string psReadLine = "PS C:\\Users\\it.assistant> " + Redraw("R", 28) + Redraw("Resolve-DnsName google.com", 53)
            + Redraw($"Resolve-DnsName{E}[39;49m {E}[37mgoogle.com{E}[39;49m {E}[90m-Type{E}[39;49m {E}[37mA", 61) + "\r\n\r\nName\r\n";
        string wrapping = "PS> " + $"{E}[5;5Habcdefghijklmnopqrstuvwxyz" + $"{E}[5;5Habcdefghijklmnopqrstuvwxyz!{E}[6;12H" + "\r\nok";

        Assert.Multiple(() => {
            Assert.That(RemoteSession.PlainText(psReadLine), Is.EqualTo("PS C:\\Users\\it.assistant> Resolve-DnsName google.com -Type A\n\nName\n"));
            Assert.That(RemoteSession.PlainText(wrapping, 20, 10), Is.EqualTo("PS> abcdefghijklmnopqrstuvwxyz!\nok"));
            Assert.That(RemoteSession.PlainText("$ lss\b\u001b[K\r\nfile"), Is.EqualTo("$ ls\nfile"), "readline backs over a character");
            Assert.That(RemoteSession.PlainText("ab\bc"), Is.EqualTo("ac"));
            Assert.That(RemoteSession.PlainText("Downloading 10%\rDownloading 100%\r\nDone"), Is.EqualTo("Downloading 100%\nDone"));
            Assert.That(RemoteSession.PlainText($"{E}]0;title\u0007{E}[31mred{E}[0m {E}(Bplain\u0001"), Is.EqualTo("red plain"));
            Assert.That(RemoteSession.PlainText("one\ntwo\r\n"), Is.EqualTo("one\ntwo\n"));
            Assert.That(RemoteSession.PlainText($"old\r\n{E}[H{E}[2Jnew"), Is.EqualTo("old\nnew"), "a cleared screen keeps what it showed");
            Assert.That(RemoteSession.PlainText($"cut {E}[3"), Is.EqualTo("cut"), "a sequence cut off at the end of a read");

            //a read after input starts where the prompt of the read before it left the cursor
            Assert.That(RemoteSession.PlainText($"{E}[?25l{E}[9;50Hping -n 4 1.1.1.1{E}[9;67H{E}[?25h\r\n\r\nPinging 1.1.1.1\r\n"), Is.EqualTo("ping -n 4 1.1.1.1\n\nPinging 1.1.1.1\n"));
            Assert.That(RemoteSession.PlainText("Name    Type   \r\n----    ----   \r\nPS> "), Is.EqualTo("Name    Type\n----    ----\nPS>"), "a table's padding");
            Assert.That(RemoteSession.PlainText("12345 789 abc", 10, 5), Is.EqualTo("12345 789 abc"), "the space a line runs on after");
            Assert.That(RemoteSession.PlainText($"a\r\n{E}[5Gb"), Is.EqualTo("a\n    b"), "blanks between text");
        });
    }

    //A read after input waits for what the input printed: past a pause after the echo, and past older output that was not read yet,
    //which comes first. The commands print what their echo does not show.
    [Test]
    [Platform(Exclude = "Win")]
    public async Task SessionReadsWaitForTheInputsOutput() {
        RemoteSession.Session session = await Terminal.OpenSessionAsync(sessionId);
        try {
            await RemoteSession.ReadAsync(session, TimeSpan.FromSeconds(5)); //the prompt

            async Task<(string output, bool running)> Type(string input, TimeSpan wait) {
                long since = Environment.TickCount64;
                await RemoteSession.SendAsync(session, input, false);
                (string output, bool running, _) = await RemoteSession.ReadAsync(session, wait, since);
                return (output, running);
            }

            (string slow, bool slowRunning) = await Type("sleep 1.5; echo slow-$((40+2))", TimeSpan.FromSeconds(10));
            (_, bool partRunning) = await Type("sleep 1; echo left-$((1+1))", TimeSpan.FromMilliseconds(500));
            await Task.Delay(2500); //it prints, and no one reads it
            (string answer, bool answerRunning) = await Type("echo answer-$((2+2))", TimeSpan.FromSeconds(10));

            Assert.Multiple(() => {
                Assert.That(slow, Does.Contain("slow-42"));
                Assert.That(slowRunning, Is.False, "it ended at the prompt");
                Assert.That(partRunning, Is.True, "the wait ran out");
                Assert.That(answer, Does.Contain("left-2").And.Contain("answer-4"));
                Assert.That(answer.IndexOf("left-2"), Is.LessThan(answer.IndexOf("answer-4")));
                Assert.That(answerRunning, Is.False);
            });
        }
        finally {
            RemoteSession.End(session);
        }
    }

    //Earlier requests reach the model as text only: the request lists the user's open sessions after their message, so a later request can reuse one.
    //The tools stay the same as sessions open and close, providers cache the start of a request, its tools first.
    [Test]
    [Platform(Exclude = "Win")]
    public async Task OpenSessionsAreListedForLaterRequests() {
        SignIn(Auth.PopulateAccessPath(["ares:write", "terminal:write"]));
        RemoteSession.Session session = await Terminal.OpenSessionAsync(sessionId);
        try {
            JsonDocument open = (await ChatAsync(null, ["terminal_session"], ANSWER))[0];
            RemoteSession.End(session);
            JsonDocument closed = (await ChatAsync(null, ["terminal_session"], ANSWER))[0];

            //the one-off command points to the session tool too
            Assert.Multiple(() => {
                Assert.That(UserMessage(open), Does.StartWith("Ping 127.0.0.1\n\n[Open now, to reuse by session id: ").And.Contain($"terminal_session {session.Id} (").And.EndWith("]"));
                Assert.That(UserMessage(closed), Is.EqualTo("Ping 127.0.0.1"), "nothing when none is open");
                Assert.That(open.RootElement.GetProperty("tools").GetRawText(), Is.EqualTo(closed.RootElement.GetProperty("tools").GetRawText()));
                Assert.That(ToolDescription(open, "terminal_session"), Does.Contain("reuse").And.Not.Contain(session.Id));
                Assert.That(ToolDescription(open, "terminal_command"), Does.Contain("listed at the end of the user's latest message, call terminal_session with its id"));
            });
        }
        finally {
            RemoteSession.End(session);
        }
    }

    //The chat asks once, when it shows a conversation: only the user's own sessions read as open.
    [Test]
    [Platform(Exclude = "Win")]
    public async Task SessionStatesAreTheUsersOwn() {
        SignIn(Auth.PopulateAccessPath(["ares:write", "terminal:write"]));
        RemoteSession.Session mine = await Terminal.OpenSessionAsync(sessionId);
        RemoteSession.Session theirs = await Terminal.OpenSessionAsync("someone-else");

        async Task<Dictionary<string, string>> States(params string[] ids) {
            using HttpClient browser = new HttpClient();
            using HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{port}/ares/session/state?ids={String.Join(",", ids)}");
            request.Headers.Add("Cookie", $"{Auth.SESSION_COOKIE}={sessionId}");

            Task<HttpResponseMessage> response = browser.SendAsync(request);
            HttpListenerContext ctx = await listener.GetContextAsync();

            byte[] body = RemoteSession.StateHandler(ctx);
            ctx.Response.Close();
            (await response).Dispose();
            return JsonSerializer.Deserialize<Dictionary<string, string>>(body)!;
        }

        try {
            Dictionary<string, string> open = await States(mine.Id, theirs.Id, "no-such-session");
            RemoteSession.End(mine);
            Dictionary<string, string> ended = await States(mine.Id);

            Assert.Multiple(() => {
                Assert.That(open[mine.Id], Is.EqualTo("open"));
                Assert.That(open[theirs.Id], Is.EqualTo("closed"), "another user's session");
                Assert.That(open["no-such-session"], Is.EqualTo("closed"));
                Assert.That(ended[mine.Id], Is.EqualTo("closed"));
            });
        }
        finally {
            RemoteSession.End(mine);
            RemoteSession.End(theirs);
        }
    }

    [Test]
    public void TerminalActionsAreLoggedOnBehalfOfTheUser() {
        Assert.That(RemoteSession.AresOrigin("alice"), Is.EqualTo("A.R.E.S. o/b/o alice"));
    }

    //Supervised, a call waits for the user and only an allowed one runs. Without an answer it does not run either.
    [TestCase(true)]
    [TestCase(false)]
    [TestCase(null)]
    public async Task SupervisedToolsRunOnlyWhenAllowed(bool? answer) {
        SignIn(Auth.PopulateAccessPath(["ares:write", "network utilities:write"]));
        List<Ares.ToolApproval> asked = new List<Ares.ToolApproval>();

        List<JsonDocument> payloads = await ChatAsync(approvals => {
            asked.AddRange(approvals);
            return Task.FromResult(approvals.Select(_ => answer).ToArray());
        }, LOAD_TOOLS, ToolCall("mac_lookup", "{\"query\":\"00:1A:2B:3C:4D:5E\"}"), ANSWER);
        string result = ToolResults(payloads[^1]).Single();

        Assert.Multiple(() => {
            Assert.That(asked.Select(approval => (approval.Name, approval.Arguments, approval.Allowed)), Is.EqualTo(new[] { ("mac_lookup", "{\"query\":\"00:1A:2B:3C:4D:5E\"}", (bool?)null) }));
            if (answer == true) {
                Assert.That(result, Does.StartWith("[").And.Not.Contain("denied"));
            }
            else {
                Assert.That(result, Does.Contain("\"denied\":true").And.Contain(answer is null ? "did not answer" : "denied this tool call"));
            }
        });
    }

    //A refused call runs nothing, so it is not put to the user.
    [Test]
    public async Task RefusedToolsAreNotPutToTheUser() {
        SignIn(Auth.PopulateAccessPath(["ares:write", "snmp polling:write"]));
        int asked = 0;

        List<JsonDocument> payloads = await ChatAsync(approvals => {
            asked += approvals.Length;
            return Task.FromResult(approvals.Select(_ => (bool?)true).ToArray());
        }, LOAD_TOOLS, SNMP_GET, ANSWER);

        Assert.Multiple(() => {
            Assert.That(asked, Is.Zero);
            Assert.That(ToolResults(payloads[^1]).Single(), Does.Contain("not authorized to use the saved SNMP profiles"));
        });
    }

    //The user approves a call as its card shows it, by the arguments' exact names, while the tools read them in any case.
    //A name given twice or one the tool does not take could run what the card does not show: the call is refused, not put to the user.
    [TestCase("{\"query\":\"00:1A:2B:3C:4D:5E\",\"QUERY\":\"00:1A:2B:3C:4D:5F\"}", "given more than once")]
    [TestCase("{\"query\":\"00:1A:2B:3C:4D:5E\",\"query\":\"00:1A:2B:3C:4D:5F\"}", "given more than once")]
    [TestCase("{\"query\":\"00:1A:2B:3C:4D:5E\",\"host\":\"10.0.0.1\"}", "has no parameter named host")]
    public async Task AmbiguousArgumentsAreRefused(string arguments, string refusal) {
        SignIn(Auth.PopulateAccessPath(["ares:write", "network utilities:write"]));
        int asked = 0;

        List<JsonDocument> payloads = await ChatAsync(approvals => {
            asked += approvals.Length;
            return Task.FromResult(approvals.Select(_ => (bool?)true).ToArray());
        }, LOAD_TOOLS, ToolCall("mac_lookup", arguments), ANSWER);

        Assert.Multiple(() => {
            Assert.That(asked, Is.Zero);
            Assert.That(ToolResults(payloads[^1]).Single(), Does.Contain(refusal));
        });
    }

    //The card, and the history, have the arguments by the names of the tool's parameters, the ones the tool reads.
    [Test]
    public async Task ArgumentsAreShownByTheirParameterNames() {
        SignIn(Auth.PopulateAccessPath(["ares:write", "network utilities:write"]));
        List<Ares.ToolApproval> asked = new List<Ares.ToolApproval>();

        List<JsonDocument> payloads = await ChatAsync(approvals => {
            asked.AddRange(approvals);
            return Task.FromResult(approvals.Select(_ => (bool?)true).ToArray());
        }, LOAD_TOOLS, ToolCall("mac_lookup", "{\"QUERY\":\"00:1A:2B:3C:4D:5E\"}"), ANSWER);

        Assert.Multiple(() => {
            Assert.That(asked.Select(approval => approval.Arguments), Is.EqualTo(new[] { "{\"query\":\"00:1A:2B:3C:4D:5E\"}" }));
            Assert.That(ToolResults(payloads[^1]).Single(), Does.StartWith("[").And.Not.Contain("error"));
        });
    }

    //A vault credential given with a host, rather than a device, goes to whatever answers there: the call waits for the user in either mode,
    //and without anyone to ask, it does not run. With a device, the credential goes to the device's address in the database, as usual.
    [Test]
    public async Task CredentialsSentToAHostAlwaysWaitForTheUser() {
        Vault.CredentialEntry login = new Vault.CredentialEntry { guid = Guid.NewGuid(), name = "Lab login", username = "admin", password = "s3cret" };
        using SavedVault vault = new SavedVault(login);
        using Devices devices = new Devices();
        devices.Add("lab1", ("name", "lab-1"), ("ip", "127.0.0.1"));

        SignIn(Auth.PopulateAccessPath(["ares:write", "secure shell:write", "telnet:write", "devices:read", "vault:read"]));
        List<Ares.ToolApproval> asked = new List<Ares.ToolApproval>();
        async Task<string> Call(string tool, object arguments) => ToolResults((await ChatAsync(approvals => {
            asked.AddRange(approvals);
            return Task.FromResult(approvals.Select(_ => (bool?)false).ToArray());
        }, LOAD_TOOLS, ToolCall(tool, JsonSerializer.Serialize(arguments)), ANSWER))[^1]).Single();

        string[] results = [
            await Call("ssh_command", new { host = "127.0.0.1:1", credential = "Lab login", command = "uptime" }),
            await Call("ssh_session", new { host = "127.0.0.1:1", credential = "Lab login" }),
            await Call("telnet_command", new { host = "127.0.0.1:1", credential = "Lab login", command = "show version" }),
            await Call("ssh_command", new { device = "lab-1", credential = "Lab login", command = "uptime" })
        ];
        string unattended = ToolResults((await ChatAsync(LOAD_TOOLS, ToolCall("ssh_command", JsonSerializer.Serialize(new { host = "127.0.0.1:1", credential = "Lab login", command = "uptime" })), ANSWER))[^1]).Single();

        Assert.Multiple(() => {
            Assert.That(asked.Select(approval => (approval.Name, approval.Always)), Is.EqualTo(new[] { ("ssh_command", true), ("ssh_session", true), ("telnet_command", true), ("ssh_command", false) }));
            Assert.That(asked.Select(approval => approval.Credential), Is.EqualTo(new[] { true, true, true, false }), "allowing the rest does not allow them");
            Assert.That(asked[0].Reason, Is.EqualTo("Sends the vault credential Lab login to 127.0.0.1:1, which is not in the devices database."));
            Assert.That(asked[^1].Reason, Is.Null);
            Assert.That(results, Has.All.Contain("denied this tool call"));
            Assert.That(unattended, Does.Contain("the user can not be asked here"));
        });
    }

    private const string SYSLOG_READ = "{\"limit\":1}";
    private const string PING_HOST   = "{\"query\":\"127.0.0.1\"}";
    private const string MAC_QUERY   = "{\"query\":\"00:1A:2B:3C:4D:5E\"}";

    //Once a response read outside content, which anyone could have written to steer the model, the calls of its later rounds wait for the user
    //in either mode, with why, and without anyone to ask, they do not run. The calls of the round that read it were chosen before it, and the
    //tools that only read Pro-test's own records still run.
    [Test]
    public async Task OutsideContentMakesLaterCallsWaitForTheUser() {
        SignIn(Auth.PopulateAccessPath(["ares:write", "network utilities:write", "syslog:write"]));
        List<Ares.ToolApproval> asked = new List<Ares.ToolApproval>();

        await ChatAsync(approvals => {
            asked.AddRange(approvals);
            return Task.FromResult(approvals.Select(approval => (bool?)(approval.Name != "ping")).ToArray());
        }, LOAD_TOOLS, ToolCalls(("syslog", SYSLOG_READ), ("ping", PING_HOST)), ToolCalls(("ping", PING_HOST), ("mac_lookup", MAC_QUERY)), ANSWER);

        string[] unattended = ToolResults((await ChatAsync(LOAD_TOOLS, ToolCall("syslog", SYSLOG_READ), ToolCalls(("ping", PING_HOST), ("mac_lookup", MAC_QUERY)), ANSWER))[^1]);

        Assert.Multiple(() => {
            Assert.That(asked.Select(approval => (approval.Name, approval.Always)), Is.EqualTo(new[] { ("syslog", false), ("ping", false), ("ping", true), ("mac_lookup", false) }));
            Assert.That(asked[2].Reason, Is.EqualTo("This response read outside content, from syslog, which could try to steer its next calls."));
            Assert.That(asked.Select(approval => approval.Credential), Has.All.False, "allowing the rest allows them");
            Assert.That(unattended, Has.Length.EqualTo(3));
            Assert.That(unattended.ElementAtOrDefault(1), Does.Contain("from syslog").And.Contain("the user can not be asked here"));
            Assert.That(unattended.ElementAtOrDefault(2), Does.StartWith("[").And.Not.Contain("error"));
        });
    }

    //A call that did not run read nothing, and results that hold nothing anyone could write, such as round trips, steer nothing.
    [Test]
    public async Task OnlyCallsThatReadOutsideContentExposeTheResponse() {
        SignIn(Auth.PopulateAccessPath(["ares:write", "network utilities:write", "syslog:write"]));
        List<Ares.ToolApproval> asked = new List<Ares.ToolApproval>();

        await ChatAsync(approvals => {
            asked.AddRange(approvals);
            return Task.FromResult(approvals.Select(approval => (bool?)(approval.Name != "syslog")).ToArray());
        }, LOAD_TOOLS, ToolCalls(("syslog", SYSLOG_READ), ("ping", PING_HOST)), ToolCall("ping", PING_HOST), ANSWER);

        Assert.That(asked.Select(approval => (approval.Name, approval.Always)), Is.EqualTo(new[] { ("syslog", false), ("ping", false), ("ping", false) }));
    }

    //Images the user attached are outside content from the first round on: a screenshot of a page or a log can say anything.
    [Test]
    public async Task AttachedImagesAreOutsideContent() {
        SignIn(Auth.PopulateAccessPath(["ares:write", "network utilities:write"]));
        List<Ares.ToolApproval> asked = new List<Ares.ToolApproval>();

        await ChatAsync(approvals => {
            asked.AddRange(approvals);
            return Task.FromResult(approvals.Select(_ => (bool?)false).ToArray());
        }, null, [new Ares.Frame("image/png", [0x89, 0x50, 0x4E, 0x47])], LOAD_TOOLS, ToolCalls(("ping", PING_HOST), ("mac_lookup", MAC_QUERY)), ANSWER);

        Assert.Multiple(() => {
            Assert.That(asked.Select(approval => (approval.Name, approval.Always)), Is.EqualTo(new[] { ("ping", true), ("mac_lookup", false) }));
            Assert.That(asked.FirstOrDefault()?.Reason, Is.EqualTo("This response read outside content, from the attached images, which could try to steer its next calls."));
        });
    }

    //So are the files the user attached: a log or a config can say anything.
    [Test]
    public async Task AttachedFilesAreOutsideContent() {
        SignIn(Auth.PopulateAccessPath(["ares:write", "network utilities:write"]));
        userText = Ares.WithFiles("Ping the hosts in the file", [new Ares.AttachedFile("hosts.txt", "127.0.0.1")]);
        List<Ares.ToolApproval> asked = new List<Ares.ToolApproval>();

        await ChatAsync(approvals => {
            asked.AddRange(approvals);
            return Task.FromResult(approvals.Select(_ => (bool?)false).ToArray());
        }, LOAD_TOOLS, ToolCalls(("ping", PING_HOST), ("mac_lookup", MAC_QUERY)), ANSWER);

        Assert.Multiple(() => {
            Assert.That(asked.Select(approval => (approval.Name, approval.Always)), Is.EqualTo(new[] { ("ping", true), ("mac_lookup", false) }));
            Assert.That(asked.FirstOrDefault()?.Reason, Is.EqualTo("This response read outside content, from the attached files, which could try to steer its next calls."));
        });
    }

    //WMI and the remote shell log in with the account Pro-test runs as: to a host that is not a device's address, as the devices database
    //writes it, the call waits for the user in either mode. A name that only starts like a device's is not one, nor is a device's name.
    [Test]
    [Platform(Include = "Win")]
    public async Task ServerLoginsToOtherHostsWaitForTheUser() {
        using Devices devices = new Devices();
        devices.Add("lab1", ("name", "lab-1"), ("hostname", "LAB-1.corp.example"), ("ip", "192.0.2.10; 192.0.2.11"));

        SignIn(Auth.PopulateAccessPath(["ares:write", "wmi:write", "remote shell:write", "devices:read"]));
        List<Ares.ToolApproval> asked = new List<Ares.ToolApproval>();
        async Task Call(string tool, object arguments) => await ChatAsync(approvals => {
            asked.AddRange(approvals);
            return Task.FromResult(approvals.Select(_ => (bool?)false).ToArray());
        }, LOAD_TOOLS, ToolCall(tool, JsonSerializer.Serialize(arguments)), ANSWER);

        const string QUERY = "SELECT Caption FROM Win32_OperatingSystem";
        await Call("wmi_query", new { target = "192.0.2.99", query = QUERY });
        await Call("wmi_query", new { target = "lab-1.corp.example.net", query = QUERY });
        await Call("wmi_query", new { target = "lab-1", query = QUERY });
        await Call("wmi_query", new { target = "lab-1.CORP.example", query = QUERY });
        await Call("wmi_query", new { target = "192.0.2.11", query = QUERY });
        await Call("winrm_command", new { host = "192.0.2.99", command = "hostname" });
        await Call("winrm_command", new { device = "lab-1", command = "hostname" });
        await Call("winrm_session", new { host = "192.0.2.99" });
        string unattended = ToolResults((await ChatAsync(LOAD_TOOLS, ToolCall("wmi_query", JsonSerializer.Serialize(new { target = "192.0.2.99", query = QUERY })), ANSWER))[^1]).Single();

        Assert.Multiple(() => {
            Assert.That(asked.Select(approval => (approval.Name, approval.Always)), Is.EqualTo(new[] {
                ("wmi_query", true), ("wmi_query", true), ("wmi_query", true), ("wmi_query", false), ("wmi_query", false),
                ("winrm_command", true), ("winrm_command", false), ("winrm_session", true)
            }));
            Assert.That(asked.Select(approval => approval.Credential), Is.EqualTo(asked.Select(approval => approval.Always)), "allowing the rest does not allow them");
            Assert.That(asked.FirstOrDefault()?.Reason, Is.EqualTo("Logs in to 192.0.2.99 with the Windows account Pro-test runs as, and 192.0.2.99 is not a device's address in the devices database."));
            Assert.That(unattended, Does.Contain("the user can not be asked here"));
        });
    }

    //A saved SNMP profile's credentials go to the target as given: to one that is not a device's address, the call waits for the user
    //in either mode. A community the model gives is no saved credential.
    [Test]
    public async Task SnmpProfilesToOtherHostsWaitForTheUser() {
        using Devices devices = new Devices();
        devices.Add("sw1", ("name", "core-sw1"), ("ip", "192.0.2.20"));

        HashSet<string> access = Auth.PopulateAccessPath(["ares:write", "snmp polling:write"]);
        access.Add("/config/snmpprofiles/list");
        SignIn(access);

        List<Ares.ToolApproval> asked = new List<Ares.ToolApproval>();
        async Task Call(string tool, object arguments) => await ChatAsync(approvals => {
            asked.AddRange(approvals);
            return Task.FromResult(approvals.Select(_ => (bool?)false).ToArray());
        }, LOAD_TOOLS, ToolCall(tool, JsonSerializer.Serialize(arguments)), ANSWER);

        await Call("snmp_get", new { target = "192.0.2.99", oid = "1.3.6.1.2.1.1.5.0", profile = "Core switches" });
        await Call("snmp_walk", new { target = "192.0.2.20", oid = "1.3.6.1.2.1.1", profile = "Core switches" });
        await Call("snmp_get", new { target = "192.0.2.99", oid = "1.3.6.1.2.1.1.5.0", community = "lab" });

        Assert.Multiple(() => {
            Assert.That(asked.Select(approval => (approval.Name, approval.Always)), Is.EqualTo(new[] { ("snmp_get", true), ("snmp_walk", false), ("snmp_get", false) }));
            Assert.That(asked.Select(approval => approval.Credential), Is.EqualTo(new[] { true, false, false }), "allowing the rest does not allow it");
            Assert.That(asked.FirstOrDefault()?.Reason, Is.EqualTo("Sends the credentials of the SNMP profile Core switches to 192.0.2.99, which is not a device's address in the devices database."));
        });
    }

    //Only the owner of the conversation answers, for its current request, and each call once.
    //The call's result then takes the place of its approval.
    [Test]
    public void ApprovalsBelongToTheActiveTurn() {
        string owner = $"approval-test-{Guid.NewGuid()}";
        string conversationId = Guid.NewGuid().ToString();
        string requestId = Guid.NewGuid().ToString();
        Ares.HistoryTurn turn = Ares.history.Begin(owner, conversationId, 0, requestId, "Ping it");

        try {
            Ares.ToolApproval approval = new Ares.ToolApproval(Guid.NewGuid().ToString(), "ping", "{\"query\":\"127.0.0.1\"}");
            Task<bool> answer = Ares.history.RequestApproval(turn, approval);

            Assert.Multiple(() => {
                Assert.That(Ares.history.GetState(owner, conversationId).Pending.Approvals, Is.EqualTo(new[] { approval }));
                Assert.That(Ares.history.Approve($"{owner}-other", conversationId, requestId, approval.Id, true), Is.False, "another user");
                Assert.That(Ares.history.Approve(owner, conversationId, Guid.NewGuid().ToString(), approval.Id, true), Is.False, "another request");
                Assert.That(Ares.history.Approve(owner, conversationId, requestId, Guid.NewGuid().ToString(), true), Is.False, "another call");
                Assert.That(answer.IsCompleted, Is.False);

                Assert.That(Ares.history.Approve(owner, conversationId, requestId, approval.Id, false), Is.True);
                Assert.That(answer.IsCompletedSuccessfully && !answer.Result, Is.True);
                Assert.That(Ares.history.Approve(owner, conversationId, requestId, approval.Id, true), Is.False, "answered once");
                Assert.That(Ares.history.GetState(owner, conversationId).Pending.Approvals.Single().Allowed, Is.False);
            });

            Ares.history.AppendTool(turn, new Ares.ToolResult("ping", approval.Arguments, "[]", approval.Id));
            Assert.That(Ares.history.GetState(owner, conversationId).Pending.Approvals, Is.Empty);
        }
        finally {
            Ares.history.Release(turn);
        }
    }

    [TestCase("ares:write", Description = "signed in without network utilities")]
    [TestCase("", Description = "signed in without any permission")]
    [TestCase(null, Description = "not signed in")]
    public async Task WithoutAccessNoToolsAreOffered(string? permission) {
        if (permission is not null) {
            SignIn(Auth.PopulateAccessPath(permission.Length == 0 ? [] : [permission]));
        }

        List<JsonDocument> payloads = await ChatAsync(ANSWER);

        Assert.Multiple(() => {
            Assert.That(payloads, Has.Count.EqualTo(1));
            Assert.That(payloads[0].RootElement.TryGetProperty("tools", out _), Is.False);
        });
    }

    //A provider could still return a call to a tool it was not given. It must not run.
    [Test]
    public void ToolsOutsideTheUsersAccessDoNotRun() {
        SignIn(["/ares/chat", "/tools/bulkping"]);

        InvalidOperationException? error = Assert.ThrowsAsync<InvalidOperationException>(() => ChatAsync(LOAD_TOOLS, PORT_SCAN));
        Assert.That(error?.Message, Does.Contain("not authorized to use the port_scan tool"));
    }

    //A response asks to keep going after every MAX_TOOL_ROUNDS rounds of tools, and goes on for as many more when the user agrees.
    [Test]
    public async Task LongResponsesAskToKeepGoing() {
        SignIn(Auth.PopulateAccessPath(["ares:write", "network utilities:write"]));
        List<string> asked = new List<string>();

        int rounds = Ares.MAX_TOOL_ROUNDS + 2;
        string[] replies = [.. Enumerable.Range(1, rounds).Select(n => MacLookupCall("ollama", n)), Answer("ollama", "Done.")];
        (List<JsonDocument> payloads, string reply) = await RoundsAsync("ollama", progress => { asked.Add(JsonSerializer.Serialize(progress)); return Task.FromResult(true); }, replies);

        Assert.Multiple(() => {
            Assert.That(asked, Is.EqualTo(new[] { $"{{\"rounds\":{Ares.MAX_TOOL_ROUNDS}}}" }), "once, after the first rounds");
            Assert.That(ToolResults(payloads[^1]), Has.Length.EqualTo(rounds), "every call ran");
            Assert.That(ToolResults(payloads[^1]), Has.None.Contain("stopped"));
            Assert.That(reply, Is.EqualTo("Done."));
        });
    }

    //Stopped, or without anyone to ask, the calls that wait do not run: they say so, and the model answers once more, without tools.
    [TestCase("ollama", true)]
    [TestCase("ollama", false)]
    [TestCase("anthropic", true)]
    [TestCase("openai", true)]
    public async Task StoppedResponsesAnswerWithoutTools(string type, bool ask) {
        SignIn(Auth.PopulateAccessPath(["ares:write", "network utilities:write"]));
        int asked = 0;

        string[] replies = [.. Enumerable.Range(1, Ares.MAX_TOOL_ROUNDS + 1).Select(n => MacLookupCall(type, n)), Answer(type, "Found most of them.")];
        (List<JsonDocument> payloads, string reply) = await RoundsAsync(type, ask ? _ => { asked++; return Task.FromResult(false); } : null, replies);

        JsonElement last = payloads[^1].RootElement;
        string[] results = type switch {
            "anthropic" => last.GetProperty("messages").EnumerateArray().Where(message => message.GetProperty("content").ValueKind == JsonValueKind.Array)
                .SelectMany(message => message.GetProperty("content").EnumerateArray()).Where(block => block.GetProperty("type").GetString() == "tool_result")
                .Select(block => block.GetProperty("content").GetString()!).ToArray(),
            "openai"    => last.GetProperty("input").EnumerateArray().Where(item => item.TryGetProperty("type", out JsonElement kind) && kind.GetString() == "function_call_output")
                .Select(item => item.GetProperty("output").GetString()!).ToArray(),
            _           => ToolResults(payloads[^1])
        };

        Assert.Multiple(() => {
            Assert.That(asked, Is.EqualTo(ask ? 1 : 0));
            Assert.That(payloads, Has.Count.EqualTo(Ares.MAX_TOOL_ROUNDS + 2), "the rounds, the stopped one, and the answer");
            Assert.That(results, Has.Length.EqualTo(Ares.MAX_TOOL_ROUNDS + 1));
            Assert.That(results.Count(result => result.Contains("\"stopped\":true")), Is.EqualTo(1), "only the last call did not run");
            Assert.That(results[^1], Does.Contain("The user stopped the tools for this response"));
            Assert.That(reply, Is.EqualTo("Found most of them."));

            switch (type) {
            case "ollama":
                Assert.That(last.TryGetProperty("tools", out _), Is.False);
                break;
            case "anthropic":
                Assert.That(last.GetProperty("tool_choice").GetProperty("type").GetString(), Is.EqualTo("none"));
                Assert.That(last.TryGetProperty("tools", out _), Is.True, "Anthropic reads earlier tool calls only with their tools");
                break;
            default:
                Assert.That(last.GetProperty("tool_choice").GetString(), Is.EqualTo("none"));
                break;
            }
        });
    }

    //A model that calls a tool after it was stopped is not run again, and the response says it stopped.
    [Test]
    public async Task StoppedModelsDoNotRunAgain() {
        SignIn(Auth.PopulateAccessPath(["ares:write", "network utilities:write"]));

        string[] replies = [.. Enumerable.Range(1, Ares.MAX_TOOL_ROUNDS + 2).Select(n => MacLookupCall("ollama", n))];
        (List<JsonDocument> payloads, string reply) = await RoundsAsync("ollama", _ => Task.FromResult(false), replies);

        Assert.Multiple(() => {
            Assert.That(payloads, Has.Count.EqualTo(Ares.MAX_TOOL_ROUNDS + 2));
            Assert.That(reply, Is.EqualTo($"I stopped after {Ares.MAX_TOOL_ROUNDS} rounds of tools, as you asked."));
        });
    }

    //More calls at once than MAX_TOOL_CALLS_PER_ROUND run as many at a time, and the response asks to keep going before each more.
    [Test]
    public async Task ManyCallsAtOnceAskToKeepGoing() {
        SignIn(Auth.PopulateAccessPath(["ares:write", "network utilities:write"]));
        List<string> asked = new List<string>();

        int calls = Ares.MAX_TOOL_CALLS_PER_ROUND * 2 + 1;
        (List<JsonDocument> payloads, string reply) = await RoundsAsync("ollama", progress => { asked.Add(JsonSerializer.Serialize(progress)); return Task.FromResult(true); },
            MacLookupCalls(calls), Answer("ollama", "Done."));

        Assert.Multiple(() => {
            Assert.That(asked, Is.EqualTo(new[] {
                $"{{\"ran\":{Ares.MAX_TOOL_CALLS_PER_ROUND},\"calls\":{calls}}}",
                $"{{\"ran\":{Ares.MAX_TOOL_CALLS_PER_ROUND * 2},\"calls\":{calls}}}"
            }), "before each more");
            Assert.That(payloads, Has.Count.EqualTo(2), "one round, and the answer");
            Assert.That(ToolResults(payloads[^1]), Has.Length.EqualTo(calls), "every call ran");
            Assert.That(ToolResults(payloads[^1]), Has.None.Contain("stopped"));
            Assert.That(reply, Is.EqualTo("Done."));
        });
    }

    //Stopped, or without anyone to ask, the calls past the first MAX_TOOL_CALLS_PER_ROUND do not run: they say so, and the model
    //answers once more, without tools.
    [TestCase(true)]
    [TestCase(false)]
    public async Task StoppedCallsAtOnceAnswerWithoutTools(bool ask) {
        SignIn(Auth.PopulateAccessPath(["ares:write", "network utilities:write"]));
        int asked = 0;

        int calls = Ares.MAX_TOOL_CALLS_PER_ROUND + 3;
        (List<JsonDocument> payloads, string reply) = await RoundsAsync("ollama", ask ? _ => { asked++; return Task.FromResult(false); } : null,
            MacLookupCalls(calls), Answer("ollama", "Found most of them."));
        string[] results = ToolResults(payloads[^1]);

        Assert.Multiple(() => {
            Assert.That(asked, Is.EqualTo(ask ? 1 : 0));
            Assert.That(payloads, Has.Count.EqualTo(2), "the calls, and the answer");
            Assert.That(results, Has.Length.EqualTo(calls), "every call has its result");
            Assert.That(results.Take(Ares.MAX_TOOL_CALLS_PER_ROUND), Has.None.Contain("\"stopped\":true"), "the first ones ran");
            Assert.That(results.Skip(Ares.MAX_TOOL_CALLS_PER_ROUND), Has.All.Contain("The user stopped the tools for this response"));
            Assert.That(payloads[^1].RootElement.TryGetProperty("tools", out _), Is.False);
            Assert.That(reply, Is.EqualTo("Found most of them."));
        });
    }

    //Wake-on-LAN runs the route of the device window's button. A device it can not wake is refused before the user is asked.
    [TestCase("{\"device\":\"no-mac\"}", "The device no-mac has no MAC address, which Wake-on-LAN needs.")]
    [TestCase("{\"device\":\"no-ip\"}", "The device no-ip has no IP address: Wake-on-LAN sends to its subnet's broadcast address.")]
    [TestCase("{\"device\":\"no-such-device\"}", "No device in the devices database matches no-such-device.")]
    [TestCase("{}", "Give the device.")]
    public async Task DevicesWakeOnlyWithWhatWakeOnLanNeeds(string arguments, string error) {
        Database? previous = DatabaseInstances.devices;
        DirectoryInfo directory = Directory.CreateTempSubdirectory("ares-wake-");
        Database devices = new Database("device", directory.FullName);
        void Add(string file, params (string name, string value)[] attributes) =>
            devices.dictionary[file] = new Database.Entry {
                filename   = file,
                attributes = new ConcurrentDictionary<string, Database.Attribute>(attributes.Select(attribute => KeyValuePair.Create(attribute.name, new Database.Attribute { value = attribute.value }))),
                mutex      = new Lock()
            };

        Add("1", ("name", "no-mac"), ("ip", "10.0.0.2"));
        Add("2", ("name", "no-ip"), ("hostname", "pc-2"), ("mac address", "00-00-5E-00-53-02"));

        int asked = 0;
        Task<bool?[]> Approve(Ares.ToolApproval[] approvals) {
            asked += approvals.Length;
            return Task.FromResult(approvals.Select(_ => (bool?)false).ToArray());
        }

        try {
            DatabaseInstances.devices = devices;
            SignIn(Auth.PopulateAccessPath(["ares:write", "manage hosts:write", "devices:read"]));

            using JsonDocument result = JsonDocument.Parse(ToolResults((await ChatAsync(Approve, LOAD_TOOLS, ToolCall("wake_device", arguments), ANSWER))[^1]).Single());
            Assert.Multiple(() => {
                Assert.That(result.RootElement.GetProperty("error").GetString(), Is.EqualTo(error));
                Assert.That(asked, Is.Zero);
            });
        }
        finally {
            DatabaseInstances.devices = previous;
            directory.Delete(true);
        }
    }

    //The route's errors are JSON, which the device's window reads too. None of these send a packet.
    [Test]
    public void WakeOnLanErrorsAreJson() {
        static string Error(byte[] result) => JsonDocument.Parse(result).RootElement.GetProperty("error").GetString()!;

        Assert.Multiple(() => {
            Assert.That(Error(Protocols.Wol.Wakeup("00-11-22", "10.0.0.2", "255.255.255.0")), Is.EqualTo("invalid mac address"));
            Assert.That(Error(Protocols.Wol.Wakeup("zz-zz-zz-zz-zz-zz", "10.0.0.2", "255.255.255.0")), Is.Not.Empty);
            Assert.That(Error(Protocols.Wol.Wakeup("00-00-5E-00-53-01", "not an address", "255.255.255.0")), Is.Not.Empty);
            Assert.That(Error(Protocols.Wol.Wakeup(new Dictionary<string, string>())), Is.EqualTo("invalid argument"));
        });
    }

    //A domain user's lockoutTime, which Active Directory keeps until the account is unlocked or logs on.
    [Test]
    public void LockoutsAreReadFromTheirTime() {
        static JsonElement Summary(long? time) => JsonDocument.Parse(JsonSerializer.Serialize(Ares.LockoutSummary("jdoe", time))).RootElement;
        long lockedAt = new DateTimeOffset(2026, 11, 30, 9, 15, 0, TimeSpan.Zero).ToFileTime();

        Assert.Multiple(() => {
            Assert.That(Summary(null).GetProperty("domainUser").GetBoolean(), Is.False);
            Assert.That(Summary(0).GetProperty("lockedOut").GetBoolean(), Is.False);
            Assert.That(Summary(lockedAt).GetProperty("lockedOut").GetBoolean(), Is.True);
            Assert.That(Summary(lockedAt).GetProperty("lockedOutAt").GetString(), Is.EqualTo(DateTimeOffset.FromFileTime(lockedAt).ToLocalTime().ToString("yyyy-MM-dd HH:mm")));
        });
    }

    //Zones and DHCP ranges as the Infrastructure window keeps them, a subnet or first and last addresses, read as Pro-test's windows read them.
    //Given an address, only the entries that contain it, the narrowest zone first.
    [Test]
    public async Task ZonesAndDhcpRangesAreReadAsTheWindowsReadThem() {
        using InfrastructureLists lists = new InfrastructureLists(
            "[{\"name\":\"Office\",\"network\":\"10.0.0.1/16\",\"vlan\":\"10\",\"color\":\"#2080f0\"},"
            + "{\"name\":\"Servers\",\"network\":\"10.0.5.0 - 10.0.5.63\",\"vlan\":20,\"color\":\"#f04020\"},"
            + "{\"name\":\"Mistyped\",\"network\":\"10.0.0.1/33\",\"vlan\":\"\"}]",
            "[{\"name\":\"Clients\",\"network\":\"10.0.1.100-10.0.1.199\"}]");
        SignIn(Auth.PopulateAccessPath(["ares:write", "infrastructure:write"]));

        JsonElement zones = await CallAsync("network_zones", "{}");
        JsonElement[] all = zones.GetProperty("zones").EnumerateArray().ToArray();
        JsonElement server = await CallAsync("network_zones", "{\"address\":\"10.0.5.20\"}");
        JsonElement outside = await CallAsync("network_zones", "{\"address\":\"192.168.1.1\"}");
        JsonElement dynamic = await CallAsync("dhcp_ranges", "{\"address\":\"10.0.1.150\"}");
        JsonElement fixedAddress = await CallAsync("dhcp_ranges", "{\"address\":\"10.0.1.20\"}");
        JsonElement hostname = await CallAsync("dhcp_ranges", "{\"address\":\"server-1\"}");

        Assert.Multiple(() => {
            Assert.That(zones.GetProperty("total").GetInt32(), Is.EqualTo(3));
            Assert.That(all[0].GetProperty("range").GetString(), Is.EqualTo("10.0.0.0 - 10.0.255.255"));
            Assert.That(all[0].GetProperty("vlan").GetString(), Is.EqualTo("10"));
            Assert.That(all[1].GetProperty("vlan").GetString(), Is.EqualTo("20"));
            Assert.That(all[1].GetProperty("color").GetString(), Is.EqualTo("#f04020"));
            Assert.That(all[2].TryGetProperty("range", out _), Is.False, "not a range the windows read");
            Assert.That(all[2].TryGetProperty("vlan", out _), Is.False);
            Assert.That(server.GetProperty("zones").EnumerateArray().Select(zone => zone.GetProperty("name").GetString()), Is.EqualTo(new[] { "Servers", "Office" }));
            Assert.That(outside.GetProperty("message").GetString(), Is.EqualTo("No network zone contains 192.168.1.1."));
            Assert.That(dynamic.GetProperty("inDhcpRange").GetBoolean(), Is.True);
            Assert.That(dynamic.GetProperty("ranges")[0].GetProperty("range").GetString(), Is.EqualTo("10.0.1.100 - 10.0.1.199"));
            Assert.That(fixedAddress.GetProperty("inDhcpRange").GetBoolean(), Is.False);
            Assert.That(fixedAddress.GetProperty("message").GetString(), Is.EqualTo("No DHCP range contains 10.0.1.20."));
            Assert.That(hostname.GetProperty("error").GetString(), Is.EqualTo("Give an IPv4 address, such as 10.0.0.5."));
        });
    }

    //No lists yet is an answer, not an error.
    [Test]
    public async Task NoZonesOrDhcpRangesSaySo() {
        using InfrastructureLists lists = new InfrastructureLists(null, null);
        SignIn(Auth.PopulateAccessPath(["ares:write", "infrastructure:write"]));

        JsonElement zones = await CallAsync("network_zones", "{}");
        JsonElement ranges = await CallAsync("dhcp_ranges", "{}");

        Assert.Multiple(() => {
            Assert.That(zones.GetProperty("message").GetString(), Is.EqualTo("There are no network zones."));
            Assert.That(ranges.GetProperty("message").GetString(), Is.EqualTo("There are no DHCP ranges."));
            Assert.That(ranges.TryGetProperty("inDhcpRange", out _), Is.False);
        });
    }

    private async Task<JsonElement> CallAsync(string tool, string arguments) =>
        JsonDocument.Parse(ToolResults((await ChatAsync(LOAD_TOOLS, ToolCall(tool, arguments), ANSWER))[^1]).Single()).RootElement;

    //The Infrastructure window's lists for a test, null for none, and the earlier ones put back after it.
    private sealed class InfrastructureLists : IDisposable {
        private readonly string? earlierZones = File.Exists(Data.FILE_ZONES) ? File.ReadAllText(Data.FILE_ZONES) : null;
        private readonly string? earlierRanges = File.Exists(Data.FILE_DHCP_RANGE) ? File.ReadAllText(Data.FILE_DHCP_RANGE) : null;

        public InfrastructureLists(string? zones, string? ranges) {
            Directory.CreateDirectory(Data.DIR_DATA);
            Write(Data.FILE_ZONES, zones);
            Write(Data.FILE_DHCP_RANGE, ranges);
        }

        private static void Write(string file, string? text) {
            if (text is null) {
                File.Delete(file);
            }
            else {
                File.WriteAllText(file, text);
            }
        }

        public void Dispose() {
            Write(Data.FILE_ZONES, earlierZones);
            Write(Data.FILE_DHCP_RANGE, earlierRanges);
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

    private Task<List<JsonDocument>> ChatAsync(params string[] replies) => ChatAsync(null, null, replies);

    //A chat with a provider of the type, where keepGoing answers whether to keep going after many rounds of tools, or many calls at once.
    //Returns the provider requests, and the reply.
    private async Task<(List<JsonDocument> payloads, string reply)> RoundsAsync(string type, Func<object, Task<bool>>? keepGoing, params string[] replies) {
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
            string reply = await Ares.FetchReplyAsync(type, "test-key", "test-model", [new("user", "Look up these MACs")], provider, endpoint: "http://127.0.0.1:11434", ctx: ctx, usedTools: ["mac_lookup"], keepGoing: keepGoing);
            return (payloads, reply);
        }
        finally {
            ctx.Response.Close();
            (await response).Dispose();
        }
    }

    //A call to mac_lookup in the provider's format, and an answer.
    private static string MacLookupCall(string type, int n) => type switch {
        "anthropic" => $"{{\"content\":[{{\"type\":\"tool_use\",\"id\":\"call_{n}\",\"name\":\"mac_lookup\",\"input\":{{\"query\":\"00:1A:2B:3C:4D:{n:X2}\"}}}}]}}",
        "openai"    => $"{{\"output\":[{{\"type\":\"function_call\",\"call_id\":\"call_{n}\",\"name\":\"mac_lookup\",\"arguments\":\"{{\\\"query\\\":\\\"00:1A:2B:3C:4D:{n:X2}\\\"}}\"}}]}}",
        _           => ToolCall("mac_lookup", $"{{\"query\":\"00:1A:2B:3C:4D:{n:X2}\"}}")
    };

    private static string Answer(string type, string text) => type switch {
        "anthropic" => $"{{\"content\":[{{\"type\":\"text\",\"text\":\"{text}\"}}]}}",
        "openai"    => $"{{\"output\":[{{\"type\":\"message\",\"role\":\"assistant\",\"content\":[{{\"type\":\"output_text\",\"text\":\"{text}\"}}]}}]}}",
        _           => $"{{\"message\":{{\"role\":\"assistant\",\"content\":\"{text}\"}},\"done\":true}}"
    };

    private Task<List<JsonDocument>> ChatAsync(Func<Ares.ToolApproval[], Task<bool?[]>>? approve, params string[] replies) => ChatAsync(approve, null, replies);

    private Task<List<JsonDocument>> ChatAsync(Func<Ares.ToolApproval[], Task<bool?[]>>? approve, string[]? usedTools, params string[] replies) => ChatAsync(approve, usedTools, null, replies);

    //Sends a chat request with the session cookie, and answers each provider request with the next reply.
    //approve answers the tool calls when the user supervises them, without it they run without asking.
    //usedTools are the tools of earlier turns, and frames the images the user attached.
    private async Task<List<JsonDocument>> ChatAsync(Func<Ares.ToolApproval[], Task<bool?[]>>? approve, string[]? usedTools, Ares.Frame[]? frames, params string[] replies) {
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
            await Ares.FetchReplyAsync("ollama", "", "test-model", [new("user", userText)], provider, endpoint: "http://127.0.0.1:11434", ctx: ctx, onTool: onTool, usedTools: usedTools, approve: approve, frames: frames, onUsage: onUsage);
            return payloads;
        }
        finally {
            ctx.Response.Close();
            (await response).Dispose();
        }
    }

    private static string[] OfferedTools(JsonDocument payload) =>
        payload.RootElement.TryGetProperty("tools", out JsonElement tools)
            ? tools.EnumerateArray().Select(tool => tool.GetProperty("function").GetProperty("name").GetString()!).ToArray()
            : [];

    private static string ToolDescription(JsonDocument payload, string name) => payload.RootElement.GetProperty("tools").EnumerateArray()
        .First(tool => tool.GetProperty("function").GetProperty("name").GetString() == name)
        .GetProperty("function").GetProperty("description").GetString()!;

    //The user's message as the request sends it, the first after the persona.
    private static string UserMessage(JsonDocument payload) => payload.RootElement.GetProperty("messages").EnumerateArray()
        .First(message => message.GetProperty("role").GetString() == "user").GetProperty("content").GetString()!;

    private static string ToolCall(string name, string arguments) =>
        $"{{\"message\":{{\"role\":\"assistant\",\"content\":\"\",\"tool_calls\":[{{\"function\":{{\"name\":\"{name}\",\"arguments\":{arguments}}}}}]}},\"done\":true}}";

    //An Ollama reply that calls the tools at once, in order.
    private static string ToolCalls(params (string name, string arguments)[] calls) =>
        $"{{\"message\":{{\"role\":\"assistant\",\"content\":\"\",\"tool_calls\":[{String.Join(",", calls.Select(call => $"{{\"function\":{{\"name\":\"{call.name}\",\"arguments\":{call.arguments}}}}}"))}]}},\"done\":true}}";

    //An Ollama reply that calls mac_lookup count times at once.
    private static string MacLookupCalls(int count) =>
        $"{{\"message\":{{\"role\":\"assistant\",\"content\":\"\",\"tool_calls\":[{String.Join(",", Enumerable.Range(1, count).Select(n => $"{{\"function\":{{\"name\":\"mac_lookup\",\"arguments\":{{\"query\":\"00:1A:2B:3C:4D:{n:X2}\"}}}}}}"))}]}},\"done\":true}}";

    private static string[] ToolResults(JsonDocument payload) =>
        payload.RootElement.GetProperty("messages").EnumerateArray()
            .Where(message => message.GetProperty("role").GetString() == "tool")
            .Select(message => message.GetProperty("content").GetString()!).ToArray();

    private static string GatewayDescription(JsonDocument payload) =>
        payload.RootElement.GetProperty("tools")[0].GetProperty("function").GetProperty("description").GetString()!;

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
