using System.IO;
using System.IO.Ports;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Protest.Http;

namespace Protest.Protocols;

internal static partial class SerialCom {

    public static byte[] ListPorts() {
        string[] ports;
        try {
            ports = SerialPort.GetPortNames();
        }
        catch (Exception ex) {
            Logger.Debug(ex);
            ports = Array.Empty<string>();
        }

        Array.Sort(ports, StringComparer.OrdinalIgnoreCase);
        return JsonSerializer.SerializeToUtf8Bytes(ports);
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

        string portName = String.Empty;
        int baudRate = 9600;
        SerialPort port = null;
        bool opening = false, opened = false;
        string failure = null; //why it did not open, for the log

        try {
            byte[] handshakeBuf = new byte[512];
            WebSocketReceiveResult handshake = await ws.ReceiveAsync(handshakeBuf, CancellationToken.None);

            if (handshake.MessageType == WebSocketMessageType.Close) {
                await Tools.Terminal.CloseWebSocket(ws);
                return;
            }

            string json = Encoding.UTF8.GetString(handshakeBuf, 0, handshake.Count);
            using JsonDocument document = JsonDocument.Parse(json);
            JsonElement root = document.RootElement;

            //a window taking over a session A.R.E.S. opened for this user
            if (root.TryGetProperty("attach", out JsonElement attach) && attach.ValueKind == JsonValueKind.String) {
                await Tools.RemoteSession.TakeOverAsync(ctx, ws, attach.GetString(), origin, "serial", "/ws/serial");
                return;
            }

            portName = root.TryGetProperty("port", out JsonElement portEl) ? portEl.GetString() : null;
            baudRate = root.TryGetProperty("baudRate", out JsonElement baudEl) ? baudEl.GetInt32() : 9600;
            int dataBits = root.TryGetProperty("dataBits", out JsonElement dataBitsEl) ? dataBitsEl.GetInt32() : 8;

            Parity parity = ParseParity(root.TryGetProperty("parity", out JsonElement parityEl) ? parityEl.GetString() : null);
            StopBits stopBits = ParseStopBits(root.TryGetProperty("stopBits", out JsonElement stopBitsEl) && stopBitsEl.ValueKind == JsonValueKind.Number ? stopBitsEl.GetInt32() : 1);
            Handshake flowControl = ParseFlowControl(root.TryGetProperty("flowControl", out JsonElement flowEl) ? flowEl.GetString() : null);

            if (String.IsNullOrWhiteSpace(portName)) {
                await WebSocketHelper.WsWriteText(ws, "{\"error\":\"No serial port specified\"}"u8.ToArray());
                await Tools.Terminal.CloseWebSocket(ws);
                return;
            }

            opening = true;
            port = new SerialPort(portName, baudRate, parity, dataBits, stopBits) {
                Handshake = flowControl,
                WriteTimeout = 5000
            };

            port.Open();

            Logger.Action(origin, "Remote-access", $"Open serial port {portName} ({baudRate},{dataBits}{parity.ToString()[0]}{(stopBits == StopBits.Two ? 2 : 1)})");
            opened = true;

            SessionRecording recording = SessionRecording.Start("serial", portName, baudRate, null, origin);
            await WebSocketHelper.WsWriteText(ws, $"{{\"connected\":true,\"sessionRecording\":{(recording is not null ? "true" : "false")}}}");

            using CancellationTokenSource cts = new();

            Task readTask = Tools.Terminal.PumpStreamToWebSocket(ctx, ws, port.BaseStream, cts.Token, recording);
            Task writeTask = PumpWebSocketToSerial(ctx, ws, port, cts.Token, recording);

            await Task.WhenAny(readTask, writeTask);
            cts.Cancel();

            recording?.Stop();

            try {
                if (port.IsOpen) port.Close();
            }
            catch (Exception ex) {
                Logger.Debug(ex);
            }

            try {
                await Task.WhenAll(readTask, writeTask);
            }
            catch (OperationCanceledException) { }
            catch (WebSocketException) { }
            catch (ObjectDisposedException) { }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        catch (UnauthorizedAccessException ex) { //port already open elsewhere, or access denied
            failure = ex.Message;
            await WebSocketHelper.WsWriteText(ws, $"{{\"error\":\"{Protest.Data.EscapeJsonText(ex.Message)}\"}}");
        }
        catch (IOException ex) { //port does not exist / device removed
            failure = ex.Message;
            await WebSocketHelper.WsWriteText(ws, $"{{\"error\":\"{Protest.Data.EscapeJsonText(ex.Message)}\"}}");
        }
        catch (ArgumentException ex) { //invalid port name or settings
            failure = ex.Message;
            await WebSocketHelper.WsWriteText(ws, $"{{\"error\":\"{Protest.Data.EscapeJsonText(ex.Message)}\"}}");
        }
        catch (Exception ex) {
            failure = ex.Message;
            Logger.Error(ex);
        }
        finally {
            //a window that takes over an A.R.E.S. session opens nothing, the session logs itself
            if (opened) {
                Logger.Action(origin, "Remote-access", $"Close serial port {portName}");
            }
            else if (opening) {
                Logger.Action(origin, "Remote-access", $"Open serial port {portName} failed: {failure}");
            }

            if (port is not null) {
                try {
                    if (port.IsOpen) port.Close();
                }
                catch (Exception ex) {
                    Logger.Debug(ex);
                }
                port.Dispose();
            }

            await Tools.Terminal.CloseWebSocket(ws);
        }
    }

    private static async Task PumpWebSocketToSerial(HttpListenerContext ctx, WebSocket ws, SerialPort port, CancellationToken token, SessionRecording recording = null) {
        byte[] buffer = new byte[4096];

        while (!token.IsCancellationRequested && ws.State == WebSocketState.Open) {
            WebSocketReceiveResult result = await ws.ReceiveAsync(buffer, token);

            if (result.MessageType == WebSocketMessageType.Close) break;
            if (!Auth.IsAuthenticatedAndAuthorized(ctx, "/ws/serial")) break;

            recording?.MarkInteracted();
            await port.BaseStream.WriteAsync(buffer.AsMemory(0, result.Count), token);
            await port.BaseStream.FlushAsync(token);
        }
    }
}
