using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Protest.Http;

namespace Protest.Tools;

internal static partial class PortScan {
    public static readonly short[] BASIC_PORTS = {
        21, 22, 23, 25, 53, 67, 80, 110, 135, 139, 170, 239, 389, 443, 445, 515, 631, 636, 853, 902, 990, 992, 993, 995, 2179, 3389, 5900, 5985, 5986, 6789, 7442, 7550, 8006, 8080, 8443, 9100, 10001, 21118
    };

    /*
       private static readonly ReadOnlyDictionary<int, string> protocol;
       static PortScan() {
           protocol = new ReadOnlyDictionary<int, string>(new Dictionary<int, string>() {
               {1,    "TCPMUX, TCP Port Service Multiplexer"},
               {5,    "RJE, Remote Job Entry"},
               {7,    "Echo"},
               {13,   "Daytime Protocol"},
               {17,   "QOTD, Quote of the Day"},
               {18,   "MSP, Message Send Protocol"},
               {19,   "CHARGEN, Character Generator Protocol"},
               {20,   "FTP, File Transfer Protocol - data"},
               {21,   "FTP, File Transfer Protocol - control"},
               {22,   "SSH, Secure Shell"},
               {23,   "Telnet"},
               {25,   "SMTP, Simple Message Transfer Protocol"},
               {26,   "RSFTP"},
               {37,   "Time Protocol"},
               {38,   "RAP, Route Access Protocol"},
               {39,   "RLP, Resource Location Protocol"},
               {42,   "WINS, Windows Internet Name Service"},
               {43,   "WHOIS, Who Is Protocol"},
               {49,   "TACACS, Terminal Access Controller Access-Control System"},
               {53,   "DNS, Domain Name Server"},
               {57,   "MTP, Mail Transfer Protocol"},
               {67,   "DHCP, Dynamic Host Configuration Protocol"},
               {69,   "TFTP, Trivial File Transfer Protocol"},
               {70,   "Gopher, Gopher Protocol"},
               {71,   "NETRJS, Remote Job Entry"},
               {72,   "NETRJS, Remote Job Entry"},
               {73,   "NETRJS, Remote Job Entry"},
               {74,   "NETRJS, Remote Job Entry"},
               {79,   "Finger"},
               {80,   "HTTP, Hypertext Transfer Protocol"},
               {81,   "TOR, The Onion Router"},
               {88,   "Kerberos, Kerberos authentication system"},
               {92,   "NPP, Network Printing Protocol"},
               {109,  "POP2, Post Office Protocol"},
               {110,  "POP3, Post Office Protocol"},
               {111,  "ONC, RPC Open Network Computing Remote Procedure Call"},
               {118,  "SQL, Structured Query Language Services"},
               {119,  "NNTP, Network News Transfer Protocol"},
               {123,  "NTP, Network Time Protocol"},
               {135,  "RPC, Remote Procedure Call"},
               {137,  "NetBIOS, Name Service"},
               {139,  "NetBIOS, Session Service"},
               {143,  "IMAP, Internet Message Access Protocol"},
               {153,  "SGMP, Simple Gateway Monitoring Protocol"},
               {156,  "SQL, Structured Query Language Service"},
               {158,  "DMSP, Distributed Mail Service Protocol"},
               {170,  "Print server"},
               {179,  "BGP, Border Gateway Protocol"},
               {194,  "IRC, Internet Relay Chat"},
               {213,  "IPX, Internetwork Packet Exchange"},
               {218,  "MPP, Message posting protocol"},
               {220,  "IMAP, Internet Message Access Protocol"},
               {259,  "ESRO, Efficient Short Remote Operations"},
               {264,  "BGMP, Border Gateway Multicast Protocol"},
               {318,  "TSP, Time Stamp Protocol"},
               {387,  "AURP, AppleTalk Update-based Routing Protocol"},
               {389,  "LDAP, Lightweight Directory Access Protocol"},
               {401,  "UPS, Uninterruptible Power Supply"},
               {427,  "SLP, Service Location Protocol"},
               {443,  "HTTP over SSL/TSL"},
               {444,  "SNPP, Simple Network Paging Protocol"},
               {445,  "SMB, Server Message Block"},
               {514,  "Syslog"},
               {515,  "LPD, Line Printer Daemon"},
               {524,  "NCP"},
               {540,  "UUCP, Unix-to-Unix Copy Protocol"},
               {547,  "DHCPv6"},
               {548,  "AFP, Apple Filing Protocol"},
               {554,  "RTSP, Real Time Streaming Protocol"},
               {563,  "NNTP protocol over TLS/SSL"},
               {587,  "MSA, Message Submission Agent"},
               {625,  "ODProxy, Open Directory Proxy"},
               {631,  "IPP, Internet Printing Protocol"},
               {636,  "LDAP over SSL/TSL"},
               {639,  "MSDP, Multicast Source Discovery Protocol"},
               {646,  "LDP, Label Distribution Protocol"},
               {647,  "DHCP Failover Protocol"},
               {648,  "RRP, Registry Registrar Protocol"},
               {652,  "DTCP, Dynamic Tunnel Configuration Protocol"},
               {674,  "ACAP, Application Configuration Access Protocol"},
               {691,  "MS Exchange Routing"},
               {695,  "IEEE-MMS-SSL"},
               {698,  "OLSR, Optimized Link State Routing"},
               {699,  "Access Network"},
               {700,  "EPP, Extensible Provisioning Protocol"},
               {701,  "LMP, Link Management Protocol"},
               {702,  "IRIS over BEEP"},
               {706,  "SILC, Secure Internet Live Conferencing"},
               {711,  "TDP, Tag Distribution Protocol"},
               {712,  "TBRPF, Topology Broadcast based on Reverse-Path Forwarding"},
               {720,  "SMQP, Simple Message Queue Protocol"},
               {829,  "CMP, Certificate Management Protocol"},
               {853,  "DNS over SSL/TSL"},
               {901,  "SWAT, Samba Web Administration Tool"},
               {902,  "VM-ware Server"},
               {989,  "FTPS over SSL/TSL, File Transfer Protocol - data"},
               {990,  "FTPS over SSL/TSL, File Transfer Protocol - control"},
               {991,  "NAS, Netnews Admin System"},
               {992,  "Telnet over SSL/TSL"},
               {993,  "IMAP over SSL/TSL"},
               {995,  "POP3 over SSL/TSL"},
               {1433, "MS-SQL, Microsoft SQL server"},
               {2049, "NFS, Network File System"},
               {2179, "Hyper-V console"},
               {3260, "iSCSI"},
               {3269, "LDAP over SSL"},
               {3389, "RDP, Remote Desktop Protocol"},
               {3306, "MySQL"},
               {5432, "PostgreSQL"},
               {5500, "VNC, Virtual Network Computer"},
               {5656, "UniFi AP-EDU broadcasting"},
               {5657, "UniFi AP-EDU broadcasting"},
               {5658, "UniFi AP-EDU broadcasting"},
               {5659, "UniFi AP-EDU broadcasting"},
               {5800, "VNC, Virtual Network Computer"},
               {5801, "VNC, Virtual Network Computer"},
               {5900, "VNC, Virtual Network Computer"},
               {5901, "uVNC, Virtual Network Computer"},
               {5902, "uVNC, Virtual Network Computer"},
               {5903, "uVNC, Virtual Network Computer"},
               {5985, "WinRM, Windows Remote Management"},
               {5986, "WinRM, Windows Remote Management over SSL"},
               {6666, "UniFi Camera Stream Listener"},
               {6789, "UniFi Mobile Speed Test"},
               {6969, "BitTorrent tracker"},
               {7004, "UniFi UVC-Micro Talkback"},
               {7442, "UniFi Camera Management"},
               {7447, "UniFi RTSP, Real Time Streaming Protocol"},
               {7680, "WUDO, Windows Update Delivery Optimization"},
               {8006, "Proxmox VE"},
               {8080, "HTTP alternate, Hypertext Transfer Protocol"},
               {8291, "Mikrotik RouterOS Winbox"},
               {8443, "HTTP over SSL/TSL alternate"},
               {8530, "WSUS, Windows Server Update Services"},
               {8531, "WSUS, Windows Server Update Services over SSL/TSL"},
               {8728, "Mikrotik RouterOS API"},
               {8729, "Mikrotik RouterOS API over SSL/TSL"},
               {9100, "Print Server"},
               {10000,"NDMP, Network Data Management Protocol"},
               {10001,"UniFi Discovery Service"},
               {21118,"RustDesk"}
           });
       }
   */

    private static readonly SemaphoreSlim scanLimiter = new SemaphoreSlim(8);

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

        using SemaphoreSlim writeSemaphore = new SemaphoreSlim(1, 1);
        using CancellationTokenSource tokenSource = new CancellationTokenSource();

        HashSet<Task> activeScans = new HashSet<Task>();

        try {
            while (ws.State == WebSocketState.Open) {
                string payload = await Http.WebSocketHelper.WsReadText(ws, CancellationToken.None);
                if (payload is null) return;
                string[] message = payload.Split(';');

                string host = message[0].Trim();

                if (String.IsNullOrWhiteSpace(host)) {
                    try {
                        await writeSemaphore.WaitAsync();
                        await ws.SendAsync(Data.CODE_INVALID_ARGUMENT, WebSocketMessageType.Text, true, CancellationToken.None);
                    }
                    finally {
                        writeSemaphore.Release();
                    }

                    continue;
                }

                int portFrom = 1;
                int portTo = 1023;
                int timeout = 2000;

                if (message.Length > 2) {
                    if (!int.TryParse(message[1], out portFrom)) {
                        portFrom = 1;
                    }

                    if (!int.TryParse(message[2], out portTo)) {
                        portTo = 1023;
                    }
                }

                if (message.Length > 3 && !int.TryParse(message[3], out timeout)) {
                    timeout = 2000;
                }

                portFrom = Math.Clamp(portFrom, 1, 65535);
                portTo   = Math.Clamp(portTo, 1, 65535);
                timeout  = Math.Clamp(timeout, 50, 30_000);

                if (portFrom > portTo) {
                    (portTo, portFrom) = (portFrom, portTo);
                }

                Task scanTask = Task.Run(async () => {
                    await scanLimiter.WaitAsync(tokenSource.Token);

                    try {
                        await ScanRangeAsync(FindNmap(), host, portFrom, portTo, timeout, open =>
                            WebSocketHelper.WsWriteText(ws, $"{host}{(char)127}{String.Join((char)127, open)}{(char)127}", writeSemaphore, tokenSource.Token), tokenSource.Token);
                        await WebSocketHelper.WsWriteText(ws, $"done{(char)127}{host}", writeSemaphore, tokenSource.Token);
                    }
                    catch (OperationCanceledException) { } //ignore
                    catch (Exception ex) {
                        Logger.Error(ex);
                    }
                    finally {
                        scanLimiter.Release();
                    }

                }, tokenSource.Token);

                lock (activeScans) {
                    activeScans.Add(scanTask);
                }

                _ = scanTask.ContinueWith(t => {
                    lock (activeScans) {
                        activeScans.Remove(t);
                    }
                });
            }
        }
        catch (WebSocketException ex) when (ex.WebSocketErrorCode == WebSocketError.ConnectionClosedPrematurely) {
            return;
        }
        catch (WebSocketException) { } //ignore
        catch (Exception ex) {
            Logger.Error(ex);
        }
        finally {
            tokenSource.Cancel(); //stop the scans of a closed socket
        }

        Task[] remaining;
        lock (activeScans) {
            remaining = new Task[activeScans.Count];
            activeScans.CopyTo(remaining);
        }

        try {
            await Task.WhenAll(remaining);
        }
        catch { }

        if (ws.State == WebSocketState.Open) {
            try {
                await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, String.Empty, CancellationToken.None);
            }
            catch (Exception ex) {
                Logger.Debug(ex);
            }
        }
    }

    internal static byte[] Scan(Dictionary<string, string> parameters) {
        if (parameters is null || !parameters.TryGetValue("query", out string query) || String.IsNullOrWhiteSpace(query)) { return null; }

        //The same limits as the port scan window.
        int from    = Math.Clamp(ReadInt(parameters, "from", 1), 1, 65535);
        int to      = Math.Clamp(ReadInt(parameters, "to", 1023), 1, 65535);
        int timeout = Math.Clamp(ReadInt(parameters, "timeout", 2000), 50, 30_000);
        if (from > to) {
            (from, to) = (to, from);
        }

        object[] result = Task.WhenAll(Protocols.Icmp.SplitHosts(query).Select(host => ScanHostAsync(host, from, to, timeout))).GetAwaiter().GetResult();
        return JsonSerializer.SerializeToUtf8Bytes(result);
    }

    private static int ReadInt(Dictionary<string, string> parameters, string name, int fallback) =>
        parameters.TryGetValue(name, out string value) && int.TryParse(value, out int number) ? number : fallback;

    private static async Task<object> ScanHostAsync(string host, int from, int to, int timeout) {
        if (host.Length == 0) return new { host, open = Array.Empty<int>() };

        await scanLimiter.WaitAsync();
        try {
            return new { host, open = (await ScanRangeAsync(FindNmap(), host, from, to, timeout, null, CancellationToken.None)).ToArray() };
        }
        finally {
            scanLimiter.Release();
        }
    }

    //Scans with nmap. Without it (null), or when it fails, scans in batches of 256 ports, and reports the open ports of each batch as it completes.
    internal static async Task<SortedSet<int>> ScanRangeAsync(string nmap, string host, int portFrom, int portTo, int timeout, Func<int[], Task> onOpen, CancellationToken token) {
        SortedSet<int> open = new SortedSet<int>();

        if (nmap is not null && await NmapScanAsync(nmap, host, portFrom, portTo, timeout, open, onOpen, token)) {
            return open;
        }

        for (int i = portFrom; i <= portTo; i += 256) {
            token.ThrowIfCancellationRequested();

            int from = i;
            int to = Math.Min(i + 255, portTo);

            bool[] scanResult = await PortsScanAsync(host, from, to, timeout, token);
            int[] batch = Enumerable.Range(from, scanResult.Length).Where(port => scanResult[port - from] && !open.Contains(port)).ToArray();
            if (batch.Length == 0) continue;

            open.UnionWith(batch);
            if (onOpen is not null) await onOpen(batch);
        }

        return open;
    }

    public static async Task<bool[]> PortsScanAsync(string host, short[] ports, int timeout, CancellationToken token) {
        List<Task<bool>> tasks = new List<Task<bool>>(ports.Length);
        for (int i = 0; i < ports.Length; i++) {
            if (token.IsCancellationRequested) break;
            tasks.Add(PortScanAsync(host, ports[i], timeout, token));
        }

        return await Task.WhenAll(tasks);
    }

    public static async Task<bool[]> PortsScanAsync(string host, int from, int to, int timeout, CancellationToken token) {
        List<Task<bool>> tasks = new List<Task<bool>>(to - from + 1);
        for (int port = from; port <= to; port++) {
            if (token.IsCancellationRequested) break;
            tasks.Add(PortScanAsync(host, port, timeout, token));
        }

        return await Task.WhenAll(tasks);
    }

    public static async Task<bool> PortScanAsync(string host, int port, int timeout, CancellationToken externalToken) {
        using CancellationTokenSource timeoutSource = new CancellationTokenSource(timeout);
        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(timeoutSource.Token, externalToken);

        try {
            using TcpClient client = new TcpClient();
            client.LingerState = new LingerOption(false, 0);
            await client.ConnectAsync(host, port, linked.Token);
            return true;
        }
        catch {
            return false;
        }
    }
}