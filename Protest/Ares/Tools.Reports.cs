using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Protest.Ares;

//A report is a list of Pro-test's records that the user downloads from its card, as a text, CSV or Excel file. create_report runs one of
//the tools that read them, its source, with as many rows as a report takes. The rows go to the card and the history, never to the model,
//which reads how many there are, the columns and the first few.
internal static partial class Core {
    private const int MAX_REPORT_ROWS   = 10_000;
    private const int MAX_REPORT_LENGTH = 2_000_000; //characters of a report's cells: the card and the history keep them all
    private const int MAX_REPORT_CELL   = 32_767;    //characters of a cell, as many as Excel takes
    private const int MAX_REPORT_TITLE  = 100;
    private const int REPORT_SAMPLE     = 5;         //rows the model reads
    private const int MAX_TABLE_ROWS    = 50;        //of a Markdown table in a reply, more go to a report

    //Parameters no model can set, since a call takes only those its tool lists: on the source's and on the report's.
    private const string REPORT_ROWS = "report rows";
    private const string REPORT_SOURCE = "report source";

    //Not a field: the tools, in another file, are made of it and may be initialized first.
    private static (string Tool, string Lists)[] REPORT_SOURCES => [
        ("search_devices", "devices and their attributes"),
        ("search_users",   "users and their attributes"),
        ("last_seen",      "the devices that did not answer in the last days, or when a device's addresses last did"),
        ("watchdog",       "watchdog monitors, their status, uptime and outages"),
        ("issues",         "the latest issues scan's problems"),
        ("change_history", "a device's or a user's changes"),
        ("syslog",         "syslog messages, newest first"),
        ("snmp_traps",     "SNMP traps, newest first"),
        ("windows_events", "Windows events, newest first"),
        ("network_zones",  "network zones"),
        ("dhcp_ranges",    "DHCP ranges")
    ];

    //As many rows as a report takes when create_report runs the tool, else as many as the model reads.
    private static int RowCap(Dictionary<string, string> parameters, int cap) => parameters.ContainsKey(REPORT_ROWS) ? MAX_REPORT_ROWS : cap;

    //The tools with create_report, which a user has when they have one of its sources.
    private static Tool[] WithReports(Tool[] tools) {
        Tool[] sources = REPORT_SOURCES.Select(source => tools.First(tool => tool.Name == source.Tool)).ToArray();
        string lists = String.Join(", ", REPORT_SOURCES.Select(source => $"{source.Tool} ({source.Lists})"));

        return [.. tools, new Tool(
            Name        : "create_report",
            Group       : "reports",
            Path        : null,
            Paths       : sources.SelectMany(tool => tool.Paths ?? [tool.Path]).Distinct().ToArray(),
            Description : String.Create(CultureInfo.InvariantCulture, $"Make a report that the user downloads from its card as a text, CSV or Excel file: up to {MAX_REPORT_ROWS:N0} rows from one of Pro-test's tools, its source, called with the arguments that tool takes. Use it for more than {MAX_TABLE_ROWS} rows. For up to {MAX_TABLE_ROWS}, write a Markdown table: the user can download it too. If you do not know how many rows, read the source first: its total, or a log's more, tells you. You read the number of rows, the columns and the first {REPORT_SAMPLE} rows. After the response that makes a report, you do not see its rows or its summary. To answer about them, call its source again: that reads the current data, which can be different from the report the user has. For a question about all of a large report, tell the user to filter the downloaded file. Sources: {lists}."),
            Parameters  : new {
                type = "object",
                properties = new {
                    title     = new { type = "string", description = "What the report lists, which also names its file, such as Offline devices." },
                    source    = new { type = "string", @enum = sources.Select(tool => tool.Name).ToArray(), description = "The tool whose results the report lists." },
                    arguments = new { type = "object", properties = ReportArguments(sources), description = "The source's arguments, as for the tool itself: only those the source takes." },
                    columns   = new { type = "string", description = "The columns to keep, in order, comma-separated, such as name, ip, type. Defaults to all of them: name the ones the user needs." }
                },
                required = new[] { "title", "source" }
            },
            Defaults    : new Dictionary<string, string>(),
            Handler     : null,
            Prepare     : PrepareReport,
            Local       : true,
            Report      : CreateReport
        )];
    }

    //Each parameter with what it is for each source that takes it, since the sources' own tools may not be loaded.
    //Not the issues' scan: a report only reads.
    private static Dictionary<string, object> ReportArguments(Tool[] sources) => sources
        .SelectMany(tool => ParameterSchemas(tool).Select(pair => (name: pair.Key, type: (string)pair.Value?["type"] ?? "string", description: (string)pair.Value?["description"] ?? String.Empty, tool: tool.Name)))
        .Where(argument => argument.name != "scan")
        .GroupBy(argument => argument.name)
        .ToDictionary(group => group.Key, group => (object)new {
            type = group.First().type,
            description = group.Key == "limit"
                ? String.Create(CultureInfo.InvariantCulture, $"For {String.Join(", ", group.Select(argument => argument.tool))}: the number of rows, at most {MAX_REPORT_ROWS:N0}. Leave it out for all of them.")
                : String.Join(" ", group.GroupBy(argument => argument.description).Select(same => $"For {String.Join(", ", same.Select(argument => argument.tool))}: {same.Key}"))
        });

    //Reads the source's arguments as its own call would, with the same checks, so a report reaches only what the user could reach with that tool.
    private static string PrepareReport(HttpListenerContext ctx, Dictionary<string, string> parameters) {
        string title = parameters.GetValueOrDefault("title")?.Trim();
        if (String.IsNullOrEmpty(title) || title.Length > MAX_REPORT_TITLE || title.Any(Char.IsControl)) {
            return $"Give the report a title of up to {MAX_REPORT_TITLE} characters, without control characters.";
        }

        string name = parameters.GetValueOrDefault("source");
        Tool source = REPORT_SOURCES.Any(entry => entry.Tool == name) ? tools.FirstOrDefault(tool => tool.Name == name) : null;
        if (source is null) {
            return $"A report's source is one of {String.Join(", ", REPORT_SOURCES.Select(entry => entry.Tool))}.";
        }
        if (!IsToolAuthorized(ctx, source)) {
            return $"You are not authorized to use the {source.Name} tool.";
        }

        JsonObject schemas = ParameterSchemas(source);
        Dictionary<string, string> sourceParameters = new Dictionary<string, string>(source.Defaults, StringComparer.OrdinalIgnoreCase);
        if (schemas.ContainsKey("limit")) {
            sourceParameters["limit"] = MAX_REPORT_ROWS.ToString(CultureInfo.InvariantCulture); //all of them, unless the call gives a limit
        }

        try {
            using JsonDocument arguments = JsonDocument.Parse(parameters.GetValueOrDefault("arguments") is string text && !String.IsNullOrWhiteSpace(text) ? text : "{}");
            if (arguments.RootElement.ValueKind != JsonValueKind.Object) {
                return "Give the source's arguments as an object.";
            }
            if (ReadArguments(source.Name, arguments.RootElement, schemas, sourceParameters, new JsonObject()) is string misread) {
                return misread;
            }
        }
        catch (JsonException ex) {
            return ex.Message;
        }

        if (source.Asks?.Invoke(sourceParameters) == true) {
            return $"A report only reads. Call {source.Name} itself for that.";
        }

        sourceParameters[REPORT_ROWS] = "true";
        if (source.Prepare?.Invoke(ctx, sourceParameters) is string refusal) {
            return refusal;
        }

        parameters[REPORT_SOURCE] = JsonSerializer.Serialize(sourceParameters);
        return null;
    }

    //Runs the source and makes a row of each entry of its list. A source's error, or a result without a list, such as a message that there
    //is nothing to list, goes to the model as it is.
    private static (byte[], ToolReport) CreateReport(HttpListenerContext ctx, Dictionary<string, string> parameters) {
        Tool source = tools.First(tool => tool.Name == parameters["source"]);
        Dictionary<string, string> sourceParameters = new Dictionary<string, string>(JsonSerializer.Deserialize<Dictionary<string, string>>(parameters[REPORT_SOURCE]), StringComparer.OrdinalIgnoreCase);

        byte[] output = source.Handler(ctx, sourceParameters);
        if (output is null || JsonNode.Parse(output) is not JsonObject root) {
            throw new InvalidOperationException($"The {source.Name} tool returned nothing to report.");
        }

        JsonArray list = root.Select(pair => pair.Value).OfType<JsonArray>().MaxBy(array => array.Count);
        if (root["error"] is not null || list is null) return (output, null);

        Dictionary<string, string>[] entries = list.Select(entry => {
            Dictionary<string, string> cells = new Dictionary<string, string>(StringComparer.Ordinal);
            AddCells(entry, null, cells);
            return cells;
        }).ToArray();
        string[] paths = entries.SelectMany(cells => cells.Keys).Distinct().ToArray();

        //a column is named by its last part, such as an attribute's name, unless two share it
        string Name(string path) {
            string last = path[(path.LastIndexOf('.') + 1)..];
            return paths.Count(other => other[(other.LastIndexOf('.') + 1)..] == last) > 1 ? path : last;
        }

        Dictionary<string, string> named = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string path in paths) {
            named.TryAdd(Name(path), path);
            named.TryAdd(path, path);
        }

        string[] asked = (parameters.GetValueOrDefault("columns") ?? String.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        string[] columns = asked.Length > 0
            ? asked.Select(column => named.TryGetValue(column, out string path) ? Name(path) : column).Distinct(StringComparer.OrdinalIgnoreCase).ToArray()
            : paths.Select(Name).ToArray();
        string[] missing = columns.Where(column => !named.ContainsKey(column)).ToArray();

        List<string[]> rows = new List<string[]>();
        int length = 0;
        foreach (Dictionary<string, string> cells in entries) {
            string[] row = columns.Select(column => named.TryGetValue(column, out string path) ? cells.GetValueOrDefault(path) ?? String.Empty : String.Empty).ToArray();
            length += row.Sum(cell => cell.Length);
            if (length > MAX_REPORT_LENGTH) break;
            rows.Add(row);
        }

        string title = parameters["title"].Trim();
        int found = root["total"] is JsonValue count && count.TryGetValue(out int value) ? Math.Max(value, entries.Length) : entries.Length;
        bool more = root["more"] is JsonValue flag && flag.TryGetValue(out bool older) && older;

        byte[] summary = JsonSerializer.SerializeToUtf8Bytes(new {
            title,
            rows    = rows.Count,
            total   = found > rows.Count ? found : (int?)null,
            columns,
            sample  = rows.Take(REPORT_SAMPLE),
            missing = missing.Length > 0 ? $"No entry has {String.Join(", ", missing)}: those columns are empty." : null,
            leftOut = rows.Count < entries.Length ? $"The report holds the first {rows.Count} of {entries.Length} entries, as many characters as a report keeps: name fewer columns, or narrow it." : null,
            more    = more ? "The log has older entries. A report reads one page of a log: to list older ones, set before." : null,
            message = "The user downloads the report from its card. Do not repeat its rows."
        }, monitoringJson);

        return (summary, new ToolReport(title, columns, rows.ToArray()));
    }

    //An entry's cells by their path, such as attributes.ip: a list of values as one cell, a list of objects as its JSON.
    private static void AddCells(JsonNode node, string path, Dictionary<string, string> cells) {
        switch (node) {
        case JsonObject entry:
            foreach ((string name, JsonNode value) in entry) {
                AddCells(value, path is null ? name : $"{path}.{name}", cells);
            }
            break;

        case JsonArray list:
            cells[path ?? "value"] = Cell(list.All(item => item is JsonValue)
                ? String.Join("; ", list.Select(item => item.GetValueKind() == JsonValueKind.String ? item.GetValue<string>() : item.ToJsonString()))
                : list.ToJsonString(plainText));
            break;

        case JsonValue value:
            cells[path ?? "value"] = Cell(value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : value.ToJsonString());
            break;
        }

        static string Cell(string text) => text.Length <= MAX_REPORT_CELL ? text : text[..MAX_REPORT_CELL];
    }
}
