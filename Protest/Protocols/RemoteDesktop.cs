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
    private const long ARES_WINDOW_MEMORY = 24 * 60 * 60 * 1000; //ms an A.R.E.S. window is remembered once it has no session open

    internal enum Button : byte { Left, Right, Middle }

    //A screenshot as the window sends it: a JPEG or PNG data URL of the part of the host's screen at X, Y, of Width by Height.
    internal sealed record Screenshot(string Image, int X, int Y, int Width, int Height);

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

        private readonly ConcurrentDictionary<int, TaskCompletionSource<Screenshot>> requests = new ConcurrentDictionary<int, TaskCompletionSource<Screenshot>>();
        private int lastRequest;

        //The window's input is off, the user wants the session to themselves: input from here is refused too.
        internal volatile bool ViewOnly;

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

        //The picture the window shows. It answers with a text message, which the gateway hands to OnWindowMessage.
        internal async Task<Screenshot> ScreenshotAsync(CancellationToken token) {
            if (!TakesText) throw new InvalidOperationException("The session is still connecting.");

            int id = Interlocked.Increment(ref lastRequest);
            TaskCompletionSource<Screenshot> answer = new TaskCompletionSource<Screenshot>(TaskCreationOptions.RunContinuationsAsynchronously);
            requests[id] = answer;

            try {
                await SendTextAsync($"{{\"ares\":\"screenshot\",\"id\":{id}}}", token);
                return await answer.Task.WaitAsync(TimeSpan.FromMilliseconds(SCREENSHOT_TIMEOUT), token);
            }
            catch (TimeoutException) {
                throw new TimeoutException("The window did not send its screenshot in time.");
            }
            finally {
                requests.TryRemove(id, out _);
            }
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

        //The window's answers: {"ares":"screenshot","id":1,"image":"data:...","x":0,"y":0,"width":1920,"height":1080} or with an error,
        //and {"ares":"viewOnly","viewOnly":true} when its view only changes. Anything else is not for here.
        internal void OnWindowMessage(ReadOnlySpan<byte> json) {
            try {
                using JsonDocument doc = JsonDocument.Parse(json.ToArray());
                JsonElement root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("ares", out JsonElement kind)) return;

                switch (kind.ValueKind == JsonValueKind.String ? kind.GetString() : null) {
                case "screenshot":
                    if (!root.TryGetProperty("id", out JsonElement id) || !id.TryGetInt32(out int request) || !requests.TryRemove(request, out TaskCompletionSource<Screenshot> answer)) break;

                    if (root.TryGetProperty("error", out JsonElement error) && error.ValueKind == JsonValueKind.String) {
                        answer.TrySetException(new InvalidOperationException(error.GetString()));
                    }
                    else if (root.TryGetProperty("image", out JsonElement image) && image.ValueKind == JsonValueKind.String
                        && ReadInt(root, "x") is int x && ReadInt(root, "y") is int y && ReadInt(root, "width") is int width and > 0 && ReadInt(root, "height") is int height and > 0) {
                        answer.TrySetResult(new Screenshot(image.GetString(), x, y, width, height));
                    }
                    else {
                        answer.TrySetException(new InvalidOperationException("The window sent an incomplete screenshot."));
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
                if (requests.TryRemove(id, out TaskCompletionSource<Screenshot> answer)) answer.TrySetException(new InvalidOperationException("The session closed."));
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
