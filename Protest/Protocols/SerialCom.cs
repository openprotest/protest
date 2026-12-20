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

            //a port of a console server, through the network
            if (root.TryGetProperty("host", out JsonElement hostEl) && hostEl.ValueKind == JsonValueKind.String) {
                int tcpPort = root.TryGetProperty("tcpPort", out JsonElement tcpPortEl) && tcpPortEl.ValueKind == JsonValueKind.Number ? tcpPortEl.GetInt32() : 0;
                TcpMode mode = ParseTcpMode(root.TryGetProperty("mode", out JsonElement modeEl) && modeEl.ValueKind == JsonValueKind.String ? modeEl.GetString() : null);
                await RunTcpWindowAsync(ctx, ws, origin, hostEl.GetString(), tcpPort, mode, new LineSettings(baudRate, dataBits, parity, stopBits, flowControl));
                return;
            }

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

            string target = PortTarget(port);
            Logger.Action(origin, "Remote-access", $"Open {target}");
            opened = true;

            //A.R.E.S. can find the session and use it too. Closing it closes the port.
            SessionRecording recording = SessionRecording.Start("serial", portName, baudRate, null, origin);
            await Tools.RemoteSession.RunWindowAsync(ctx, ws, "serial", target, origin, PortChannel(port), recording);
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
}
