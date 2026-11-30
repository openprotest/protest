using System.Collections.Generic;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;

namespace Protest.Protocols;

//A RustDesk session for the remote desktop calls. Input goes to the host as mouse and key event messages, encrypted like the
//window's. Keys go in the legacy keyboard mode, named keys as control keys and characters as code points, which every host takes.
internal static partial class RustDesk {
    private const int MOUSE_TYPE_DOWN  = 1;
    private const int MOUSE_TYPE_UP    = 2;
    private const int MOUSE_TYPE_WHEEL = 3;

    private const int MOUSE_BUTTON_LEFT   = 0x01;
    private const int MOUSE_BUTTON_RIGHT  = 0x02;
    private const int MOUSE_BUTTON_MIDDLE = 0x04;

    private const int CONTROL_KEY_ALT          = 1;
    private const int CONTROL_KEY_CONTROL      = 4;
    private const int CONTROL_KEY_DELETE       = 5;
    private const int CONTROL_KEY_META         = 23;
    private const int CONTROL_KEY_RETURN       = 27;
    private const int CONTROL_KEY_SHIFT        = 29;
    private const int CONTROL_KEY_CTRL_ALT_DEL = 100;

    //the control keys of the named keys, as the window's legacy mode sends them
    private static readonly Dictionary<string, int> CONTROL_KEYS = new Dictionary<string, int> {
        ["alt"]  = CONTROL_KEY_ALT, ["backspace"] = 2, ["capslock"] = 3, ["ctrl"] = CONTROL_KEY_CONTROL, ["delete"] = CONTROL_KEY_DELETE,
        ["down"] = 6, ["end"] = 7, ["escape"] = 8,
        ["f1"] = 9, ["f10"] = 10, ["f11"] = 11, ["f12"] = 12, ["f2"] = 13, ["f3"] = 14, ["f4"] = 15, ["f5"] = 16, ["f6"] = 17, ["f7"] = 18, ["f8"] = 19, ["f9"] = 20,
        ["home"] = 21, ["left"] = 22, ["meta"] = CONTROL_KEY_META, ["pagedown"] = 25, ["pageup"] = 26, ["enter"] = CONTROL_KEY_RETURN, ["right"] = 28,
        ["shift"] = CONTROL_KEY_SHIFT, ["space"] = 30, ["tab"] = 31, ["up"] = 32, ["pause"] = 46, ["printscreen"] = 55, ["insert"] = 58,
        ["scrolllock"] = 62, ["numlock"] = 63, ["menu"] = 65
    };

    internal static byte[] MouseEvent(int mask, int x, int y) =>
        new ProtoWriter().Message(MOUSE_EVENT, new ProtoWriter()
            .Varint(1, (ulong)mask)
            .Sint32(2, x)
            .Sint32(3, y)
        ).ToArray();

    //A press, the key going down and up on the host, with the modifiers held for it.
    internal static byte[] KeyPress(string key, IEnumerable<int> modifiers) {
        ProtoWriter keyEvent = new ProtoWriter().Bool(2, true);
        if (CONTROL_KEYS.TryGetValue(key, out int controlKey)) {
            keyEvent.Varint(3, (ulong)controlKey);
        }
        else if (RemoteDesktop.Character(key) is int character) {
            keyEvent.Varint(4, (ulong)character);
        }
        else {
            throw new ArgumentException($"{key} has no RustDesk key.");
        }

        foreach (int modifier in modifiers) keyEvent.Varint(8, (ulong)modifier);
        return new ProtoWriter().Message(KEY_EVENT, keyEvent).ToArray();
    }

    //A Windows host takes ctrl+alt+del as the secure attention sequence, once, so it goes down alone.
    internal static byte[] CtrlAltDel() =>
        new ProtoWriter().Message(KEY_EVENT, new ProtoWriter().Bool(1, true).Varint(3, CONTROL_KEY_CTRL_ALT_DEL)).ToArray();

    //The host types a sequence as it is.
    internal static byte[] KeySequence(string text) =>
        new ProtoWriter().Message(KEY_EVENT, new ProtoWriter().Bool(2, true).String(6, text)).ToArray();

    private sealed class DesktopSession : RemoteDesktop.Session {
        private readonly Connection connection;
        private readonly Session session;

        internal DesktopSession(WebSocket ws, Connection connection, Session session) : base("rustdesk", session.origin, session.label, ws) {
            this.connection = connection;
            this.session = session;
        }

        protected override string Refusal => session.authorized ? null : "The session is still connecting.";

        protected override byte[][] Move(int x, int y) => [MouseEvent(MOUSE_TYPE_MOVE, x, y)];

        private static int ButtonBit(RemoteDesktop.Button button) => button switch { RemoteDesktop.Button.Right => MOUSE_BUTTON_RIGHT, RemoteDesktop.Button.Middle => MOUSE_BUTTON_MIDDLE, _ => MOUSE_BUTTON_LEFT };

        //the host keeps a button down from its press to its release, moves in between drag
        protected override byte[] Press(int x, int y, RemoteDesktop.Button button, bool down) => MouseEvent(ButtonBit(button) << 3 | (down ? MOUSE_TYPE_DOWN : MOUSE_TYPE_UP), x, y);
        protected override byte[] Hold(int x, int y, RemoteDesktop.Button button) => MouseEvent(MOUSE_TYPE_MOVE, x, y);

        //a Mac pastes with command
        internal override string[] PasteKeys => session.platform == "Mac OS" ? ["meta", "v"] : base.PasteKeys;

        //the host presses at the pointer's position, so it is moved there first
        protected override byte[][] Click(int x, int y, RemoteDesktop.Button button, int count) {
            int pressed = ButtonBit(button);
            List<byte[]> messages = [MouseEvent(MOUSE_TYPE_MOVE, x, y)];
            for (int i = 0; i < count; i++) {
                messages.Add(MouseEvent(pressed << 3 | MOUSE_TYPE_DOWN, x, y));
                messages.Add(MouseEvent(pressed << 3 | MOUSE_TYPE_UP, x, y));
            }
            return messages.ToArray();
        }

        //the host scrolls by notches, down and right are negative to it
        protected override byte[][] Scroll(int x, int y, int horizontal, int vertical) =>
            [MouseEvent(MOUSE_TYPE_MOVE, x, y), MouseEvent(MOUSE_TYPE_WHEEL, -horizontal, -vertical)];

        //Each key that is not a modifier is pressed with the modifiers, a combination of modifiers alone presses its last one with the others.
        protected override byte[][] Keys(string[] combination) {
            if (session.platform == "Windows" && combination.Length == 3 && combination.Order().SequenceEqual(["alt", "ctrl", "delete"])) {
                return [CtrlAltDel()];
            }

            string[] keys = combination.Where(key => !RemoteDesktop.IsModifier(key)).ToArray();
            if (keys.Length == 0) keys = [combination[^1]];

            int[] modifiers = combination.Except(keys).Distinct().Select(key => CONTROL_KEYS[key]).ToArray();
            return keys.Select(key => KeyPress(key, modifiers)).ToArray();
        }

        //a line break is a press of the return key, as when the window sends keystrokes
        protected override byte[][] Text(string text) {
            List<byte[]> messages = new List<byte[]>();
            string[] lines = text.Split('\n');
            for (int i = 0; i < lines.Length; i++) {
                if (i > 0) messages.Add(KeyPress("enter", []));
                if (lines[i].Length > 0) messages.Add(KeySequence(lines[i]));
            }
            return messages.ToArray();
        }

        protected override async Task WriteAsync(byte[][] messages, CancellationToken token) {
            foreach (byte[] message in messages) {
                await connection.SendAsync(message, token);
            }
        }

        protected override void Interacted() => session.recording?.MarkInteracted();
    }
}
