using System.Threading.Tasks;
using Protest.Tools;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace Protest.Protocols;

//SSH for A.R.E.S.: one command over a command channel, with a clean output and exit code, or a shell session.
internal static partial class Ssh {

    private static ConnectionInfo Connection(string host, int port, string username, AuthenticationMethod[] methods) =>
        new ConnectionInfo(host, port, username, methods) { Timeout = TimeSpan.FromSeconds(15) };

    internal static RemoteSession.CommandResult Run(string host, int port, string username, AuthenticationMethod[] methods, string command, int timeout, string owner, string device) {
        string origin = RemoteSession.AresOrigin(owner);
        Logger.Action(origin, "Remote-access", $"Run on SSH {username}@{host}:{port}: {command}");

        using SshClient ssh = new SshClient(Connection(host, port, username, methods));
        ssh.Connect();

        using SshCommand ssh_command = ssh.CreateCommand(command);
        ssh_command.CommandTimeout = TimeSpan.FromMilliseconds(timeout);

        bool timedOut = false;
        try {
            ssh_command.Execute();
        }
        catch (SshOperationTimeoutException) {
            timedOut = true;
        }

        string output = $"{ssh_command.Result}{ssh_command.Error}";
        int? exitCode = timedOut ? null : ssh_command.ExitStatus;

        try {
            ssh.Disconnect();
        }
        catch (Exception ex) {
            Logger.Debug(ex);
        }

        RemoteSession.RecordTranscript("ssh", host, port, origin, command, output, device);
        return new RemoteSession.CommandResult(exitCode, timedOut, output);
    }

    internal static RemoteSession.Session Open(string host, int port, string username, AuthenticationMethod[] methods, string owner, string device) {
        RemoteSession.EnsureRoom(owner);

        SshClient ssh = new SshClient(Connection(host, port, username, methods));
        ShellStream shell;
        try {
            ssh.Connect();
            shell = ssh.CreateShellStream("xterm", Terminal.DEFAULT_COLS, Terminal.DEFAULT_ROWS, 800, 600, 4096);
        }
        catch {
            ssh.Dispose();
            throw;
        }

        RemoteSession.Channel channel = new RemoteSession.Channel {
            Output = shell,
            Write  = bytes => {
                shell.Write(bytes.ToArray(), 0, bytes.Length);
                shell.Flush();
                return Task.CompletedTask;
            },
            Resize = (cols, rows) => shell.ChangeWindowSize((uint)cols, (uint)rows, 0, 0),
            Close  = () => {
                shell.Dispose();
                try { ssh.Disconnect(); } catch { }
                ssh.Dispose();
            },
            Filter = (buffer, count) => count == 1 && buffer[0] == 0 ? 0 : count //keep-alive
        };

        return RemoteSession.Open("ssh", $"SSH {username}@{host}:{port}", owner, channel,
            SessionRecording.Start("ssh", host, port, device, RemoteSession.AresOrigin(owner)));
    }
}
