using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Runtime.Versioning;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Protest.Http;
using Porta.Pty;

namespace Protest.Tools;

internal static class WinRM {

    private static readonly Regex hostnamePattern = new Regex(@"^[A-Za-z0-9](?:[A-Za-z0-9\-\._]*[A-Za-z0-9])?$", RegexOptions.Compiled);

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

        string host;
        try {
            byte[] handshakeBuf = new byte[512];
            WebSocketReceiveResult handshake = await ws.ReceiveAsync(handshakeBuf, CancellationToken.None);
            if (handshake.MessageType == WebSocketMessageType.Close) {
                await Terminal.CloseWebSocket(ws);
                return;
            }

            host = Encoding.UTF8.GetString(handshakeBuf, 0, handshake.Count).Trim();
        }
        catch {
            return;
        }

        //a window taking over a session A.R.E.S. opened for this user
        if (host.StartsWith("attach=")) {
            await RemoteSession.TakeOverAsync(ctx, ws, host[7..], origin, "winrm", "/ws/winrm");
            return;
        }

        if (!hostnamePattern.IsMatch(host)) {
            await WebSocketHelper.WsWriteText(ws, "{\"error\":\"Invalid hostname\"}");
            await Terminal.CloseWebSocket(ws);
            return;
        }

        if (await Task.Run(() => IsServerItself(host))) {
            await WebSocketHelper.WsWriteText(ws, $"{{\"error\":\"{SERVER_ITSELF}\"}}");
            await Terminal.CloseWebSocket(ws);
            return;
        }

        if (!OperatingSystem.IsWindows()) {
            await WebSocketHelper.WsWriteText(ws, "{\"error\":\"WinRM is available on Windows hosts only\"}");
            await Terminal.CloseWebSocket(ws);
            return;
        }

        if (OperatingSystem.IsWindows()) {
            await RunWindowsAsync(ctx, ws, origin, host);
        }
        else {
            await WebSocketHelper.WsWriteText(ws, "{\"error\":\"WinRM is available on Windows hosts only\"}");
            await Terminal.CloseWebSocket(ws);
        }
    }

    private const string EXIT_WHEN_SESSION_ENDS = "function prompt { if (-not $Host.IsRunspacePushed) { [Environment]::Exit(0) } }";

    internal static bool IsValidHost(string host) => host is not null && hostnamePattern.IsMatch(host);

    private static string PowerShell => Path.Join(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");

    [SupportedOSPlatform("windows")]
    private static PtyOptions SessionOptions(string host) => new PtyOptions {
        App = PowerShell,
        CommandLine = new[] { "-NoLogo", "-NoProfile", "-NoExit", "-Command", $"{EXIT_WHEN_SESSION_ENDS}; Enter-PSSession -ComputerName {host}" },
        Cwd = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        Cols = Terminal.DEFAULT_COLS,
        Rows = Terminal.DEFAULT_ROWS
    };

    [SupportedOSPlatform("windows")]
    private static Task RunWindowsAsync(HttpListenerContext ctx, WebSocket ws, string origin, string host) =>
        Terminal.RunPtyAsync(ctx, ws, origin, SessionOptions(host), "winrm", $"remote shell to {host}", host);

    //A.R.E.S.: the remote shell of the Remote shell window, as the account Pro-test runs as.
    [SupportedOSPlatform("windows")]
    internal static async Task<RemoteSession.Session> OpenAsync(string host, string owner) {
        if (await Task.Run(() => IsServerItself(host))) throw new InvalidOperationException(SERVER_ITSELF);
        RemoteSession.EnsureRoom(owner);

        string target = $"remote shell to {host}";
        IPtyConnection pty;
        try {
            pty = await PtyProvider.SpawnAsync(SessionOptions(host), CancellationToken.None);
        }
        catch (Exception ex) {
            RemoteSession.LogFailure(RemoteSession.AresOrigin(owner), target, ex);
            throw;
        }

        RemoteSession.Session session = RemoteSession.Open("winrm", target, owner, RemoteSession.PtyChannel(pty),
            Protocols.SessionRecording.Start("winrm", host, 0, null, RemoteSession.AresOrigin(owner)));

        pty.ProcessExited += (_, _) => RemoteSession.End(session);
        return session;
    }

    //One command through Invoke-Command.
    [SupportedOSPlatform("windows")]
    internal static RemoteSession.CommandResult Run(string host, string command, int timeout, string owner, CancellationToken token = default) {
        if (IsServerItself(host)) throw new InvalidOperationException(SERVER_ITSELF);

        ProcessStartInfo info = new ProcessStartInfo(PowerShell) {
            Arguments        = $"-NoLogo -NoProfile -NonInteractive -EncodedCommand {Convert.ToBase64String(Encoding.Unicode.GetBytes(RunScript(host, command)))}",
            WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
        };

        return RemoteSession.RunProcess(info, timeout, RemoteSession.AresOrigin(owner), $"remote shell to {host}", command, "winrm", host, token: token);
    }

    //The script that runs a command on a host. The command reaches it base64-encoded, which has no quotes: as an escaped string literal,
    //a quote PowerShell reads besides the ASCII one, such as ’, could end the literal and run the rest on the Pro-test server.
    //The host is a valid hostname or address, which has none either.
    internal static string RunScript(string host, string command) {
        if (!IsValidHost(host)) throw new ArgumentException("Invalid hostname", nameof(host));
        string encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(command ?? String.Empty));
        return $"$ErrorActionPreference = 'Stop'; try {{ Invoke-Command -ComputerName '{host}' -ScriptBlock ([scriptblock]::Create([Text.Encoding]::Unicode.GetString([Convert]::FromBase64String('{encoded}')))); exit 0 }} catch {{ Write-Error $_; exit 1 }}";
    }

    private const string SERVER_ITSELF = "The remote shell connects to other hosts, not to the Pro-test server itself.";

    //The remote shell is for other hosts. To the Pro-test server itself, it would be a shell on the server as the account Pro-test runs as,
    //which only the Terminal gives, to the users who can use it. A host is the server's when it is a loopback name or address, an unspecified
    //address, or resolves to one of these or to one of the server's addresses. A name that does not resolve reaches no host.
    internal static bool IsServerItself(string host) {
        host = host?.Trim();
        if (String.IsNullOrEmpty(host)) return false;
        if (String.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)) return true;

        IPAddress[] addresses;
        if (IPAddress.TryParse(host, out IPAddress address)) {
            addresses = [address];
        }
        else {
            try {
                addresses = Dns.GetHostAddresses(host);
            }
            catch (Exception ex) when (ex is SocketException or ArgumentException) {
                return false;
            }
        }

        HashSet<IPAddress> local = NetworkInterface.GetAllNetworkInterfaces()
            .SelectMany(adapter => adapter.GetIPProperties().UnicastAddresses)
            .Select(unicast => Unscoped(unicast.Address))
            .ToHashSet();

        return addresses.Select(Unscoped).Any(entry => IPAddress.IsLoopback(entry) || entry.Equals(IPAddress.Any) || entry.Equals(IPAddress.IPv6Any) || local.Contains(entry));
    }

    //An address as a plain IPv4 or IPv6 one, without an IPv6 scope, to compare it with the server's own.
    private static IPAddress Unscoped(IPAddress address) {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        return new IPAddress(address.GetAddressBytes());
    }
}
