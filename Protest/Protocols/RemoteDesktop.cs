using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Protest.Tools;

namespace Protest.Protocols;

//The remote desktops a user has open in their RDP, VNC and RustDesk windows. Each protocol takes the same calls: take a screenshot,
//move the pointer, click, scroll, press keys and type. The window decodes the screen, so a screenshot is the picture it shows,
//asked for over the session's WebSocket. Input is written to the host by the gateway, in the protocol's own messages, as if the
//window sent it. Coordinates are the host's, the part of its screen a screenshot shows comes with it.
internal static class RemoteDesktop {
    internal const int SCREENSHOT_TIMEOUT = 10_000;
    internal const int MAX_SCROLL = 20; //wheel notches of one call
    internal const int MAX_PASTE = 20_000; //characters put on the host's clipboard at once

    private const int DRAG_STEPS = 10;      //moves between press and release, for the apps that follow the motion
    private const int DRAG_STEP_DELAY = 20; //ms between them, as a hand would take
    private const int PASTE_DELAY = 300;    //ms for the host to take the clipboard before the keys paste it

    //An outline's cells that differ by more than this much brightness count as changed, and an outline with fewer changed cells than this
    //is the same picture: a blinking caret or a ticking clock is not a change.
    private const int OUTLINE_CELL_CHANGE = 32;
    private const int OUTLINE_CHANGED_CELLS = 2;

    //An outline's size, as the windows draw it, the cells around a point that hold what is there, such as a button or a field,
    //and the part of all the cells that changes with a dialog or another page, and not with a line of typing.
    private const int OUTLINE_WIDTH = 160;
    private const int OUTLINE_HEIGHT = 90;
    private const int OUTLINE_NEAR_COLUMNS = 2;
    private const int OUTLINE_NEAR_ROWS = 1;
    private const int OUTLINE_MOVED_PART = 50; //one in so many

    private const long ARES_WINDOW_MEMORY = 24 * 60 * 60 * 1000; //ms an A.R.E.S. window is remembered once it has no session open

    internal enum Button : byte { Left, Right, Middle }

    //A screenshot as the window sends it: a JPEG or PNG data URL of the part of the host's screen at X, Y, of Width by Height.
    internal sealed record Screenshot(string Image, int X, int Y, int Width, int Height);

    //Whether two outlines, a small grey picture of the screen each, show a different screen.
    internal static bool Differs(byte[] a, byte[] b) {
        if (a is null || b is null || a.Length != b.Length) return true;

        int changed = 0;
        for (int i = 0; i < a.Length; i++) {
            if (Math.Abs(a[i] - b[i]) > OUTLINE_CELL_CHANGE && ++changed >= OUTLINE_CHANGED_CELLS) return true;
        }
        return false;
    }

    //Whether a point, given as parts of the screen's width and height, may show something else than it did in an earlier outline:
    //the screen changed around it, or much of it did. Without both outlines there is no telling, so it may.
    internal static bool Moved(byte[] before, byte[] now, double x, double y) {
        if (before is not { Length: OUTLINE_WIDTH * OUTLINE_HEIGHT } || now is not { Length: OUTLINE_WIDTH * OUTLINE_HEIGHT }) return true;

        int column = Math.Clamp((int)(x * OUTLINE_WIDTH), 0, OUTLINE_WIDTH - 1);
        int row = Math.Clamp((int)(y * OUTLINE_HEIGHT), 0, OUTLINE_HEIGHT - 1);
        int changed = 0, near = 0;

        for (int i = 0; i < now.Length; i++) {
            if (Math.Abs(before[i] - now[i]) <= OUTLINE_CELL_CHANGE) continue;

            changed++;
            if (Math.Abs(i % OUTLINE_WIDTH - column) <= OUTLINE_NEAR_COLUMNS && Math.Abs(i / OUTLINE_WIDTH - row) <= OUTLINE_NEAR_ROWS) {
                near++;
            }
        }

        return near >= OUTLINE_CHANGED_CELLS || changed >= now.Length / OUTLINE_MOVED_PART;
    }

    internal static readonly string[] MODIFIERS = ["ctrl", "shift", "alt", "meta"];

    //The names a key is given, by the name each protocol maps.
    private static readonly Dictionary<string, string> KEY_NAMES = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) {
        ["ctrl"]       = "ctrl",       ["control"]   = "ctrl",
        ["shift"]      = "shift",
        ["alt"]        = "alt",        ["option"]    = "alt",
        ["meta"]       = "meta",       ["win"]       = "meta",       ["windows"] = "meta", ["super"] = "meta", ["cmd"] = "meta", ["command"] = "meta",
        ["enter"]      = "enter",      ["return"]    = "enter",
        ["tab"]        = "tab",
        ["escape"]     = "escape",     ["esc"]       = "escape",
        ["backspace"]  = "backspace",
        ["delete"]     = "delete",     ["del"]       = "delete",
        ["insert"]     = "insert",     ["ins"]       = "insert",
        ["home"]       = "home",
        ["end"]        = "end",
        ["pageup"]     = "pageup",     ["pgup"]      = "pageup",
        ["pagedown"]   = "pagedown",   ["pgdn"]      = "pagedown",
        ["up"]         = "up",         ["arrowup"]   = "up",
        ["down"]       = "down",       ["arrowdown"] = "down",
        ["left"]       = "left",       ["arrowleft"] = "left",
        ["right"]      = "right",      ["arrowright"] = "right",
        ["space"]      = "space",      ["spacebar"]  = "space",
        ["printscreen"] = "printscreen", ["prtsc"]   = "printscreen", ["print"] = "printscreen",
        ["menu"]       = "menu",       ["apps"]      = "menu",       ["contextmenu"] = "menu",
        ["capslock"]   = "capslock",
        ["numlock"]    = "numlock",
        ["scrolllock"] = "scrolllock",
        ["pause"]      = "pause",
        ["plus"]       = "+",
        ["f1"] = "f1", ["f2"] = "f2", ["f3"] = "f3", ["f4"]  = "f4",  ["f5"]  = "f5",  ["f6"]  = "f6",
        ["f7"] = "f7", ["f8"] = "f8", ["f9"] = "f9", ["f10"] = "f10", ["f11"] = "f11", ["f12"] = "f12"
    };

    //Keys as they are given, such as "ctrl+alt+delete" or "tab tab enter": combinations separated by spaces, the keys of one by +.
    //Each key is a name, or a character in lower case. An unknown name throws, the caller tells the model.
    internal static string[][] ParseKeys(string keys) {
        string[] combinations = (keys ?? String.Empty).Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
        if (combinations.Length == 0) throw new ArgumentException("Give the keys to press, such as enter or ctrl+c.");

        return combinations.Select(combination => {
            //a + of its own is the key itself: "ctrl++", or "+" alone
            List<string> parts = combination == "+" ? ["+"] : combination.EndsWith("++") ? [.. combination[..^2].Split('+'), "+"] : [.. combination.Split('+')];
            return parts.Select(part =>
                part.Length == 0 ? throw new ArgumentException($"{combination} is not a key combination. Join keys with +, such as ctrl+c.")
                : KEY_NAMES.TryGetValue(part, out string name) ? name
                : part.EnumerateRunes().Count() == 1 ? part.ToLowerInvariant()
                : throw new ArgumentException($"{part} is not a key. Give a key's name, such as enter, tab, escape, f5 or ctrl, or a single character.")
            ).ToArray();
        }).ToArray();
    }

    internal static bool IsModifier(string key) => MODIFIERS.Contains(key);

    //A key that is a character: its code point, or null for a named key, as names are longer.
    internal static int? Character(string key) => key.EnumerateRunes().Count() == 1 ? key.EnumerateRunes().First().Value : null;

    //An open desktop of a protocol. The base sends the window its requests and takes its answers, the protocol writes the input.
    internal abstract class Session {
        private static int count;

        internal readonly string Id;
        internal readonly string Kind;   //rdp, vnc or rustdesk, the window's protocol
        internal readonly string Owner;
        internal readonly string Target; //how the logs name the host
        internal readonly long Opened = Environment.TickCount64;

        //Set by the gateway before the session opens: the device the window is for, and the request of the A.R.E.S. call that opened it.
        internal string Device;
        internal string Request;

        //The WebSocket takes one message at a time: the gateway's own and the requests here go through it in turn.
        internal readonly SemaphoreSlim SendLock = new SemaphoreSlim(1, 1);
        private readonly WebSocket ws;

        private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonElement>> requests = new ConcurrentDictionary<int, TaskCompletionSource<JsonElement>>();
        private int lastRequest;

        //The window's input is off, the user wants the session to themselves: input from here is refused too.
        internal volatile bool ViewOnly;

        private int controllers; //the A.R.E.S. responses that work in the window now

        protected Session(string kind, string owner, string target, WebSocket ws) {
            Id = $"{kind}-{Interlocked.Increment(ref count)}";
            Kind = kind;
            Owner = owner;
            Target = target;
            this.ws = ws;
        }

        //Why the host can not take input now, such as a session still connecting, or null when it can.
        protected abstract string Refusal { get; }

        //Whether the window takes text messages yet: one that does not would read them as the protocol's.
        protected virtual bool TakesText => true;

        //The protocol's messages for each call, in the host's coordinates, and how they are written.
        //A key the protocol has no code for throws an ArgumentException.
        protected abstract byte[][] Move(int x, int y);
        protected abstract byte[][] Click(int x, int y, Button button, int count);
        protected abstract byte[][] Scroll(int x, int y, int horizontal, int vertical);
        protected abstract byte[][] Keys(string[] combination);
        protected abstract byte[][] Text(string text);
        protected abstract Task WriteAsync(byte[][] messages, CancellationToken token);

        //A drag's parts: a button going down or up, and a move with it held.
        protected abstract byte[] Press(int x, int y, Button button, bool down);
        protected abstract byte[] Hold(int x, int y, Button button);

        //What pastes on the host, ctrl+v unless its protocol knows it is a Mac.
        internal virtual string[] PasteKeys => ["ctrl", "v"];

        //Input that changes something on the host marks the session's recording as interacted with.
        protected abstract void Interacted();

        internal string InputRefusal => ViewOnly
            ? "The user set this session to view only in its window. Ask them to turn view only off."
            : Refusal;

        //The same calls for every protocol. x and y are on the host's screen, scrolling is in notches: down and right are positive.
        internal Task MoveMouseAsync(int x, int y, CancellationToken token) => InputAsync(Move(x, y), false, token);
        internal Task ClickAsync(int x, int y, Button button, int count, CancellationToken token) => InputAsync(Click(x, y, button, Math.Clamp(count, 1, 3)), true, token);
        internal Task LeftClickAsync(int x, int y, CancellationToken token) => ClickAsync(x, y, Button.Left, 1, token);
        internal Task RightClickAsync(int x, int y, CancellationToken token) => ClickAsync(x, y, Button.Right, 1, token);
        internal Task ScrollAsync(int x, int y, int horizontal, int vertical, CancellationToken token) =>
            InputAsync(Scroll(x, y, Math.Clamp(horizontal, -MAX_SCROLL, MAX_SCROLL), Math.Clamp(vertical, -MAX_SCROLL, MAX_SCROLL)), true, token);
        internal Task SendKeysAsync(string[][] combinations, CancellationToken token) => InputAsync(combinations.SelectMany(Keys).ToArray(), true, token);
        internal Task TypeAsync(string text, CancellationToken token) => InputAsync(Text(text.ReplaceLineEndings("\n")), true, token);

        private async Task InputAsync(byte[][] messages, bool interaction, CancellationToken token) {
            if (InputRefusal is string refusal) throw new InvalidOperationException(refusal);
            await WriteAsync(messages, token);
            if (interaction) Interacted();
        }

        //Presses the left button at the start, moves in steps with it held, and releases it at the end. A drag cut short still releases.
        internal async Task DragAsync(int fromX, int fromY, int toX, int toY, CancellationToken token) {
            if (InputRefusal is string refusal) throw new InvalidOperationException(refusal);

            await WriteAsync([.. Move(fromX, fromY), Press(fromX, fromY, Button.Left, true)], token);
            Interacted();

            bool released = false;
            try {
                for (int i = 1; i <= DRAG_STEPS; i++) {
                    await Task.Delay(DRAG_STEP_DELAY, token);
                    await WriteAsync([Hold(fromX + (toX - fromX) * i / DRAG_STEPS, fromY + (toY - fromY) * i / DRAG_STEPS, Button.Left)], token);
                }
                await Task.Delay(DRAG_STEP_DELAY, token);
                await WriteAsync([Press(toX, toY, Button.Left, false)], token);
                released = true;
            }
            finally {
                if (!released) {
                    using CancellationTokenSource release = new CancellationTokenSource(2_000);
                    try { await WriteAsync([Press(toX, toY, Button.Left, false)], release.Token); } catch (Exception) { }
                }
            }
        }

        //Puts the text on the host's clipboard, through the window, which has its own way for each protocol, then presses the keys that paste it.
        internal async Task PasteAsync(string text, string[] keys, CancellationToken token) {
            if (InputRefusal is string refusal) throw new InvalidOperationException(refusal);

            byte[][] paste = Keys(keys ?? PasteKeys);
            await RequestAsync("clipboard", $",\"text\":{JsonSerializer.Serialize(text)}", token);
            await Task.Delay(PASTE_DELAY, token);
            await WriteAsync(paste, token);
            Interacted();
        }

        //The picture the window shows.
        internal async Task<Screenshot> ScreenshotAsync(CancellationToken token) {
            JsonElement answer = await RequestAsync("screenshot", String.Empty, token);
            return answer.TryGetProperty("image", out JsonElement image) && image.ValueKind == JsonValueKind.String
                && ReadInt(answer, "x") is int x && ReadInt(answer, "y") is int y && ReadInt(answer, "width") is int width and > 0 && ReadInt(answer, "height") is int height and > 0
                ? new Screenshot(image.GetString(), x, y, width, height)
                : throw new InvalidOperationException("The window sent an incomplete screenshot.");
        }

        //A small grey picture of what the window shows, cheap to ask for again and again to see whether the screen changes.
        internal async Task<byte[]> OutlineAsync(CancellationToken token) {
            JsonElement answer = await RequestAsync("screenshot", ",\"outline\":true", token);
            return answer.TryGetProperty("outline", out JsonElement outline) && outline.ValueKind == JsonValueKind.String && outline.TryGetBytesFromBase64(out byte[] cells)
                ? cells
                : throw new InvalidOperationException("The window sent no outline.");
        }

        //A request to the window, {"ares":kind,"id":1,...}, which it answers with a text message of the same kind and id, and an error
        //when it can not. The gateway hands the answer to OnWindowMessage.
        private async Task<JsonElement> RequestAsync(string kind, string fields, CancellationToken token) {
            if (!TakesText) throw new InvalidOperationException("The session is still connecting.");

            int id = Interlocked.Increment(ref lastRequest);
            TaskCompletionSource<JsonElement> answer = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
            requests[id] = answer;

            try {
                await SendTextAsync($"{{\"ares\":\"{kind}\",\"id\":{id}{fields}}}", token);
                JsonElement reply = await answer.Task.WaitAsync(TimeSpan.FromMilliseconds(SCREENSHOT_TIMEOUT), token);
                return reply.TryGetProperty("error", out JsonElement error) && error.ValueKind == JsonValueKind.String
                    ? throw new InvalidOperationException(error.GetString())
                    : reply;
            }
            catch (System.TimeoutException) {
                throw new System.TimeoutException("The window did not answer in time.");
            }
            finally {
                requests.TryRemove(id, out _);
            }
        }

        //An A.R.E.S. response that works in the window counts as one of its controllers, from its first call to it until it ends.
        //While it has any, the window shows "Controlled by A.R.E.S.".
        internal void Control(bool take) {
            if (take) Interlocked.Increment(ref controllers);
            else Interlocked.Decrement(ref controllers);
            _ = SendControlAsync();
        }

        //The window is told the state as it is when the message goes, so two changes that cross leave it right.
        private async Task SendControlAsync() {
            if (!TakesText) return;
            try {
                await SendLock.WaitAsync();
                try {
                    if (ws.State != WebSocketState.Open) return;
                    string controlled = Volatile.Read(ref controllers) > 0 ? "true" : "false";
                    await ws.SendAsync(Encoding.UTF8.GetBytes($"{{\"ares\":\"control\",\"controlled\":{controlled}}}"), WebSocketMessageType.Text, true, CancellationToken.None);
                }
                finally {
                    SendLock.Release();
                }
            }
            catch (Exception ex) when (ex is WebSocketException or ObjectDisposedException) { }
        }

        private async Task SendTextAsync(string text, CancellationToken token) {
            await SendLock.WaitAsync(token);
            try {
                if (ws.State != WebSocketState.Open) throw new InvalidOperationException("The session is closed.");
                await ws.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, token);
            }
            finally {
                SendLock.Release();
            }
        }

        //The window's answers to requests, such as {"ares":"screenshot","id":1,"image":"data:...","x":0,"y":0,"width":1920,"height":1080}
        //or with an error, and {"ares":"viewOnly","viewOnly":true} when its view only changes. Anything else is not for here.
        internal void OnWindowMessage(ReadOnlySpan<byte> json) {
            try {
                using JsonDocument doc = JsonDocument.Parse(json.ToArray());
                JsonElement root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("ares", out JsonElement kind)) return;

                switch (kind.ValueKind == JsonValueKind.String ? kind.GetString() : null) {
                case "screenshot":
                case "clipboard":
                    if (root.TryGetProperty("id", out JsonElement id) && id.TryGetInt32(out int request) && requests.TryRemove(request, out TaskCompletionSource<JsonElement> answer)) {
                        answer.TrySetResult(root.Clone());
                    }
                    break;

                case "viewOnly":
                    ViewOnly = root.TryGetProperty("viewOnly", out JsonElement value) && value.ValueKind == JsonValueKind.True;
                    break;
                }
            }
            catch (JsonException) { }
        }

        private static int? ReadInt(JsonElement root, string name) =>
            root.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out double number) && Double.IsFinite(number) && Math.Abs(number) < 1 << 20
                ? (int)Math.Round(number) : null;

        //The window closed: what still waits for it ends.
        internal void Fail() {
            foreach (int id in requests.Keys) {
                if (requests.TryRemove(id, out TaskCompletionSource<JsonElement> answer)) answer.TrySetException(new InvalidOperationException("The session closed."));
            }
        }
    }

    private static readonly ConcurrentDictionary<string, Session> sessions = new ConcurrentDictionary<string, Session>();

    //The windows A.R.E.S. asked to open, by request, until they connect: their sessions go to the calls that wait for them.
    private static readonly ConcurrentDictionary<string, (string owner, TaskCompletionSource<Session> opened)> expected = new ConcurrentDictionary<string, (string, TaskCompletionSource<Session>)>();

    internal static void Open(Session session) {
        sessions[session.Id] = session;

        if (session.Request is not null && expected.TryGetValue(session.Request, out (string owner, TaskCompletionSource<Session> opened) entry) && entry.owner == session.Owner) {
            expected.TryRemove(session.Request, out _);
            entry.opened.TrySetResult(session);
        }
    }

    //The windows A.R.E.S. asked to open, by request, with their user and when they were asked for. A window names its request
    //each time it connects, also when it reconnects by itself, such as a RustDesk host that restarts in another user session.
    //A window the user connects again by hand names none.
    private static readonly ConcurrentDictionary<string, (string owner, long asked)> aresWindows = new ConcurrentDictionary<string, (string, long)>();

    //Before a window is asked to open: the session it opens, once it connects naming the request.
    internal static Task<Session> Expect(string owner, string request) {
        long now = Environment.TickCount64;
        foreach (KeyValuePair<string, (string owner, long asked)> window in aresWindows) {
            if (now - window.Value.asked > ARES_WINDOW_MEMORY && !sessions.Values.Any(session => session.Request == window.Key)) {
                aresWindows.TryRemove(window.Key, out _);
            }
        }
        aresWindows[request] = (owner, now);

        TaskCompletionSource<Session> opened = new TaskCompletionSource<Session>(TaskCreationOptions.RunContinuationsAsynchronously);
        expected[request] = (owner, opened);
        return opened.Task;
    }

    //the call stops waiting for the window, which may still connect, or connect again
    internal static void Forget(string request) => expected.TryRemove(request, out _);

    //How a gateway's logs and its recording name who connects: A.R.E.S. on behalf of the user for a window it asked to open,
    //which names its request, else the user.
    internal static string Origin(string owner, string request) =>
        request is not null && aresWindows.TryGetValue(request, out (string owner, long asked) window) && window.owner == owner ? RemoteSession.AresOrigin(owner) : owner;

    internal static void Close(Session session) {
        if (session is null) return;
        sessions.TryRemove(session.Id, out _);
        session.Fail();
    }

    internal static Session[] List(string owner) =>
        sessions.Values.Where(session => session.Owner == owner).OrderBy(session => session.Opened).ToArray();

    internal static Session Find(string id, string owner) =>
        id is not null && sessions.TryGetValue(id, out Session session) && session.Owner == owner ? session : null;
}
