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
        await RunPtyAsync(ctx, ws, origin, options, "/ws/terminal", $"Open local shell ({Path.GetFileName(options.App)})", "terminal", Environment.MachineName, 0, null);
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

    internal static async Task PumpStreamToWebSocket(HttpListenerContext ctx, WebSocket ws, Stream stream, CancellationToken token, Protocols.SessionRecording recording = null) {
        byte[] buffer = new byte[4096];

        while (!token.IsCancellationRequested && ws.State == WebSocketState.Open) {
            int count = await stream.ReadAsync(buffer, token);
            if (count == 0) break;

            recording?.WriteVideo(buffer, count);
            await ws.SendAsync(new ArraySegment<byte>(buffer, 0, count), WebSocketMessageType.Text, true, token);
        }
    }

    internal static async Task RunPtyAsync(HttpListenerContext ctx, WebSocket ws, string origin, PtyOptions options, string wsPath, string logMessage, string recordingProtocol = null, string recordingHost = null, int recordingPort = 0, string recordingDevice = null) {
        using CancellationTokenSource cts = new();

        IPtyConnection pty;
        try {
            pty = await PtyProvider.SpawnAsync(options, CancellationToken.None);
        }
        catch (Exception ex) {
            Logger.Action(origin, "Remote-access", $"{logMessage} failed: {ex.Message}");
            await WebSocketHelper.WsWriteText(ws, $"{{\"error\":\"{Protest.Data.EscapeJsonText(ex.Message)}\"}}");
            await CloseWebSocket(ws);
            return;
        }

        using (pty) {
            pty.ProcessExited += (_, _) => {
                try {
                    cts.Cancel();
                }
                catch (ObjectDisposedException) { }
            };

            Logger.Action(origin, "Remote-access", logMessage);

            Protocols.SessionRecording recording = recordingProtocol is null
                ? null
                : Protocols.SessionRecording.Start(recordingProtocol, recordingHost, recordingPort, recordingDevice, origin);
            await WebSocketHelper.WsWriteText(ws, $"{{\"connected\":true,\"sessionRecording\":{(recording is not null ? "true" : "false")}}}");

            Task readTask = PumpStreamToWebSocket(ctx, ws, pty.ReaderStream, cts.Token, recording);
            Task writeTask = PumpWebSocketToPty(ctx, ws, pty, wsPath, cts.Token, recording);

            await Task.WhenAny(readTask, writeTask);
            cts.Cancel();

            try {
                await Task.WhenAll(readTask, writeTask);
            }
            catch (OperationCanceledException) { }
            catch (WebSocketException) { }
            catch (ObjectDisposedException) { }

            recording?.Stop();

            try {
                pty.Kill();
            }
            catch { }
        }

        await CloseWebSocket(ws);
    }

    private static async Task PumpWebSocketToPty(HttpListenerContext ctx, WebSocket ws, IPtyConnection pty, string wsPath, CancellationToken token, Protocols.SessionRecording recording = null) {
        byte[] buffer = new byte[4096];

        while (!token.IsCancellationRequested && ws.State == WebSocketState.Open) {
            WebSocketReceiveResult result = await ws.ReceiveAsync(buffer, token);

            if (result.MessageType == WebSocketMessageType.Close) break;
            if (!Auth.IsAuthenticatedAndAuthorized(ctx, wsPath)) break;
            if (TryResizePty(buffer, result.Count, pty)) continue;

            recording?.MarkInteracted();
            await pty.WriterStream.WriteAsync(buffer.AsMemory(0, result.Count), token);
            await pty.WriterStream.FlushAsync(token);
        }
    }

    private static bool TryResizePty(byte[] buffer, int count, IPtyConnection pty) {
        if (count >= 100 || count == 0 || buffer[0] != '{') return false;

        try {
            using JsonDocument document = JsonDocument.Parse(System.Text.Encoding.UTF8.GetString(buffer, 0, count));
            JsonElement root = document.RootElement;

            if (!root.TryGetProperty("cols", out JsonElement cols) || !root.TryGetProperty("rows", out JsonElement rows)) {
                return false;
            }

            pty.Resize(Math.Max(1, cols.GetInt32()), Math.Max(1, rows.GetInt32()));
            return true;
        }
        catch {
            return false;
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
