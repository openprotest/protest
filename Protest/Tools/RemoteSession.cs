using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Protest.Http;
using Porta.Pty;

namespace Protest.Tools;

//The sessions A.R.E.S. opens for a user: a local shell, SSH, a remote shell, telnet or a serial console. A session stays open until
//A.R.E.S. or the user closes it, or the other end does. The user can take it over in its window and type in it too: A.R.E.S. keeps
//its access and reads what they typed. Closing the window closes the session.
//Credentials never pass through the model, each kind of session finds its own on the server.
//The logs have a session's connection alone: opening it, or failing to, and closing it. What is done in it goes to its recording,
//while session recording is on.
internal static partial class RemoteSession {
    internal const int MAX_SESSIONS_PER_USER = 5;
    private const int MAX_REPLAY_BYTES = 256 * 1024; //what a take-over shows of the session so far
    private const int QUIET_MILLISECONDS = 800;      //a read ends once the output stops this long at a prompt
    private const int PAUSE_MILLISECONDS = 3000;     //or this long anywhere else, as a command can pause before it prints

    internal enum State : byte { Open, TakenOver, Closed } //TakenOver: open, and in a window too

    internal sealed record CommandResult(int? ExitCode, bool TimedOut, string Output);

    //What a kind of session does with its connection. Filter, when set, takes protocol bytes out of what is read and returns how many are left.
    //Enter is what pressing Enter sends: a carriage return for terminals, with a line feed for telnet.
    internal sealed class Channel {
        public string Enter = "\r";
        public Stream Output;
        public Func<ReadOnlyMemory<byte>, Task> Write;
        public Action<int, int> Resize;
        public Action Close;
        public Func<byte[], int, int> Filter;
    }

    //Kind is the window that takes it over: terminal, ssh, winrm, telnet or serial. Target names it in the log.
    internal sealed class Session(string kind, string target, string owner, Channel channel, Protocols.SessionRecording recording) {
        internal readonly string Id = Guid.NewGuid().ToString();
        internal readonly long Opened = Environment.TickCount64;
        internal readonly string Kind = kind;
        internal readonly string Target = target;
        internal readonly string Owner = owner;
        internal readonly Channel Channel = channel;
        internal readonly Protocols.SessionRecording Recording = recording;
        internal readonly Lock Gate = new Lock();
        internal readonly SemaphoreSlim SendLock = new SemaphoreSlim(1, 1); //output to the taking over window, in order
        internal readonly List<byte> Output = new List<byte>(); //the newest output, at most MAX_REPLAY_BYTES
        internal long Dropped;    //bytes dropped from the start of Output
        internal long Read;       //what A.R.E.S. has read, counted from the start of the session
        internal long LastOutput; //Environment.TickCount64
        internal State State;
        internal WebSocket Attached;
        internal byte[] Carry = [];  //the start of a character split between chunks, for the window
        internal TaskCompletionSource Changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        internal State CurrentState {
            get { lock (Gate) return State; }
        }
    }

    private static readonly ConcurrentDictionary<string, Session> sessions = new ConcurrentDictionary<string, Session>();

    internal static string AresOrigin(string username) => $"A.R.E.S. o/b/o {username}";

    //A connection that could not be opened, and why. Its error goes on to A.R.E.S.
    internal static void LogFailure(string origin, string target, Exception ex) =>
        Logger.Action(origin, "Remote-access", $"Open {target} failed: {ex.Message}");

    internal static void EnsureRoom(string owner) {
        if (sessions.Values.Count(session => session.Owner == owner && session.CurrentState == State.Open) >= MAX_SESSIONS_PER_USER) {
            throw new InvalidOperationException($"There are already {MAX_SESSIONS_PER_USER} open A.R.E.S. sessions. Close one first.");
        }
    }

    internal static Session Open(string kind, string target, string owner, Channel channel, Protocols.SessionRecording recording) {
        Session session = new Session(kind, target, owner, channel, recording);
        sessions[session.Id] = session;
        _ = Task.Run(() => PumpAsync(session));

        Logger.Action(AresOrigin(owner), "Remote-access", $"Open {target}");
        return session;
    }

    internal static Channel PtyChannel(IPtyConnection pty) => new Channel {
        Output = pty.ReaderStream,
        Write  = async bytes => {
            await pty.WriterStream.WriteAsync(bytes);
            await pty.WriterStream.FlushAsync();
        },
        Resize = (cols, rows) => pty.Resize(cols, rows),
        Close  = () => {
            try { pty.Kill(); } catch { }
        }
    };

    //The owner's sessions of a kind that are still open, the oldest first.
    internal static Session[] List(string owner, string kind) =>
        sessions.Values
            .Where(session => session.Owner == owner && session.Kind == kind && session.CurrentState != State.Closed)
            .OrderBy(session => session.Opened)
            .ToArray();

    //Only the session's owner finds it.
    internal static Session Find(string id, string owner) =>
        id is not null && sessions.TryGetValue(id, out Session session) && session.Owner == owner ? session : null;

    private static async Task PumpAsync(Session session) {
        byte[] buffer = new byte[4096];

        try {
            while (true) {
                int count = await session.Channel.Output.ReadAsync(buffer);
                if (count == 0) break;

                if (session.Channel.Filter is not null) {
                    count = session.Channel.Filter(buffer, count);
                    if (count == 0) continue;
                }

                session.Recording?.WriteVideo(buffer, count);

                WebSocket attached;
                lock (session.Gate) {
                    session.Output.AddRange(new ArraySegment<byte>(buffer, 0, count));
                    if (session.Output.Count > MAX_REPLAY_BYTES) {
                        int drop = session.Output.Count - MAX_REPLAY_BYTES;
                        session.Output.RemoveRange(0, drop);
                        session.Dropped += drop;
                    }

                    session.LastOutput = Environment.TickCount64;
                    attached = session.Attached;
                    Signal(session);
                }

                if (attached is not null) {
                    await SendToWindowAsync(session, attached, buffer.AsSpan(0, count).ToArray());
                }
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException or InvalidOperationException or TimeoutException) { }
        catch (Exception ex) {
            Logger.Error(ex);
        }
        finally {
            End(session);
        }
    }

    //A window drops a connection on a text message that is not valid UTF-8: a character split between chunks waits for the rest.
    private static async Task SendToWindowAsync(Session session, WebSocket ws, byte[] data) {
        await session.SendLock.WaitAsync();
        try {
            byte[] bytes = [..session.Carry, ..data];
            int length = CompleteUtf8Length(bytes);
            session.Carry = bytes[length..];

            if (length > 0 && ws.State == WebSocketState.Open) {
                await ws.SendAsync(new ArraySegment<byte>(bytes, 0, length), WebSocketMessageType.Text, true, CancellationToken.None);
            }
        }
        catch (Exception ex) when (ex is WebSocketException or ObjectDisposedException) { }
        finally {
            session.SendLock.Release();
        }
    }

    //Callers hold the gate.
    private static void Signal(Session session) {
        TaskCompletionSource changed = session.Changed;
        session.Changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        changed.TrySetResult();
    }

    //Closes the connection, once, however it ends: A.R.E.S., the user, the other end, or the taking over window closing.
    //It is logged once, as the user when they close it, else as A.R.E.S.: the window that took it over logs nothing of its own.
    internal static void End(Session session, string principal = null) {
        WebSocket attached;
        lock (session.Gate) {
            if (session.State == State.Closed) return;
            session.State = State.Closed;
            attached = session.Attached;
            Signal(session);
        }

        sessions.TryRemove(session.Id, out _);
        session.Recording?.Stop();

        try {
            session.Channel.Close();
        }
        catch (Exception ex) {
            Logger.Debug(ex);
        }

        Logger.Action(principal ?? AresOrigin(session.Owner), "Remote-access", $"Close {session.Target}");

        if (attached?.State == WebSocketState.Open) {
            _ = attached.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, String.Empty, CancellationToken.None).ContinueWith(_ => { }, TaskScheduler.Default);
        }
    }

    internal static async Task SendAsync(Session session, string input, bool interrupt) {
        string enter = session.Channel.Enter;
        await WriteAsync(session, interrupt ? [3] : Encoding.UTF8.GetBytes(input.ReplaceLineEndings(enter) + enter));
    }

    //Types the bytes as they are, such as a login the server answers itself.
    internal static async Task WriteAsync(Session session, byte[] bytes) {
        session.Recording?.MarkInteracted();
        await session.Channel.Write(bytes);
    }

    //Waits for output that came since then, such as since input was typed, and until it stops for a moment, or for wait at most,
    //and returns what A.R.E.S. has not read yet, older output included. Output that does not end at a prompt has to stop for longer:
    //a command can pause before it prints, after its echo. Running is true when the wait ran out first, or the output stopped
    //without a prompt: the command may still be printing, not have printed yet, or wait for input.
    internal static async Task<(string output, bool running, bool closed)> ReadAsync(Session session, TimeSpan wait, long since = 0) {
        long deadline = Environment.TickCount64 + (long)wait.TotalMilliseconds;
        bool running;

        while (true) {
            Task changed;
            bool fresh, closed;
            long last;
            string tail;
            lock (session.Gate) {
                changed = session.Changed.Task;
                fresh = session.Dropped + session.Output.Count > session.Read && session.LastOutput >= since;
                closed = session.State == State.Closed;
                last = session.LastOutput;
                tail = fresh ? Tail(session) : null;
            }

            long now = Environment.TickCount64;
            if (closed) { running = false; break; }

            bool prompt = fresh && EndsAtPrompt(tail);
            long quiet = prompt ? QUIET_MILLISECONDS : PAUSE_MILLISECONDS;
            if (fresh && now - last >= quiet) { running = !prompt; break; }
            if (now >= deadline) { running = true; break; }

            long until = fresh ? Math.Min(deadline, last + quiet) : deadline;
            await Task.WhenAny(changed, Task.Delay(TimeSpan.FromMilliseconds(Math.Max(1, until - now))));
        }

        lock (session.Gate) {
            long from = Math.Max(session.Read, session.Dropped);
            int start = (int)(from - session.Dropped);
            byte[] bytes = session.Output.GetRange(start, session.Output.Count - start).ToArray();
            int length = CompleteUtf8Length(bytes); //the rest of a character split between reads comes with the next one
            session.Read = from + length;
            return (Encoding.UTF8.GetString(bytes, 0, length), running, session.State == State.Closed);
        }
    }

    //Waits until the last line of the output, as plain text, matches, for a login prompt. It does not count as read.
    internal static async Task<bool> WaitForAsync(Session session, Regex pattern, TimeSpan wait) {
        long deadline = Environment.TickCount64 + (long)wait.TotalMilliseconds;

        while (true) {
            Task changed;
            string tail;
            lock (session.Gate) {
                if (session.State == State.Closed) return false;
                changed = session.Changed.Task;
                tail = Tail(session);
            }

            if (pattern.IsMatch(PlainText(tail).TrimEnd('\n').Split('\n')[^1])) return true;

            long now = Environment.TickCount64;
            if (now >= deadline) return false;
            await Task.WhenAny(changed, Task.Delay(TimeSpan.FromMilliseconds(deadline - now)));
        }
    }

    //The end of the output, for its last line. Callers hold the gate.
    private static string Tail(Session session) {
        int start = Math.Max(0, session.Output.Count - 256);
        return Encoding.UTF8.GetString(session.Output.GetRange(start, session.Output.Count - start).ToArray());
    }

    //A prompt ends in a sign, such as $, #, %, >, : or a dot, where the cursor waits. A word or an empty line, as after an echo, does not end one.
    internal static bool EndsAtPrompt(string tail) {
        string line = PlainText(tail).Split('\n')[^1].TrimEnd();
        return line.Length > 0 && !Char.IsLetterOrDigit(line[^1]);
    }

    private static int CompleteUtf8Length(byte[] bytes) {
        for (int i = bytes.Length - 1, back = 0; i >= 0 && back < 4; i--, back++) {
            byte b = bytes[i];
            if ((b & 0xC0) == 0x80) continue; //continuation byte
            int size = b < 0x80 ? 1 : (b & 0xE0) == 0xC0 ? 2 : (b & 0xF0) == 0xE0 ? 3 : (b & 0xF8) == 0xF0 ? 4 : 1;
            return i + size <= bytes.Length ? bytes.Length : i;
        }
        return bytes.Length;
    }

    //The window takes the session over: it sees the output so far, then types into the same connection, alongside A.R.E.S.
    //One window at a time, of the session's own kind, through its own route and its permission.
    internal static async Task TakeOverAsync(HttpListenerContext ctx, WebSocket ws, string id, string principal, string kind, string wsPath) {
        Session session = Find(id, principal);
        byte[] replay = null;

        if (session?.Kind == kind) {
            await session.SendLock.WaitAsync();
            try {
                lock (session.Gate) {
                    if (session.State == State.Open) {
                        session.State = State.TakenOver;
                        session.Attached = ws;
                        replay = session.Output.ToArray();
                        Signal(session);
                    }
                }

                if (replay is not null) {
                    //the replay starts at a character and ends at one
                    int start = 0;
                    while (start < replay.Length && (replay[start] & 0xC0) == 0x80) start++;
                    int length = CompleteUtf8Length(replay);
                    session.Carry = replay[length..];

                    await WebSocketHelper.WsWriteText(ws, $"{{\"connected\":true,\"sessionRecording\":{(session.Recording is not null ? "true" : "false")}}}");
                    if (length > start) {
                        await ws.SendAsync(new ArraySegment<byte>(replay, start, length - start), WebSocketMessageType.Text, true, CancellationToken.None);
                    }
                }
            }
            catch (Exception ex) when (ex is WebSocketException or ObjectDisposedException) { }
            finally {
                session.SendLock.Release();
            }
        }

        if (replay is null) {
            await WebSocketHelper.WsWriteText(ws, "{\"error\":\"This A.R.E.S. session is no longer open.\"}");
            await Terminal.CloseWebSocket(ws);
            return;
        }

        Logger.Action(principal, "Remote-access", $"Take over {session.Target} from A.R.E.S.");

        byte[] buffer = new byte[4096];
        try {
            while (ws.State == WebSocketState.Open) {
                WebSocketReceiveResult result = await ws.ReceiveAsync(buffer, CancellationToken.None);
                if (result.MessageType == WebSocketMessageType.Close) break;
                if (!Auth.IsAuthenticatedAndAuthorized(ctx, wsPath)) break;
                if (TryResize(session, buffer, result.Count)) continue;

                session.Recording?.MarkInteracted();
                await session.Channel.Write(buffer.AsMemory(0, result.Count));
            }
        }
        catch (Exception ex) when (ex is WebSocketException or ObjectDisposedException or IOException or OperationCanceledException or InvalidOperationException) { }

        End(session, principal);
        await Terminal.CloseWebSocket(ws);
    }

    private static bool TryResize(Session session, byte[] buffer, int count) {
        if (count >= 100 || count == 0 || buffer[0] != '{') return false;

        try {
            using JsonDocument document = JsonDocument.Parse(buffer.AsMemory(0, count));
            if (!document.RootElement.TryGetProperty("cols", out JsonElement cols) || !document.RootElement.TryGetProperty("rows", out JsonElement rows)) return false;
            session.Channel.Resize?.Invoke(Math.Max(1, cols.GetInt32()), Math.Max(1, rows.GetInt32()));
            return true;
        }
        catch {
            return false;
        }
    }

    //The window route of each kind of session.
    internal static string WindowPath(string kind) => kind switch {
        "terminal" => "/ws/terminal",
        "ssh"      => "/ws/ssh",
        "winrm"    => "/ws/winrm",
        "telnet"   => "/ws/telnet",
        "serial"   => "/ws/serial",
        _          => null
    };

    //The chat's close button. Only the owner closes a session, with the permission of its kind. A window that took it over closes with it.
    public static byte[] CloseHandler(HttpListenerContext ctx) {
        string principal = Auth.GetPrincipal(ctx);
        if (principal is null) return Data.CODE_NOT_FOUND.Array;

        Session session = Find(ctx.Request.QueryString["id"], principal);
        bool closed = session is not null && session.CurrentState != State.Closed && Auth.IsAuthorized(ctx, WindowPath(session.Kind));
        if (closed) End(session, principal);

        return JsonSerializer.SerializeToUtf8Bytes(new { closed });
    }

    //The chat asks once, when it shows a conversation, which of its sessions are still open: open, takenover,
    //or closed for one that ended, or that is not the user's.
    public static byte[] StateHandler(HttpListenerContext ctx) {
        string principal = Auth.GetPrincipal(ctx);
        if (principal is null) return Data.CODE_NOT_FOUND.Array;

        string[] ids = (ctx.Request.QueryString["ids"] ?? String.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Dictionary<string, string> states = ids.Distinct().Take(200).ToDictionary(id => id, id => Find(id, principal)?.CurrentState switch {
            State.Open      => "open",
            State.TakenOver => "takenover",
            _               => "closed"
        });

        return JsonSerializer.SerializeToUtf8Bytes(states);
    }

    //A command in a process without a terminal: its input is closed, so it can not wait for an answer.
    //Long output keeps its start and its end. It is logged like a session that opens and closes, its transcript is recorded like one.
    internal static CommandResult RunProcess(ProcessStartInfo info, int timeout, string origin, string target, string command, string recordingKind, string recordingHost, int recordingPort = 0) {
        info.RedirectStandardInput  = true;
        info.RedirectStandardOutput = true;
        info.RedirectStandardError  = true;
        info.UseShellExecute        = false;
        info.CreateNoWindow         = true;
        info.StandardOutputEncoding = Encoding.UTF8;
        info.StandardErrorEncoding  = Encoding.UTF8;

        CappedText output = new CappedText(4_000, 12_000);
        using Process process = new Process { StartInfo = info };
        process.OutputDataReceived += (_, e) => { if (e.Data is not null) output.Append(e.Data + "\n"); };
        process.ErrorDataReceived  += (_, e) => { if (e.Data is not null) output.Append(e.Data + "\n"); };

        try {
            process.Start();
        }
        catch (Exception ex) {
            LogFailure(origin, target, ex);
            throw;
        }

        Logger.Action(origin, "Remote-access", $"Open {target}");
        process.StandardInput.Close();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        bool exited = process.WaitForExit(timeout);
        if (exited) {
            process.WaitForExit(); //the rest of the output
        }
        else {
            try {
                process.Kill(true);
            }
            catch (Exception ex) {
                Logger.Debug(ex);
            }
        }

        Logger.Action(origin, "Remote-access", $"Close {target}");

        string text = output.ToString();
        RecordTranscript(recordingKind, recordingHost, recordingPort, origin, command, text);
        return new CommandResult(exited ? process.ExitCode : null, !exited, text);
    }

    internal static void RecordTranscript(string kind, string host, int port, string origin, string command, string output, string device = null) {
        Protocols.SessionRecording recording = Protocols.SessionRecording.Start(kind, host, port, device, origin);
        if (recording is null) return;

        byte[] transcript = Encoding.UTF8.GetBytes($"$ {command}\r\n{output.ReplaceLineEndings("\r\n")}");
        recording.MarkInteracted();
        recording.WriteVideo(transcript, transcript.Length);
        recording.Stop();
    }

    //The text as a terminal would show it: without escape sequences, with backspaces applied, the part of a line a carriage return
    //wrote over left out, and without the other control characters.
    [GeneratedRegex(@"\x1B\][^\x07\x1B]*(?:\x07|\x1B\\)|\x1B\[[0-?]*[ -/]*[@-~]|\x1B[ -/]*[0-~]")]
    private static partial Regex EscapeSequences();

    [GeneratedRegex(@"[\x00-\x07\x0B\x0C\x0E-\x1F\x7F]")]
    private static partial Regex ControlCharacters();

    internal static string PlainText(string text) {
        string[] lines = EscapeSequences().Replace(text, String.Empty).Split('\n');
        StringBuilder builder = new StringBuilder();

        for (int i = 0; i < lines.Length; i++) {
            string line = lines[i].TrimEnd('\r');
            int carriage = line.LastIndexOf('\r');
            if (carriage >= 0) line = line[(carriage + 1)..];

            builder.Clear();
            foreach (char c in line) {
                if (c != '\b') builder.Append(c);
                else if (builder.Length > 0) builder.Length--;
            }

            lines[i] = ControlCharacters().Replace(builder.ToString(), String.Empty);
        }
        return String.Join('\n', lines);
    }

    //Keeps the start and the end of long output, and says how much was left out between them.
    internal static string Shorten(string text, int head, int tail) =>
        text.Length <= head + tail ? text : $"{text[..head]}\n[... {text.Length - head - tail} characters left out ...]\n{text[^tail..]}";

    internal sealed class CappedText(int head, int tail) {
        private readonly StringBuilder start = new StringBuilder();
        private readonly StringBuilder end = new StringBuilder();
        private long skipped;

        public void Append(string text) {
            lock (start) {
                int room = Math.Min(head - start.Length, text.Length);
                if (room > 0) {
                    start.Append(text, 0, room);
                    text = text[room..];
                }

                end.Append(text);
                if (end.Length > tail * 2) {
                    int drop = end.Length - tail;
                    end.Remove(0, drop);
                    skipped += drop;
                }
            }
        }

        public override string ToString() {
            lock (start) {
                long left = skipped + Math.Max(0, end.Length - tail);
                string last = end.Length > tail ? end.ToString(end.Length - tail, tail) : end.ToString();
                return left > 0 ? $"{start}\n[... {left} characters left out ...]\n{last}" : $"{start}{last}";
            }
        }
    }
}
