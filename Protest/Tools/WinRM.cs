using System.Diagnostics;
using System.IO;
using System.Net;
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
        Terminal.RunPtyAsync(ctx, ws, origin, SessionOptions(host), "/ws/winrm", $"Open remote shell to {host}", "winrm", host, 0, null);

    //A.R.E.S.: the remote shell of the Remote shell window, as the account Pro-test runs as.
    [SupportedOSPlatform("windows")]
    internal static async Task<RemoteSession.Session> OpenAsync(string host, string owner) {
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

    //One command through Invoke-Command. The command reaches the script as a string literal, so no quoting of it changes the script.
    [SupportedOSPlatform("windows")]
    internal static RemoteSession.CommandResult Run(string host, string command, int timeout, string owner) {
        string script = $"$ErrorActionPreference = 'Stop'; try {{ Invoke-Command -ComputerName '{host}' -ScriptBlock ([scriptblock]::Create('{command.Replace("'", "''")}')); exit 0 }} catch {{ Write-Error $_; exit 1 }}";
        ProcessStartInfo info = new ProcessStartInfo(PowerShell) {
            Arguments        = $"-NoLogo -NoProfile -NonInteractive -EncodedCommand {Convert.ToBase64String(Encoding.Unicode.GetBytes(script))}",
            WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
        };

        return RemoteSession.RunProcess(info, timeout, RemoteSession.AresOrigin(owner), $"remote shell to {host}", command, "winrm", host);
    }
}
