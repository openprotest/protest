using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Protest.Tools;

namespace Protest.Protocols;

//Telnet for A.R.E.S.: a session, or one command in a short one. With a saved login the server answers the login prompts itself,
//so the password never reaches the model or the log.
internal static partial class Telnet {
    internal const byte IAC = 255, DONT = 254, DO = 253, WONT = 252, WILL = 251, SB = 250, SE = 240;
    internal const byte ECHO = 1, SUPPRESS_GO_AHEAD = 3, NAWS = 31;

    [GeneratedRegex(@"(?i)(login|user\s?name|password)\s*:\s*$")]
    private static partial Regex LoginPrompt();

    [GeneratedRegex(@"(?i)password\s*:\s*$")]
    private static partial Regex PasswordPrompt();

    //Takes the negotiation out of what the server sends and answers it: the server may echo and suppress go-ahead, every other option is refused,
    //so servers do not wait for a client that never answers. Each request is answered once, a sequence split between reads waits for the rest.
    //The window size is sent once the window has one, and the server's agreement to it, which may come after, is not refused.
    private sealed class Negotiation(Stream stream, Lock writeLock) {
        private readonly List<byte> pending = new List<byte>();
        private readonly HashSet<(byte, byte)> answered = new HashSet<(byte, byte)>();
        private bool nawsAnnounced; //guarded by writeLock

        public void Resize(int cols, int rows) {
            lock (writeLock) {
                SendWindowSize(stream, cols, rows, ref nawsAnnounced);
            }
        }

        private bool NawsAnnounced() {
            lock (writeLock) return nawsAnnounced;
        }

        public int Filter(byte[] buffer, int count) {
            byte[] input = [..pending, ..buffer.AsSpan(0, count)];
            pending.Clear();

            List<byte> reply = new List<byte>();
            int written = 0;

            for (int i = 0; i < input.Length; i++) {
                if (input[i] != IAC) {
                    buffer[written++] = input[i];
                    continue;
                }

                if (i + 1 >= input.Length) {
                    pending.AddRange(input[i..]);
                    break;
                }

                byte command = input[i + 1];
                if (command == IAC) { //an escaped data byte
                    buffer[written++] = IAC;
                    i++;
                }
                else if (command is DO or DONT or WILL or WONT) {
                    if (i + 2 >= input.Length) {
                        pending.AddRange(input[i..]);
                        break;
                    }

                    byte option = input[i + 2];
                    if (answered.Add((command, option))) {
                        if (command == DO && !(option == NAWS && NawsAnnounced())) reply.AddRange([IAC, WONT, option]);
                        else if (command == WILL) reply.AddRange([IAC, option is ECHO or SUPPRESS_GO_AHEAD ? DO : DONT, option]);
                    }
                    i += 2;
                }
                else if (command == SB) {
                    int end = -1;
                    for (int j = i + 2; j + 1 < input.Length; j++) {
                        if (input[j] == IAC && input[j + 1] == SE) { end = j + 1; break; }
                    }
                    if (end < 0) {
                        pending.AddRange(input[i..]);
                        break;
                    }
                    i = end;
                }
                else {
                    i++; //a command without an option
                }
            }

            if (reply.Count > 0) {
                lock (writeLock) {
                    stream.Write(reply.ToArray());
                }
            }

            return written;
        }
    }

    private static async Task<(TcpClient, NetworkStream)> ConnectAsync(string host, int port) {
        TcpClient client = new TcpClient();
        try {
            using CancellationTokenSource timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await client.ConnectAsync(host, port, timeout.Token);
            return (client, client.GetStream());
        }
        catch {
            client.Dispose();
            throw;
        }
    }

    internal static async Task<RemoteSession.Session> OpenAsync(string host, int port, string owner, string device, string username, string password) {
        RemoteSession.EnsureRoom(owner);
        string target = $"telnet {host}:{port}";

        TcpClient client;
        NetworkStream stream;
        try {
            (client, stream) = await ConnectAsync(host, port);
        }
        catch (Exception ex) {
            RemoteSession.LogFailure(RemoteSession.AresOrigin(owner), target, ex);
            throw;
        }

        RemoteSession.Session session = RemoteSession.Open("telnet", target, owner, Channel(client, stream),
            SessionRecording.Start("telnet", host, port, device, RemoteSession.AresOrigin(owner)));

        if (!String.IsNullOrEmpty(username) || !String.IsNullOrEmpty(password)) {
            await LogInAsync(session, username, password);
        }

        return session;
    }

    //A connection's session, of A.R.E.S. or of the Telnet window, with its negotiation answered.
    internal static RemoteSession.Channel Channel(TcpClient client, NetworkStream stream) {
        Lock writeLock = new Lock();
        Negotiation negotiation = new Negotiation(stream, writeLock);

        return new RemoteSession.Channel {
            Enter  = "\r\n",
            Output = stream,
            Write  = bytes => {
                lock (writeLock) {
                    stream.Write(bytes.Span);
                }
                return Task.CompletedTask;
            },
            Resize = negotiation.Resize,
            Close  = client.Close,
            Filter = negotiation.Filter
        };
    }

    //Answers a login prompt with the username, and a password prompt with the password. A server that asks for neither is left as it is.
    private static async Task LogInAsync(RemoteSession.Session session, string username, string password) {
        if (!await RemoteSession.WaitForAsync(session, LoginPrompt(), TimeSpan.FromSeconds(10))) return;

        if (!await RemoteSession.WaitForAsync(session, PasswordPrompt(), TimeSpan.Zero)) {
            if (String.IsNullOrEmpty(username)) return;
            await RemoteSession.WriteAsync(session, Encoding.UTF8.GetBytes($"{username}\r\n"));
            Logger.Action(RemoteSession.AresOrigin(session.Owner), "Remote-access", $"Log in to {session.Target} as {username}");

            if (!await RemoteSession.WaitForAsync(session, PasswordPrompt(), TimeSpan.FromSeconds(10))) return;
        }

        if (!String.IsNullOrEmpty(password)) {
            await RemoteSession.WriteAsync(session, Encoding.UTF8.GetBytes($"{password}\r\n"));
        }
    }
}
