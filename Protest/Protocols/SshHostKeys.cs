using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text.Json;
using System.Threading;
using Protest.Http;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace Protest.Protocols;

//The host keys of the SSH servers Pro-test logs in to, by host and port, trusted on first use like ssh's known_hosts.
//A server that presents another key is refused during the key exchange, before any password or key is sent: a host that answers
//in a device's place, through a spoofed address or name, would otherwise receive the credential the server logs in with.
//A changed key is trusted again only when a user who can use SSH accepts the exact key the refused connection showed them.
internal static class SshHostKeys {
    //Type is the key's algorithm, such as ssh-ed25519, and Fingerprint its SHA-256 in base64 without padding, as ssh shows it.
    internal sealed record HostKey(string Type, string Fingerprint, long Added, string AddedBy);

    private sealed record Presented(string Type, string Fingerprint);

    private static readonly Lock mutex = new Lock();
    private static readonly JsonSerializerOptions jsonOptions = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true };

    //The key each refused connection presented, by host, until a user accepts it: the one key they can accept is the one they were shown.
    private static readonly Dictionary<string, Presented> presented = new Dictionary<string, Presented>(StringComparer.Ordinal);
    private static Dictionary<string, HostKey> keys; //read from the file on first use

    //A host as ssh's known_hosts names one with its port, and its name in any case.
    private static string Name(string host, int port) => $"[{host.Trim().ToLowerInvariant()}]:{port}";

    private static Dictionary<string, HostKey> Keys() {
        if (keys is not null) return keys;
        if (!File.Exists(Data.FILE_SSH_HOST_KEYS)) return keys = new Dictionary<string, HostKey>(StringComparer.Ordinal);

        byte[] bytes;
        try {
            bytes = File.ReadAllBytes(Data.FILE_SSH_HOST_KEYS);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            //not read, not cached: no host is trusted anew while the trusted keys can not be read
            throw new SshException($"Unable to read the trusted SSH host keys: {ex.Message}", ex);
        }

        try {
            Dictionary<string, HostKey> loaded = JsonSerializer.Deserialize<Dictionary<string, HostKey>>(bytes, jsonOptions) ?? [];
            return keys = loaded.Where(entry => !String.IsNullOrEmpty(entry.Value?.Type) && !String.IsNullOrEmpty(entry.Value.Fingerprint))
                .ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.Ordinal);
        }
        catch (JsonException ex) {
            //a file that does not parse is kept aside for its owner to look at, not written over, and each host is trusted anew on its next connection
            Logger.Error(ex);
            try {
                File.Move(Data.FILE_SSH_HOST_KEYS, $"{Data.FILE_SSH_HOST_KEYS}.{DateTime.UtcNow:yyyyMMddHHmmss}.invalid", true);
            }
            catch (Exception moveException) when (moveException is IOException or UnauthorizedAccessException) {
                throw new SshException($"Unable to read the trusted SSH host keys: {ex.Message}", ex);
            }
            return keys = new Dictionary<string, HostKey>(StringComparer.Ordinal);
        }
    }

    //A key that could not be saved is trusted until the server restarts all the same.
    private static void Save() {
        try {
            Directory.CreateDirectory(Path.GetDirectoryName(Data.FILE_SSH_HOST_KEYS));
            string temporary = $"{Data.FILE_SSH_HOST_KEYS}.tmp";
            File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(keys, jsonOptions));
            File.Move(temporary, Data.FILE_SSH_HOST_KEYS, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            Logger.Error(ex);
        }
    }

    //Forgets the keys read from the file, so the next check reads it again.
    internal static void Unload() {
        lock (mutex) {
            keys = null;
            presented.Clear();
        }
    }

    //The key trusted for a host, or null when it has none yet.
    internal static HostKey Trusted(string host, int port) {
        lock (mutex) {
            return Keys().GetValueOrDefault(Name(host, port));
        }
    }

    //Whether a server's key is the one trusted for its host. The first key a host presents is trusted from then on, and any other,
    //of another type too, is a change: a server that offers several types presents the same one each time.
    //Returns the change, or null when the key can be trusted.
    internal static HostKeyChangedException Check(string host, int port, string type, string fingerprint, string origin) {
        string name = Name(host, port);
        lock (mutex) {
            Dictionary<string, HostKey> trusted = Keys();
            if (trusted.TryGetValue(name, out HostKey known)) {
                if (String.Equals(known.Type, type, StringComparison.Ordinal) && String.Equals(known.Fingerprint, fingerprint, StringComparison.Ordinal)) return null;

                presented[name] = new Presented(type, fingerprint);
                return new HostKeyChangedException(host, port, known, type, fingerprint);
            }

            trusted[name] = new HostKey(type, fingerprint, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), origin);
            Save();
        }

        Logger.Action(origin, "Remote-access", $"Trust the SSH host key of {host}:{port} on first use: {type} SHA256:{fingerprint}");
        return null;
    }

    //Connects an SSH or SFTP client to a host whose key it checks first. A changed key ends the key exchange, before the client logs in.
    internal static void Connect(BaseClient client, string host, int port, string origin) {
        HostKeyChangedException changed = null;
        Exception failed = null;

        client.HostKeyReceived += (_, e) => {
            e.CanTrust = false; //until the check says otherwise, also if it fails
            try {
                changed = Check(host, port, e.HostKeyName, e.FingerPrintSHA256, origin);
                e.CanTrust = changed is null;
            }
            catch (Exception ex) {
                failed = ex;
            }
        };

        try {
            client.Connect();
        }
        catch (Exception) when (changed is not null || failed is not null) {
            throw changed ?? new SshException($"Unable to check the SSH host key of {host}:{port}: {failed.Message}", failed);
        }

        //the client refuses an untrusted key, and this would be a client that did not
        if (changed is not null || failed is not null) {
            try { client.Disconnect(); } catch { }
            throw changed ?? new SshException($"Unable to check the SSH host key of {host}:{port}: {failed.Message}", failed);
        }
    }

    //Trusts the key a refused connection to the host presented, which a user who can use SSH accepted. Only that key: one that no connection
    //presented, or that another connection replaced since, is not accepted. Returns why it was not accepted, or null.
    internal static string Accept(string host, int port, string type, string fingerprint, string origin) {
        string name = Name(host, port);
        HostKey previous;

        lock (mutex) {
            if (!presented.TryGetValue(name, out Presented key) || key.Type != type || key.Fingerprint != fingerprint) {
                return $"No connection to {host}:{port} presented this key. Connect again, then accept the key it presents.";
            }

            Dictionary<string, HostKey> trusted = Keys();
            trusted.TryGetValue(name, out previous);
            trusted[name] = new HostKey(type, fingerprint, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), origin);
            presented.Remove(name);
            Save();
        }

        Logger.Action(origin, "Remote-access", $"Accept the changed SSH host key of {host}:{port}: {type} SHA256:{fingerprint}, in place of {previous?.Type} SHA256:{previous?.Fingerprint}");
        return null;
    }

    public static byte[] AcceptHandler(HttpListenerContext ctx, string origin) {
        Dictionary<string, string> parameters = Listener.ParseQuery(ctx);
        if (parameters is null
            || !parameters.TryGetValue("host", out string host) || String.IsNullOrWhiteSpace(host) || host.Length > 255
            || !parameters.TryGetValue("port", out string portValue) || !Int32.TryParse(portValue, out int port) || port is < 1 or > 65535
            || !parameters.TryGetValue("type", out string type) || String.IsNullOrEmpty(type)
            || !parameters.TryGetValue("fingerprint", out string fingerprint) || String.IsNullOrEmpty(fingerprint)) {
            return Data.CODE_INVALID_ARGUMENT.Array;
        }

        try {
            string error = Accept(host, port, type, fingerprint, origin);
            return error is null ? Data.CODE_OK.Array : JsonSerializer.SerializeToUtf8Bytes(new { error });
        }
        catch (SshException ex) {
            return JsonSerializer.SerializeToUtf8Bytes(new { error = ex.Message });
        }
    }
}

//A server that presents another key than the one trusted for its host. It reads as a connection failure, like the others.
internal sealed class HostKeyChangedException(string host, int port, SshHostKeys.HostKey trusted, string type, string fingerprint) : SshException(
    $"The SSH host key of {host}:{port} changed: Pro-test trusts {trusted.Type} SHA256:{trusted.Fingerprint}, and the server presented {type} SHA256:{fingerprint}. " +
    "The host may have been reinstalled or given a new key, or another host may be answering in its place, so Pro-test did not log in. " +
    "If the change is expected, a user who can use SSH can accept the new key in the SSH or SFTP window.") {

    public string Host => host;
    public int Port => port;
    public string Type => type;
    public string Fingerprint => fingerprint;
    public SshHostKeys.HostKey Trusted => trusted;

    //What the SSH and SFTP windows read: the error, and the key to accept.
    public byte[] ToJson() => JsonSerializer.SerializeToUtf8Bytes(new {
        error   = Message,
        hostKey = new { host, port, type, fingerprint, trustedType = trusted.Type, trustedFingerprint = trusted.Fingerprint }
    });
}
