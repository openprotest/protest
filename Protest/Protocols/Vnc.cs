using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Org.BouncyCastle.Crypto.Engines;
using Org.BouncyCastle.Crypto.Parameters;
using Protest.Http;

namespace Protest.Protocols;

internal static partial class Vnc {

    private const int DEFAULT_PORT = 5900;
    private const int HANDSHAKE_TIMEOUT = 20_000;
    private const int MAX_CLIENT_MESSAGE_LENGTH = 4 * 1024 * 1024; //a pasted clipboard, or a screenshot for A.R.E.S.

    private const byte SECURITY_NONE = 1;
    private const byte SECURITY_VNC_AUTH = 2;

    private static readonly byte[] RFB_VERSION_38 = "RFB 003.008\n"u8.ToArray();

    //A device's saved VNC password, from the attribute that holds it, read on the server as the device's page would read it.
    //Only for the device's own address and VNC ports, so the password does not go to another host. Null when there is none.
    internal static string DevicePassword(string file, string attribute, string host, int port) {
        if (attribute is not ("vnc password" or "uvnc password") || String.IsNullOrEmpty(file)) return null;

        Database.Entry entry = DatabaseInstances.devices?.GetEntry(file);
        if (entry is null) return null;

        (string deviceHost, int vncPort) = Ssh.DeviceTarget(entry.attributes, "vnc", DEFAULT_PORT);
        (_, int uvncPort) = Ssh.DeviceTarget(entry.attributes, "uvnc", DEFAULT_PORT);
        if (String.IsNullOrEmpty(deviceHost) || !String.Equals(host, deviceHost, StringComparison.OrdinalIgnoreCase) || (port != vncPort && port != uvncPort)) return null;

        string password = entry.attributes.TryGetValue(attribute, out Database.Attribute value) ? value?.value : null;
        return String.IsNullOrEmpty(password) ? null : password;
    }

    public static async Task WebSocketHandler(HttpListenerContext ctx) {
        if (!Auth.IsAuthenticatedAndAuthorized(ctx, ctx.Request.Url.AbsolutePath)) {
            ctx.Response.Close();
            return;
        }

        string target = ctx.Request.QueryString["target"];
        string console = ctx.Request.QueryString["console"]; //a VM's console, which a hypervisor's API opens
        VmConsole.Platform platform = VmConsole.FindPlatform(console);
        bool isConsole = platform is not null;

        if (string.IsNullOrEmpty(target) || (console is not null && !isConsole)) {
            ctx.Response.StatusCode = 400;
            ctx.Response.Close();
            return;
        }

        (string host, int port) = Ssh.ParseTarget(target, platform?.Port ?? DEFAULT_PORT);

        string vm = ctx.Request.QueryString["vm"];
        string deviceFile = ctx.Request.QueryString["file"];
        string credentialGuid = ctx.Request.QueryString["credential"];
        string passwordAttribute = isConsole ? null : ctx.Request.QueryString["passwordattribute"];

        //how the logs and A.R.E.S. name it
        string endpoint = isConsole ? $"{host}:{port}, VM {vm}" : $"{host}:{port}";
        string connection = $"{(isConsole ? $"{platform.Name} console" : "VNC")} connection to {endpoint}";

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

        string principal = Auth.GetPrincipal(ctx);
        if (principal is null) {
            ws.Abort();
            return;
        }

        string origin = RemoteDesktop.Origin(principal, ctx.Request.QueryString["ares"]);

        //with a vault credential, or the device's saved password, the proxy authenticates on the client's behalf and the password never reaches the browser.
        //A credential's username is a Mac account's, for Apple's authentication, or the hypervisor's for a console.
        bool vaultAuth = !String.IsNullOrEmpty(credentialGuid) || !String.IsNullOrEmpty(passwordAttribute);
        bool serverSideAuth = vaultAuth || isConsole; //a console's VNC password is the gateway's, from the API
        string username = null, password = null;

        if (vaultAuth && !Vault.CanRead(ctx)) {
            Logger.Action(origin, "Remote-access", $"{connection} failed: access denied for this credential");
            await RejectClient(ws, "Access denied for this credential");
            return;
        }

        if (!String.IsNullOrEmpty(credentialGuid)) {
            if (!Guid.TryParse(credentialGuid, out Guid guid) || !Vault.FromGuid(guid, out Vault.CredentialEntry credential)) {
                Logger.Action(origin, "Remote-access", $"{connection} failed: credentials don't exist");
                await RejectClient(ws, "Credentials don't exist");
                return;
            }

            username = credential.username;
            password = credential.password ?? String.Empty;
        }
        else if (vaultAuth) {
            password = DevicePassword(deviceFile, passwordAttribute, host, port);
            if (password is null) {
                Logger.Action(origin, "Remote-access", $"{connection} failed: the device has no saved VNC password for this address");
                await RejectClient(ws, "The device has no saved VNC password for this address");
                return;
            }
        }

        TcpClient tcp = null;
        VmConsole.Session api = null;
        Stream stream = null;
        SessionRecording recording = null;
        DesktopSession desktop = null;
        bool established = false;

        try {
            if (isConsole) {
                using CancellationTokenSource consoleCts = new CancellationTokenSource(HANDSHAKE_TIMEOUT);
                try {
                    //the window sends the account it was given, first
                    if (String.IsNullOrEmpty(credentialGuid)) (username, password) = await ReceiveLogin(ws, consoleCts.Token);

                    api = await VmConsole.Login(platform, host, port, username, password, ctx.Request.QueryString["thumbprint"], consoleCts.Token);
                    (stream, password) = await api.OpenConsole(vm, consoleCts.Token);
                    username = null; //the console's VNC authentication has a password only
                }
                catch (VmConsole.ConsoleException ex) {
                    Logger.Action(origin, "Remote-access", $"{connection} failed: {ex.Message}");
                    await RejectClient(ws, ex.Message);
                    return;
                }
            }
            else {
                tcp = new TcpClient();
                await tcp.ConnectAsync(host, port);
                stream = tcp.GetStream();
            }

            byte[] clientLeftover = null;

            if (serverSideAuth) {
                using CancellationTokenSource handshakeCts = new CancellationTokenSource(HANDSHAKE_TIMEOUT);

                string error;
                try {
                    error = await AuthenticateUpstream(stream, username, password ?? String.Empty, handshakeCts.Token);
                }
                catch (OperationCanceledException) {
                    error = "The server did not respond in time";
                }
                catch (EndOfStreamException) {
                    error = "The server closed the connection";
                }
                catch (Exception ex) when (ex is IOException or WebSocketException) {
                    error = "The connection to the server was lost";
                }

                if (error is not null) {
                    Logger.Action(origin, "Remote-access", $"{connection} failed: {error}");
                    await RejectClient(ws, error);
                    return;
                }

                //the client sees a server with no authentication
                clientLeftover = await HandshakeClient(ws, handshakeCts.Token);
                if (clientLeftover is null) return;
            }

            string with = !String.IsNullOrEmpty(credentialGuid) ? " with vault credentials" : vaultAuth ? " with the device's saved password" : "";
            Logger.Action(origin, "Remote-access", $"Establish {connection}{with}");
            established = true;

            recording = SessionRecording.Start("vnc", host, port, deviceFile, origin);
            if (recording is not null) {
                await WebSocketHelper.WsWriteText(ws, "{\"sessionRecording\":true}"u8.ToArray());
            }

            if (serverSideAuth && recording is not null) {
                recording.WriteVideo(RFB_VERSION_38, RFB_VERSION_38.Length);
                recording.WriteVideo(new byte[] { 1, SECURITY_NONE }, 2);
                recording.WriteVideo(new byte[4], 4);
            }

            if (clientLeftover?.Length > 0) {
                await stream.WriteAsync(clientLeftover);
                await stream.FlushAsync();
            }

            //A.R.E.S. can see and use the session from here on, a console isn't the device's own desktop
            desktop = new DesktopSession(ws, stream, principal, endpoint, recording) { Device = isConsole ? null : deviceFile, Request = ctx.Request.QueryString["ares"] };
            RemoteDesktop.Open(desktop);

            using CancellationTokenSource cts = new CancellationTokenSource();

            Task upstream   = PumpToServer(ctx, ws, desktop, stream, cts, recording);
            Task downstream = PumpToWs(ws, desktop, stream, cts, recording);

            await Task.WhenAny(upstream, downstream);
            cts.Cancel();
        }
        catch (SocketException ex) {
            if (!established) Logger.Action(origin, "Remote-access", $"{connection} failed: {ex.Message}");
            Logger.Debug(ex);
        }
        catch (OperationCanceledException) { } //timed out
        catch (WebSocketException) { }
        catch (IOException) { }
        catch (Exception ex) {
            Logger.Error(ex);
        }
        finally {
            RemoteDesktop.Close(desktop);

            if (established) {
                Logger.Action(origin, "Remote-access", $"Close {connection}");
            }

            recording?.Stop();

            stream?.Dispose();
            tcp?.Close();
            if (api is not null) await api.DisposeAsync(); //an XAPI session ends with its console

            if (ws.State == WebSocketState.Open) {
                try {
                    await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, string.Empty, CancellationToken.None);
                }
                catch (Exception ex) {
                    Logger.Debug(ex);
                }
            }
        }
    }

    //A console window's first message: the hypervisor account it was given, {username, password}.
    private static async Task<(string username, string password)> ReceiveLogin(WebSocket ws, CancellationToken token) {
        (byte[] message, bool isText)? received = await ReceiveMessage(ws, new byte[1024], token);
        if (received is not { isText: true }) throw new VmConsole.ConsoleException("The window did not send the login");

        try {
            using JsonDocument document = JsonDocument.Parse(received.Value.message);
            JsonElement root = document.RootElement;
            return (root.GetProperty("username").GetString(), root.GetProperty("password").GetString());
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException) {
            throw new VmConsole.ConsoleException("The window did not send the login");
        }
    }

    //Logs in to the VNC server, the gateway's part of the handshake. Returns why it could not, or null.
    internal static async Task<string> AuthenticateUpstream(Stream stream, string username, string password, CancellationToken token) {
        byte[] versionBytes = await ReadExactly(stream, 12, token);
        string version = Encoding.ASCII.GetString(versionBytes);

        if (!version.StartsWith("RFB ") || version[11] != '\n'
            || !int.TryParse(version[4..7], out int major) || !int.TryParse(version[8..11], out int minor)) {
            return "Not a VNC server";
        }

        //3.3, 3.7 and 3.8 are the only versions that differ, anything newer (like Apple's 3.889) speaks 3.8
        int protocol = major > 3 || minor >= 8 ? 8 : minor == 7 ? 7 : 3;
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"RFB 003.00{protocol}\n"), token);

        byte securityType;
        if (protocol == 3) {
            //in 3.3 the server picks the security type
            uint type = await ReadUInt32(stream, token);
            if (type == 0) return await ReadReason(stream, token) ?? "The server refused the connection";
            if (type != SECURITY_NONE && type != SECURITY_VNC_AUTH) return $"Unsupported security type: {type}";
            securityType = (byte)type;
        }
        else {
            byte count = (await ReadExactly(stream, 1, token))[0];
            if (count == 0) return await ReadReason(stream, token) ?? "The server refused the connection";

            byte[] types = await ReadExactly(stream, count, token);
            securityType = ChooseSecurityType(types, !String.IsNullOrEmpty(username));
            if (securityType == 0) {
                return types.Contains(SECURITY_ARD)
                    ? "The server asks for a username and password, such as a Mac's account: use credentials with a username"
                    : $"The server requires an authentication method that isn't supported with saved credentials (security types: {String.Join(", ", types)})";
            }

            await stream.WriteAsync(new byte[] { securityType }, token);
        }

        if (securityType == SECURITY_VNC_AUTH) {
            byte[] challenge = await ReadExactly(stream, 16, token);
            await stream.WriteAsync(EncryptChallenge(password, challenge), token);
        }
        else if (securityType == SECURITY_ARD) {
            string error = await AuthenticateArd(stream, username, password, token);
            if (error is not null) return error;
        }

        //3.3 and 3.7 skip the security result when there is no authentication
        if (securityType != SECURITY_NONE || protocol == 8) {
            uint result = await ReadUInt32(stream, token);
            if (result != 0) {
                string reason = protocol == 8 ? await ReadReason(stream, token) : null;
                return !String.IsNullOrEmpty(reason) ? reason : securityType == SECURITY_ARD ? "Invalid username or password" : "Invalid password";
            }
        }

        return null;
    }

    private static async Task<byte[]> HandshakeClient(WebSocket ws, CancellationToken token) {
        List<byte> received = new List<byte>();

        await SendBinary(ws, RFB_VERSION_38, token);
        if (!await ReceiveAtLeast(ws, received, 12, token)) return null; //client version, we only speak 3.8

        await SendBinary(ws, new byte[] { 1, SECURITY_NONE }, token);
        if (!await ReceiveAtLeast(ws, received, 13, token)) return null; //chosen security type

        await SendBinary(ws, new byte[4], token); //security result: ok

        return received.GetRange(13, received.Count - 13).ToArray();
    }

    //Fails the client's handshake with a reason, which noVNC reports through its "securityfailure" event.
    private static async Task RejectClient(WebSocket ws, string reason) {
        if (ws.State != WebSocketState.Open) return;

        try {
            using CancellationTokenSource cts = new CancellationTokenSource(5_000);

            await SendBinary(ws, RFB_VERSION_38, cts.Token);
            if (!await ReceiveAtLeast(ws, new List<byte>(), 12, cts.Token)) return;

            byte[] reasonBytes = Encoding.UTF8.GetBytes(reason);
            byte[] message = new byte[5 + reasonBytes.Length];
            message[0] = 0; //no security types, a reason follows
            WriteUInt32(message, 1, (uint)reasonBytes.Length);
            reasonBytes.CopyTo(message, 5);

            await SendBinary(ws, message, cts.Token);
            await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, string.Empty, cts.Token);
        }
        catch (Exception ex) {
            Logger.Debug(ex);
        }
    }

    internal static byte[] EncryptChallenge(string password, byte[] challenge) {
        byte[] key = new byte[8];
        for (int i = 0; i < 8 && i < password.Length; i++) {
            key[i] = ReverseBits((byte)password[i]);
        }

        DesEngine des = new DesEngine();
        des.Init(true, new KeyParameter(key));

        byte[] response = new byte[16];
        des.ProcessBlock(challenge, 0, response, 0);
        des.ProcessBlock(challenge, 8, response, 8);
        return response;
    }

    private static byte ReverseBits(byte b) {
        int result = 0;
        for (int i = 0; i < 8; i++) {
            result = (result << 1) | ((b >> i) & 1);
        }
        return (byte)result;
    }

    private static async Task<byte[]> ReadExactly(Stream stream, int count, CancellationToken token) {
        byte[] buffer = new byte[count];
        await stream.ReadExactlyAsync(buffer, token);
        return buffer;
    }

    private static async Task<uint> ReadUInt32(Stream stream, CancellationToken token) {
        byte[] bytes = await ReadExactly(stream, 4, token);
        return (uint)(bytes[0] << 24 | bytes[1] << 16 | bytes[2] << 8 | bytes[3]);
    }

    private static async Task<string> ReadReason(Stream stream, CancellationToken token) {
        uint length = await ReadUInt32(stream, token);
        if (length == 0 || length > 4096) return null;
        return Encoding.UTF8.GetString(await ReadExactly(stream, (int)length, token));
    }

    private static void WriteUInt32(byte[] buffer, int offset, uint value) {
        buffer[offset]     = (byte)(value >> 24);
        buffer[offset + 1] = (byte)(value >> 16);
        buffer[offset + 2] = (byte)(value >> 8);
        buffer[offset + 3] = (byte)value;
    }

    private static Task SendBinary(WebSocket ws, byte[] data, CancellationToken token) =>
        ws.SendAsync(new ArraySegment<byte>(data), WebSocketMessageType.Binary, true, token);

    private static async Task<bool> ReceiveAtLeast(WebSocket ws, List<byte> received, int count, CancellationToken token) {
        while (received.Count < count) {
            byte[] message = await WebSocketHelper.WsReadBinary(ws, token, 1024);
            if (message is null) return false; //close frame received
            received.AddRange(message);
        }
        return true;
    }

    private static async Task PumpToServer(HttpListenerContext ctx, WebSocket ws, DesktopSession desktop, Stream stream, CancellationTokenSource cts, SessionRecording recording) {
        byte[] buffer = new byte[8192];

        try {
            while (ws.State == WebSocketState.Open && !cts.IsCancelled()) {

                (byte[] message, bool isText)? received = await ReceiveMessage(ws, buffer, cts.Token);
                if (received is null) {
                    return; //close frame received
                }

                if (!Auth.IsAuthenticatedAndAuthorized(ctx, "/ws/vnc")) {
                    return;
                }

                //text is the window's, for the remote desktop calls, never the server's
                if (received.Value.isText) {
                    desktop.OnWindowMessage(received.Value.message);
                    continue;
                }

                byte[] message = received.Value.message;
                bool complete = ReadClientMessages(message, out bool input, out bool encodings);

                if (recording is not null && complete && input) {
                    recording.MarkInteracted();
                }

                await desktop.WriteLock.WaitAsync(cts.Token);
                try {
                    await stream.WriteAsync(message, cts.Token);
                    await stream.FlushAsync(cts.Token);
                }
                finally {
                    desktop.WriteLock.Release();
                }

                if (complete && encodings) desktop.Ready = true;
            }
        }
        catch (OperationCanceledException) { }
        catch (WebSocketException) { }
        catch (IOException) { }
        catch (InvalidDataException) { } //too large a message
        finally {
            cts.Cancel();
        }
    }

    //Whether the message is whole client messages, and whether they carry the user's input, or the encodings the client
    //sends once the handshake is over.
    internal static bool ReadClientMessages(byte[] message, out bool input, out bool encodings) {
        input = false;
        encodings = false;
        int i = 0;

        while (i < message.Length) {
            int length;

            switch (message[i]) {
            case 0: //SetPixelFormat
                length = 20;
                break;

            case 2: //SetEncodings
                if (i + 4 > message.Length) return false;
                length = 4 + 4 * (message[i + 2] << 8 | message[i + 3]);
                encodings = true;
                break;

            case 3: //FramebufferUpdateRequest
                length = 10;
                break;

            case 4: //KeyEvent
                length = 8;
                input = true;
                break;

            case 5: //PointerEvent
                if (i + 2 > message.Length) return false;
                length = 6;
                if (message[i + 1] != 0) input = true; //button mask, includes the wheel
                break;

            case 6: //ClientCutText
                if (i + 8 > message.Length) return false;
                uint textLength = (uint)(message[i + 4] << 24 | message[i + 5] << 16 | message[i + 6] << 8 | message[i + 7]);
                if (textLength > message.Length) return false;
                length = 8 + (int)textLength;
                break;

            case 255: //QEMU extended key event
                if (i + 2 > message.Length || message[i + 1] != 0) return false;
                length = 12;
                input = true;
                break;

            default:
                return false;
            }

            i += length;
        }

        return i == message.Length;
    }

    private static async Task PumpToWs(WebSocket ws, DesktopSession desktop, Stream stream, CancellationTokenSource cts, SessionRecording recording) {
        byte[] buffer = new byte[8192];

        try {
            while (ws.State == WebSocketState.Open && !cts.IsCancelled()) {
                int count = await stream.ReadAsync(buffer, cts.Token);
                if (count == 0) return; //remote host closed the connection
                recording?.WriteVideo(buffer, count);

                await desktop.SendLock.WaitAsync(cts.Token);
                try {
                    await ws.SendAsync(new ArraySegment<byte>(buffer, 0, count), WebSocketMessageType.Binary, true, cts.Token);
                }
                finally {
                    desktop.SendLock.Release();
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (WebSocketException) { }
        catch (IOException) { }
        finally {
            cts.Cancel();
        }
    }

    private static async Task<(byte[] message, bool isText)?> ReceiveMessage(WebSocket ws, byte[] buffer, CancellationToken token) {
        WebSocketReceiveResult result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), token);
        if (result.MessageType == WebSocketMessageType.Close) return null;

        bool isText = result.MessageType == WebSocketMessageType.Text;
        if (result.EndOfMessage) return (buffer[..result.Count], isText);

        using MemoryStream ms = new MemoryStream();
        ms.Write(buffer, 0, result.Count);

        do {
            result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), token);
            if (result.MessageType == WebSocketMessageType.Close) return null;
            ms.Write(buffer, 0, result.Count);
            if (ms.Length > MAX_CLIENT_MESSAGE_LENGTH) throw new InvalidDataException("The message is too large");
        } while (!result.EndOfMessage);

        return (ms.ToArray(), isText);
    }

    private static bool IsCancelled(this CancellationTokenSource cts) => cts.Token.IsCancellationRequested;
}
