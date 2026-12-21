using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Protest.Http;

namespace Protest.Ares;

internal static partial class Core {
    internal const int MAX_TOOL_CALLS_PER_ROUND = 8;
    internal const int MAX_TOOL_ROUNDS = 16; //rounds that run tools, after which a response asks the user to keep going; loading a group takes none
    internal const string KEEP_GOING = "keep_going"; //the question's name, on its card and in the history

    //What a call the user stopped returns, to the model and on its card.
    private static readonly string STOPPED_RESULT = JsonSerializer.Serialize(new { error = "The user stopped the tools for this response, so this call did not run. Answer from the results you have, and say what is left to do.", stopped = true });
    //What a loader's call returns, when it came with calls that ran.
    private static readonly string LOADED_RESULT = JsonSerializer.Serialize(new { loaded = "Its tools can be called now." });
    private const int MAX_TOOL_ROWS = 200; //WMI rows and SNMP variables the model reads from one call
    internal const int MAX_RESULT_LENGTH = 24_000; //characters of a call's result, about 5,000 tokens: every later call of the response sends it again
    private const int LEFT_OUT_LENGTH = 200; //characters a shortened result takes to say so
    private static readonly TimeSpan APPROVAL_TIMEOUT = TimeSpan.FromMinutes(15);

    private sealed record ToolCall(string Id, string Name, string Arguments);
    //A screenshot goes to the model and the card it shows on, not to the history. Kind is what the call acted on, for its card, see Tool.
    //A report goes to the card and the history, not to the model, see create_report.
    internal sealed record ToolResult(string Name, string Arguments, string Result, string Id = null, [property: JsonIgnore] Frame Screenshot = null, string Kind = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ToolReport Report = null);
    internal sealed record ToolReport(string Title, string[] Columns, string[][] Rows);
    //Allowed is null until the user answers. Always is a call that waits for the user even when the conversation runs tools without asking,
    //and Reason says why, on its card. Credential is one that sends a credential, or the login Pro-test runs as, to a host outside the devices
    //database: it waits for the user even once they allowed the rest of the response.
    internal sealed record ToolApproval(string Id, string Name, string Arguments, bool? Allowed = null, string Kind = null, bool Always = false, string Reason = null, bool Credential = false);
    private sealed record ProviderReply(string Text, List<ToolCall> Calls, object AssistantContent = null, string Thinking = null);

    private sealed class ToolCallBuilder {
        public string Id = Guid.NewGuid().ToString();
        public string Name = String.Empty;
        public readonly StringBuilder Arguments = new StringBuilder();
    }

    //Rebuilds a streamed Anthropic content block, so a tool round can send it back unchanged.
    private sealed class AnthropicBlock {
        public readonly string Type;
        public readonly string Id;
        public readonly string Name;
        public readonly Dictionary<string, object> Properties = new Dictionary<string, object>(StringComparer.Ordinal);
        public readonly StringBuilder Content = new StringBuilder(); //text, thinking, or partial tool input JSON

        public AnthropicBlock(JsonElement block) {
            Type = GetString(block, "type");
            Id   = GetString(block, "id");
            Name = GetString(block, "name");

            foreach (JsonProperty property in block.EnumerateObject()) {
                Properties[property.Name] = property.Value.Clone();
            }

            if (Type is "text" or "thinking") {
                Content.Append(GetString(block, Type));
            }
        }

        public string Arguments => Content.Length > 0 ? Content.ToString()
            : Properties.GetValueOrDefault("input") is JsonElement input ? input.GetRawText()
            : "{}";

        public Dictionary<string, object> Build() {
            Dictionary<string, object> block = new Dictionary<string, object>(Properties, StringComparer.Ordinal);

            if (Type is "text" or "thinking") {
                block[Type] = Content.ToString();
            }
            else if (Type == "tool_use" && Content.Length > 0) {
                block["input"] = JsonElement.Parse(Content.ToString());
            }
            return block;
        }
    }

    private static string GetToolCallId(JsonElement toolCall) {
        string id = GetString(toolCall, "id");
        return String.IsNullOrWhiteSpace(id) ? Guid.NewGuid().ToString() : id;
    }

    //Reads complete tool calls from an OpenAI-compatible or Ollama message.
    private static ToolCall[] ReadToolCalls(JsonElement message) {
        if (!message.TryGetProperty("tool_calls", out JsonElement toolCalls) || toolCalls.ValueKind != JsonValueKind.Array) {
            return [];
        }

        return toolCalls.EnumerateArray().Select(toolCall => {
            JsonElement function = toolCall.GetProperty("function");
            //OpenAI-compatible providers send the arguments as a JSON string, Ollama as an object.
            string arguments = !function.TryGetProperty("arguments", out JsonElement value) ? "{}"
                : value.ValueKind == JsonValueKind.String ? value.GetString()
                : value.GetRawText();
            return new ToolCall(GetToolCallId(toolCall), GetString(function, "name"), arguments);
        }).ToArray();
    }

    //Reads the function calls of OpenAI's Responses output items. Its call_id, not its id, is what the result answers.
    private static IEnumerable<ToolCall> ReadResponseCalls(IEnumerable<JsonElement> items) =>
        items.Where(item => GetString(item, "type") == "function_call").Select(item => new ToolCall(
            GetString(item, "call_id") is string id && !String.IsNullOrWhiteSpace(id) ? id : Guid.NewGuid().ToString(),
            GetString(item, "name"),
            GetString(item, "arguments") is string arguments && arguments.Length > 0 ? arguments : "{}"));

    //OpenAI's Responses output items as the next round's input. They are not stored, so each is sent without its id, which would refer to a stored one,
    //and a reasoning item only with its encrypted reasoning: without it, it is nothing the provider can read.
    private static object[] ResponseInputItems(IEnumerable<JsonElement> items) =>
        items.Where(item => GetString(item, "type") != "reasoning" || GetString(item, "encrypted_content") is not null).Select(item => {
            JsonObject input = JsonNode.Parse(item.GetRawText()).AsObject();
            input.Remove("id");
            return (object)input;
        }).ToArray();

    //Some OpenAI-compatible providers omit the index of streamed tool calls.
    //A new id or function name starts a new call, other fragments continue the last one.
    private static int FindToolCallIndex(Dictionary<int, ToolCallBuilder> calls, string id, string name) {
        if (calls.Count == 0) return 0;

        if (!String.IsNullOrWhiteSpace(id)) {
            foreach (KeyValuePair<int, ToolCallBuilder> entry in calls) {
                if (entry.Value.Id == id) return entry.Key;
            }
            return calls.Keys.Max() + 1;
        }

        return String.IsNullOrEmpty(name) ? calls.Keys.Max() : calls.Keys.Max() + 1;
    }

    //Tools are offered by group, each loaded only when a request needs it, so plain chat and other requests stay light.
    //Until then a group is one small loader, named in Gateway, that lists its tools. With names the groups that load with it.
    //Note is what a model needs to know of the group's tools before it loads them, such as that they need nothing from the user.
    //Groups with the same Gateway share its loader, which loads the ones a call names: every call of a response sends the loaded tools again,
    //and a task on a host uses one or two of the ways in. For tells what each is for: without it, the loader loads them all.
    //Preferred are the tools to load even if another tool could do it too. Only these say so: when all did, models loaded ones the request had no use for.
    private sealed record ToolGroup(string Name, string Gateway, string Description, string[] With = null, string Note = null, string For = null, bool Preferred = false);

    private const string LOG_IN_NOTE = "Given a device, they log in with its saved credentials on the server: never ask the user for a username or password.";

    //A shell can also ping, resolve or trace, and models pick a shell they have over a tool they still have to load, so the checks that the shells
    //point to, see CHECK_TOOLS, load with them. The other network checks load only when asked for. WMI is one more way into a Windows host, and loads with WinRM.
    private static readonly ToolGroup[] toolGroups = [
        new ToolGroup("network",        "load_network",        "network checks", Preferred: true),
        new ToolGroup("network_other",  "load_network",        "network checks", Preferred: true),
        new ToolGroup("database",       "load_database",       OperatingSystem.IsWindows() ? "devices and users databases, and domain users' lock-outs" : "devices and users databases"),
        new ToolGroup("logs",           "load_snmp_logs",      "SNMP and stored logs (syslog, SNMP traps, Windows events)"),
        new ToolGroup("wake",           "load_remote_access",  "remote access", For: "starting a device that is off"),
        new ToolGroup("terminal",       "load_remote_access",  "remote access", For: "the Pro-test server itself", With: ["network"]),
        new ToolGroup("ssh",            "load_remote_access",  "remote access", For: "Linux, Unix and network devices", With: ["network"], Note: LOG_IN_NOTE),
        new ToolGroup("telnet",         "load_remote_access",  "remote access", For: "devices without SSH", With: ["network"], Note: LOG_IN_NOTE),
        new ToolGroup("desktop",        "load_remote_access",  "remote access", For: "a device's screen", Note: LOG_IN_NOTE),
        new ToolGroup("serial",         "load_remote_access",  "remote access", For: "a device on a serial port of the Pro-test server or of a console server", With: ["network"]),
        new ToolGroup("winrm",          "load_remote_access",  "remote access", For: "Windows hosts", With: ["network"], Note: LOG_IN_NOTE),
        new ToolGroup("monitoring",     "load_monitoring",     "monitoring history (ping, CPU, GPU, memory, disks), when devices were last seen, watchdog monitors, issues and change history"),
        new ToolGroup("infrastructure", "load_infrastructure", "network zones (subnets and VLANs) and DHCP ranges"),
        new ToolGroup("reports",        "load_reports",        $"reports (files the user downloads, for lists of more than {MAX_TABLE_ROWS} rows of devices, users, monitoring records or logs)")
    ];

    //Each tool runs the code behind a Pro-test route and is authorized against that route's path.
    //Defaults are the values the tool's front-end window starts with, the model's arguments override them.
    //Prepare completes the arguments that depend on the user's access, such as what reaches behind another route,
    //and returns why the call can not run, or null. Asks tells whether a supervised call waits for the user, by default every call does.
    //Session is the kind of session the tool keeps open: its calls are checked against the user's sessions, only the ones that send are asked,
    //and its description lists the user's open sessions, so a later request can reuse one.
    //Paths, in place of Path, authorizes a tool for several routes: the user needs one of them. Screen, in place of Handler, runs a tool
    //whose result comes with a screenshot, and which can tell the user's A.R.E.S. window something. Such a tool is offered only to models
    //that see. Brief says what a tool does in its group's loader, when its name does not say enough for a model to load the group.
    //Kind tells what a call acts on, such as a remote desktop's protocol, which names its card for the user, from before it is asked
    //to after it ran. Null when it is not known. Confirms tells why a call waits for the user even when the conversation runs tools
    //without asking, such as one that sends a vault credential to a host outside the devices database, or returns null when it does not.
    //Exposes is a tool whose result can hold outside content, which anyone could have written: a log, a page, a device's answer or a screen.
    //Local is a tool that only reads Pro-test's own records, or what the domain says of a user in them, and changes nothing: outside content
    //can not steer it into acting. Report, in place of Handler, runs a tool whose result comes with a report for its card, see create_report.
    private sealed record Tool(string Name, string Group, string Path, string Description, object Parameters, Dictionary<string, string> Defaults, Func<HttpListenerContext, Dictionary<string, string>, byte[]> Handler,
        Func<HttpListenerContext, Dictionary<string, string>, string> Prepare = null, Func<Dictionary<string, string>, bool> Asks = null, string Session = null,
        string[] Paths = null, Func<HttpListenerContext, Dictionary<string, string>, ToolContext, (byte[] Result, Frame Screenshot)> Screen = null, string Brief = null,
        Func<HttpListenerContext, Dictionary<string, string>, string> Kind = null, Func<Dictionary<string, string>, string> Confirms = null, bool Exposes = true, bool Local = false,
        Func<HttpListenerContext, Dictionary<string, string>, (byte[] Result, ToolReport Report)> Report = null);

    private static readonly Tool[] tools = WithReports([
        new Tool(
            Name        : "dns_lookup",
            Group       : "network",
            Path        : "/tools/dnslookup",
            Description : "Resolve DNS records with Pro-test's resolver. Returns each answer's type, data (such as an A record's address) and TTL. Set only the domain, unless the user asks to change the rest.",
            Parameters  : new {
                type = "object",
                properties = new {
                    domain    = new { type = "string", description = "Domain names or IP addresses, comma-separated." },
                    server    = new { type = "string", description = "DNS server IP address or DNS-over-HTTPS host. Empty uses the system resolver." },
                    timeout   = new { type = "integer", description = "Milliseconds. Defaults to 2000, also the minimum." },
                    transport = new { type = "string", @enum = new[] { "auto", "udp", "tcp", "tls", "https" }, description = "Defaults to auto. TLS uses port 853, UDP and TCP port 53, HTTPS /dns-query." },
                    type      = new { type = "string", @enum = new[] { "A", "NS", "CNAME", "SOA", "PTR", "MX", "TXT", "AAAA", "SRV", "ANY" }, description = "Record type. Defaults to A." },
                    standard  = new { type = "boolean", description = "Standard query formatting. Defaults to false." },
                    inverse   = new { type = "boolean", description = "Mark the query as inverse. Defaults to false." },
                    status    = new { type = "boolean", description = "Include the server's status details. Defaults to false." },
                    truncated = new { type = "boolean", description = "Set the truncation desired bit. Defaults to false." },
                    recursive = new { type = "boolean", description = "Request recursion. Defaults to true." }
                },
                required = new[] { "domain" }
            },
            Defaults    : new Dictionary<string, string> {
                ["server"]    = String.Empty,
                ["type"]      = "A",
                ["timeout"]   = "2000",
                ["transport"] = "auto",
                ["standard"]  = "false",
                ["inverse"]   = "false",
                ["status"]    = "false",
                ["truncated"] = "false",
                ["recursive"] = "true"
            },
            Handler     : (_, parameters) => DnsAnswers(Protocols.Dns.Resolve(parameters))
        ),

        new Tool(
            Name        : "ping",
            Group       : "network",
            Path        : "/tools/bulkping",
            Description : "Ping hosts with ICMP from the Pro-test server. Returns one value per host, in order: the round trip in milliseconds, -1 for no reply, or -2 for an invalid host or a failed ping. Set the timeout only when the user asks.",
            Parameters  : new {
                type = "object",
                properties = new {
                    query   = new { type = "string", description = "Hostnames or IP addresses, semicolon-separated." },
                    timeout = new { type = "integer", description = "Milliseconds, at least 50. Defaults to 1000." }
                },
                required = new[] { "query" }
            },
            Defaults    : new Dictionary<string, string> {
                ["timeout"] = "1000"
            },
            Handler     : (_, parameters) => Protocols.Icmp.BulkPing(parameters),
            Exposes     : false
        ),

        new Tool(
            Name        : "arp_ping",
            Group       : "network_other",
            Path        : "/ws/ping",
            Description : "Check whether IPv4 hosts on the Pro-test server's broadcast domain answer ARP. Returns one value per host, in order: \"0\" when it answered, otherwise \"Unreachable\", \"Unknown net.\" (not on a local network), \"Unknown host\" or \"Unknown error\".",
            Parameters  : new {
                type = "object",
                properties = new {
                    query = new { type = "string", description = "Hostnames or IPv4 addresses, semicolon-separated." }
                },
                required = new[] { "query" }
            },
            Defaults    : new Dictionary<string, string>(),
            Handler     : (_, parameters) => Protocols.Icmp.ArpPing(parameters),
            Exposes     : false
        ),

        new Tool(
            Name        : "mdns_lookup",
            Group       : "network_other",
            Path        : "/tools/mdnslookup",
            Description : "Query mDNS and DNS-SD on the Pro-test server's network segment, only for .local names and DNS-SD service types: use dns_lookup for anything else. Only devices on that segment answer, so no answer does not prove a device is down. Returns each answer's type, data, TTL and responding device's address (remote). Set only the query, unless the user asks to change the rest.",
            Parameters  : new {
                type = "object",
                properties = new {
                    query         = new { type = "string", description = "One .local hostname, such as printer.local, or DNS-SD service type, such as _ipp._tcp.local. Query _services._dns-sd._udp.local with type PTR to list the advertised types." },
                    type          = new { type = "string", @enum = new[] { "A", "AAAA", "PTR", "SRV", "TXT", "ANY" }, description = "Record type. Defaults to ANY." },
                    timeout       = new { type = "integer", description = "Milliseconds to collect responses, at least 500. Defaults to 1000." },
                    additionalrrs = new { type = "boolean", description = "Include each response's additional records, which can be many: only when needed. Defaults to false." }
                },
                required = new[] { "query" }
            },
            Defaults    : new Dictionary<string, string> {
                ["type"]          = "ANY",
                ["timeout"]       = "1000",
                ["additionalrrs"] = "false"
            },
            Handler     : (_, parameters) => DnsAnswers(Protocols.Mdns.Resolve(parameters))
        ),

        new Tool(
            Name        : "traceroute",
            Group       : "network",
            Path        : "/ws/traceroute",
            Description : "Trace the path from the Pro-test server to hosts with ICMP: up to 30 hops, 2000 ms per hop, so up to a minute when hops do not reply. Returns one entry per host, in order: the host, whether it was reached, and its hops, each with its number and either its address, round trip in milliseconds and reverse DNS name, or timedOut.",
            Parameters  : new {
                type = "object",
                properties = new {
                    query = new { type = "string", description = "Hostnames or IP addresses, semicolon-separated." }
                },
                required = new[] { "query" }
            },
            Defaults    : new Dictionary<string, string>(),
            Handler     : (_, parameters) => Protest.Tools.TraceRoute.Trace(parameters)
        ),

        new Tool(
            Name        : "port_scan",
            Group       : "network",
            Path        : "/ws/portscan",
            Description : "Scan the TCP ports of hosts from the Pro-test server. Returns one entry per host, in order, with its open ports. The default range takes seconds per host; all 65535 ports can take minutes. Set only the query, unless the user asks to change the rest.",
            Parameters  : new {
                type = "object",
                properties = new {
                    query   = new { type = "string", description = "Hostnames or IP addresses, semicolon-separated." },
                    from    = new { type = "integer", description = "First port. Defaults to 1." },
                    to      = new { type = "integer", description = "Last port, at most 65535. Defaults to 1023." },
                    timeout = new { type = "integer", description = "Milliseconds per port, 50 to 30000. Defaults to 2000." }
                },
                required = new[] { "query" }
            },
            Defaults    : new Dictionary<string, string> {
                ["from"]    = "1",
                ["to"]      = "1023",
                ["timeout"] = "2000"
            },
            Handler     : (_, parameters) => Protest.Tools.PortScan.Scan(parameters),
            Exposes     : false
        ),

        new Tool(
            Name        : "ip_discovery",
            Group       : "network_other",
            Path        : "/ws/ipdiscovery",
            Description : "Find the hosts on the subnet of one of the Pro-test server's network adapters, as its IP discovery window does: it pings every address of the subnet, listens for mDNS and SSDP, then reads each host's name and checks its SSH, Telnet, DNS, HTTP, HTTPS, SMB, RDP and print ports, twice: several seconds, longer on a large subnet. Only hosts on the server's own subnets are found, and a host that does not answer is not. Without an adapter, it lists the adapters, each with how many addresses a scan pings, and scans nothing. Returns the hosts by address, each with the name, MAC address and vendor, IPv6 address and services found, and with access to the devices database, the device that has its IP address, or else its MAC address (match).",
            Parameters  : new {
                type = "object",
                properties = new {
                    adapter = new { type = "string", description = "The adapter to scan: its name, or an IPv4 address or subnet on it, such as 192.168.1.0/24. Empty lists the adapters." }
                }
            },
            Defaults    : new Dictionary<string, string>(),
            Handler     : IpDiscoveryHosts,
            Asks        : DiscoveryScans,
            Brief       : "finds the hosts on a subnet of the Pro-test server"
        ),

        new Tool(
            Name        : "mac_lookup",
            Group       : "network_other",
            Path        : "/tools/maclookup",
            Description : "Look up the vendors of MAC addresses in Pro-test's OUI database. Returns one value per address, in order: the vendor, or \"not found\".",
            Parameters  : new {
                type = "object",
                properties = new {
                    query = new { type = "string", description = "MAC addresses in any common format, semicolon-separated." }
                },
                required = new[] { "query" }
            },
            Defaults    : new Dictionary<string, string>(),
            Handler     : (_, parameters) => Protest.Tools.MacLookup.Lookup(parameters),
            Exposes     : false,
            Local       : true
        ),

        new Tool(
            Name        : "ntp",
            Group       : "network_other",
            Path        : "/tools/ntp",
            Description : "Ask a time server for the time over NTP, from the Pro-test server. Returns its time of day in UTC (transmit) and in the Pro-test server's time zone (local), and in milliseconds the round trip and its offset from the Pro-test clock, positive when that clock is behind. Set the server and the timeout only when the user asks.",
            Parameters  : new {
                type = "object",
                properties = new {
                    server  = new { type = "string", description = "Hostname or IP address. Defaults to time.nist.gov." },
                    timeout = new { type = "integer", description = "Milliseconds. Defaults to 3000." }
                }
            },
            Defaults    : new Dictionary<string, string> {
                ["server"]  = "time.nist.gov",
                ["timeout"] = "3000"
            },
            Handler     : (_, parameters) => WithoutRawPackets(Protocols.Ntp.Request(parameters)),
            Exposes     : false
        ),

        new Tool(
            Name        : "snmp_get",
            Group       : "logs",
            Path        : "/snmp/get",
            Description : "Read values from a device with SNMP get. Returns each OID's type and value, printable octet strings as text and others in hex. Set only the target and the OIDs, unless the user asks to change the rest.",
            Parameters  : SnmpParameters("OIDs in dotted notation, comma-separated, such as 1.3.6.1.2.1.1.5.0 for sysName."),
            Defaults    : new Dictionary<string, string> {
                ["version"] = "2",
                ["timeout"] = "5000"
            },
            Handler     : (_, parameters) => PollSnmp(parameters, Protocols.Snmp.Polling.SnmpOperation.Get),
            Prepare     : PrepareSnmp,
            Confirms    : SendsProfileToHost
        ),

        new Tool(
            Name        : "snmp_walk",
            Group       : "logs",
            Path        : "/snmp/walk",
            Description : $"Walk an SNMP subtree of a device. Returns every value under one OID (OID, type and value, printable octet strings as text and others in hex), at most {MAX_TOOL_ROWS}, and the total count: walk the narrowest subtree that answers the question. Set only the target and the OID, unless the user asks to change the rest.",
            Parameters  : SnmpParameters("The subtree's OID in dotted notation, such as 1.3.6.1.2.1.1 for the system group or 1.3.6.1.2.1.2.2 for the interfaces table."),
            Defaults    : new Dictionary<string, string> {
                ["version"] = "2",
                ["timeout"] = "5000"
            },
            Handler     : (_, parameters) => PollSnmp(parameters, Protocols.Snmp.Polling.SnmpOperation.Walk),
            Prepare     : PrepareSnmp,
            Confirms    : SendsProfileToHost
        ),

        new Tool(
            Name        : "snmp_traps",
            Group       : "logs",
            Path        : "/snmptraps/list",
            Description : "Read the SNMP traps Pro-test received and stored, newest first. Each entry has the UTC time, device, severity, version, source address, trap OID, the device's uptime and the variables; more is true when older entries exist. Set only what the user asks for.",
            Parameters  : LogParameters(Enum.GetNames<Protocols.Snmp.Traps.Severity>(), "all"),
            Defaults    : new Dictionary<string, string> {
                ["limit"] = DEFAULT_LOG_ENTRIES.ToString()
            },
            Handler     : (ctx, parameters) => ReadLog(ctx, parameters, Data.DIR_SNMP_TRAPS, Protocols.Snmp.Traps.ListEntries, Enum.GetNames<Protocols.Snmp.Traps.Severity>(), 8, ReadTrapFields),
            Local       : true
        ),

        new Tool(
            Name        : "syslog",
            Group       : "logs",
            Path        : "/syslog/list",
            Description : "Read the syslog messages Pro-test received and stored, newest first. Each entry has the UTC time, device, severity, facility, source address, and the hostname, app and message when set; more is true when older entries exist. Set only what the user asks for.",
            Parameters  : LogParameters(Enum.GetNames<Protocols.Syslog.Severity>(), "emergency, alert, critical, error and warning"),
            Defaults    : new Dictionary<string, string> {
                ["limit"]    = DEFAULT_LOG_ENTRIES.ToString(),
                ["severity"] = "emergency,alert,critical,error,warning"
            },
            Handler     : (ctx, parameters) => ReadLog(ctx, parameters, Data.DIR_SYSLOG, Protocols.Syslog.ListEntries, Enum.GetNames<Protocols.Syslog.Severity>(), 8, ReadSyslogFields),
            Local       : true
        ),

        new Tool(
            Name        : "windows_events",
            Group       : "logs",
            Path        : "/winevents/list",
            Description : "Read the Windows events Pro-test collected and stored, newest first: the critical, error and warning events of the System and Application logs. Each entry has the UTC time, device, severity, log, event ID, source, task and message; more is true when older entries exist. Set only what the user asks for. Fall back to `wevtutil` or `Get-WinEvent` if data is outdated.",
            Parameters  : LogParameters(Enum.GetNames<Protocols.WinEvents.Severity>(), "all"),
            Defaults    : new Dictionary<string, string> {
                ["limit"] = DEFAULT_LOG_ENTRIES.ToString()
            },
            Handler     : (ctx, parameters) => ReadLog(ctx, parameters, Data.DIR_WIN_EVENTS, Protocols.WinEvents.ListEntries, Enum.GetNames<Protocols.WinEvents.Severity>(), 6, ReadEventFields),
            Local       : true
        ),

        new Tool(
            Name        : "search_devices",
            Group       : "database",
            Path        : "/db/device/list",
            Description : $"Search Pro-test's devices database: an entry matches when every word of the keyword is in one of its attributes, or is its file id. Returns each match's file id and attributes, never passwords, and the total count. {SAVED_CREDENTIALS} {INTERFACES_ATTRIBUTE} is a switch's long list of ports: name it when you need the ports.",
            Parameters  : DatabaseParameters("device", "name, type, ip, hostname, mac address, serial number", $"all but {INTERFACES_ATTRIBUTE}", MANUFACTURER_ATTRIBUTES),
            Defaults    : new Dictionary<string, string> {
                ["limit"] = DEFAULT_DATABASE_ENTRIES.ToString()
            },
            Handler     : (ctx, parameters) => SearchDatabase(ctx, DatabaseInstances.devices, parameters, MANUFACTURER_ATTRIBUTES),
            Local       : true
        ),

        new Tool(
            Name        : "search_users",
            Group       : "database",
            Path        : "/db/user/list",
            Description : "Search Pro-test's users database: an entry matches when every word of the keyword is in one of its attributes. Returns each match's file id and attributes, never passwords, and the total count.",
            Parameters  : DatabaseParameters("user", "first name, last name, username, e-mail"),
            Defaults    : new Dictionary<string, string> {
                ["limit"] = DEFAULT_DATABASE_ENTRIES.ToString()
            },
            Handler     : (ctx, parameters) => SearchDatabase(ctx, DatabaseInstances.users, parameters),
            Local       : true
        ),

        new Tool(
            Name        : "device_history",
            Group       : "monitoring",
            Path        : "/lifeline/ping/view",
            Description : $"A device's monitoring history from Pro-test's Lifeline, which samples every {Protest.Tasks.Lifeline.intervalHours} hours: ping replies and round trip, CPU, GPU (its busiest engine, as in Task Manager), memory, disk space and disk activity of Windows devices, and the counters of printers and switches. Returns the latest values, averages and peaks over the days asked, how fast each disk fills and the days until it is full. Use it for what happened over time, such as a slow server or a filling disk; for the state now, use a network tool or a WMI query.",
            Parameters  : HistoryParameters,
            Defaults    : new Dictionary<string, string>(),
            Handler     : DeviceHistory,
            Local       : true
        ),

        new Tool(
            Name        : "last_seen",
            Group       : "monitoring",
            Path        : "/ws/livestats/device",
            Description : $"When devices last answered a ping, from Pro-test's records: Lifeline, every {Protest.Tasks.Lifeline.intervalHours} hours, the device's window and the Last seen job record each reply. Given a device, returns when each of its addresses last replied, in the Pro-test server's time zone, and how long ago, or never. Without one, lists the devices none of whose addresses answered in the last days, oldest first, at most {MAX_UNSEEN}, and the total count. To check a device now, use ping.",
            Parameters  : LastSeenParameters,
            Defaults    : new Dictionary<string, string>(),
            Handler     : DeviceLastSeen,
            Local       : true
        ),

        new Tool(
            Name        : "watchdog",
            Group       : "monitoring",
            Path        : "/watchdog/list",
            Description : "Pro-test's watchdog monitors, which check hosts, ports, DNS records, websites and certificates every few minutes: each one's status now, and its uptime and outages over the days asked.",
            Parameters  : WatchdogParameters,
            Defaults    : new Dictionary<string, string>(),
            Handler     : WatchdogStatus,
            Local       : true
        ),

        new Tool(
            Name        : "issues",
            Group       : "monitoring",
            Path        : "/ws/issues",
            Description : $"The problems Pro-test's latest issues scan found in the devices and users, by severity, at most {MAX_ISSUES}: high CPU, GPU, memory or disk activity, full disks, ping slower than usual, weak passwords, locked or expired domain users, printer supplies, missing Windows updates and more. It can also start a new scan.",
            Parameters  : IssuesParameters,
            Defaults    : new Dictionary<string, string>(),
            Handler     : IssuesList,
            Asks        : IssuesScans
        ),

        new Tool(
            Name        : "change_history",
            Group       : "monitoring",
            Path        : null,
            Paths       : ["/db/device/timeline", "/db/user/timeline"],
            Description : $"The change history of a device or a user in Pro-test's databases: which attribute changed, from what to what, when and by whom, newest first, at most {MAX_CHANGES}. Passwords are left out.",
            Parameters  : ChangeParameters,
            Defaults    : new Dictionary<string, string>(),
            Handler     : ChangeHistory,
            Prepare     : PrepareChanges,
            Local       : true
        ),

        new Tool(
            Name        : "network_zones",
            Group       : "infrastructure",
            Path        : "/config/zones/list",
            Description : $"Pro-test's network zones, from its Infrastructure window: each one's name, IP range as entered (a subnet such as 10.0.1.0/24, or first and last addresses), first and last addresses, VLAN ID and color, which Pro-test's windows show its addresses in. Given an IPv4 address, returns only the zones that contain it, narrowest first. At most {MAX_TOOL_ROWS}, and the total count.",
            Parameters  : AddressParameters("to find the zones that contain it"),
            Defaults    : new Dictionary<string, string>(),
            Handler     : NetworkZones,
            Exposes     : false,
            Local       : true
        ),

        new Tool(
            Name        : "dhcp_ranges",
            Group       : "infrastructure",
            Path        : "/config/dhcprange/list",
            Description : $"The DHCP ranges entered in Pro-test's Infrastructure window, not read from the DHCP servers: each one's name, IP range as entered, and first and last addresses. Pro-test's ping window marks the addresses in them. Given an IPv4 address, tells whether a range contains it (inDhcpRange) and returns only those ranges. At most {MAX_TOOL_ROWS}, and the total count.",
            Parameters  : AddressParameters("to find whether a DHCP range contains it"),
            Defaults    : new Dictionary<string, string>(),
            Handler     : DhcpRanges,
            Exposes     : false,
            Local       : true
        ),

        new Tool(
            Name        : "wake_device",
            Group       : "wake",
            Path        : "/manage/device/wol",
            Description : "Wake a device with Wake-on-LAN: Pro-test sends the magic packet to its subnet's broadcast address. Returns status ok once the packet is sent; the device takes a minute or two to start, so ping it to check. It needs a MAC address and an IP address in the devices database, and Wake-on-LAN enabled.",
            Parameters  : new {
                type = "object",
                properties = new {
                    device = new { type = "string", description = "A device in Pro-test's devices database, by name, hostname or IP address." }
                },
                required = new[] { "device" }
            },
            Defaults    : new Dictionary<string, string>(),
            Handler     : WakeDevice,
            Prepare     : PrepareWake,
            Exposes     : false
        ),

        new Tool(
            Name        : "terminal_command",
            Group       : "terminal",
            Path        : "/ws/terminal",
            Description : $"Run one command in a new shell ({SHELL}) on the Pro-test server, as the account Pro-test runs as. Returns its output and exit code. Use it only for a single action, such as restarting a service or the host: to troubleshoot, investigate or run more than one command, use terminal_session. {RUNS_TO_END}",
            Parameters  : RemoteParameters(null, CommandProperty(TIME_LIMIT), ["command"]),
            Defaults    : new Dictionary<string, string>(),
            Handler     : RunTerminalCommand
        ),

        new Tool(
            Name        : "terminal_session",
            Group       : "terminal",
            Path        : "/ws/terminal",
            Description : $"An interactive shell ({SHELL}) on the Pro-test server, as the account Pro-test runs as. It stays open between calls: use it to troubleshoot, investigate, or run more than one command or anything interactive. To open one, set open to true.",
            Parameters  : RemoteParameters(null, SessionProperties),
            Defaults    : new Dictionary<string, string>(),
            Handler     : UseTerminalSession,
            Session     : "terminal"
        ),

        new Tool(
            Name        : "ssh_command",
            Group       : "ssh",
            Path        : "/ws/ssh",
            Description : $"Run one command on a host over SSH. Returns its output and exit code. Use it only for a single action, such as restarting a service or the host: to troubleshoot, investigate or run more than one command, use ssh_session. {LOGS_IN} {RUNS_TO_END}",
            Parameters  : RemoteParameters(LoginTarget("SSH"), CommandProperty(TIME_LIMIT), ["command"]),
            Defaults    : new Dictionary<string, string>(),
            Handler     : RunSshCommand,
            Prepare     : LoginCheck("ssh", 22, true),
            Confirms    : SendsCredentialToHost
        ),

        new Tool(
            Name        : "ssh_session",
            Group       : "ssh",
            Path        : "/ws/ssh",
            Description : $"An interactive SSH shell on a host. It stays open between calls: use it to troubleshoot, investigate, or run more than one command or anything interactive, such as a network device's CLI. To open one: {LOGS_IN} Pagers wait for keys: turn them off, such as with terminal length 0 on network devices.",
            Parameters  : RemoteParameters(LoginTarget("SSH"), SessionProperties),
            Defaults    : new Dictionary<string, string>(),
            Handler     : UseSshSession,
            Prepare     : LoginCheck("ssh", 22, true),
            Session     : "ssh",
            Confirms    : SendsCredentialToHost
        ),

        new Tool(
            Name        : "telnet_command",
            Group       : "telnet",
            Path        : "/ws/telnet",
            Description : $"Send one command to a host over telnet. Returns what it printed until the output stopped, with no exit code. {LOGS_IN} Pro-test answers the login prompts. Use it only for a single command: to troubleshoot, or for more than one, use telnet_session.",
            Parameters  : RemoteParameters(LoginTarget("telnet"), CommandProperty(REPLY_WAIT), ["command"]),
            Defaults    : new Dictionary<string, string>(),
            Handler     : RunTelnetCommand,
            Prepare     : LoginCheck("telnet", 23, false),
            Confirms    : SendsCredentialToHost
        ),

        new Tool(
            Name        : "telnet_session",
            Group       : "telnet",
            Path        : "/ws/telnet",
            Description : $"A telnet session on a host. It stays open between calls: use it to troubleshoot, or for more than one command, such as a network device's CLI. To open one: {LOGS_IN} Pro-test answers the login prompts.",
            Parameters  : RemoteParameters(LoginTarget("telnet"), SessionProperties),
            Defaults    : new Dictionary<string, string>(),
            Handler     : UseTelnetSession,
            Prepare     : LoginCheck("telnet", 23, false),
            Session     : "telnet",
            Confirms    : SendsCredentialToHost
        ),

        new Tool(
            Name        : "remote_desktop",
            Group       : "desktop",
            Path        : null,
            Paths       : DESKTOP_PATHS,
            Description : DesktopGuidance(false),
            Parameters  : DesktopParameters(false),
            Defaults    : new Dictionary<string, string>(),
            Handler     : null,
            Screen      : UseDesktop,
            Prepare     : DesktopCheck,
            Asks        : DesktopSends,
            Brief       : "opens a device's RDP, VNC or RustDesk desktop, and sees and uses it: screenshots, clicks, scrolling, keys and typing",
            Kind        : DesktopProtocol,
            Confirms    : DesktopSendsCredential
        ),

        new Tool(
            Name        : "serial_command",
            Group       : "serial",
            Path        : "/ws/serial",
            Description : "Send one command to the device on a serial port of the Pro-test server, or of a console server on the network, through the RS-232 console. Returns what it printed until the output stopped, with no exit code. Use it only for a single command: to troubleshoot, or for more than one, use serial_session. A port can be open in one place at a time. Give the port, or a console server's host, and the port's settings only when the user gives them.",
            Parameters  : RemoteParameters(SerialProperties, CommandProperty(REPLY_WAIT), ["command"]),
            Defaults    : new Dictionary<string, string>(),
            Handler     : RunSerialCommand
        ),

        new Tool(
            Name        : "serial_session",
            Group       : "serial",
            Path        : "/ws/serial",
            Description : "A session with the device on a serial port of the Pro-test server, or of a console server on the network, through the RS-232 console. It stays open between calls: use it to troubleshoot, or for more than one command. A port can be open in one place at a time. To open one, give the port, or a console server's host, and the port's settings only when the user gives them.",
            Parameters  : RemoteParameters(SerialProperties, SessionProperties),
            Defaults    : new Dictionary<string, string>(),
            Handler     : UseSerialSession,
            Session     : "serial"
        ),

        //WMI and the remote shell are Windows APIs, other servers do not offer their tools.
        .. (OperatingSystem.IsWindows() ? new[] {
            new Tool(
                Name        : "winrm_command",
                Group       : "winrm",
                Path        : "/ws/winrm",
                Description : $"Run one PowerShell command on a Windows host through the remote shell (WinRM), as the account Pro-test runs as. Returns its output and an exit code: 0, or 1 when it failed. Use it only for a single action, such as restarting a service or the host: to troubleshoot, investigate or run more than one command, use winrm_session. {WINRM_HOSTNAME} {RUNS_TO_END}",
                Parameters  : RemoteParameters(WinRmTarget, CommandProperty(TIME_LIMIT), ["command"]),
                Defaults    : new Dictionary<string, string>(),
                Handler     : RunWinRmCommand,
                Confirms    : WinRmSendsServerLogin
            ),

            new Tool(
                Name        : "winrm_session",
                Group       : "winrm",
                Path        : "/ws/winrm",
                Description : $"An interactive PowerShell session on a Windows host through the remote shell (WinRM), as the account Pro-test runs as. It stays open between calls: use it to troubleshoot, investigate or run more than one command. To open one, give a device or a host. {WINRM_HOSTNAME} {READABLE_POWERSHELL} {POWERSHELL_CONSOLE}",
                Parameters  : RemoteParameters(WinRmTarget, SessionProperties),
                Defaults    : new Dictionary<string, string>(),
                Handler     : UseWinRmSession,
                Session     : "winrm",
                Confirms    : WinRmSendsServerLogin
            ),

            new Tool(
                Name        : "user_lockout",
                Group       : "database",
                Path        : "/ws/livestats/user",
                Description : "Whether a user of Pro-test's users database is locked out of the domain, from Active Directory's lockoutTime attribute alone: when it was locked out, if it is. It can not unlock: the user does that, in the user's window.",
                Parameters  : new {
                    type = "object",
                    properties = new {
                        user = new { type = "string", description = "A user in Pro-test's users database, by username, name or e-mail." }
                    },
                    required = new[] { "user" }
                },
                Defaults    : new Dictionary<string, string>(),
                Handler     : UserLockout,
                Local       : true
            ),

            new Tool(
                Name        : "wmi_query",
                Group       : "winrm",
                Path        : "/wmi/query",
                Description : $"Run a read-only WQL query on a Windows host with Pro-test's WMI client and the Pro-test server's credentials, such as SELECT Caption, Version FROM Win32_OperatingSystem. Returns the property names (columns), one row per object, at most {MAX_TOOL_ROWS}, and the total count: select only the properties you need, not *. Set the namespace only when the user asks.",
                Parameters  : new {
                    type = "object",
                    properties = new {
                        target     = new { type = "string", description = "The Windows host's hostname or IP address." },
                        query      = new { type = "string", description = "The WQL query." },
                        @namespace = new { type = "string", description = "Namespace under root, such as CIMV2, StandardCimv2 or SecurityCenter2. Defaults to CIMV2." }
                    },
                    required = new[] { "target", "query" }
                },
                Defaults    : new Dictionary<string, string> {
                    ["namespace"] = "CIMV2",
                    ["query"]     = "SELECT * FROM Win32_BIOS WHERE Status = \"OK\""
                },
                Handler     : (_, parameters) => OperatingSystem.IsWindows() ? Protocols.Wmi.Query(parameters, MAX_TOOL_ROWS) : null,
                Confirms    : parameters => SendsServerLoginToHost(parameters.GetValueOrDefault("target"))
            )
        } : Array.Empty<Tool>())
    ]);

    private static object SnmpParameters(string oid) => new {
        type = "object",
        properties = new {
            target    = new { type = "string", description = "The device's hostname or IP address." },
            oid       = new { type = "string", description = oid },
            version   = new { type = "string", @enum = new[] { "1", "2" }, description = "1, or 2 for v2c. Defaults to 2. SNMPv3 needs a saved profile." },
            community = new { type = "string", description = "For v1 and v2c. Defaults to public." },
            profile   = new { type = "string", description = "A saved Pro-test SNMP profile, only when the user names one. It supplies the version and credentials, including SNMPv3, in place of version and community." },
            timeout   = new { type = "integer", description = "Milliseconds. Defaults to 5000." }
        },
        required = new[] { "target", "oid" }
    };

    //The SNMP polling window can only offer the saved profiles to users who can list them.
    private static string PrepareSnmp(HttpListenerContext ctx, Dictionary<string, string> parameters) =>
        String.IsNullOrWhiteSpace(parameters.GetValueOrDefault("profile")) || Auth.IsAuthorized(ctx, "/config/snmpprofiles/list")
            ? null
            : "You are not authorized to use the saved SNMP profiles.";

    //A profile's credentials, SNMPv3's too, go to the target as it is given. To one that is not a device's address, such as a host named
    //in a log the model read, they go to whatever answers there, which could collect them: such a call waits for the user in either mode.
    private static string SendsProfileToHost(Dictionary<string, string> parameters) {
        string profile = parameters.GetValueOrDefault("profile")?.Trim();
        string target = parameters.GetValueOrDefault("target")?.Trim();

        return String.IsNullOrEmpty(profile) || String.IsNullOrEmpty(target) || IsDeviceAddress(target)
            ? null
            : $"Sends the credentials of the SNMP profile {profile} to {target}, which is not a device's address in the devices database.";
    }

    //The window sends the version as ver and an SNMPv3 profile by its guid as cred. The model names a profile instead,
    //and only the parameters of a get or a walk reach the request.
    private static byte[] PollSnmp(Dictionary<string, string> parameters, Protocols.Snmp.Polling.SnmpOperation operation) {
        Dictionary<string, string> request = new Dictionary<string, string> {
            ["target"]    = parameters.GetValueOrDefault("target"),
            ["oid"]       = parameters.GetValueOrDefault("oid"),
            ["timeout"]   = parameters.GetValueOrDefault("timeout"),
            ["ver"]       = parameters.GetValueOrDefault("version"),
            ["community"] = parameters.GetValueOrDefault("community")
        };

        string name = parameters.GetValueOrDefault("profile")?.Trim();
        if (!String.IsNullOrEmpty(name)) {
            Protest.Tools.SnmpProfiles.Profile profile = Protest.Tools.SnmpProfiles.Load()
                .FirstOrDefault(entry => String.Equals(entry.name?.Trim(), name, StringComparison.OrdinalIgnoreCase));

            if (profile is null) {
                return JsonSerializer.SerializeToUtf8Bytes(new { error = $"No SNMP profile is named {name}" });
            }

            request["ver"]       = profile.version.ToString();
            request["community"] = profile.community;
            request["cred"]      = profile.guid.ToString();
        }

        return SnmpVariables(Protocols.Snmp.Polling.Poll(request, operation));
    }

    private static readonly UTF8Encoding strictUtf8 = new UTF8Encoding(false, true);

    //The window reads [oid, type, value] arrays with octet strings in hex. The model reads them as objects,
    //with octet strings as text when they are printable, and at most MAX_TOOL_ROWS of them.
    private static byte[] SnmpVariables(byte[] result) {
        try {
            if (result is null || JsonNode.Parse(result) is not JsonArray array) return result;

            JsonArray variables = new JsonArray();
            foreach (JsonNode node in array.Take(MAX_TOOL_ROWS)) {
                if (node is not JsonArray entry || entry.Count < 3) continue;

                string type  = (string)entry[1];
                string value = (string)entry[2];
                variables.Add(new JsonObject {
                    ["oid"]   = (string)entry[0],
                    ["type"]  = type,
                    ["value"] = type == "octet-string" ? OctetStringText(value) : value
                });
            }

            return Encoding.UTF8.GetBytes(new JsonObject { ["variables"] = variables, ["total"] = array.Count }.ToJsonString());
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) {
            return result;
        }
    }

    private static string OctetStringText(string hex) {
        if (String.IsNullOrEmpty(hex) || hex.Length % 2 != 0) return hex;

        try {
            string text = strictUtf8.GetString(Convert.FromHexString(hex)).TrimEnd('\0');
            return text.Length > 0 && !text.Any(c => Char.IsControl(c) && c is not ('\r' or '\n' or '\t')) ? text : hex;
        }
        catch (Exception ex) when (ex is FormatException or DecoderFallbackException) {
            return hex;
        }
    }

    //The raw request and response packets add nothing for the model or the result cards, and mDNS collects many.
    private static byte[] WithoutRawPackets(byte[] result, Action<JsonObject> shape = null) {
        try {
            if (result is null || JsonNode.Parse(result) is not JsonObject json) return result;
            json.Remove("req");
            json.Remove("res");
            shape?.Invoke(json);
            return Encoding.UTF8.GetBytes(json.ToJsonString());
        }
        catch (JsonException) {
            return result;
        }
    }

    //Pro-test's resolvers put an answer's data, such as an address, in its name, which models read as the record's owner: they get it as data.
    //DNS over HTTPS answers have their data already.
    internal static byte[] DnsAnswers(byte[] result) => WithoutRawPackets(result, json => {
        if (json["answer"] is not JsonArray answers) return;

        foreach (JsonObject answer in answers.OfType<JsonObject>()) {
            if (answer.ContainsKey("data") || !answer.TryGetPropertyValue("name", out JsonNode data)) continue;
            answer.Remove("name");
            answer["data"] = data;
        }
    });

    //The same checks the listener applies to a direct request to the tool's route:
    //an authenticated session, access to the route's path, and a principal to attribute it to.
    //The chat request has already passed the listener's same-origin check.
    private static bool IsToolAuthorized(HttpListenerContext ctx, Tool tool) =>
        ctx is not null && Auth.IsAuthenticated(ctx) && (tool.Paths ?? [tool.Path]).Any(path => Auth.IsAuthorized(ctx, path)) && Auth.GetPrincipal(ctx) is not null;

    //Only the tools the user could also use through their routes.
    private static Tool[] AuthorizedTools(HttpListenerContext ctx) => tools.Where(tool => IsToolAuthorized(ctx, tool)).ToArray();

    //Calling a group's loader loads its tools, and the request is sent again with them. The connections open now, which its tools can use,
    //are listed in the request's last message, each by its tool, see WithOpenNow. A loader that groups share takes the ones to load by name,
    //and stays, for the others, until all are loaded: waiting are the groups it still loads.
    private static Tool ToolGateway(ToolGroup[] waiting, IEnumerable<Tool> authorized) {
        bool typed = waiting.Length > 1 && waiting.All(group => group.For is not null);
        Tool[] members = authorized.Where(tool => waiting.Any(group => group.Name == tool.Group)).ToArray();
        string Names(IEnumerable<Tool> listed) => String.Join(", ", listed.Select(tool => tool.Name));

        string callable = typed
            ? $"callable, by type: {String.Join("; ", waiting.Select(group => $"{group.Name}, for {group.For} ({Names(members.Where(tool => tool.Group == group.Name))})"))}."
            : $"callable: {Names(members)}.";
        string briefs = String.Concat(members.Where(tool => tool.Brief is not null).Select(tool => $" {tool.Name} {tool.Brief}."));
        string notes = String.Concat(waiting.Select(group => group.Note).Where(note => note is not null).Distinct().Select(note => $" {note}"));
        string manufacturer = waiting.Any(group => TellsManufacturerFirst(group.Name, authorized)) ? $" {MANUFACTURER_FIRST}" : String.Empty;
        string when = waiting[0].Preferred
            ? "Call it whenever the user asks for something these tools do, even if another tool could do it too,"
            : "Call it only when the request needs one of these tools,";

        return new Tool(
            Name        : waiting[0].Gateway,
            Group       : waiting[0].Name,
            Path        : null,
            Description : $"Makes Pro-test's {waiting[0].Description} tools {callable}{briefs}{notes}{manufacturer} It runs nothing itself. {when} in the same reply as the other loaders and ready tools the request needs, then call its tools.",
            Parameters  : typed ? new {
                type = "object",
                properties = new {
                    types = new { type = "array", items = new { type = "string", @enum = waiting.Select(group => group.Name).ToArray() }, description = "Only the types the request needs now, usually one. Call this again for another." }
                },
                required = new[] { "types" }
            } : new { type = "object", properties = new { } },
            Defaults    : new Dictionary<string, string>(),
            Handler     : null
        );
    }

    //Whether a call is to the loader of a group the user has.
    private static bool IsLoader(ToolCall call, HashSet<string> groups) => toolGroups.Any(group => group.Gateway == call.Name && groups.Contains(group.Name));

    //The groups a call asks for, of those the user has that are not loaded: the ones it names to their loader, or all of the loader's when it names
    //none of them. A name that is neither a loader nor a tool tells nothing of what the model wants: all of them.
    private static IEnumerable<string> AskedGroups(ToolCall call, HashSet<string> groups, HashSet<string> loaded) {
        if (!IsLoader(call, groups)) return groups.Except(loaded);

        string[] waiting = toolGroups.Where(group => group.Gateway == call.Name && groups.Contains(group.Name) && !loaded.Contains(group.Name)).Select(group => group.Name).ToArray();
        string[] types = [];
        try {
            using JsonDocument arguments = JsonDocument.Parse(call.Arguments);
            if (arguments.RootElement.ValueKind == JsonValueKind.Object && arguments.RootElement.TryGetProperty("types", out JsonElement value)) {
                //models also give one type as text, or several separated by commas
                types = (value.ValueKind == JsonValueKind.Array ? value.EnumerateArray() : Enumerable.Repeat(value, 1))
                    .Where(type => type.ValueKind == JsonValueKind.String)
                    .SelectMany(type => type.GetString().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).ToArray();
            }
        }
        catch (JsonException) { }

        string[] named = waiting.Where(name => types.Contains(name, StringComparer.OrdinalIgnoreCase)).ToArray();
        return named.Length > 0 ? named : waiting;
    }

    private static object[] ProviderTools(string type, IEnumerable<Tool> offered) {
        return offered.Select(tool => type switch {
            "anthropic" => (object)new {
                name         = tool.Name,
                description  = tool.Description,
                input_schema = tool.Parameters
            },
            //OpenAI's Responses API makes a function strict unless told otherwise, and a strict one can not have optional parameters.
            "openai" => new {
                type        = "function",
                name        = tool.Name,
                description = tool.Description,
                parameters  = tool.Parameters,
                strict      = false
            },
            _ => new {
                type = "function",
                function = new {
                    name        = tool.Name,
                    description = tool.Description,
                    parameters  = tool.Parameters
                }
            }
        }).ToArray();
    }

    //What a tool may need of its request beyond the call's arguments: Notify tells the user's A.R.E.S. window something during the call,
    //and Thousandths says the model gives a screenshot's points on a scale of 0 to 1000, as its kind of model does, rather than in pixels.
    private sealed record ToolContext(Func<object, Task> Notify, bool Thousandths);

    //What stops each A.R.E.S. response, by its chat request: once it is stopped, the calls of its round that did not run do not, and
    //a call that waits, such as for a command's output, stops waiting.
    private static readonly ConditionalWeakTable<HttpListenerContext, StrongBox<CancellationToken>> stops = new ConditionalWeakTable<HttpListenerContext, StrongBox<CancellationToken>>();

    private static CancellationToken Stopping(HttpListenerContext ctx) =>
        ctx is not null && stops.TryGetValue(ctx, out StrongBox<CancellationToken> stop) ? stop.Value : CancellationToken.None;

    //A call that passed its checks, with an id and a kind that follow it from its approval to its result.
    //Arguments are the call's as its card shows them and its history keeps them: by the names of the tool's parameters.
    private sealed record PreparedTool(string Id, ToolCall Call, Tool Tool, Dictionary<string, string> Parameters, string Refusal, string Kind, string Arguments);

    //When the user supervises, every call of a round is put to them before any runs, so they see them together.
    //The allowed ones then run in order. approve is null when tools run without asking.
    //exposure names what brought outside content into the response before this round, and read collects the tools of this round that did.
    private static async Task<ToolResult[]> RunToolsAsync(HttpListenerContext ctx, IEnumerable<ToolCall> calls, Func<ToolApproval[], Task<bool?[]>> approve, ToolContext context,
        IReadOnlyCollection<string> exposure = null, ICollection<string> read = null) {
        PreparedTool[] prepared = calls.Select(call => PrepareTool(ctx, call)).ToArray();
        bool?[] allowed = prepared.Select(_ => (bool?)true).ToArray();

        //A call that waits for the user in either mode is always asked, with why, and without anyone to ask, it does not run.
        string[] credentials = prepared.Select(SendsCredential).ToArray();
        string[] reasons = prepared.Select((tool, i) => credentials[i] ?? ExposedAsks(tool, exposure)).ToArray();
        if (approve is null) {
            prepared = prepared.Select((tool, i) => reasons[i] is null ? tool : tool with { Refusal = Unconfirmed(reasons[i]) }).ToArray();
        }

        int[] asked = approve is null ? [] : Enumerable.Range(0, prepared.Length)
            .Where(i => prepared[i].Refusal is null && (reasons[i] is not null || SupervisedAsks(prepared[i]))).ToArray();
        if (asked.Length > 0) {
            bool?[] answers = await approve(asked.Select(i => new ToolApproval(prepared[i].Id, prepared[i].Tool.Name, prepared[i].Arguments, Kind: prepared[i].Kind, Always: reasons[i] is not null, Reason: reasons[i], Credential: credentials[i] is not null)).ToArray());
            for (int i = 0; i < asked.Length; i++) {
                allowed[asked[i]] = answers[i];
            }
        }

        ToolResult[] results = prepared.Select((tool, i) => RunTool(ctx, tool, allowed[i], context)).ToArray();

        if (read is not null) {
            for (int i = 0; i < prepared.Length; i++) {
                if (prepared[i].Refusal is null && allowed[i] == true && prepared[i].Tool.Exposes && !read.Contains(prepared[i].Tool.Name)) {
                    read.Add(prepared[i].Tool.Name);
                }
            }
        }

        return results;
    }

    //Whether a supervised call waits for the user: as its tool's Asks says, a session tool's call only when it sends, by default every call.
    private static bool SupervisedAsks(PreparedTool tool) =>
        (tool.Tool.Asks ?? (tool.Tool.Session is null ? null : SessionSends))?.Invoke(tool.Parameters) ?? true;

    //Why a call sends a credential, or the login Pro-test runs as, to a host outside the devices database, as its tool's Confirms says,
    //or null when it does not. Such a call waits for the user in either mode, and even once they allowed the rest of the response.
    //A refused call runs nothing, there is nothing to ask.
    private static string SendsCredential(PreparedTool tool) =>
        tool.Refusal is null ? tool.Tool.Confirms?.Invoke(tool.Parameters) : null;

    //Why a call waits for the user even when the conversation runs tools without asking, once the response read outside content, such as text
    //in a log, on a page or on a screen: whoever wrote it could steer the calls that follow as the user's request would. Those ask as
    //supervised calls do, but for the tools that only read Pro-test's own records. Null when it does not.
    private static string ExposedAsks(PreparedTool tool, IReadOnlyCollection<string> exposure) =>
        tool.Refusal is null && exposure is { Count: > 0 } && !tool.Tool.Local && SupervisedAsks(tool)
            ? $"This response read outside content, from {String.Join(", ", exposure)}, which could try to steer its next calls."
            : null;

    //What a call that waits for the user returns when no one can be asked.
    private static string Unconfirmed(string reason) => $"{reason} Such a call runs only once the user allows it, and the user can not be asked here.";

    private static PreparedTool PrepareTool(HttpListenerContext ctx, ToolCall call) {
        Tool tool = tools.FirstOrDefault(entry => entry.Name == call.Name)
            ?? throw new InvalidOperationException($"Unknown A.R.E.S. tool: {call.Name}");

        if (!IsToolAuthorized(ctx, tool)) {
            throw new InvalidOperationException($"You are not authorized to use the {tool.Name} tool.");
        }

        using JsonDocument arguments = JsonDocument.Parse(call.Arguments);
        if (arguments.RootElement.ValueKind != JsonValueKind.Object) {
            throw new JsonException($"The {tool.Name} tool arguments must be a JSON object.");
        }

        //The user approves a call as its card shows it, and the card reads the arguments by their exact names, while the tools read them
        //in any case. A name given twice, such as command and COMMAND, or one the tool does not take, could run what the card does not show:
        //such a call is refused before it is put to the user. The others are shown and kept by the names of the tool's parameters.
        Dictionary<string, string> parameters = new Dictionary<string, string>(tool.Defaults, StringComparer.OrdinalIgnoreCase);
        JsonObject shown = new JsonObject();

        if (ReadArguments(tool.Name, arguments.RootElement, ParameterSchemas(tool), parameters, shown) is string misread) {
            return new PreparedTool(Guid.NewGuid().ToString(), call, tool, parameters, misread, null, call.Arguments);
        }

        string refusal = tool.Prepare?.Invoke(ctx, parameters) ?? (tool.Session is null ? null : SessionCheck(ctx, tool.Session, parameters));
        return new PreparedTool(Guid.NewGuid().ToString(), call, tool, parameters, refusal, tool.Kind?.Invoke(ctx, parameters), shown.ToJsonString());
    }

    //A tool's parameters as the model is given them, by name.
    private static JsonObject ParameterSchemas(Tool tool) =>
        JsonSerializer.SerializeToNode(tool.Parameters, jsonOptions)?["properties"] as JsonObject ?? new JsonObject();

    //Reads a call's arguments into parameters, and into shown as its card shows them. Returns why the call is refused, or null.
    //The entries of a parameter that is a list, such as the actions a remote desktop call goes on with, are read with the same checks,
    //and the tool gets them as JSON, by the names of their parameters.
    private static string ReadArguments(string tool, JsonElement arguments, JsonObject schemas, Dictionary<string, string> parameters, JsonObject shown) {
        Dictionary<string, string> names = schemas.Select(schema => schema.Key).ToDictionary(name => name, StringComparer.OrdinalIgnoreCase);

        foreach (JsonProperty property in arguments.EnumerateObject()) {
            if (!names.TryGetValue(property.Name, out string name)) {
                return $"The {tool} tool has no parameter named {property.Name}. Its parameters are {String.Join(", ", names.Values)}.";
            }

            if (shown.ContainsKey(name)) {
                return $"The {tool} parameter {name} is given more than once. Give each parameter once.";
            }

            if (schemas[name]?["items"]?["properties"] is JsonObject entrySchemas) {
                if (property.Value.ValueKind != JsonValueKind.Array || property.Value.EnumerateArray().Any(entry => entry.ValueKind != JsonValueKind.Object)) {
                    return $"The {tool} parameter {name} must be a list of objects.";
                }

                JsonArray entries = new JsonArray();
                foreach (JsonElement entry in property.Value.EnumerateArray()) {
                    JsonObject shownEntry = new JsonObject();
                    if (ReadArguments(tool, entry, entrySchemas, new Dictionary<string, string>(), shownEntry) is string misread) {
                        return $"In {name}: {misread}";
                    }
                    entries.Add((JsonNode)shownEntry);
                }

                parameters[name] = entries.ToJsonString();
                shown[name] = entries;
                continue;
            }

            //an object of its own parameters, such as a report's source arguments, which the tool's Prepare checks
            if ((string)schemas[name]?["type"] == "object" && property.Value.ValueKind == JsonValueKind.Object) {
                parameters[name] = property.Value.GetRawText();
                shown[name] = JsonNode.Parse(parameters[name]);
                continue;
            }

            parameters[name] = property.Value.ValueKind switch {
                JsonValueKind.String => property.Value.GetString(),
                JsonValueKind.True   => "true",
                JsonValueKind.False  => "false",
                JsonValueKind.Number => property.Value.GetRawText(),
                _ => throw new JsonException($"The {tool} parameter '{property.Name}' must be a string, number, or boolean.")
            };
            shown[name] = JsonNode.Parse(property.Value.GetRawText());
        }

        return null;
    }

    //Refusals and unanswered or denied calls are reported to the model, which can tell the user, like any other tool error.
    private static ToolResult RunTool(HttpListenerContext ctx, PreparedTool prepared, bool? allowed, ToolContext context) {
        Stopping(ctx).ThrowIfCancellationRequested();

        //access can change while the user is asked
        if (prepared.Refusal is null && allowed == true && !IsToolAuthorized(ctx, prepared.Tool)) {
            throw new InvalidOperationException($"You are not authorized to use the {prepared.Tool.Name} tool.");
        }

        byte[] output = null;
        Frame screenshot = null;
        ToolReport report = null;
        string failure = null;
        if (prepared.Refusal is null && allowed == true) {
            try {
                if (prepared.Tool.Screen is not null) {
                    (output, screenshot) = prepared.Tool.Screen(ctx, prepared.Parameters, context);
                }
                else if (prepared.Tool.Report is not null) {
                    (output, report) = prepared.Tool.Report(ctx, prepared.Parameters);
                }
                else {
                    output = prepared.Tool.Handler(ctx, prepared.Parameters);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException) {
                if (ex is not InvalidOperationException) {
                    Logger.Error($"A.R.E.S. tool {prepared.Tool.Name}: {ex}");
                }
                failure = ex is InvalidOperationException ? ex.Message : $"The {prepared.Tool.Name} tool failed: {ex.Message}";
            }
        }

        string result = FitResult(PlainJson(prepared.Refusal is not null
            ? JsonSerializer.Serialize(new { error = prepared.Refusal }) : allowed is null
            ? JsonSerializer.Serialize(new { error = "The user did not answer, so the tool did not run.", denied = true }) : allowed == false
            ? JsonSerializer.Serialize(new { error = "The user denied this tool call.", denied = true }) : failure is not null
            ? JsonSerializer.Serialize(new { error = failure }) : Encoding.UTF8.GetString(output ?? Data.CODE_INVALID_ARGUMENT.Array)));

        return new ToolResult(prepared.Tool.Name, prepared.Arguments, result, prepared.Id, screenshot, prepared.Kind, report);
    }

    private static readonly JsonWriterOptions plainJson = new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly JsonSerializerOptions plainText = new JsonSerializerOptions(JsonSerializerOptions.Default) { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    //A result with its text as it is. For web pages, the serializer writes quotes, apostrophes, <, > and letters that are not ASCII as "
    //and the like, which the model reads as several tokens each. The chat parses a result or shows it as text, never as HTML.
    internal static string PlainJson(string json) {
        if (!json.Contains("\\u", StringComparison.Ordinal)) return json;

        try {
            using JsonDocument document = JsonDocument.Parse(json);
            using MemoryStream stream = new MemoryStream(json.Length);
            using (Utf8JsonWriter writer = new Utf8JsonWriter(stream, plainJson)) {
                document.RootElement.WriteTo(writer);
            }
            return Encoding.UTF8.GetString(stream.GetBuffer(), 0, (int)stream.Length);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException) {
            return json; //not JSON, or text with half of a surrogate pair
        }
    }

    //A result of up to MAX_RESULT_LENGTH characters. A longer one loses the last items of its longest list, such as the oldest entries of a log,
    //and says how many: its total, or more, still tells the model and the card that there are others. At least one item stays, however long,
    //and a result without a list, such as a session's output, which has its own limit, stays as it is.
    internal static string FitResult(string json) {
        if (json.Length <= MAX_RESULT_LENGTH) return json;

        try {
            JsonNode root = JsonNode.Parse(json);

            for (int length = json.Length; length > MAX_RESULT_LENGTH; length = PlainText(root).Length) {
                (JsonObject parent, string name, JsonArray list) longest = Longest(root);
                while (longest.list?.Count == 1) { //its one item stays, but can have a list of its own
                    longest = Longest(longest.list);
                }

                (JsonObject parent, string name, JsonArray list) = longest;
                if (list is null || list.Count < 2) break;

                int before = list.Count;
                for (int excess = length + LEFT_OUT_LENGTH - MAX_RESULT_LENGTH; excess > 0 && list.Count > 1;) {
                    excess -= PlainText(list[^1]).Length + 1;
                    list.RemoveAt(list.Count - 1);
                }

                string earlier = parent["leftOut"] is JsonValue note ? $"{note} " : String.Empty;
                parent["leftOut"] = $"{earlier}The last {before - list.Count} of the {before} {name} are left out, as the result was too long. To read them, narrow the request or ask for fewer fields.";
                if (parent["more"] is JsonValue more && more.GetValueKind() == JsonValueKind.False) {
                    parent["more"] = true;
                }
            }

            return PlainText(root);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException) {
            return json;
        }

        //The lists that can say what they lost: those of an object, however deep. A list of plain values, one for each host of the call, can not.
        static IEnumerable<(JsonObject parent, string name, JsonArray list)> Lists(JsonNode node) => node switch {
            JsonObject parent => parent.SelectMany(pair => pair.Value is JsonArray list ? Lists(list).Prepend((parent, pair.Key, list)) : Lists(pair.Value)),
            JsonArray items   => items.SelectMany(Lists),
            _                 => []
        };

        static (JsonObject parent, string name, JsonArray list) Longest(JsonNode node) => Lists(node).DefaultIfEmpty().MaxBy(entry => PlainText(entry.list).Length);

        static string PlainText(JsonNode node) => node?.ToJsonString(plainText) ?? "null";
    }
}
