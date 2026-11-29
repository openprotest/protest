using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Protest.Http;

internal static class WebSocketHelper {
    internal static async Task WsWriteText(WebSocket ws, string data) {
        if (ws.State != WebSocketState.Open) return;
        byte[] bytes = Encoding.UTF8.GetBytes(data);
        await ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, CancellationToken.None);
    }

    internal static async Task WsWriteText(WebSocket ws, byte[] data) {
        if (ws.State != WebSocketState.Open) return;
        await ws.SendAsync(new ArraySegment<byte>(data), WebSocketMessageType.Text, true, CancellationToken.None);
    }

    //Background tasks sharing one socket write one message at a time. Sockets that closed are skipped.
    internal static async Task WsWriteText(WebSocket ws, string data, SemaphoreSlim writeLock, CancellationToken token) {
        await writeLock.WaitAsync(token);
        try {
            if (ws.State != WebSocketState.Open) return;
            await ws.SendAsync(Encoding.UTF8.GetBytes(data), WebSocketMessageType.Text, true, token);
        }
        finally {
            writeLock.Release();
        }
    }

    internal static async Task<string> WsReadText(WebSocket ws, CancellationToken token, int bufferSize = 1024) {
        byte[] buffer = new byte[bufferSize];
        WebSocketReceiveResult result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), token);

        if (result.MessageType == WebSocketMessageType.Close) {
            await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, result.CloseStatusDescription, token);
            return null;
        }

        if (result.EndOfMessage) return Encoding.UTF8.GetString(buffer, 0, result.Count);

        StringBuilder builder = new StringBuilder();
        builder.Append(Encoding.UTF8.GetString(buffer, 0, result.Count));

        while (true) {
            result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), token);

            if (result.MessageType == WebSocketMessageType.Close) {
                await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, result.CloseStatusDescription, token);
                return null;
            }

            builder.Append(Encoding.UTF8.GetString(buffer, 0, result.Count));

            if (result.EndOfMessage) return builder.ToString();
        }
    }

    internal static async Task<byte[]> WsReadBinary(WebSocket ws, CancellationToken token, int bufferSize = 1024) {
        byte[] buffer = new byte[bufferSize];
        WebSocketReceiveResult result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), token);

        if (result.MessageType == WebSocketMessageType.Close) return null;

        if (result.EndOfMessage) return buffer[..result.Count];

        using MemoryStream ms = new MemoryStream();
        ms.Write(buffer, 0, result.Count);

        while (true) {
            result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), token);
            if (result.MessageType == WebSocketMessageType.Close) return null;
            ms.Write(buffer, 0, result.Count);
            if (result.EndOfMessage) return ms.ToArray();
        }
    }
}