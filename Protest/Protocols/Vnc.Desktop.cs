using System.Collections.Generic;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;

namespace Protest.Protocols;

//A VNC session for the remote desktop calls. Input goes to the server as RFB pointer and key events, between the window's own
//messages: noVNC sends whole messages, and none of the security types it speaks encrypts the stream after the handshake.
internal static partial class Vnc {
    private const byte MESSAGE_KEY     = 4;
    private const byte MESSAGE_POINTER = 5;

    //RFB pointer buttons: 1 left, 2 middle, 3 right, 4 and 5 the wheel up and down, 6 and 7 left and right.
    private const byte BUTTON_LEFT   = 0x01;
    private const byte BUTTON_MIDDLE = 0x02;
    private const byte BUTTON_RIGHT  = 0x04;
    private const byte WHEEL_UP      = 0x08;
    private const byte WHEEL_DOWN    = 0x10;
    private const byte WHEEL_LEFT    = 0x20;
    private const byte WHEEL_RIGHT   = 0x40;

    private const uint KEYSYM_RETURN = 0xff0d;
    private const uint KEYSYM_TAB    = 0xff09;

    //X11 keysyms of the named keys
    private static readonly Dictionary<string, uint> KEYSYMS = new Dictionary<string, uint> {
        ["ctrl"]      = 0xffe3, ["shift"]    = 0xffe1, ["alt"]       = 0xffe9, ["meta"]  = 0xffeb,
        ["enter"]     = KEYSYM_RETURN, ["tab"] = KEYSYM_TAB, ["escape"] = 0xff1b, ["backspace"] = 0xff08,
        ["delete"]    = 0xffff, ["insert"]   = 0xff63, ["home"]      = 0xff50, ["end"]   = 0xff57,
        ["pageup"]    = 0xff55, ["pagedown"] = 0xff56,
        ["left"]      = 0xff51, ["up"]       = 0xff52, ["right"]     = 0xff53, ["down"]  = 0xff54,
        ["space"]     = 0x0020, ["printscreen"] = 0xff61, ["menu"]   = 0xff67,
        ["capslock"]  = 0xffe5, ["numlock"]  = 0xff7f, ["scrolllock"] = 0xff14, ["pause"] = 0xff13,
        ["f1"] = 0xffbe, ["f2"] = 0xffbf, ["f3"] = 0xffc0, ["f4"]  = 0xffc1, ["f5"]  = 0xffc2, ["f6"]  = 0xffc3,
        ["f7"] = 0xffc4, ["f8"] = 0xffc5, ["f9"] = 0xffc6, ["f10"] = 0xffc7, ["f11"] = 0xffc8, ["f12"] = 0xffc9
    };

    internal static byte[] PointerEvent(byte buttons, int x, int y) {
        ushort px = (ushort)Math.Clamp(x, 0, UInt16.MaxValue), py = (ushort)Math.Clamp(y, 0, UInt16.MaxValue);
        return [MESSAGE_POINTER, buttons, (byte)(px >> 8), (byte)px, (byte)(py >> 8), (byte)py];
    }

    internal static byte[] KeyEvent(bool down, uint keysym) =>
        [MESSAGE_KEY, (byte)(down ? 1 : 0), 0, 0, (byte)(keysym >> 24), (byte)(keysym >> 16), (byte)(keysym >> 8), (byte)keysym];

    //A named key's keysym, or a character's: Latin-1 as it is, any other with the Unicode flag.
    internal static uint Keysym(string key) =>
        KEYSYMS.TryGetValue(key, out uint keysym) ? keysym
        : RemoteDesktop.Character(key) is int character ? CharacterKeysym(character)
        : throw new ArgumentException($"{key} has no VNC key.");

    private static uint CharacterKeysym(int character) => character switch {
        '\n' => KEYSYM_RETURN,
        '\t' => KEYSYM_TAB,
        < 0x20 => throw new ArgumentException("Control characters can not be typed."),
        <= 0xff => (uint)character,
        _ => 0x0100_0000u | (uint)character
    };

    internal sealed class DesktopSession : RemoteDesktop.Session {
        private readonly NetworkStream stream;
        private readonly SessionRecording recording;

        //Writes to the server, the window's and the calls', one message at a time.
        internal readonly SemaphoreSlim WriteLock = new SemaphoreSlim(1, 1);

        //The handshake is over once the window sends its encodings.
        internal volatile bool Ready;

        internal DesktopSession(WebSocket ws, NetworkStream stream, string owner, string target, SessionRecording recording) : base("vnc", owner, target, ws) {
            this.stream = stream;
            this.recording = recording;
        }

        protected override string Refusal => Ready ? null : "The session is still connecting.";

        protected override byte[][] Move(int x, int y) => [PointerEvent(0, x, y)];

        private static byte Mask(RemoteDesktop.Button button) => button switch { RemoteDesktop.Button.Right => BUTTON_RIGHT, RemoteDesktop.Button.Middle => BUTTON_MIDDLE, _ => BUTTON_LEFT };

        //RFB's pointer events carry the buttons held, a release is an event without it
        protected override byte[] Press(int x, int y, RemoteDesktop.Button button, bool down) => PointerEvent(down ? Mask(button) : (byte)0, x, y);
        protected override byte[] Hold(int x, int y, RemoteDesktop.Button button) => PointerEvent(Mask(button), x, y);

        protected override byte[][] Click(int x, int y, RemoteDesktop.Button button, int count) {
            byte pressed = Mask(button);
            List<byte[]> messages = [PointerEvent(0, x, y)];
            for (int i = 0; i < count; i++) {
                messages.Add(PointerEvent(pressed, x, y));
                messages.Add(PointerEvent(0, x, y));
            }
            return messages.ToArray();
        }

        //each notch is a press and a release of the wheel's button
        protected override byte[][] Scroll(int x, int y, int horizontal, int vertical) {
            List<byte[]> messages = [PointerEvent(0, x, y)];
            void Notches(int count, byte negative, byte positive) {
                for (int i = 0; i < Math.Abs(count); i++) {
                    messages.Add(PointerEvent(count < 0 ? negative : positive, x, y));
                    messages.Add(PointerEvent(0, x, y));
                }
            }
            Notches(vertical, WHEEL_UP, WHEEL_DOWN);
            Notches(horizontal, WHEEL_LEFT, WHEEL_RIGHT);
            return messages.ToArray();
        }

        //down in order, up the other way
        protected override byte[][] Keys(string[] combination) {
            uint[] keysyms = combination.Select(Keysym).ToArray();
            return keysyms.Select(keysym => KeyEvent(true, keysym)).Concat(keysyms.Reverse().Select(keysym => KeyEvent(false, keysym))).ToArray();
        }

        protected override byte[][] Text(string text) =>
            text.EnumerateRunes().SelectMany(rune => {
                uint keysym = CharacterKeysym(rune.Value);
                return new[] { KeyEvent(true, keysym), KeyEvent(false, keysym) };
            }).ToArray();

        protected override async Task WriteAsync(byte[][] messages, CancellationToken token) {
            byte[] bytes = messages.SelectMany(message => message).ToArray();

            await WriteLock.WaitAsync(token);
            try {
                await stream.WriteAsync(bytes, token);
                await stream.FlushAsync(token);
            }
            finally {
                WriteLock.Release();
            }
        }

        protected override void Interacted() => recording?.MarkInteracted();
    }
}
