using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Protest.Http;

namespace Protest.Ares;

//Syslog, SNMP traps and Windows events are stored per device and per day, one line per entry:
//the utc time, the severity digit, then the fields of each log. Their list routes return the newest lines as "device \t line".
internal static partial class Core {
    private const int DEFAULT_LOG_ENTRIES = 20;

    private static readonly string[] SYSLOG_FACILITIES = ["kern", "user", "mail", "daemon", "auth", "syslog", "lpr", "news", "uucp", "cron", "authpriv", "ftp", "ntp", "audit", "alert", "clock", "local0", "local1", "local2", "local3", "local4", "local5", "local6", "local7"];

    private static object LogParameters(string[] severities, string defaultSeverities) => new {
        type = "object",
        properties = new {
            device   = new { type = "string", description = "A device in Pro-test's devices database, by name, hostname or IP address. Leave it out for all devices." },
            severity = new { type = "string", description = $"Severities to include, comma-separated: {String.Join(", ", severities).ToLowerInvariant()}. Defaults to {defaultSeverities}." },
            search   = new { type = "string", description = "Text the entries must contain, ignoring case." },
            before   = new { type = "string", description = "A UTC time, as yyyy-MM-dd HH:mm:ss, to read further back: only entries at or before it are returned." },
            limit    = new { type = "integer", description = $"Number of entries, at most {MAX_TOOL_ROWS}. Defaults to {DEFAULT_LOG_ENTRIES}." }
        }
    };

    //Reads the newest entries through the log's list, the same as its window, and returns them newest first.
    //root is the log's folder, with one folder per device, and fields reads the fields after the time and the severity into the entry.
    //Like the log windows, it names devices only for users who can list the devices. A device it can not find is its log folder.
    private static byte[] ReadLog(HttpListenerContext ctx, Dictionary<string, string> parameters, string root, Func<Dictionary<string, string>, byte[]> list, string[] severities, int fieldCount, Action<string[], Dictionary<string, object>> fields) {
        int limit = Int32.TryParse(parameters.GetValueOrDefault("limit"), out int value) ? value : DEFAULT_LOG_ENTRIES;
        Dictionary<string, string> request = new Dictionary<string, string> {
            ["limit"] = Math.Clamp(limit, 1, RowCap(parameters, MAX_TOOL_ROWS)).ToString(CultureInfo.InvariantCulture)
        };

        //An unknown device would only read as no entries.
        string device = parameters.GetValueOrDefault("device")?.Trim();
        if (!String.IsNullOrEmpty(device)) {
            device = FindDeviceFile(ctx, device) ?? device;
            if (!Protocols.LogFiles.IsValidFile(device) || !System.IO.Directory.Exists(System.IO.Path.Join(root, device))) {
                return JsonSerializer.SerializeToUtf8Bytes(new { error = $"Pro-test has no entries stored for {device}." });
            }
            request["device"] = device;
        }

        string search = parameters.GetValueOrDefault("search");
        if (!String.IsNullOrWhiteSpace(search)) {
            request["q"] = search.Trim();
        }

        string severity = parameters.GetValueOrDefault("severity");
        if (!String.IsNullOrWhiteSpace(severity)) {
            StringBuilder levels = new StringBuilder();
            foreach (string name in severity.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries)) {
                //full names, or the first letters of one: info, warn, err, crit
                int level = name.Length < 3 ? -1 : Array.FindIndex(severities, entry => entry.StartsWith(name, StringComparison.OrdinalIgnoreCase));
                if (level < 0) {
                    return JsonSerializer.SerializeToUtf8Bytes(new { error = $"Unknown severity {name}. Use {String.Join(", ", severities).ToLowerInvariant()}." });
                }
                levels.Append(level);
            }
            request["levels"] = levels.ToString();
        }

        string before = parameters.GetValueOrDefault("before");
        if (!String.IsNullOrWhiteSpace(before)) {
            if (!DateTime.TryParse(before, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out DateTime time)) {
                return JsonSerializer.SerializeToUtf8Bytes(new { error = $"Invalid time {before}. Use yyyy-MM-dd HH:mm:ss, in UTC." });
            }
            request["before"] = time.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture);
        }

        byte[] result = list(request);

        try {
            if (result is null || JsonNode.Parse(result) is not JsonObject json || json["lines"] is not JsonArray lines) return result;

            bool names = Auth.IsAuthorized(ctx, "/db/device/list");
            List<Dictionary<string, object>> entries = new List<Dictionary<string, object>>(lines.Count);

            //the list is oldest first
            for (int i = lines.Count - 1; i >= 0; i--) {
                string[] split = ((string)lines[i])?.Split('\t', fieldCount + 3);
                if (split is null || split.Length < fieldCount + 3 || !Int32.TryParse(split[2], out int level) || level < 0 || level >= severities.Length) continue;

                Dictionary<string, object> entry = new Dictionary<string, object> {
                    ["time"]     = $"{split[1].Replace(' ', 'T')}Z",
                    ["device"]   = names ? DeviceName(split[0]) : split[0],
                    ["severity"] = severities[level]
                };
                fields(split[3..], entry);
                entries.Add(entry);
            }

            return JsonSerializer.SerializeToUtf8Bytes(new { entries, more = json["end"]?.GetValue<bool>() == false });
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException) {
            return result;
        }
    }

    //Leaves out empty fields, and the nil value "-" of syslog.
    private static void AddLogField(Dictionary<string, object> entry, string name, string value) {
        value = UnescapeLogField(value);
        if (!String.IsNullOrWhiteSpace(value) && value != "-") entry[name] = value;
    }

    //Log fields escape backslash, tab, new line and carriage return.
    private static string UnescapeLogField(string value) {
        if (value is null || value.IndexOf('\\') < 0) return value;

        StringBuilder builder = new StringBuilder(value.Length);
        for (int i = 0; i < value.Length; i++) {
            char c = value[i];
            if (c == '\\' && i + 1 < value.Length) {
                c = value[++i] switch { 't' => '\t', 'n' => '\n', 'r' => '\r', char other => other };
            }
            builder.Append(c);
        }
        return builder.ToString();
    }

    //facility \t source \t hostname \t app \t procid \t msgid \t structured-data \t message
    private static void ReadSyslogFields(string[] fields, Dictionary<string, object> entry) {
        entry["facility"] = Int32.TryParse(fields[0], out int facility) && facility >= 0 && facility < SYSLOG_FACILITIES.Length ? SYSLOG_FACILITIES[facility] : fields[0];
        AddLogField(entry, "source",         fields[1]);
        AddLogField(entry, "hostname",       fields[2]);
        AddLogField(entry, "app",            fields[3]);
        AddLogField(entry, "procid",         fields[4]);
        AddLogField(entry, "msgid",          fields[5]);
        AddLogField(entry, "structuredData", fields[6]);
        AddLogField(entry, "message",        fields[7]);
    }

    //version \t source \t pdu \t user \t trap oid \t uptime in hundredths of a second \t origin \t variables as [oid, type, value] arrays
    private static void ReadTrapFields(string[] fields, Dictionary<string, object> entry) {
        AddLogField(entry, "version", fields[0]);
        AddLogField(entry, "source",  fields[1]);
        AddLogField(entry, "pdu",     fields[2]);
        AddLogField(entry, "user",    fields[3]);
        AddLogField(entry, "oid",     fields[4]);
        if (Int64.TryParse(fields[5], out long uptime) && uptime >= 0) {
            entry["uptime"] = TimeSpan.FromMilliseconds(uptime * 10).ToString(@"d\.hh\:mm\:ss", CultureInfo.InvariantCulture);
        }
        AddLogField(entry, "origin",  fields[6]);

        try {
            if (JsonNode.Parse(fields[7]) is JsonArray variables) {
                entry["variables"] = variables.OfType<JsonArray>().Where(variable => variable.Count >= 3)
                    .Select(variable => new { oid = (string)variable[0], type = (string)variable[1], value = (string)variable[2] }).ToArray();
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { }
    }

    //log \t record \t source \t event id \t task \t message
    private static void ReadEventFields(string[] fields, Dictionary<string, object> entry) {
        AddLogField(entry, "log",     fields[0]);
        AddLogField(entry, "record",  fields[1]);
        AddLogField(entry, "source",  fields[2]);
        AddLogField(entry, "eventId", fields[3]);
        AddLogField(entry, "task",    fields[4]);
        AddLogField(entry, "message", fields[5]);
    }
}
