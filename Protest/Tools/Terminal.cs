using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Protest.Http;
using Porta.Pty;

namespace Protest.Tools;

internal static partial class Terminal {
    internal const int DEFAULT_COLS = 120;
    internal const int DEFAULT_ROWS = 30;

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
        catch (Exception ex) {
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

        //an empty handshake opens a new shell, {"attach":"id"} takes over a shell A.R.E.S. opened for this user
        string attach;
        try {
            byte[] handshakeBuf = new byte[512];
            WebSocketReceiveResult handshake = await ws.ReceiveAsync(handshakeBuf, CancellationToken.None);
            if (handshake.MessageType == WebSocketMessageType.Close) {
                await CloseWebSocket(ws);
                return;
            }
            attach = ReadAttach(handshakeBuf, handshake.Count);
        }
        catch {
            return;
        }

        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS()) return;

        if (attach is not null) {
            await RemoteSession.TakeOverAsync(ctx, ws, attach, origin, "terminal", "/ws/terminal");
            return;
        }

        PtyOptions options = LocalShellOptions();
        await RunPtyAsync(ctx, ws, origin, options, "terminal", $"local shell ({Path.GetFileName(options.App)})", Environment.MachineName);
    }

    private static string ReadAttach(byte[] buffer, int count) {
        if (count == 0 || buffer[0] != '{') return null;

        try {
            using JsonDocument document = JsonDocument.Parse(buffer.AsMemory(0, count));
            return document.RootElement.TryGetProperty("attach", out JsonElement attach) && attach.ValueKind == JsonValueKind.String ? attach.GetString() : null;
        }
        catch (JsonException) {
            return null;
        }
    }

    //The shell of the Terminal window. A.R.E.S. uses the same one.
    internal static string LocalShell() => OperatingSystem.IsWindows() ? WindowsShell() : PosixShell();

    internal static PtyOptions LocalShellOptions(Dictionary<string, string> environment = null) {
        string app = LocalShell();
        Dictionary<string, string> env = OperatingSystem.IsWindows()
            ? new Dictionary<string, string>()
            : new Dictionary<string, string> {
                ["TERM"] = "xterm-256color",
                ["LANG"] = Environment.GetEnvironmentVariable("LANG") ?? "en_US.UTF-8"
            };

        if (!OperatingSystem.IsWindows() && environment is not null) {
            foreach (KeyValuePair<string, string> pair in environment) {
                env[pair.Key] = pair.Value;
            }
        }

        return new PtyOptions {
            App         = app,
            CommandLine = OperatingSystem.IsWindows() ? Array.Empty<string>() : ["-l"],
            Cwd         = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Cols        = DEFAULT_COLS,
            Rows        = DEFAULT_ROWS,
            Environment = env
        };
    }

    //The shell of a window, the Terminal's or the remote shell's: a session of the user that A.R.E.S. can find and use too.
    //Kind is the window's, target names the shell in the log, and the recording is of the host it runs on.
    internal static async Task RunPtyAsync(HttpListenerContext ctx, WebSocket ws, string origin, PtyOptions options, string kind, string target, string recordingHost) {
        IPtyConnection pty;
        try {
            pty = await PtyProvider.SpawnAsync(options, CancellationToken.None);
        }
        catch (Exception ex) {
            Logger.Action(origin, "Remote-access", $"Open {target} failed: {ex.Message}");
            await WebSocketHelper.WsWriteText(ws, $"{{\"error\":\"{Protest.Data.EscapeJsonText(ex.Message)}\"}}");
            await CloseWebSocket(ws);
            return;
        }

        using (pty) {
            Logger.Action(origin, "Remote-access", $"Open {target}");

            //the session kills the shell once the window closes, and closes once the shell exits
            await RemoteSession.RunWindowAsync(ctx, ws, kind, target, origin, RemoteSession.PtyChannel(pty),
                Protocols.SessionRecording.Start(kind, recordingHost, 0, null, origin),
                session => pty.ProcessExited += (_, _) => RemoteSession.End(session));
        }
    }

    //After the other side's close, only the reply is left to send.
    internal static async Task CloseWebSocket(WebSocket ws) {
        try {
            if (ws.State == WebSocketState.Open) {
                await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
            }
            else if (ws.State == WebSocketState.CloseReceived) {
                await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
            }
        }
        catch { }
    }
}
