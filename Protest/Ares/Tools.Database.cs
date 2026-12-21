using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Text.Json;
using Protest.Http;

namespace Protest.Ares;

//Ares searches the devices and users like the find box of their windows: an entry matches when each word is in one of its attributes.
//Like their lists, it never reads a password: those attributes are neither searched nor returned, so they never reach the provider.
//The vault credentials an entry names are returned by name, never with their usernames or passwords.
internal static partial class Core {
    private const int DEFAULT_DATABASE_ENTRIES = 20;

    private const string INTERFACES_ATTRIBUTE = ".interfaces";

    //What a device is, which its commands depend on: a search returns these, when set, whichever attributes the model names.
    //Not a field: the tools, in another file, are made of it, and may be first.
    private static string[] MANUFACTURER_ATTRIBUTES => ["manufacturer", "model", "operating system"];

    //always are the attributes that come with the named ones.
    private static object DatabaseParameters(string kind, string attributes, string defaults = "all", string[] always = null) => new {
        type = "object",
        properties = new {
            keyword    = new { type = "string", description = $"Words to find, separated by spaces, ignoring case. Leave it out to list the {kind}s." },
            type       = new { type = "string", description = $"The {kind} type, as a whole value, ignoring case." },
            attributes = new { type = "string", description = $"Attribute names to return, comma-separated, such as {attributes}. Defaults to {defaults}.{(always is null ? String.Empty : $" With any of them come {String.Join(", ", always)}, when set.")}" },
            limit      = new { type = "integer", description = $"Number of entries, at most {MAX_TOOL_ROWS}. Defaults to {DEFAULT_DATABASE_ENTRIES}: set it only when the user asks for more." }
        }
    };

    private static bool IsPasswordAttribute(string name) => name.Contains("password", StringComparison.OrdinalIgnoreCase);

    //Attributes that name vault credentials by their ids, like "credentials" or "ssh credentials", as the vault's window tells them.
    private static bool IsCredentialAttribute(string name) =>
        name.Contains("credentials", StringComparison.OrdinalIgnoreCase) || String.Equals(name, "ssh key", StringComparison.OrdinalIgnoreCase);

    private const string SAVED_CREDENTIALS = "Attributes such as credentials or ssh credentials name the device's vault credentials: given the device, the remote access tools log in with them on the server, and their usernames and passwords are never shown.";

    //A device by its file, or with access to the devices, by its name, hostname or address, like the windows that list them.
    private static string FindDeviceFile(HttpListenerContext ctx, string device) {
        if (DatabaseInstances.devices?.dictionary.ContainsKey(device) == true) return device;
        if (!Auth.IsAuthorized(ctx, "/db/device/list")) return null;
        return Protocols.SenderIndex.ResolveHost(device) ?? FindDeviceByName(device);
    }

    private static string FindDeviceByName(string name) {
        if (DatabaseInstances.devices is null) return null;

        foreach (KeyValuePair<string, Database.Entry> pair in DatabaseInstances.devices.dictionary) {
            if (pair.Value.attributes.TryGetValue("name", out Database.Attribute attribute) && String.Equals(attribute?.value?.Trim(), name, StringComparison.OrdinalIgnoreCase)) {
                return pair.Key;
            }
        }
        return null;
    }

    //Whether a host is an address the devices database has for a device: one of the values of a device's ip or hostname, as written there.
    //It is compared as text and as a whole, never resolved: a name that only starts like a device's, such as dc01.example.net for dc01, is not one.
    private static bool IsDeviceAddress(string host) {
        host = host?.Trim();
        if (String.IsNullOrEmpty(host) || DatabaseInstances.devices is null) return false;

        foreach (Database.Entry entry in DatabaseInstances.devices.dictionary.Values) {
            foreach (string name in new[] { "ip", "hostname" }) {
                if (entry.attributes.TryGetValue(name, out Database.Attribute attribute) && attribute?.value is string values
                    && values.Split(';', StringSplitOptions.TrimEntries).Any(value => String.Equals(value, host, StringComparison.OrdinalIgnoreCase))) {
                    return true;
                }
            }
        }
        return false;
    }

    private static (string file, Database.Entry entry) RequireDevice(HttpListenerContext ctx, string device) {
        string file = FindDeviceFile(ctx, device);
        Database.Entry entry = file is null ? null : DatabaseInstances.devices?.GetEntry(file);
        return entry is null ? throw new InvalidOperationException($"No device in the devices database matches {device}.") : (file, entry);
    }

    private static string DeviceName(string file) {
        if (DatabaseInstances.devices?.dictionary.TryGetValue(file, out Database.Entry entry) == true) {
            foreach (string attribute in new[] { "name", "hostname", "ip" }) {
                if (entry.attributes.TryGetValue(attribute, out Database.Attribute value) && !String.IsNullOrWhiteSpace(value?.value)) return value.value;
            }
        }
        return file;
    }

    //Whether a domain user is locked out, from its lockoutTime attribute alone, which the user's window shows too. It only reads:
    //unlocking is the user's, in that window.
    private static byte[] UserLockout(HttpListenerContext ctx, Dictionary<string, string> parameters) {
        if (!OperatingSystem.IsWindows()) return ToolError("Active Directory is read on Windows servers only.");

        string user = parameters.GetValueOrDefault("user")?.Trim();
        if (String.IsNullOrEmpty(user)) return ToolError("Give the user.");

        string file = FindUserFile(ctx, user);
        if (file is null || !DatabaseInstances.users.dictionary.TryGetValue(file, out Database.Entry entry)) return ToolError($"No user in the users database matches {user}.");

        string username = entry.attributes.GetValueOrDefault("username")?.value?.Trim();
        if (String.IsNullOrEmpty(username)) return ToolError($"{user} has no username in the users database, which the domain account is found by.");

        return JsonSerializer.SerializeToUtf8Bytes(LockoutSummary(username, Protocols.Ldap.LockoutTime(username)));
    }

    //Active Directory keeps lockoutTime set until the account is unlocked or its user logs on: past the domain's lockout duration a set
    //time no longer locks the account, which the attribute alone does not tell.
    internal static object LockoutSummary(string username, long? lockoutTime) => lockoutTime switch {
        null   => new { user = username, domainUser = false, message = $"The domain has no account for {username}, or it can not be reached." },
        0      => new { user = username, domainUser = true, lockedOut = false, message = "Not locked out." },
        long time => (object)new {
            user        = username,
            domainUser  = true,
            lockedOut   = true,
            lockedOutAt = LocalTime(DateTimeOffset.FromFileTime(time)),
            message     = "Locked out at this time. It stays locked for the domain's lockout duration from then, or until it is unlocked, which the user can do in the user's window."
        }
    };

    //A device's uplinks keep each switch by its file id, which tells a model nothing: they read as its name, its address and the port.
    private static string ShownUplinks(string value) {
        static string Switch(string file) {
            string name = DeviceName(file);
            string ip = DatabaseInstances.devices?.dictionary.GetValueOrDefault(file)?.attributes.GetValueOrDefault("ip")?.value?.Trim();
            return String.IsNullOrEmpty(ip) || ip == name ? name : $"{name} ({ip})";
        }

        try {
            using JsonDocument document = JsonDocument.Parse(value);
            (string file, string port)[] uplinks = document.RootElement.EnumerateArray()
                .Select(uplink => (uplink.GetProperty("device").GetString(), uplink.GetProperty("port").GetString())).ToArray();

            return uplinks.Length == 0 || uplinks.Any(uplink => String.IsNullOrEmpty(uplink.file))
                ? value
                : String.Join("; ", uplinks.Select(uplink => $"{Switch(uplink.file)}, port {uplink.port}"));
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException) {
            return value;
        }
    }

    //An attribute's value as the model reads it: vault credentials by name, which a remote tool takes, for a user who can read the vault,
    //like the windows' credential pickers, and uplinks by the switch they name. The vault is read once, when a credential is shown.
    private static Func<string, string, string> ShownValue(HttpListenerContext ctx) {
        bool vault = Vault.CanRead(ctx);
        bool devices = Auth.IsAuthorized(ctx, "/db/device/list");
        Dictionary<Guid, string> names = null;
        string Name(string guid) {
            names ??= Vault.Load().Select(entry => (entry.guid, entry.name)).Concat(VaultSshKeys.Load().Select(entry => (entry.guid, entry.name)))
                .Where(entry => !String.IsNullOrEmpty(entry.name)).DistinctBy(entry => entry.guid).ToDictionary(entry => entry.guid, entry => entry.name);
            return Guid.TryParse(guid, out Guid id) && names.TryGetValue(id, out string name) ? name : guid;
        }

        return (name, value) => vault && IsCredentialAttribute(name)
            ? String.Join("; ", value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(Name)) : devices && String.Equals(name, "uplink", StringComparison.OrdinalIgnoreCase)
            ? ShownUplinks(value) : value;
    }

    private static byte[] SearchDatabase(HttpListenerContext ctx, Database database, Dictionary<string, string> parameters, string[] always = null) {
        if (database is null) {
            return JsonSerializer.SerializeToUtf8Bytes(new { error = "The database is not loaded." });
        }

        Func<string, string, string> Value = ShownValue(ctx);

        string[] keywords = (parameters.GetValueOrDefault("keyword") ?? String.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        string type = parameters.GetValueOrDefault("type")?.Trim();
        string[] selected = (parameters.GetValueOrDefault("attributes") ?? String.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        int limit = Math.Clamp(Int32.TryParse(parameters.GetValueOrDefault("limit"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) ? value : DEFAULT_DATABASE_ENTRIES, 1, RowCap(parameters, MAX_TOOL_ROWS));

        bool Matches(Database.Entry entry) {
            if (!String.IsNullOrEmpty(type) && !String.Equals(entry.attributes.GetValueOrDefault("type")?.value?.Trim(), type, StringComparison.OrdinalIgnoreCase)) return false;

            return keywords.All(keyword => String.Equals(keyword, entry.filename, StringComparison.OrdinalIgnoreCase) || entry.attributes.Any(pair =>
                !IsPasswordAttribute(pair.Key) && pair.Value?.value?.Contains(keyword, StringComparison.OrdinalIgnoreCase) == true));
        }

        bool Returned(string name) => selected.Length > 0
            ? selected.Contains(name, StringComparer.OrdinalIgnoreCase) || always?.Contains(name, StringComparer.OrdinalIgnoreCase) == true
            : !String.Equals(name, INTERFACES_ATTRIBUTE, StringComparison.OrdinalIgnoreCase);

        //The lists name the attributes in lower case.
        Dictionary<string, string> Attributes(Database.Entry entry) {
            Dictionary<string, string> attributes = new Dictionary<string, string>();
            foreach (KeyValuePair<string, Database.Attribute> pair in entry.attributes.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)) {
                if (IsPasswordAttribute(pair.Key) || String.IsNullOrEmpty(pair.Value?.value)) continue;
                if (!Returned(pair.Key)) continue;
                attributes.TryAdd(pair.Key.ToLowerInvariant(), Value(pair.Key, pair.Value.value));
            }
            return attributes;
        }

        //an entry asked for by its file id goes first: others can name it in an attribute, such as the devices on a switch
        Database.Entry[] matches = database.dictionary.Values.Where(Matches)
            .OrderByDescending(entry => keywords.Contains(entry.filename, StringComparer.OrdinalIgnoreCase))
            .ThenBy(entry => entry.filename, StringComparer.Ordinal).ToArray();

        return JsonSerializer.SerializeToUtf8Bytes(new {
            entries = matches.Take(limit).Select(entry => new { file = entry.filename, attributes = Attributes(entry) }),
            total   = matches.Length
        });
    }
}
