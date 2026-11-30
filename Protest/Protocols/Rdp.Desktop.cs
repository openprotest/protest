using System.Collections.Generic;
using System.IO;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;

namespace Protest.Protocols;

//An RDP session for the remote desktop calls. Input goes to the server as fast-path input PDUs, between the window's own:
//IronRDP sends whole PDUs, and over TLS fast-path input is not encrypted by RDP itself.
internal static partial class Rdp {
    private const int MAX_FASTPATH_EVENTS = 15; //what the header's count holds

    private const byte FASTPATH_INPUT_EVENT_SCANCODE = 0x0;
    private const byte FASTPATH_INPUT_EVENT_MOUSE    = 0x1;
    private const byte FASTPATH_INPUT_EVENT_UNICODE  = 0x4;

    private const byte FASTPATH_INPUT_KBDFLAGS_RELEASE  = 0x01;
    private const byte FASTPATH_INPUT_KBDFLAGS_EXTENDED = 0x02;

    private const ushort PTRFLAGS_HWHEEL         = 0x0400;
    private const ushort PTRFLAGS_WHEEL          = 0x0200;
    private const ushort PTRFLAGS_WHEEL_NEGATIVE = 0x0100;
    private const ushort PTRFLAGS_MOVE           = 0x0800;
    private const ushort PTRFLAGS_DOWN           = 0x8000;
    private const ushort PTRFLAGS_BUTTON1        = 0x1000; //left
    private const ushort PTRFLAGS_BUTTON2        = 0x2000; //right
    private const ushort PTRFLAGS_BUTTON3        = 0x4000; //middle
    private const int WHEEL_NOTCH = 120;

    //Scan codes, and whether each is an extended one. Characters are the keys of a US keyboard, the host's layout makes the character.
    private static readonly Dictionary<string, (byte code, bool extended)> SCANCODES = new Dictionary<string, (byte, bool)> {
        ["ctrl"]   = (0x1D, false), ["shift"]  = (0x2A, false), ["alt"]   = (0x38, false), ["meta"] = (0x5B, true),
        ["enter"]  = (0x1C, false), ["tab"] = (0x0F, false), ["escape"] = (0x01, false), ["backspace"] = (0x0E, false),
        ["delete"] = (0x53, true),  ["insert"] = (0x52, true),  ["home"]  = (0x47, true),  ["end"]  = (0x4F, true),
        ["pageup"] = (0x49, true),  ["pagedown"] = (0x51, true),
        ["left"]   = (0x4B, true),  ["up"]     = (0x48, true),  ["right"] = (0x4D, true),  ["down"] = (0x50, true),
        ["space"]  = (0x39, false), ["printscreen"] = (0x37, true), ["menu"] = (0x5D, true),
        ["capslock"] = (0x3A, false), ["numlock"] = (0x45, false), ["scrolllock"] = (0x46, false),
        ["f1"] = (0x3B, false), ["f2"] = (0x3C, false), ["f3"] = (0x3D, false), ["f4"]  = (0x3E, false), ["f5"]  = (0x3F, false), ["f6"]  = (0x40, false),
        ["f7"] = (0x41, false), ["f8"] = (0x42, false), ["f9"] = (0x43, false), ["f10"] = (0x44, false), ["f11"] = (0x57, false), ["f12"] = (0x58, false),

        ["1"] = (0x02, false), ["2"] = (0x03, false), ["3"] = (0x04, false), ["4"] = (0x05, false), ["5"] = (0x06, false),
        ["6"] = (0x07, false), ["7"] = (0x08, false), ["8"] = (0x09, false), ["9"] = (0x0A, false), ["0"] = (0x0B, false),
        ["-"] = (0x0C, false), ["="] = (0x0D, false), ["["] = (0x1A, false), ["]"] = (0x1B, false), [";"] = (0x27, false),
        ["'"] = (0x28, false), ["`"] = (0x29, false), ["\\"] = (0x2B, false), [","] = (0x33, false), ["."] = (0x34, false),
        ["/"] = (0x35, false), ["+"] = (0x4E, false), ["*"] = (0x37, false), //the keypad's
        ["q"] = (0x10, false), ["w"] = (0x11, false), ["e"] = (0x12, false), ["r"] = (0x13, false), ["t"] = (0x14, false),
        ["y"] = (0x15, false), ["u"] = (0x16, false), ["i"] = (0x17, false), ["o"] = (0x18, false), ["p"] = (0x19, false),
        ["a"] = (0x1E, false), ["s"] = (0x1F, false), ["d"] = (0x20, false), ["f"] = (0x21, false), ["g"] = (0x22, false),
        ["h"] = (0x23, false), ["j"] = (0x24, false), ["k"] = (0x25, false), ["l"] = (0x26, false),
        ["z"] = (0x2C, false), ["x"] = (0x2D, false), ["c"] = (0x2E, false), ["v"] = (0x2F, false), ["b"] = (0x30, false),
        ["n"] = (0x31, false), ["m"] = (0x32, false)
    };

    //TS_FP_INPUT_PDU without encryption: the action and the count of events, the length, then the events.
    internal static byte[] FastPathInput(IReadOnlyList<byte[]> events) {
        if (events.Count is 0 or > MAX_FASTPATH_EVENTS) throw new ArgumentOutOfRangeException(nameof(events));

        int size = events.Sum(e => e.Length);
        int length = size + 2 <= 0x7f ? size + 2 : size + 3;

        List<byte> pdu = new List<byte>(length) { (byte)(events.Count << 2) };
        if (length <= 0x7f) {
            pdu.Add((byte)length);
        }
        else {
            pdu.Add((byte)(0x80 | length >> 8));
            pdu.Add((byte)length);
        }
        foreach (byte[] e in events) pdu.AddRange(e);
        return pdu.ToArray();
    }

    //Events of up to MAX_FASTPATH_EVENTS a PDU.
    internal static byte[][] FastPathInputs(IEnumerable<byte[]> events) =>
        events.Chunk(MAX_FASTPATH_EVENTS).Select(chunk => FastPathInput(chunk)).ToArray();

    internal static byte[] MouseEvent(ushort flags, int x, int y) {
        ushort px = (ushort)Math.Clamp(x, 0, UInt16.MaxValue), py = (ushort)Math.Clamp(y, 0, UInt16.MaxValue);
        return [FASTPATH_INPUT_EVENT_MOUSE << 5, (byte)flags, (byte)(flags >> 8), (byte)px, (byte)(px >> 8), (byte)py, (byte)(py >> 8)];
    }

    internal static byte[] ScancodeEvent(byte code, bool extended, bool release) =>
        [(byte)(FASTPATH_INPUT_EVENT_SCANCODE << 5 | (release ? FASTPATH_INPUT_KBDFLAGS_RELEASE : 0) | (extended ? FASTPATH_INPUT_KBDFLAGS_EXTENDED : 0)), code];

    internal static byte[] UnicodeEvent(char unit, bool release) =>
        [(byte)(FASTPATH_INPUT_EVENT_UNICODE << 5 | (release ? FASTPATH_INPUT_KBDFLAGS_RELEASE : 0)), (byte)unit, (byte)(unit >> 8)];

    //A wheel notch: the rotation is a 9-bit two's complement, its sign bit is WHEEL_NEGATIVE.
    internal static ushort WheelFlags(bool horizontal, bool negative) =>
        (ushort)((horizontal ? PTRFLAGS_HWHEEL : PTRFLAGS_WHEEL) | (negative ? PTRFLAGS_WHEEL_NEGATIVE | (0x100 - WHEEL_NOTCH) : WHEEL_NOTCH));

    internal static (byte code, bool extended) Scancode(string key) =>
        SCANCODES.TryGetValue(key, out (byte, bool) scancode) ? scancode
        : throw new ArgumentException($"{key} has no key on the RDP keyboard. Type it as text instead.");

    internal sealed class DesktopSession : RemoteDesktop.Session {
        private readonly Stream stream;
        private readonly PointerTracker pointer;
        private readonly FlowControl flow;
        private readonly SessionRecording recording;
        private readonly bool standardSecurity;

        //Writes to the server, the window's and the calls', one PDU at a time.
        internal readonly SemaphoreSlim WriteLock = new SemaphoreSlim(1, 1);

        internal DesktopSession(WebSocket ws, Stream stream, string owner, string target, PointerTracker pointer, FlowControl flow, SessionRecording recording, bool standardSecurity) : base("rdp", owner, target, ws) {
            this.stream = stream;
            this.pointer = pointer;
            this.flow = flow;
            this.recording = recording;
            this.standardSecurity = standardSecurity;
        }

        //Input fits only once the server's fast-path output has started: the connection sequence is over.
        protected override string Refusal =>
            standardSecurity ? "The session uses standard RDP security, which encrypts its input: input can not be added to it."
            : pointer.Active ? null
            : "The session is still connecting.";

        //text messages would end up in IronRDP's stream, only a window that acknowledges takes them out first
        protected override bool TakesText => flow.Enabled;

        protected override byte[][] Move(int x, int y) => FastPathInputs([MouseEvent(PTRFLAGS_MOVE, x, y)]);

        private static ushort ButtonFlag(RemoteDesktop.Button button) => button switch { RemoteDesktop.Button.Right => PTRFLAGS_BUTTON2, RemoteDesktop.Button.Middle => PTRFLAGS_BUTTON3, _ => PTRFLAGS_BUTTON1 };

        //the server keeps a button down from its press to its release, moves in between drag
        protected override byte[] Press(int x, int y, RemoteDesktop.Button button, bool down) => FastPathInput([MouseEvent((ushort)((down ? PTRFLAGS_DOWN : 0) | ButtonFlag(button)), x, y)]);
        protected override byte[] Hold(int x, int y, RemoteDesktop.Button button) => FastPathInput([MouseEvent(PTRFLAGS_MOVE, x, y)]);

        protected override byte[][] Click(int x, int y, RemoteDesktop.Button button, int count) {
            ushort pressed = ButtonFlag(button);
            List<byte[]> events = [MouseEvent(PTRFLAGS_MOVE, x, y)];
            for (int i = 0; i < count; i++) {
                events.Add(MouseEvent((ushort)(PTRFLAGS_DOWN | pressed), x, y));
                events.Add(MouseEvent(pressed, x, y));
            }
            return FastPathInputs(events);
        }

        //down and right are negative rotations on the vertical wheel and positive ones on the horizontal one
        protected override byte[][] Scroll(int x, int y, int horizontal, int vertical) {
            List<byte[]> events = [MouseEvent(PTRFLAGS_MOVE, x, y)];
            events.AddRange(Enumerable.Repeat(MouseEvent(WheelFlags(false, vertical > 0), x, y), Math.Abs(vertical)));
            events.AddRange(Enumerable.Repeat(MouseEvent(WheelFlags(true, horizontal < 0), x, y), Math.Abs(horizontal)));
            return FastPathInputs(events);
        }

        //down in order, up the other way
        protected override byte[][] Keys(string[] combination) {
            (byte code, bool extended)[] keys = combination.Select(Scancode).ToArray();
            return FastPathInputs(keys.Select(key => ScancodeEvent(key.code, key.extended, false))
                .Concat(keys.Reverse().Select(key => ScancodeEvent(key.code, key.extended, true))));
        }

        //characters as Unicode events, whatever the host's layout, and a line break or a tab as its key
        protected override byte[][] Text(string text) =>
            FastPathInputs(text.SelectMany(unit => unit switch {
                '\n' or '\t' => Press(Scancode(unit == '\n' ? "enter" : "tab")),
                < ' ' => throw new ArgumentException("Control characters can not be typed."),
                _ => [UnicodeEvent(unit, false), UnicodeEvent(unit, true)]
            }));

        private static byte[][] Press((byte code, bool extended) key) =>
            [ScancodeEvent(key.code, key.extended, false), ScancodeEvent(key.code, key.extended, true)];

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
