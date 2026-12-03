using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Protest.Http;

namespace Protest.Protocols;

internal static partial class Telnet {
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

        string host = "0.0.0.0";
        int port = 23;
        SessionRecording recording = null;
        bool connecting = false, established = false;

        try {
            byte[] connectionBuffer = new byte[512];
            WebSocketReceiveResult targetResult = await ws.ReceiveAsync(connectionBuffer, CancellationToken.None);
            string target = Encoding.UTF8.GetString(connectionBuffer, 0, targetResult.Count);

            //a window taking over a session A.R.E.S. opened for this user
            if (target.StartsWith("attach=")) {
                await Tools.RemoteSession.TakeOverAsync(ctx, ws, target[7..], origin, "telnet", "/ws/telnet");
                return;
            }

            string[] split = target.Split(':');
            host = split[0];
            port = 23;

            if (split.Length > 1) {
                _ = int.TryParse(split[1], out port);
            }

            TcpClient telnet;
            connecting = true;

            if (IPAddress.TryParse(host, out IPAddress ip)) {
                telnet = new TcpClient();
                telnet.Connect(ip, port);
            }
            else {
                telnet = new TcpClient(host, port);
            }

            NetworkStream stream = telnet.GetStream();

            Logger.Action(origin, "Remote-access", $"Establish telnet connection to {host}:{port}");
            established = true;

            recording = SessionRecording.Start("telnet", host, port, null, origin);

            //A.R.E.S. can find the session and use it too
            await Tools.RemoteSession.RunWindowAsync(ctx, ws, "telnet", $"telnet {host}:{port}", origin, Channel(telnet, stream), recording);
        }
        catch (SocketException ex) {
            if (!established) Logger.Action(origin, "Remote-access", $"Telnet connection to {host}:{port} failed: {ex.Message}");
            if (ws.State == WebSocketState.Open) {
                try {
                    await WebSocketHelper.WsWriteText(ws, $"{{\"error\":\"{ex.Message}\"}}");
                    await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, String.Empty, CancellationToken.None);
                }
                catch (Exception exg) {
                    Logger.Debug(exg);
                }
            }
            return;
        }
        catch (Exception ex) {
            if (connecting && !established) Logger.Action(origin, "Remote-access", $"Telnet connection to {host}:{port} failed: {ex.Message}");
            Logger.Error(ex);
        }
        finally {
            //a window that takes over an A.R.E.S. session connects nothing, the session logs itself
            if (established) {
                Logger.Action(origin, "Remote-access", $"Close telnet connection to {host}:{port}");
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

    //Telnet Negotiate About Window Size (RFC 1073). Best-effort: the client offers WILL NAWS once, then sends an SB NAWS update
    //per resize. Servers that never agreed to NAWS ignore it.
    internal static void SendWindowSize(Stream stream, int cols, int rows, ref bool nawsAnnounced) {
        int width  = Math.Clamp(cols, 1, 65535);
        int height = Math.Clamp(rows, 1, 65535);

        if (!nawsAnnounced) {
            stream.Write(new byte[] { IAC, WILL, NAWS }, 0, 3);
            nawsAnnounced = true;
        }

        List<byte> payload = new List<byte> { IAC, SB, NAWS };
        //Data bytes equal to IAC (255) must be doubled inside the subnegotiation.
        void AddEscaped(byte b) {
            payload.Add(b);
            if (b == IAC) payload.Add(IAC);
        }
        AddEscaped((byte)(width >> 8));
        AddEscaped((byte)(width & 0xFF));
        AddEscaped((byte)(height >> 8));
        AddEscaped((byte)(height & 0xFF));
        payload.Add(IAC);
        payload.Add(SE);

        stream.Write(payload.ToArray(), 0, payload.Count);
        stream.Flush();
    }
}
