using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Protest.Http;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace Protest.Protocols;

internal static partial class Ssh {

    private const int DEFAULT_PORT = 22;

    //"host", "host:port", "[ipv6]" or "[ipv6]:port", a bare ipv6 address has no port
    internal static (string host, int port) ParseTarget(string target, int defaultPort = DEFAULT_PORT) {
        target = target?.Trim() ?? String.Empty;

        if (target.StartsWith('[')) {
            int end = target.IndexOf(']');
            if (end > 0) {
                string rest = target[(end + 1)..];
                return (target[1..end], rest.StartsWith(':') ? ParsePort(rest[1..], defaultPort) : defaultPort);
            }
        }

        int colon = target.IndexOf(':');
        if (colon > 0 && colon == target.LastIndexOf(':')) {
            return (target[..colon], ParsePort(target[(colon + 1)..], defaultPort));
        }

        return (target, defaultPort);
    }

    private static int ParsePort(string value, int defaultPort) =>
        int.TryParse(value, out int port) && port is > 0 and <= 65535 ? port : defaultPort;

    //A device's address, with the port its protocol override names: "ssh:2222" in .overwriteprotocol, for example.
    internal static (string host, int port) DeviceTarget(ConcurrentDictionary<string, Database.Attribute> attributes, string protocol = "ssh", int defaultPort = DEFAULT_PORT) {
        if (!attributes.TryGetValue("ip", out Database.Attribute address)) {
            attributes.TryGetValue("hostname", out address);
        }

        (string host, int port) = ParseTarget(address?.value?.Split(';', 2)[0], defaultPort);

        //match the device view: the public override takes precedence over the legacy one
        string protocolPort = null;
        foreach (string name in new string[] { ".overwriteprotocol", "overwriteprotocol" }) {
            if (!attributes.TryGetValue(name, out Database.Attribute attribute) || String.IsNullOrEmpty(attribute.value)) continue;

            foreach (string item in attribute.value.Split(';', StringSplitOptions.TrimEntries)) {
                string[] parts = item.Split(':');
                if (parts.Length == 2 && parts[0] == protocol) protocolPort = parts[1];
            }
        }

        return (host, String.IsNullOrEmpty(protocolPort) ? port : ParsePort(protocolPort, defaultPort));
    }

    //A device's saved login: the one of the protocol when it has one, "ssh username" for example, else the general one.
    internal static (string username, string password) DeviceLogin(ConcurrentDictionary<string, Database.Attribute> attributes, string protocol = "ssh") {
        string Read(string name) =>
            attributes.TryGetValue($"{protocol} {name}", out Database.Attribute specific) ? specific.value
            : attributes.TryGetValue(name, out Database.Attribute general) ? general.value
            : String.Empty;

        return (Read("username"), Read("password"));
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

        string origin = Auth.GetPrincipal(ctx);
        if (origin is null) {
            ws.Abort();
            return;
        }

        string username = String.Empty;
        string host = "0.0.0.0";
        int port = 22;
        SessionRecording recording = null;
        bool connecting = false, established = false;
        string failure = null; //why it did not connect, for the log

        try {
            byte[] connectionBuffer = new byte[2048];
            WebSocketReceiveResult targetResult = await ws.ReceiveAsync(new ArraySegment<byte>(connectionBuffer), CancellationToken.None);
            string connectionString = Encoding.UTF8.GetString(connectionBuffer, 0, targetResult.Count);

            string[] lines = connectionString.Split('\n');
            string target = String.Empty;
            string file = null;
            string credentialGuid = null;
            username = String.Empty;
            string password = String.Empty;
            //a window taking over a session A.R.E.S. opened for this user
            if (lines.FirstOrDefault(line => line.StartsWith("attach=")) is string attach) {
                await Tools.RemoteSession.TakeOverAsync(ctx, ws, attach[7..], origin, "ssh", "/ws/ssh");
                return;
            }

            for (int i = 0; i < lines.Length; i++) {
                if (lines[i].StartsWith("target="))     target         = lines[i][7..];
                if (lines[i].StartsWith("file="))       file           = lines[i][5..];
                if (lines[i].StartsWith("un="))         username       = lines[i][3..];
                if (lines[i].StartsWith("pw="))         password       = lines[i][3..];
                if (lines[i].StartsWith("credential=")) credentialGuid = lines[i][11..];
            }

            (host, port) = ParseTarget(target);

            AuthenticationMethod[] authMethods;
            bool permissionDenied;
            try {
                authMethods = CredentialResolver.Resolve(ctx, credentialGuid, ref username, ref password, out permissionDenied);
            }
            catch (SshException ex) { //invalid private key or wrong passphrase
                failure = $"unable to load the SSH key: {ex.Message}";
                await WebSocketHelper.WsWriteText(ws, $"{{\"error\":\"Unable to load the SSH key: {Data.EscapeJsonText(ex.Message)}\"}}");
                await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, String.Empty, CancellationToken.None);
                return;
            }

            if (permissionDenied) {
                failure = "access denied for this credential";
                await WebSocketHelper.WsWriteText(ws, "{\"error\":\"Access denied for this credential\"}"u8.ToArray());
                await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, String.Empty, CancellationToken.None);
                return;
            }

            if (authMethods is null && !String.IsNullOrEmpty(file)) {
                if (!Vault.CanRead(ctx)) {
                    failure = "access denied for this credential";
                    await WebSocketHelper.WsWriteText(ws, "{\"error\":\"Access denied for this credential\"}"u8.ToArray());
                    await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, String.Empty, CancellationToken.None);
                    return;
                }

                Database.Entry entry = DatabaseInstances.devices.GetEntry(file);
                if (entry is null) {
                    failure = "device not found";
                    await WebSocketHelper.WsWriteText(ws, "{\"error\":\"Device not found\"}"u8.ToArray());
                    await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, String.Empty, CancellationToken.None);
                    return;
                }

                ConcurrentDictionary<string, Database.Attribute> attributes = entry.attributes;
                (string deviceHost, int devicePort) = DeviceTarget(attributes);
                if (deviceHost.Length == 0 || !String.Equals(host, deviceHost, StringComparison.OrdinalIgnoreCase) || port != devicePort) {
                    failure = "the target does not match the saved device";
                    await WebSocketHelper.WsWriteText(ws, "{\"error\":\"SSH target does not match the saved device\"}"u8.ToArray());
                    await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, String.Empty, CancellationToken.None);
                    return;
                }

                (host, port) = (deviceHost, devicePort);
                (username, password) = DeviceLogin(attributes);
            }

            if (authMethods is null && (String.IsNullOrEmpty(username) || String.IsNullOrEmpty(password))) {
                failure = "invalid username or password";
                await WebSocketHelper.WsWriteText(ws, "{\"error\":\"Invalid username or password\"}"u8.ToArray());
                await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, String.Empty, CancellationToken.None);
                return;
            }

            authMethods ??= CredentialResolver.FromPassword(username, password);

            using SshClient ssh = new SshClient(new ConnectionInfo(host, port, username, authMethods));
            connecting = true;
            SshHostKeys.Connect(ssh, host, port, origin);

            Logger.Action(origin, "Remote-access", $"Establish SSH connection to {username}@{host}:{port}");
            established = true;

            recording = SessionRecording.Start("ssh", host, port, file, origin);
            await WebSocketHelper.WsWriteText(ws, $"{{\"connected\":true,\"sessionRecording\":{(recording is not null ? "true" : "false")}}}");

            ShellStream shellStream = ssh.CreateShellStream("xterm", 80, 24, 800, 600, 1024);

            _ = Task.Run(()=> HandleDownstream(ctx, ws, ssh, shellStream, recording));

            byte[] buff = new byte[2048];
            while (ws.State == WebSocketState.Open && ssh.IsConnected) {
                WebSocketReceiveResult receiveResult = await ws.ReceiveAsync(buff, CancellationToken.None);

                if (receiveResult.MessageType == WebSocketMessageType.Close) {
                    await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, String.Empty, CancellationToken.None);
                    ssh.Disconnect();
                    break;
                }

                if (!Auth.IsAuthenticatedAndAuthorized(ctx, "/ws/ssh")) {
                    ctx.Response.Close();
                    ssh.Disconnect();
                    return;
                }

                if (TryResizeShell(buff, receiveResult.Count, shellStream)) continue;

                recording?.MarkInteracted();
                shellStream.Write(Encoding.UTF8.GetString(buff, 0, receiveResult.Count));
            }
        }
        catch (HostKeyChangedException ex) { //the window offers to accept the new key
            failure = $"the host key changed, from {ex.Trusted.Type} SHA256:{ex.Trusted.Fingerprint} to {ex.Type} SHA256:{ex.Fingerprint}";
            await WebSocketHelper.WsWriteText(ws, ex.ToJson());
            await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, String.Empty, CancellationToken.None);
            return;
        }
        catch (SshAuthenticationException ex) {
            failure = ex.Message;
            await WebSocketHelper.WsWriteText(ws, $"{{\"error\":\"{Data.EscapeJsonText(ex.Message)}\"}}");
            await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, String.Empty, CancellationToken.None);
            return;
        }
        catch (SocketException ex) {
            failure = ex.Message;
            await WebSocketHelper.WsWriteText(ws, $"{{\"error\":\"{Data.EscapeJsonText(ex.Message)}\"}}");
            await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, String.Empty, CancellationToken.None);
            return;
        }
        catch (Exception ex) {
            if (connecting) failure = ex.Message;
            Logger.Error(ex);
        }
        finally {
            //a window that takes over an A.R.E.S. session connects nothing, the session logs itself
            if (established) {
                Logger.Action(origin, "Remote-access", $"Close SSH connection to {username}@{host}:{port}");
            }
            else if (failure is not null) {
                Logger.Action(origin, "Remote-access", $"SSH connection to {(String.IsNullOrEmpty(username) ? "" : $"{username}@")}{host}:{port} failed: {failure}");
            }

            recording?.Stop();

            if (ws.State == WebSocketState.Open) {
                try {
                    await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, String.Empty, CancellationToken.None);
                }
                catch (Exception ex) {
                    Logger.Debug(ex);
                }
            }
        }
    }

    private static bool TryResizeShell(byte[] buffer, int count, ShellStream shellStream) {
        if (count >= 100 || count == 0 || buffer[0] != '{') return false;

        try {
            using JsonDocument document = JsonDocument.Parse(Encoding.UTF8.GetString(buffer, 0, count));
            JsonElement root = document.RootElement;

            if (!root.TryGetProperty("cols", out JsonElement cols) || !root.TryGetProperty("rows", out JsonElement rows)) {
                return false;
            }

            uint columns = (uint)Math.Max(1, cols.GetInt32());
            uint lines   = (uint)Math.Max(1, rows.GetInt32());
            shellStream.ChangeWindowSize(columns, lines, 0, 0);
            return true;
        }
        catch {
            return false;
        }
    }

    private static async Task HandleDownstream(HttpListenerContext ctx, WebSocket ws, SshClient ssh, ShellStream shellStream, SessionRecording recording) {
        byte[] data = new byte[2048];

        while (ws.State == WebSocketState.Open && ssh.IsConnected) {
            if (!Auth.IsAuthenticatedAndAuthorized(ctx, "/ws/ssh")) { //check session
                ctx.Response.Close();
                shellStream.Close();
                return;
            }

            try {
                int count = await shellStream.ReadAsync(data);

                if (count == 0) { //remote host closed the connection
                    if (ws.State == WebSocketState.Open) {
                        try {
                            await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, String.Empty, CancellationToken.None);
                        }
                        catch (Exception ex) {
                            Logger.Debug(ex);
                        }
                    }
                    return;
                }

                if (count == 1 && data[0] == 0) continue; //keep alive

                for (int i = 0; i < count; i++) {
                    if (data[i] > 127) data[i] = 46; //.
                }

                recording?.WriteVideo(data, count);
                await ws.SendAsync(new ArraySegment<byte>(data, 0, count), WebSocketMessageType.Text, true, CancellationToken.None);
            }
            catch (IOException) {
                return;
            }
            catch {
                return;
            }
        }
    }
}
