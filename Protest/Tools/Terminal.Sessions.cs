using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Porta.Pty;

namespace Protest.Tools;

//The local shells A.R.E.S. runs for a user on the Pro-test server, as the account Pro-test runs as.
internal static partial class Terminal {

    //Pagers wait for keys: commands print everything at once instead.
    internal static readonly Dictionary<string, string> NO_PAGER = new Dictionary<string, string> {
        ["PAGER"]         = "cat",
        ["GIT_PAGER"]     = "cat",
        ["SYSTEMD_PAGER"] = ""
    };

    private static string Target => $"local shell ({Path.GetFileName(LocalShell())})";

    internal static RemoteSession.CommandResult RunCommand(string command, int timeout, string username, CancellationToken token = default) {
        ProcessStartInfo info = new ProcessStartInfo(LocalShell()) {
            WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
        };

        if (OperatingSystem.IsWindows()) {
            info.Arguments = $"/d /s /c \"chcp 65001>nul & {command}\"";
        }
        else {
            info.ArgumentList.Add("-l");
            info.ArgumentList.Add("-c");
            info.ArgumentList.Add(command);
            info.Environment["TERM"] = "dumb";

            foreach (KeyValuePair<string, string> pair in NO_PAGER) {
                info.Environment[pair.Key] = pair.Value;
            }
        }

        return RemoteSession.RunProcess(info, timeout, RemoteSession.AresOrigin(username), Target, command, "terminal", Environment.MachineName, token: token);
    }

    internal static async Task<RemoteSession.Session> OpenSessionAsync(string owner) {
        RemoteSession.EnsureRoom(owner);

        IPtyConnection pty;
        try {
            pty = await PtyProvider.SpawnAsync(LocalShellOptions(NO_PAGER), CancellationToken.None);
        }
        catch (Exception ex) {
            RemoteSession.LogFailure(RemoteSession.AresOrigin(owner), Target, ex);
            throw;
        }

        RemoteSession.Session session = RemoteSession.Open("terminal", Target, owner, RemoteSession.PtyChannel(pty),
            Protocols.SessionRecording.Start("terminal", Environment.MachineName, 0, null, RemoteSession.AresOrigin(owner)));

        pty.ProcessExited += (_, _) => RemoteSession.End(session);
        return session;
    }
}
