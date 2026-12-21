using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Text.Json;

namespace Protest.Ares;

//Infrastructure: the network zones and the DHCP ranges the Infrastructure window keeps, each a JSON list. An entry's network is an IPv4 range,
//its first and last addresses or an address and its prefix length, read here as the front end's KEEP.ParseRange reads it: Pro-test's windows
//color an address by its zone, and the ping window marks an address in a DHCP range.
internal static partial class Core {
    //Range is null when the network is not a range the windows read.
    private sealed record RangeEntry(string Name, string Network, string Vlan, string Color, (uint First, uint Last)? Range);

    private static byte[] NetworkZones(HttpListenerContext ctx, Dictionary<string, string> parameters) {
        if (!TryReadAddress(parameters, out string text, out uint? address)) return ToolError("Give an IPv4 address, such as 10.0.0.5.");

        RangeEntry[] zones = ReadRanges(Protest.Tools.Zones.ListZonesString());
        if (zones is null) return ToolError("Unable to read the network zones.");

        RangeEntry[] shown = address is uint value ? Containing(zones, value) : zones;

        return JsonSerializer.SerializeToUtf8Bytes(new {
            address = text,
            zones   = shown.Take(RowCap(parameters, MAX_TOOL_ROWS)).Select(zone => new { name = zone.Name, network = zone.Network, range = RangeText(zone.Range), vlan = zone.Vlan, color = zone.Color }),
            total   = shown.Length,
            message = shown.Length > 0 ? null : text is null ? "There are no network zones." : $"No network zone contains {text}."
        }, monitoringJson);
    }

    private static byte[] DhcpRanges(HttpListenerContext ctx, Dictionary<string, string> parameters) {
        if (!TryReadAddress(parameters, out string text, out uint? address)) return ToolError("Give an IPv4 address, such as 10.0.0.5.");

        RangeEntry[] ranges = ReadRanges(Protest.Tools.DhcpRange.ListRangeString());
        if (ranges is null) return ToolError("Unable to read the DHCP ranges.");

        RangeEntry[] shown = address is uint value ? Containing(ranges, value) : ranges;

        return JsonSerializer.SerializeToUtf8Bytes(new {
            address     = text,
            inDhcpRange = text is null ? (bool?)null : shown.Length > 0,
            ranges      = shown.Take(RowCap(parameters, MAX_TOOL_ROWS)).Select(range => new { name = range.Name, network = range.Network, range = RangeText(range.Range) }),
            total       = shown.Length,
            message     = shown.Length > 0 ? null : text is null ? "There are no DHCP ranges." : $"No DHCP range contains {text}."
        }, monitoringJson);
    }

    //Null when the list is not JSON.
    private static RangeEntry[] ReadRanges(string json) {
        try {
            using JsonDocument doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return [];

            return doc.RootElement.EnumerateArray().Where(entry => entry.ValueKind == JsonValueKind.Object).Select(entry => {
                string network = EntryText(entry, "network");
                return new RangeEntry(EntryText(entry, "name"), network, EntryText(entry, "vlan"), EntryText(entry, "color"), ParseRange(network));
            }).ToArray();
        }
        catch (JsonException) {
            return null;
        }
    }

    private static string EntryText(JsonElement entry, string name) {
        if (!entry.TryGetProperty(name, out JsonElement value)) return null;

        return value.ValueKind switch {
            JsonValueKind.String => String.IsNullOrWhiteSpace(value.GetString()) ? null : value.GetString().Trim(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null
        };
    }

    private static RangeEntry[] Containing(RangeEntry[] entries, uint address) =>
        entries.Where(entry => entry.Range is (uint first, uint last) && first <= address && address <= last)
            .OrderBy(entry => entry.Range.Value.Last - entry.Range.Value.First).ToArray();

    //Null when none is given. False when the one given is not an IPv4 address.
    private static bool TryReadAddress(Dictionary<string, string> parameters, out string text, out uint? address) {
        string given = parameters.GetValueOrDefault("address")?.Trim();
        text = String.IsNullOrEmpty(given) ? null : given;
        address = text is null ? null : Ipv4(text);
        return text is null || address is not null;
    }

    //First and last addresses, "10.0.0.100 - 10.0.0.199", or an address and its prefix length, "10.0.0.1/24". Null when it is neither.
    private static (uint First, uint Last)? ParseRange(string network) {
        if (network is null) return null;

        string[] dash = network.Split('-', StringSplitOptions.TrimEntries);
        if (dash.Length == 2) {
            return Ipv4(dash[0]) is uint first && Ipv4(dash[1]) is uint last && first <= last ? (first, last) : null;
        }

        string[] slash = network.Split('/', StringSplitOptions.TrimEntries);
        if (slash.Length == 2 && Ipv4(slash[0]) is uint address && Int32.TryParse(slash[1], NumberStyles.None, CultureInfo.InvariantCulture, out int prefix) && prefix <= 32) {
            uint mask = prefix == 0 ? 0 : UInt32.MaxValue << (32 - prefix);
            return (address & mask, address | ~mask);
        }

        return null;
    }

    //Four decimal octets, as the windows read them.
    private static uint? Ipv4(string text) {
        string[] octets = text.Split('.');
        if (octets.Length != 4) return null;

        uint value = 0;
        foreach (string octet in octets) {
            if (!Byte.TryParse(octet, NumberStyles.None, CultureInfo.InvariantCulture, out byte part)) return null;
            value = value << 8 | part;
        }
        return value;
    }

    private static string RangeText((uint First, uint Last)? range) => range is (uint first, uint last) ? $"{Dotted(first)} - {Dotted(last)}" : null;

    private static string Dotted(uint address) => $"{address >> 24}.{address >> 16 & 255}.{address >> 8 & 255}.{address & 255}";

    private static object AddressParameters(string find) => new {
        type = "object",
        properties = new {
            address = new { type = "string", description = $"An IPv4 address, {find}. Leave it out to list all." }
        }
    };
}
