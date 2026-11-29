using System.Collections.Generic;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Protest.Http;

namespace Protest.Tools;

internal static class TraceRoute {
    private const int TIMEOUT = 2_000; //2s
    private const short MAX_HOPS = 30;

    static readonly byte[] ICMP_PAYLOAD = "0123456789abcdef"u8.ToArray();

    //Address is null when the hop timed out. Reached marks the reply from the destination itself.
    private sealed record Hop(short Ttl, IPAddress Address, long RoundTrip, bool Reached);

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

        Task traceTask = Task.CompletedTask;

        using CancellationTokenSource cts = new CancellationTokenSource();
        using SemaphoreSlim writeSemaphore = new SemaphoreSlim(1, 1);

        Task SendTextAsync(string text) => WebSocketHelper.WsWriteText(ws, text, writeSemaphore, cts.Token);

        try {
            while (ws.State == WebSocketState.Open) {
                byte[] buff = new byte[2048];
                WebSocketReceiveResult receiveResult = await ws.ReceiveAsync(new ArraySegment<byte>(buff), cts.Token);

                if (!Auth.IsAuthenticatedAndAuthorized(ctx, ctx.Request.Url.AbsolutePath)) {
                    await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, cts.Token);
                    return;
                }

                if (receiveResult.MessageType == WebSocketMessageType.Close) {
                    await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, String.Empty, cts.Token);
                    break;
                }

                string hostname = Encoding.UTF8.GetString(buff, 0, receiveResult.Count);
                hostname = hostname.Trim();
                if (hostname.Length == 0) {
                    await ws.SendAsync(Data.CODE_INVALID_ARGUMENT, WebSocketMessageType.Text, true, cts.Token);
                    continue;
                }

                traceTask = Task.Run(async () => {
                    List<Hop> hops = await TraceAsync(hostname, hop => SendTextAsync(hop.Address is null
                        ? $"{hostname}{(char)127}Timed out"
                        : $"{hostname}{(char)127}{hop.Address}{(char)127}{hop.RoundTrip}"), cts.Token);

                    IEnumerable<string> names = (await ReverseLookupAsync(hops)).Select(entry => $"{entry.Key}{(char)127}{entry.Value}");
                    await SendTextAsync(String.Join((char)127, new[] { "[hostnames]", hostname }.Concat(names)));
                    await SendTextAsync($"over{(char)127}{hostname}");
                });
            }
        }
        catch (WebSocketException ex) when (ex.WebSocketErrorCode == WebSocketError.ConnectionClosedPrematurely) {
            return;
        }
        catch (WebSocketException ex) when (ex.WebSocketErrorCode != WebSocketError.ConnectionClosedPrematurely) { }
        catch (Exception ex) {
            Logger.Error(ex);
        }

        cts.Cancel();

        try {
            await traceTask;
        }
        catch (OperationCanceledException) { } //ignored: task was canceled as part of shutdown
        catch (Exception ex) {
            Logger.Debug(ex);
        }

        if (ws.State == WebSocketState.Open) {
            try {
                await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, String.Empty, CancellationToken.None);
            }
            catch (Exception ex) {
                Logger.Debug(ex);
            }
        }
    }

    internal static byte[] Trace(Dictionary<string, string> parameters) {
        if (parameters is null || !parameters.TryGetValue("query", out string query) || String.IsNullOrWhiteSpace(query)) { return null; }

        object[] result = Task.WhenAll(Protocols.Icmp.SplitHosts(query).Select(host => Task.Run(() => TraceHostAsync(host)))).GetAwaiter().GetResult();
        return JsonSerializer.SerializeToUtf8Bytes(result);
    }

    private static async Task<object> TraceHostAsync(string hostname) {
        List<Hop> hops = hostname.Length == 0 ? [] : await TraceAsync(hostname, null, CancellationToken.None);
        Dictionary<IPAddress, string> names = await ReverseLookupAsync(hops);

        return new {
            host    = hostname,
            reached = hops.Any(hop => hop.Reached),
            hops    = hops.Select(hop => hop.Address is null
                ? (object)new { hop = hop.Ttl, timedOut = true }
                : new { hop = hop.Ttl, address = hop.Address.ToString(), roundtrip = hop.RoundTrip, hostname = names.GetValueOrDefault(hop.Address) }).ToArray()
        };
    }

    private static async Task<List<Hop>> TraceAsync(string hostname, Func<Hop, Task> onHop, CancellationToken token) {
        List<Hop> hops = new List<Hop>();
        string lastAddress = String.Empty;

        using Ping p = new Ping();

        for (short i = 1; i <= MAX_HOPS; i++) {
            if (token.IsCancellationRequested) break;

            Hop hop;
            try {
                PingReply reply = p.Send(hostname, TIMEOUT, ICMP_PAYLOAD, new PingOptions(i, true));

                if (reply.Status == IPStatus.Success || reply.Status == IPStatus.TtlExpired) {
                    if (lastAddress == reply.Address.ToString()) {
                        break;
                    }

                    lastAddress = reply.Address.ToString();
                    hop = new Hop(i, reply.Address, reply.RoundtripTime, reply.Status == IPStatus.Success);
                }
                else if (reply.Status == IPStatus.TimedOut) {
                    hop = new Hop(i, null, 0, false);
                }
                else {
                    break;
                }
            }
            catch (Exception ex) {
                Logger.Error(ex);
                break;
            }

            hops.Add(hop);
            if (onHop is not null) await onHop(hop);
        }

        return hops;
    }

    //Reverse DNS names of the hops that replied, leaving out addresses without one.
    private static async Task<Dictionary<IPAddress, string>> ReverseLookupAsync(List<Hop> hops) {
        IPAddress[] addresses = hops.Where(hop => hop.Address is not null).Select(hop => hop.Address).Distinct().ToArray();
        string[] names = await Task.WhenAll(addresses.Select(address => Protocols.Dns.NativeReverseDnsLookupAsync(address)));

        Dictionary<IPAddress, string> result = new Dictionary<IPAddress, string>();
        for (int i = 0; i < addresses.Length; i++) {
            if (names[i].Length > 0 && names[i] != addresses[i].ToString()) {
                result[addresses[i]] = names[i];
            }
        }

        return result;
    }
}
