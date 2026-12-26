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

//The sessions of a user's shells: a local shell, SSH, a remote shell, telnet or a serial console. A.R.E.S. opens some, the user
//opens the others in their windows, and A.R.E.S. can use those too. A session stays open until A.R.E.S. or the user closes it, or
//the other end does, and only the user closes one they opened. One A.R.E.S. left at its prompt also closes after a while without use,
//see IsIdle. The user can take one A.R.E.S. opened over in its window and type in it too: A.R.E.S. keeps its access and reads what
//they typed. Closing the window closes the session.
//Credentials never pass through the model, each kind of session finds its own on the server.
//The logs have a session's connection alone: opening it, or failing to, and closing it. What is done in it goes to its recording,
//while session recording is on.
internal static partial class RemoteSession {
    internal const int MAX_SESSIONS_PER_USER = 5;
    internal const int IDLE_MINUTES = 10;            //how long a session A.R.E.S. left at its prompt stays open without use
    private const int MAX_REPLAY_BYTES = 256 * 1024; //what a take-over shows of the session so far
    private const int QUIET_MILLISECONDS = 800;      //a read ends once the output stops this long at a prompt
    private const int PAUSE_MILLISECONDS = 3000;     //or this long anywhere else, as a command can pause before it prints

    internal enum State : byte { Open, TakenOver, Closed } //TakenOver: open, and in a window too, as a session the user opened always is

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
    //Window is a session the user opened in their window, which A.R.E.S. found there.
    internal sealed class Session(string kind, string target, string owner, Channel channel, Protocols.SessionRecording recording, bool window = false) {
        internal readonly string Id = Guid.NewGuid().ToString();
        internal readonly long Opened = Environment.TickCount64;
        internal readonly string Kind = kind;
        internal readonly string Target = target;
        internal readonly string Owner = owner;
        internal readonly Channel Channel = channel;
        internal readonly Protocols.SessionRecording Recording = recording;
        internal readonly bool Window = window;
        internal readonly Lock Gate = new Lock();
        internal readonly SemaphoreSlim SendLock = new SemaphoreSlim(1, 1); //output to the taking over window, in order
        internal readonly List<byte> Output = new List<byte>(); //the newest output, at most MAX_REPLAY_BYTES
        internal long Dropped;    //bytes dropped from the start of Output
        internal long Read;       //what A.R.E.S. has read, counted from the start of the session
        internal long LastOutput; //Environment.TickCount64
        internal long Typed;      //where the output was when A.R.E.S. or the user last typed, counted as Read is
        internal State State;
        internal WebSocket Attached;
        internal HttpListenerContext WindowContext; //the window's request, whose user has to stay signed in to see the output
        internal int Controllers;    //the A.R.E.S. responses that work in the session now
        internal long LastUsed = Environment.TickCount64; //when a response last started or stopped working in it
        internal byte[] Carry = [];  //the start of a character split between chunks, for the window
        internal volatile int Cols = Terminal.DEFAULT_COLS, Rows = Terminal.DEFAULT_ROWS; //the screen its output is laid out on, as the window resizes it
        internal TaskCompletionSource Changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        internal State CurrentState {
            get { lock (Gate) return State; }
        }
    }

    private static readonly ConcurrentDictionary<string, Session> sessions = new ConcurrentDictionary<string, Session>();

    internal static string AresOrigin(string username) => $"ARES o/b/o {username}";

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
        _ = Task.Run(() => CloseIdleAsync(session));

        Logger.Action(AresOrigin(owner), "Remote-access", $"Open {target}");
        return session;
    }

    private static async Task CloseIdleAsync(Session session) {
        while (session.CurrentState != State.Closed) {
            await Task.Delay(TimeSpan.FromMinutes(1));
            EndIdle(session, Environment.TickCount64);
        }
    }

    //A session no response works in, whose shell waits at its prompt, with nothing printed and no use for IDLE_MINUTES. One in a window,
    //the user's own among them, is never idle, nor is one that shows anything else than a prompt: a command may still run in it.
    //Callers hold the gate.
    private static bool IsIdle(Session session, long now) =>
        session.State == State.Open && session.Controllers == 0
        && now - Math.Max(session.LastOutput, session.LastUsed) >= IDLE_MINUTES * 60_000L
        && AtPrompt(session);

    //Whether its shell waits at a prompt it printed after what was typed last: until then, a command that prints nothing yet may run.
    //Callers hold the gate.
    private static bool AtPrompt(Session session) => session.Dropped + session.Output.Count > session.Typed && IsShellPrompt(Tail(session));

    //An open session at its prompt, with nothing that A.R.E.S. has not read: there is nothing to wait for.
    internal static bool AtRest(Session session) {
        lock (session.Gate) {
            return session.State != State.Closed && session.Dropped + session.Output.Count <= session.Read && AtPrompt(session);
        }
    }

    //Stricter than EndsAtPrompt, which only ends a read: progress, such as 50%, Copying... or =====>, is not a shell's prompt.
    internal static bool IsShellPrompt(string tail) => ShellPrompt().IsMatch(PlainText(tail).Split('\n')[^1].TrimEnd());

    //user@host:~$, root#, PS C:\>, <switch>, host% and [switch]
    [GeneratedRegex(@"(?<![#=>\-])[$#>]$|(?<!\d\s?)%$|^\[[^\s=#>]+\]$")]
    private static partial Regex ShellPrompt();

    //Output that ends in a question, such as a login's, takes what is typed next as its answer.
    internal static bool AsksQuestion(string output) => PlainText(output).TrimEnd() is { Length: > 0 } text && text[^1] is ':' or '?';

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
                HttpListenerContext window;
                lock (session.Gate) {
                    session.Output.AddRange(new ArraySegment<byte>(buffer, 0, count));
                    if (session.Output.Count > MAX_REPLAY_BYTES) {
                        int drop = session.Output.Count - MAX_REPLAY_BYTES;
                        session.Output.RemoveRange(0, drop);
                        session.Dropped += drop;
                    }

                    session.LastOutput = Environment.TickCount64;
                    attached = session.Attached;
                    window = session.WindowContext;
                    Signal(session);
                }

                if (attached is not null) {
                    //the window's user signed out, or lost the permission: the session ends, as the window's connection did on its own
                    if (window is not null && !Auth.IsAuthenticatedAndAuthorized(window, WindowPath(session.Kind))) break;
                    await SendToWindowAsync(session, attached, buffer.AsSpan(0, count).ToArray());
                }
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException or InvalidOperationException or System.TimeoutException) { }
        catch (Exception ex) {
            Logger.Error(ex);
        }
        finally {
            End(session);
        }
    }

    //A character split between chunks waits for the rest.
    private static async Task SendToWindowAsync(Session session, WebSocket ws, byte[] data) {
        await session.SendLock.WaitAsync();
        try {
            byte[] bytes = [..session.Carry, ..data];
            int length = CompleteUtf8Length(bytes);
            session.Carry = bytes[length..];

            if (length > 0 && ws.State == WebSocketState.Open) {
                await SendTextAsync(ws, bytes, 0, length);
            }
        }
        catch (Exception ex) when (ex is WebSocketException or ObjectDisposedException) { }
        finally {
            session.SendLock.Release();
        }
    }

    //A window drops its connection on a text message that is not valid UTF-8, which a host or a serial port at the wrong speed can send:
    //such bytes show as the replacement character.
    private static Task SendTextAsync(WebSocket ws, byte[] bytes, int start, int length) {
        ReadOnlyMemory<byte> text = bytes.AsMemory(start, length);
        if (!System.Text.Unicode.Utf8.IsValid(text.Span)) text = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(text.Span));
        return ws.SendAsync(text, WebSocketMessageType.Text, true, CancellationToken.None).AsTask();
    }

    //A window's messages of its own go as binary, as the session's output is all text.
    private static readonly byte[] CONTROLLED = "{\"ares\":\"control\",\"controlled\":true}"u8.ToArray();
    private static readonly byte[] RELEASED   = "{\"ares\":\"control\",\"controlled\":false}"u8.ToArray();

    //An A.R.E.S. response that works in the session counts as one of its controllers, from its first call to it until it ends. While it
    //has any, its window shows "Controlled by A.R.E.S.".
    internal static void Control(Session session, bool take) {
        lock (session.Gate) {
            session.Controllers = Math.Max(0, session.Controllers + (take ? 1 : -1));
            session.LastUsed = Environment.TickCount64;
        }
        _ = SendControlAsync(session);
    }

    //The window is told the state as it is when the message goes, so two changes that cross leave it right.
    private static async Task SendControlAsync(Session session) {
        try {
            await session.SendLock.WaitAsync();
            try {
                WebSocket ws;
                bool controlled;
                lock (session.Gate) {
                    ws = session.Attached;
                    controlled = session.Controllers > 0;
                }

                if (ws?.State == WebSocketState.Open) {
                    await ws.SendAsync(controlled ? CONTROLLED : RELEASED, WebSocketMessageType.Binary, true, CancellationToken.None);
                }
            }
            finally {
                session.SendLock.Release();
            }
        }
        catch (Exception ex) when (ex is WebSocketException or ObjectDisposedException) { }
    }

    //Callers hold the gate.
    private static void Signal(Session session) {
        TaskCompletionSource changed = session.Changed;
        session.Changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        changed.TrySetResult();
    }

    //Closes the connection, once, however it ends: A.R.E.S., the user, the other end, or the taking over window closing.
    //It is logged once, as the user when they close it, else as A.R.E.S.: the window that took it over logs nothing of its own.
    //A session the user opened in their window is logged by the window's gateway, which logged its opening.
    internal static void End(Session session, string principal = null) => End(session, principal, null);

    //Closes the session if it is idle at that time, an Environment.TickCount64.
    internal static void EndIdle(Session session, long now) => End(session, null, now);

    private static void End(Session session, string principal, long? idleAt) {
        WebSocket attached;
        lock (session.Gate) {
            if (session.State == State.Closed) return;
            if (idleAt is long now && !IsIdle(session, now)) return; //checked with the state: a response can take it meanwhile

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

        if (!session.Window) Logger.Action(principal ?? AresOrigin(session.Owner), "Remote-access", $"Close {session.Target}");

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
        MarkTyped(session);
        await session.Channel.Write(bytes);
    }

    //By the output, not the clock: a quick command prints in the same step of the clock it was typed in.
    private static void MarkTyped(Session session) {
        lock (session.Gate) session.Typed = session.Dropped + session.Output.Count;
    }

    //Waits for output that came since then, such as since input was typed, and until it stops for a moment, or for wait at most,
    //and returns what A.R.E.S. has not read yet, older output included. Output that does not end at a prompt has to stop for longer:
    //a command can pause before it prints, after its echo. Running is true when the wait ran out first, or the output stopped
    //without a prompt: the command may still be printing, not have printed yet, or wait for input. It is not for a session that printed
    //nothing new and still waits at its prompt. token stops the wait, and the output stays to read.
    internal static async Task<(string output, bool running, bool closed)> ReadAsync(Session session, TimeSpan wait, long since = 0, CancellationToken token = default) {
        long deadline = Environment.TickCount64 + (long)wait.TotalMilliseconds;
        bool running;

        while (true) {
            token.ThrowIfCancellationRequested();
            Task changed;
            bool fresh, closed, resting;
            long last;
            string tail;
            lock (session.Gate) {
                changed = session.Changed.Task;
                fresh = session.Dropped + session.Output.Count > session.Read && session.LastOutput >= since;
                closed = session.State == State.Closed;
                last = session.LastOutput;
                tail = fresh ? Tail(session) : null;
                resting = !fresh && AtPrompt(session);
            }

            long now = Environment.TickCount64;
            if (closed) { running = false; break; }

            bool prompt = fresh && EndsAtPrompt(tail);
            long quiet = prompt ? QUIET_MILLISECONDS : PAUSE_MILLISECONDS;
            if (fresh && now - last >= quiet) { running = !prompt; break; }
            if (now >= deadline) { running = !resting; break; }

            long until = fresh ? Math.Min(deadline, last + quiet) : deadline;
            await Task.WhenAny(changed, Task.Delay(TimeSpan.FromMilliseconds(Math.Max(1, until - now)), token));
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

            if (pattern.IsMatch(PlainText(tail).TrimEnd('\n').Split('\n')[^1])) {
                return true;
            }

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
                bool controlled = false;
                lock (session.Gate) {
                    if (session.State == State.Open) {
                        session.State = State.TakenOver;
                        session.Attached = ws;
                        session.WindowContext = ctx;
                        replay = session.Output.ToArray();
                        controlled = session.Controllers > 0;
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
                    if (length > start) await SendTextAsync(ws, replay, start, length - start);
                    if (controlled) await ws.SendAsync(CONTROLLED, WebSocketMessageType.Binary, true, CancellationToken.None);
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
        await ServeWindowAsync(ctx, ws, session, principal, wsPath);
    }

    //A connection the user opens in their window is a session of theirs, in the window from the start, which A.R.E.S. can find and use
    //like one of its own, as the user sees. The window's gateway has connected it, and logs it as the user: it is not logged here.
    //opened ties the session to how its connection ends, such as a shell's process exiting. Returns once the session is closed.
    internal static async Task RunWindowAsync(HttpListenerContext ctx, WebSocket ws, string kind, string target, string owner, Channel channel, Protocols.SessionRecording recording, Action<Session> opened = null) {
        Session session = new Session(kind, target, owner, channel, recording, true) {
            State         = State.TakenOver,
            Attached      = ws,
            WindowContext = ctx
        };

        //before anything else is sent: the output, and A.R.E.S.'s control, which can come once the session is listed
        try {
            await WebSocketHelper.WsWriteText(ws, $"{{\"connected\":true,\"sessionRecording\":{(recording is not null ? "true" : "false")}}}");
        }
        catch (Exception ex) when (ex is WebSocketException or ObjectDisposedException) {
            End(session, owner);
            return;
        }

        sessions[session.Id] = session;
        opened?.Invoke(session);
        _ = Task.Run(() => PumpAsync(session));
        await ServeWindowAsync(ctx, ws, session, owner, WindowPath(kind));
    }

    //What the window types goes to the connection, alongside A.R.E.S., and its size lays the output out. Closing it closes the session.
    private static async Task ServeWindowAsync(HttpListenerContext ctx, WebSocket ws, Session session, string principal, string wsPath) {
        byte[] buffer = new byte[4096];
        try {
            while (ws.State == WebSocketState.Open) {
                WebSocketReceiveResult result = await ws.ReceiveAsync(buffer, CancellationToken.None);
                if (result.MessageType == WebSocketMessageType.Close) break;
                if (!Auth.IsAuthenticatedAndAuthorized(ctx, wsPath)) break;
                if (TryResize(session, buffer, result.Count)) continue;

                session.Recording?.MarkInteracted();
                MarkTyped(session);
                await session.Channel.Write(buffer.AsMemory(0, result.Count));
            }
        }
        catch (Exception ex) when (ex is WebSocketException or ObjectDisposedException or IOException or OperationCanceledException or InvalidOperationException or System.TimeoutException) { }

        End(session, principal);
        await Terminal.CloseWebSocket(ws);
    }

    private static bool TryResize(Session session, byte[] buffer, int count) {
        if (count >= 100 || count == 0 || buffer[0] != '{') return false;

        try {
            using JsonDocument document = JsonDocument.Parse(buffer.AsMemory(0, count));
            if (!document.RootElement.TryGetProperty("cols", out JsonElement cols) || !document.RootElement.TryGetProperty("rows", out JsonElement rows)) return false;
            int width = Math.Max(1, cols.GetInt32()), height = Math.Max(1, rows.GetInt32());
            session.Channel.Resize?.Invoke(width, height);

            if (session.Channel.Resize is not null) {
                session.Cols = width;
                session.Rows = height;
            }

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

        if (closed) {
            End(session, principal);
        }

        return JsonSerializer.SerializeToUtf8Bytes(new { closed });
    }

    //The chat asks once, when it shows a conversation, which of its sessions are still open: open, takenover, window for one the user
    //opened in their window, or closed for one that ended, or that is not the user's.
    public static byte[] StateHandler(HttpListenerContext ctx) {
        string principal = Auth.GetPrincipal(ctx);
        if (principal is null) return Data.CODE_NOT_FOUND.Array;

        string[] ids = (ctx.Request.QueryString["ids"] ?? String.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Dictionary<string, string> states = ids.Distinct().Take(200).ToDictionary(id => id, id => Find(id, principal) is Session session ? session.CurrentState switch {
            State.Open      => "open",
            State.TakenOver => session.Window ? "window" : "takenover",
            _               => "closed"
        } : "closed");

        return JsonSerializer.SerializeToUtf8Bytes(states);
    }

    //A command in a process without a terminal: its input is closed, so it can not wait for an answer.
    //Long output keeps its start and its end. It is logged like a session that opens and closes, its transcript is recorded like one.
    //token stops it: the process ends, what it printed is recorded all the same, and the call throws.
    internal static CommandResult RunProcess(ProcessStartInfo info, int timeout, string origin, string target, string command, string recordingKind, string recordingHost, int recordingPort = 0, CancellationToken token = default) {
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

        bool exited;
        using (token.Register(() => EndProcess(process))) {
            exited = process.WaitForExit(timeout) && !token.IsCancellationRequested;
        }

        if (exited) {
            process.WaitForExit(); //the rest of the output
        }
        else {
            EndProcess(process);
        }

        Logger.Action(origin, "Remote-access", $"Close {target}");

        string text = output.ToString();
        RecordTranscript(recordingKind, recordingHost, recordingPort, origin, command, text);
        token.ThrowIfCancellationRequested();
        return new CommandResult(exited ? process.ExitCode : null, !exited, text);
    }

    internal static void EndProcess(Process process) {
        try {
            process.Kill(true);
        }
        catch (Exception ex) {
            Logger.Debug(ex);
        }
    }

    internal static void RecordTranscript(string kind, string host, int port, string origin, string command, string output, string device = null) {
        Protocols.SessionRecording recording = Protocols.SessionRecording.Start(kind, host, port, device, origin);
        if (recording is null) return;

        byte[] transcript = Encoding.UTF8.GetBytes($"$ {command}\r\n{output.ReplaceLineEndings("\r\n")}");
        recording.MarkInteracted();
        recording.WriteVideo(transcript, transcript.Length);
        recording.Stop();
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
