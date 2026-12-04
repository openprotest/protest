using System.Threading;
using System.Threading.Tasks;
using Protest.Tools;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace Protest.Protocols;

//SSH for A.R.E.S.: one command over a command channel, with a clean output and exit code, or a shell session.
internal static partial class Ssh {

    private static ConnectionInfo Connection(string host, int port, string username, AuthenticationMethod[] methods) =>
        new ConnectionInfo(host, port, username, methods) { Timeout = TimeSpan.FromSeconds(15) };

    //token stops the command, with a signal to its process: what it printed is recorded all the same, and the call throws.
    internal static RemoteSession.CommandResult Run(string host, int port, string username, AuthenticationMethod[] methods, string command, int timeout, string owner, string device, CancellationToken token = default) {
        //logged like a session that opens and closes, the command and its output go to the recording
        string origin = RemoteSession.AresOrigin(owner);
        string target = $"SSH {username}@{host}:{port}";

        using SshClient ssh = new SshClient(Connection(host, port, username, methods));
        try {
            SshHostKeys.Connect(ssh, host, port, origin);
        }
        catch (Exception ex) {
            RemoteSession.LogFailure(origin, target, ex);
            throw;
        }

        Logger.Action(origin, "Remote-access", $"Open {target}");

        bool timedOut = false, stopped = false;
        string output;
        int? exitCode;
        try {
            using SshCommand ssh_command = ssh.CreateCommand(command);
            ssh_command.CommandTimeout = TimeSpan.FromMilliseconds(timeout);

            try {
                ssh_command.ExecuteAsync(token).GetAwaiter().GetResult();
            }
            catch (SshOperationTimeoutException) {
                timedOut = true;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) {
                stopped = true;
            }

            output = $"{ssh_command.Result}{ssh_command.Error}";
            exitCode = timedOut || stopped ? null : ssh_command.ExitStatus;
        }
        finally { //also when the connection drops during the command
            try {
                ssh.Disconnect();
            }
            catch (Exception ex) {
                Logger.Debug(ex);
            }

            Logger.Action(origin, "Remote-access", $"Close {target}");
        }

        RemoteSession.RecordTranscript("ssh", host, port, origin, command, output, device);
        if (stopped) throw new OperationCanceledException(token);
        return new RemoteSession.CommandResult(exitCode, timedOut, output);
    }

    internal static RemoteSession.Session Open(string host, int port, string username, AuthenticationMethod[] methods, string owner, string device) {
        RemoteSession.EnsureRoom(owner);
        string target = $"SSH {username}@{host}:{port}";

        SshClient ssh = new SshClient(Connection(host, port, username, methods));
        ShellStream shell;
        try {
            SshHostKeys.Connect(ssh, host, port, RemoteSession.AresOrigin(owner));
            shell = ssh.CreateShellStream("xterm", Terminal.DEFAULT_COLS, Terminal.DEFAULT_ROWS, 800, 600, 4096);
        }
        catch (Exception ex) {
            ssh.Dispose();
            RemoteSession.LogFailure(RemoteSession.AresOrigin(owner), target, ex);
            throw;
        }

        return RemoteSession.Open("ssh", target, owner, ShellChannel(ssh, shell),
            SessionRecording.Start("ssh", host, port, device, RemoteSession.AresOrigin(owner)));
    }

    //A shell's session, of A.R.E.S. or of the SSH window. Closing it disconnects.
    internal static RemoteSession.Channel ShellChannel(SshClient ssh, ShellStream shell) => new RemoteSession.Channel {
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
}
