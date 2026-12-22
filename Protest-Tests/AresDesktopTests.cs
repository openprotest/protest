using System.Collections.Concurrent;
using System.Formats.Asn1;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Protest.Http;
using Protest.Protocols;

namespace Protest.Tests;

using Ares = global::Protest.Ares.Core;

//A.R.E.S. sees and uses the remote desktops the user has open in their windows. The window sends the screenshot, the gateway
//writes the input in each protocol's own messages, and coordinates are pixels of the newest screenshot.
[NonParallelizable]
public class AresDesktopTests {
    private const string ANSWER = "{\"message\":{\"role\":\"assistant\",\"content\":\"Done.\"},\"done\":true}";
    private const string OPENAI_ANSWER = "{\"status\":\"completed\",\"error\":null,\"output\":[{\"type\":\"message\",\"role\":\"assistant\",\"content\":[{\"type\":\"output_text\",\"text\":\"Done.\"}]}]}";

    private HttpListener listener = null!;
    private int port;
    private bool backdoor;
    private string sessionId = String.Empty;

    [OneTimeSetUp]
    public void StartListener() {
        port = FreePort();
        listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
    }

    [OneTimeTearDown]
    public void StopListener() => listener.Close();

    [SetUp]
    public void Setup() {
        backdoor = Configuration.backdoor;
        Configuration.backdoor = false;
        sessionId = $"unit-test-{Guid.NewGuid()}";
    }

    [TearDown]
    public void TearDown() {
        Configuration.backdoor = backdoor;
        Auth.sessions.TryRemove(sessionId, out _);
    }

    //Keys are named, or a character in lower case. A + of its own is the key.
    [Test]
    public void KeysAreNamedOrCharacters() {
        Assert.Multiple(() => {
            Assert.That(RemoteDesktop.ParseKeys("ctrl+alt+delete"), Is.EqualTo(new[] { new[] { "ctrl", "alt", "delete" } }));
            Assert.That(RemoteDesktop.ParseKeys("Win+R"), Is.EqualTo(new[] { new[] { "meta", "r" } }));
            Assert.That(RemoteDesktop.ParseKeys(" tab tab  Return "), Is.EqualTo(new[] { new[] { "tab" }, new[] { "tab" }, new[] { "enter" } }));
            Assert.That(RemoteDesktop.ParseKeys("ctrl++"), Is.EqualTo(new[] { new[] { "ctrl", "+" } }));
            Assert.That(RemoteDesktop.ParseKeys("+"), Is.EqualTo(new[] { new[] { "+" } }));
            Assert.That(RemoteDesktop.ParseKeys("cmd+shift+T"), Is.EqualTo(new[] { new[] { "meta", "shift", "t" } }));
            Assert.That(RemoteDesktop.Character("é"), Is.EqualTo((int)'é'));
            Assert.That(RemoteDesktop.Character("enter"), Is.Null);
            Assert.Throws<ArgumentException>(() => RemoteDesktop.ParseKeys("hyper+a"));
            Assert.Throws<ArgumentException>(() => RemoteDesktop.ParseKeys("ctrl+"));
            Assert.Throws<ArgumentException>(() => RemoteDesktop.ParseKeys(" "));
        });
    }

    //VNC input is RFB pointer and key events, which the gateway's own check counts as input.
    [Test]
    public void VncInputIsRfbEvents() {
        static bool HasInput(byte[] message) => Vnc.ReadClientMessages(message, out bool input, out _) && input;

        Assert.Multiple(() => {
            Assert.That(Vnc.PointerEvent(0x01, 1920, 1080), Is.EqualTo(new byte[] { 5, 1, 0x07, 0x80, 0x04, 0x38 }));
            Assert.That(Vnc.PointerEvent(0, -5, 70_000), Is.EqualTo(new byte[] { 5, 0, 0, 0, 0xFF, 0xFF }), "clamped");
            Assert.That(Vnc.KeyEvent(true, 0xffe3), Is.EqualTo(new byte[] { 4, 1, 0, 0, 0, 0, 0xFF, 0xE3 }));
            Assert.That(Vnc.Keysym("enter"), Is.EqualTo(0xff0d));
            Assert.That(Vnc.Keysym("a"), Is.EqualTo((uint)'a'));
            Assert.That(Vnc.Keysym("é"), Is.EqualTo((uint)'é'), "Latin-1 as it is");
            Assert.That(Vnc.Keysym("€"), Is.EqualTo(0x0100_20ACu), "any other with the Unicode flag");
            Assert.That(HasInput([.. Vnc.PointerEvent(0, 10, 10), .. Vnc.PointerEvent(1, 10, 10), .. Vnc.PointerEvent(0, 10, 10)]), Is.True);
            Assert.That(HasInput([.. Vnc.KeyEvent(true, 0xff0d), .. Vnc.KeyEvent(false, 0xff0d)]), Is.True);
            Assert.That(HasInput(Vnc.PointerEvent(0, 10, 10)), Is.False, "a move alone");
        });
    }

    //RDP input is fast-path input PDUs, with a one or two byte length, which the gateway's own check counts as input.
    [Test]
    public void RdpInputIsFastPathEvents() {
        byte[] move = Rdp.MouseEvent(0x0800, 300, 200);
        byte[] down = Rdp.MouseEvent(0x9000, 300, 200);
        byte[] click = Rdp.FastPathInput([move, down, Rdp.MouseEvent(0x1000, 300, 200)]);
        byte[] text = Rdp.FastPathInput(Enumerable.Repeat(Rdp.UnicodeEvent('x', false), 15).ToArray());
        byte[] large = Rdp.FastPathInput([new byte[100], new byte[100]]);

        Assert.Multiple(() => {
            Assert.That(move, Is.EqualTo(new byte[] { 0x20, 0x00, 0x08, 0x2C, 0x01, 0xC8, 0x00 }));
            Assert.That(click[0], Is.EqualTo(3 << 2), "fast-path, three events, not encrypted");
            Assert.That(click[1], Is.EqualTo(click.Length));
            Assert.That(text[0], Is.EqualTo(15 << 2));
            Assert.That(text[1], Is.EqualTo(2 + 15 * 3));
            Assert.That(large[1] & 0x80, Is.EqualTo(0x80), "a two byte length past 127");
            Assert.That((large[1] & 0x7f) << 8 | large[2], Is.EqualTo(large.Length));
            Assert.That(Rdp.ScancodeEvent(0x53, true, true), Is.EqualTo(new byte[] { 0x03, 0x53 }), "released and extended");
            Assert.That(Rdp.UnicodeEvent('€', false), Is.EqualTo(new byte[] { 0x80, 0xAC, 0x20 }));
            Assert.That(Rdp.WheelFlags(false, false), Is.EqualTo(0x0200 | 120), "up");
            Assert.That(Rdp.WheelFlags(false, true), Is.EqualTo(0x0200 | 0x0100 | 0x88), "down, -120 in nine bits");
            Assert.That(Rdp.WheelFlags(true, false), Is.EqualTo(0x0400 | 120), "right");
            Assert.That(Rdp.Scancode("meta"), Is.EqualTo(((byte)0x5B, true)));
            Assert.Throws<ArgumentException>(() => Rdp.Scancode("é"));
            Assert.That(Rdp.FastPathInputs(Enumerable.Repeat(move, 16)), Has.Length.EqualTo(2), "fifteen events a PDU");
            Assert.That(Rdp.HasUserInput(click), Is.True);
            Assert.That(Rdp.HasUserInput(Rdp.FastPathInput([Rdp.ScancodeEvent(0x1C, false, false)])), Is.True);
            Assert.That(Rdp.HasUserInput(Rdp.FastPathInput([move])), Is.False, "a move alone");
        });
    }

    //RustDesk input is mouse and key event messages, which the gateway's filter lets through as the window's.
    [Test]
    public void RustDeskInputPassesTheGatewaysFilter() {
        static (int field, Dictionary<int, List<ulong>> values, string text) Read(byte[] message) {
            RustDesk.ProtoReader reader = new RustDesk.ProtoReader(message);
            reader.Next();
            int field = reader.Field;
            Dictionary<int, List<ulong>> values = new Dictionary<int, List<ulong>>();
            string text = String.Empty;
            RustDesk.ProtoReader inner = reader.Nested();
            while (inner.Next()) {
                if (inner.WireType == 2) text = inner.String();
                else (values.TryGetValue(inner.Field, out List<ulong>? list) ? list : values[inner.Field] = new List<ulong>()).Add(inner.Value);
            }
            return (field, values, text);
        }

        byte[] press = RustDesk.MouseEvent(1 << 3 | 1, 2880, -20);
        byte[] copy = RustDesk.KeyPress("c", [4]);
        byte[] enter = RustDesk.KeyPress("enter", []);
        byte[] typed = RustDesk.KeySequence("hello");

        Assert.Multiple(() => {
            Assert.That(Read(press).field, Is.EqualTo(RustDesk.MOUSE_EVENT));
            Assert.That(Read(press).values[1], Is.EqualTo(new ulong[] { 9 }), "left button down");
            Assert.That(Read(press).values[2], Is.EqualTo(new ulong[] { 5760 }), "zigzag x");
            Assert.That(Read(press).values[3], Is.EqualTo(new ulong[] { 39 }), "zigzag -20");
            Assert.That(Read(copy).values[4], Is.EqualTo(new ulong[] { 'c' }), "a character as its code point");
            Assert.That(Read(copy).values[8], Is.EqualTo(new ulong[] { 4 }), "with ctrl held");
            Assert.That(Read(copy).values[2], Is.EqualTo(new ulong[] { 1 }), "pressed");
            Assert.That(Read(enter).values[3], Is.EqualTo(new ulong[] { 27 }), "a named key as its control key");
            Assert.That(Read(typed).text, Is.EqualTo("hello"));
            Assert.That(Read(RustDesk.CtrlAltDel()).values[3], Is.EqualTo(new ulong[] { 100 }));
            Assert.Throws<ArgumentException>(() => RustDesk.KeyPress("hyper", []));

            foreach (byte[] message in new[] { press, copy, enter, typed }) {
                Assert.That(RustDesk.IsAllowedClientMessage(message, out bool interaction), Is.True);
                Assert.That(interaction, Is.True);
            }
            Assert.That(RustDesk.IsAllowedClientMessage(RustDesk.MouseEvent(0, 10, 10), out bool moved), Is.True);
            Assert.That(moved, Is.False, "a move alone");
        });
    }

    [Test]
    public void ImagesHaveTheirSize() {
        Assert.Multiple(() => {
            Assert.That(Ares.ImageSize(new Ares.Frame("image/png", Png(1280, 720))), Is.EqualTo((1280, 720)));
            Assert.That(Ares.ImageSize(new Ares.Frame("image/jpeg", Jpeg(640, 480))), Is.EqualTo((640, 480)));
            Assert.That(Ares.ImageSize(new Ares.Frame("image/jpeg", [0xFF, 0xD8, 0xFF, 0xD9])), Is.Null);
        });
    }

    //The window answers a request for its screen, and says when it is in view only, which stops the input.
    [Test]
    public async Task ScreenshotsComeFromTheWindow() {
        await using Desktop desktop = await Desktop.OpenAsync(sessionId, 1920, 0, 1920, 1080, 1280, 720);

        RemoteDesktop.Screenshot screen = await desktop.Session.ScreenshotAsync(CancellationToken.None);
        desktop.Session.OnWindowMessage("{\"ares\":\"viewOnly\",\"viewOnly\":true}"u8);
        InvalidOperationException? viewOnly = Assert.ThrowsAsync<InvalidOperationException>(() => desktop.Session.LeftClickAsync(10, 10, CancellationToken.None));
        desktop.Session.OnWindowMessage("{\"ares\":\"viewOnly\",\"viewOnly\":false}"u8);
        await desktop.Session.LeftClickAsync(10, 10, CancellationToken.None);

        desktop.Error = "The window shows no picture yet.";
        InvalidOperationException? none = Assert.ThrowsAsync<InvalidOperationException>(() => desktop.Session.ScreenshotAsync(CancellationToken.None));

        Assert.Multiple(() => {
            Assert.That(desktop.Requests[0], Is.EqualTo("{\"ares\":\"screenshot\",\"id\":1}"));
            Assert.That(screen, Is.EqualTo(new RemoteDesktop.Screenshot(desktop.Image, 1920, 0, 1920, 1080)));
            Assert.That(viewOnly?.Message, Does.Contain("view only"));
            Assert.That(desktop.Session.Written, Is.EqualTo(new[] { "move 10,10", "left 10,10 x1" }));
            Assert.That(desktop.Session.Interactions, Is.EqualTo(1));
            Assert.That(none?.Message, Is.EqualTo("The window shows no picture yet."));
        });
    }

    //While A.R.E.S. responses work in a desktop, its window shows "Controlled by A.R.E.S.": each message says how it is when it goes,
    //so changes that cross leave the window right.
    [Test]
    public async Task TheWindowIsToldOfControl() {
        await using Desktop desktop = await Desktop.OpenAsync(sessionId, 0, 0, 1920, 1080, 1920, 1080);

        async Task<bool> Told(int count) {
            for (int i = 0; i < 100; i++) {
                lock (desktop.Controlled) if (desktop.Controlled.Count >= count) return desktop.Controlled[^1];
                await Task.Delay(50);
            }
            throw new TimeoutException("The window was not told.");
        }

        desktop.Session.Control(true);
        desktop.Session.Control(true);
        desktop.Session.Control(false);
        bool oneLeft = await Told(3);
        desktop.Session.Control(false);
        bool none = await Told(4);

        Assert.Multiple(() => {
            Assert.That(oneLeft, Is.True, "one response still works in it");
            Assert.That(none, Is.False);
            Assert.That(desktop.Requests, Is.Empty, "nothing for the window to answer");
        });
    }

    //x and y are pixels of the newest screenshot, which shows a part of the host's screen: here the second of two screens, halved.
    //Each call returns a screenshot, and only the newest one goes to the model.
    [Test]
    public async Task CoordinatesArePixelsOfTheNewestScreenshot() {
        SignIn(Auth.PopulateAccessPath(["ares:write", "rdp:write"]));
        await using Desktop desktop = await Desktop.OpenAsync(sessionId, 1920, 0, 1920, 1080, 960, 540);

        List<JsonDocument> payloads = await ChatAsync("ollama", AllowEach,
            Call("ollama", new { action = "left_click", x = 100, y = 100 }),
            Call("ollama", new { action = "screenshot" }),
            Call("ollama", new { action = "double_click", x = 480, y = 270, wait = 0 }),
            Call("ollama", new { action = "scroll", direction = "down", wait = 0 }),
            Call("ollama", new { action = "keys", keys = "ctrl+a delete", wait = 0 }),
            Call("ollama", new { action = "type", text = "hello\nworld", wait = 0 }),
            ANSWER);

        string[] results = ToolResults(payloads[^1]);
        static string? Done(string result) => JsonDocument.Parse(result).RootElement.GetProperty("done").GetString();
        JsonElement[] screenshots = payloads[^1].RootElement.GetProperty("messages").EnumerateArray().Where(message => message.TryGetProperty("images", out _)).ToArray();

        Assert.Multiple(() => {
            Assert.That(results[0], Does.Contain("Take a screenshot first"));
            Assert.That(results[1], Is.EqualTo("{\"session\":\"" + desktop.Session.Id + "\",\"kind\":\"rdp\",\"screenshot\":{\"width\":960,\"height\":540}}"), "the protocol names the card");
            Assert.That(results.Skip(2).Select(Done), Is.EqualTo(new[] {
                "Double-clicked at 480, 270",
                "Scrolled down 3 at 480, 270", //the middle of the screen
                "Pressed ctrl+a delete",
                "Typed 11 characters"
            }));
            Assert.That(desktop.Session.Written, Is.EqualTo(new[] {
                "move 2880,540", "left 2880,540 x2",
                "scroll 2880,540 0,3",
                "keys ctrl+a", "keys delete",
                "text hello\nworld"
            }));
            Assert.That(screenshots, Has.Length.EqualTo(1), "only the newest");
            Assert.That(screenshots[0].GetProperty("images")[0].GetString(), Is.EqualTo(Convert.ToBase64String(Png(960, 540))));
            Assert.That(payloads[^1].RootElement.GetProperty("messages").EnumerateArray().Count(message => message.TryGetProperty("content", out JsonElement content) && content.GetString() == "[An earlier screenshot, left out]"), Is.EqualTo(4));
            Assert.That(UserMessage(payloads[1]), Does.EndWith($"[Open now, to reuse by session id: remote_desktop {desktop.Session.Id} (RDP, 10.0.0.5:3389)]"));
            Assert.That(ToolDescription(payloads[1], "remote_desktop"), Does.Not.Contain(desktop.Session.Id), "the tools stay the same, for the providers' caches");
        });
    }

    //Anthropic and OpenAI take a screenshot in its tool result, other providers in a user message after the results.
    [TestCase("anthropic")]
    [TestCase("openai")]
    [TestCase("xai")]
    public async Task ScreenshotsGoWithTheResultsInEachProvidersFormat(string type) {
        SignIn(Auth.PopulateAccessPath(["ares:write", "rdp:write"]));
        await using Desktop desktop = await Desktop.OpenAsync(sessionId, 0, 0, 1920, 1080, 1280, 720);

        List<JsonDocument> payloads = await ChatAsync(type, null, Call(type, new { action = "screenshot" }), type switch {
            "anthropic" => "{\"content\":[{\"type\":\"text\",\"text\":\"Done.\"}]}",
            "openai"    => OPENAI_ANSWER,
            _           => "{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"Done.\"}}]}"
        });

        JsonElement messages = payloads[1].RootElement.GetProperty(type == "openai" ? "input" : "messages");
        JsonElement last = messages[messages.GetArrayLength() - 1];
        string base64 = Convert.ToBase64String(Png(1280, 720));

        Assert.Multiple(() => {
            switch (type) {
            case "anthropic":
                JsonElement content = last.GetProperty("content")[0].GetProperty("content");
                Assert.That(last.GetProperty("content")[0].GetProperty("type").GetString(), Is.EqualTo("tool_result"));
                Assert.That(content[0].GetProperty("text").GetString(), Does.Contain("\"width\":1280"));
                Assert.That(content[1].GetProperty("source").GetProperty("data").GetString(), Is.EqualTo(base64));
                break;

            case "openai":
                JsonElement output = last.GetProperty("output");
                Assert.That(last.GetProperty("type").GetString(), Is.EqualTo("function_call_output"));
                Assert.That(output[0].GetProperty("type").GetString(), Is.EqualTo("input_text"));
                Assert.That(output[0].GetProperty("text").GetString(), Does.Contain("\"width\":1280"));
                Assert.That(output[1].GetProperty("type").GetString(), Is.EqualTo("input_image"));
                Assert.That(output[1].GetProperty("image_url").GetString(), Is.EqualTo($"data:image/png;base64,{base64}"));
                break;

            default:
                Assert.That(messages[messages.GetArrayLength() - 2].GetProperty("role").GetString(), Is.EqualTo("tool"));
                Assert.That(last.GetProperty("role").GetString(), Is.EqualTo("user"));
                Assert.That(last.GetProperty("content")[1].GetProperty("image_url").GetProperty("url").GetString(), Is.EqualTo($"data:image/png;base64,{base64}"));
                break;
            }
        });
    }

    //OpenAI takes function tools with a reasoning level through its Responses API. Its output items go back with the results, streamed or not,
    //without their ids, as nothing is stored, and a reasoning item only with its encrypted reasoning.
    [TestCase(false)]
    [TestCase(true)]
    public async Task OpenAiCallsGoBackWithTheirReasoning(bool streaming) {
        SignIn(Auth.PopulateAccessPath(["ares:write", "rdp:write"]));
        await using Desktop desktop = await Desktop.OpenAsync(sessionId, 0, 0, 1920, 1080, 1280, 720);

        object[] items = [
            new { type = "reasoning", id = "rs_encrypted", summary = Array.Empty<object>(), encrypted_content = "ENCRYPTED" },
            new { type = "reasoning", id = "rs_unreadable", summary = Array.Empty<object>() },
            new { type = "message", id = "msg_1", role = "assistant", status = "completed", content = new[] { new { type = "output_text", text = "Taking a screenshot." } } },
            new { type = "function_call", id = "fc_1", call_id = "call_screenshot", name = "remote_desktop", arguments = "{\"action\":\"screenshot\"}", status = "completed" }
        ];

        const string completed = "data: {\"type\":\"response.completed\",\"response\":{\"status\":\"completed\",\"error\":null}}\n\n";
        string call = streaming
            ? String.Concat(items.Select((item, i) => "data: " + JsonSerializer.Serialize(new { type = "response.output_item.done", output_index = i, item }) + "\n\n")) + completed
            : JsonSerializer.Serialize(new { status = "completed", error = (object?)null, output = items });
        string answer = streaming ? "data: {\"type\":\"response.output_text.delta\",\"delta\":\"Done.\"}\n\n" + completed : OPENAI_ANSWER;

        List<JsonDocument> payloads = await ChatAsync("openai", null, true, null, "high", streaming, [call, answer]);

        JsonElement first = payloads[0].RootElement;
        JsonElement tool = first.GetProperty("tools")[0];
        JsonElement[] input = payloads[1].RootElement.GetProperty("input").EnumerateArray().Skip(2).ToArray(); //after the persona and the user's message

        Assert.Multiple(() => {
            Assert.That(first.GetProperty("reasoning").GetProperty("effort").GetString(), Is.EqualTo("high"));
            Assert.That(first.TryGetProperty("reasoning_effort", out _), Is.False);
            Assert.That(tool.GetProperty("type").GetString(), Is.EqualTo("function"));
            Assert.That(tool.GetProperty("name").GetString(), Is.Not.Empty);
            Assert.That(tool.TryGetProperty("function", out _), Is.False);
            Assert.That(tool.GetProperty("strict").GetBoolean(), Is.False, "the tools have optional parameters");

            Assert.That(input.Select(item => item.GetProperty("type").GetString()), Is.EqualTo(new[] { "reasoning", "message", "function_call", "function_call_output" }));
            Assert.That(input.Count(item => item.TryGetProperty("id", out _)), Is.Zero);
            Assert.That(input[0].GetProperty("encrypted_content").GetString(), Is.EqualTo("ENCRYPTED"));
            Assert.That(input[1].GetProperty("content")[0].GetProperty("text").GetString(), Is.EqualTo("Taking a screenshot."));
            Assert.That(input[2].GetProperty("call_id").GetString(), Is.EqualTo("call_screenshot"));
            Assert.That(input[2].GetProperty("arguments").GetString(), Is.EqualTo("{\"action\":\"screenshot\"}"));
            Assert.That(input[3].GetProperty("call_id").GetString(), Is.EqualTo("call_screenshot"));
            Assert.That(payloads[1].RootElement.GetRawText(), Does.Not.Contain("rs_unreadable"));
        });
    }

    //Supervised, input waits for the user and a screenshot does not. Input the session can not take is refused before it is asked.
    [Test]
    public async Task SupervisedInputIsAskedFirst() {
        SignIn(Auth.PopulateAccessPath(["ares:write", "rdp:write"]));
        await using Desktop desktop = await Desktop.OpenAsync(sessionId, 0, 0, 1920, 1080, 1920, 1080);

        List<string> asked = new List<string>();
        List<string?> kinds = new List<string?>();
        Task<bool?[]> Approve(Ares.ToolApproval[] approvals) {
            asked.AddRange(approvals.Select(approval => approval.Arguments));
            kinds.AddRange(approvals.Select(approval => approval.Kind));
            return Task.FromResult(approvals.Select(_ => (bool?)false).ToArray());
        }

        await ChatAsync("ollama", Approve, Call("ollama", new { action = "screenshot" }), Call("ollama", new { action = "left_click", x = 5, y = 5 }), ANSWER);
        desktop.Session.Refused = "The session is still connecting.";
        List<JsonDocument> payloads = await ChatAsync("ollama", Approve, Call("ollama", new { action = "left_click", x = 5, y = 5 }), ANSWER);

        Assert.Multiple(() => {
            Assert.That(asked, Is.EqualTo(new[] { "{\"action\":\"left_click\",\"x\":5,\"y\":5}" }));
            Assert.That(kinds, Is.EqualTo(new[] { "rdp" }), "the session's protocol names the card the user is asked with");
            Assert.That(desktop.Session.Written, Is.Empty, "denied");
            Assert.That(ToolResults(payloads[^1])[0], Does.Contain("The session is still connecting."));
        });
    }

    //Only the user's sessions, of the protocols they can use, and only for models that see.
    [Test]
    public async Task DesktopsAreTheUsersAndNeedVision() {
        SignIn(Auth.PopulateAccessPath(["ares:write", "vnc:write"]));
        await using Desktop desktop = await Desktop.OpenAsync(sessionId, 0, 0, 1920, 1080, 1920, 1080); //an RDP session
        await using Desktop other = await Desktop.OpenAsync("someone-else", 0, 0, 1920, 1080, 1920, 1080);

        List<JsonDocument> seeing = await ChatAsync("ollama", null, Call("ollama", new { action = "screenshot", session = desktop.Session.Id }), ANSWER);
        List<JsonDocument> blind = await ChatAsync("ollama", null, false, ANSWER);

        SignIn(Auth.PopulateAccessPath(["ares:write", "rdp:write"]));
        List<JsonDocument> others = await ChatAsync("ollama", null, Call("ollama", new { action = "screenshot", session = other.Session.Id }), ANSWER);

        Assert.Multiple(() => {
            Assert.That(OfferedTools(seeing[0]), Is.EqualTo(new[] { "load_remote_access" }));
            Assert.That(seeing[0].RootElement.GetProperty("tools")[0].GetProperty("function").GetProperty("description").GetString(),
                Does.Contain("callable: remote_desktop. remote_desktop opens a device's RDP, VNC or RustDesk desktop, and sees and uses it"), "a model knows to load it for a desktop");
            Assert.That(ToolResults(seeing[^1])[0], Does.Contain("No remote desktop is open"), "an RDP session, to a user of VNC");
            Assert.That(OfferedTools(blind[0]), Is.Empty);
            Assert.That(ToolResults(others[^1])[0], Does.Contain("No open remote desktop has this id").And.Contain(desktop.Session.Id).And.Not.Contain(other.Session.Id));
            Assert.That(desktop.Requests, Is.Empty);
            Assert.That(other.Requests, Is.Empty);
        });
    }

    //Opening a device's desktop is put to the user first. Their A.R.E.S. window is told what to open, as the device's page would:
    //its address, its RDP port and its saved credential, never a password, and the call gets the session of the window that names its request.
    [Test]
    public async Task OpenedWindowsAreTheDevicesAfterApproval() {
        using Devices devices = new Devices();
        devices.Add("pc1", ("name", "pc-1"), ("ip", "10.0.0.7; 10.0.1.7"), ("ports", "445; 3389"), ("credentials", "6c2f1a4e-9d3b-4f7a-8e21-3b5c7d9e1f20"));
        devices.Add("mac1", ("name", "mac-1"), ("hostname", "mac-1.local"), ("ports", "5900"), ("vnc password", "s3cret"));
        SignIn(Auth.PopulateAccessPath(["ares:write", "rdp:write", "vnc:write", "devices:read", "vault:read"]));

        List<string> asked = new List<string>();
        List<string?> kinds = new List<string?>();
        Task<bool?[]> Approve(Ares.ToolApproval[] approvals) {
            asked.AddRange(approvals.Select(approval => approval.Arguments));
            kinds.AddRange(approvals.Select(approval => approval.Kind));
            return Task.FromResult(approvals.Select(_ => (bool?)true).ToArray());
        }

        //the browser opens the window, which connects naming the request
        List<string> events = new List<string>();
        ConcurrentBag<Desktop> opened = new ConcurrentBag<Desktop>();
        Task Notify(object value) {
            string json = JsonSerializer.Serialize(value);
            events.Add(json);
            using JsonDocument doc = JsonDocument.Parse(json);
            string request = doc.RootElement.GetProperty("request").GetString()!;
            string file = doc.RootElement.GetProperty("file").GetString()!;
            _ = Task.Run(async () => opened.Add(await Desktop.OpenAsync(sessionId, 0, 0, 1920, 1080, 1280, 720, file, request)));
            return Task.CompletedTask;
        }

        try {
            List<JsonDocument> payloads = await ChatAsync("ollama", Approve, true, Notify, Call("ollama", new { action = "open", device = "pc-1" }), Call("ollama", new { action = "open", device = "mac-1" }), ANSWER);
            string[] results = ToolResults(payloads[^1]);
            Desktop[] windows = opened.ToArray();

            using JsonDocument rdp = JsonDocument.Parse(events[0]);
            using JsonDocument vnc = JsonDocument.Parse(events[1]);
            using JsonDocument first = JsonDocument.Parse(results[0]);

            Assert.Multiple(() => {
                Assert.That(asked, Is.EqualTo(new[] { "{\"action\":\"open\",\"device\":\"pc-1\"}", "{\"action\":\"open\",\"device\":\"mac-1\"}" }));
                Assert.That(kinds, Is.EqualTo(new[] { "rdp", "vnc" }), "the approval names the protocol, though the call does not");
                Assert.That(rdp.RootElement.GetProperty("type").GetString(), Is.EqualTo("desktop"));
                Assert.That(rdp.RootElement.GetProperty("kind").GetString(), Is.EqualTo("rdp"));
                Assert.That(rdp.RootElement.GetProperty("host").GetString(), Is.EqualTo("10.0.0.7"));
                Assert.That(rdp.RootElement.GetProperty("port").GetInt32(), Is.EqualTo(3389));
                Assert.That(rdp.RootElement.GetProperty("credential").GetString(), Is.EqualTo("6c2f1a4e-9d3b-4f7a-8e21-3b5c7d9e1f20"));
                Assert.That(vnc.RootElement.GetProperty("kind").GetString(), Is.EqualTo("vnc"));
                Assert.That(vnc.RootElement.GetProperty("host").GetString(), Is.EqualTo("mac-1.local"));
                Assert.That(vnc.RootElement.GetProperty("passwordAttribute").GetString(), Is.EqualTo("vnc password"), "the gateway reads it, the window names it");
                Assert.That(events[1], Does.Not.Contain("s3cret"));
                Assert.That(first.RootElement.GetProperty("done").GetString(), Is.EqualTo("Opened RDP 10.0.0.7:3389"));
                Assert.That(first.RootElement.GetProperty("screenshot").GetProperty("width").GetInt32(), Is.EqualTo(1280));
                Assert.That(windows.Select(window => window.Session.Id), Does.Contain(first.RootElement.GetProperty("session").GetString()));
                Assert.That(windows.Sum(window => window.Screenshots), Is.EqualTo(2), "a screenshot each");
            });
        }
        finally {
            foreach (Desktop window in opened) await window.DisposeAsync();
        }
    }

    //A desktop of the device that is open already is used again, without a new window.
    [Test]
    public async Task OpeningUsesTheDevicesOpenDesktop() {
        using Devices devices = new Devices();
        devices.Add("pc1", ("name", "pc-1"), ("ip", "10.0.0.7"), ("ports", "3389"));
        SignIn(Auth.PopulateAccessPath(["ares:write", "rdp:write", "devices:read"]));
        await using Desktop desktop = await Desktop.OpenAsync(sessionId, 0, 0, 1920, 1080, 1280, 720, "pc1");

        int notified = 0;
        List<JsonDocument> payloads = await ChatAsync("ollama", null, true, _ => { notified++; return Task.CompletedTask; }, Call("ollama", new { action = "open", device = "pc-1" }), ANSWER);
        using JsonDocument result = JsonDocument.Parse(ToolResults(payloads[^1])[0]);

        Assert.Multiple(() => {
            Assert.That(notified, Is.Zero);
            Assert.That(result.RootElement.GetProperty("session").GetString(), Is.EqualTo(desktop.Session.Id));
            Assert.That(result.RootElement.GetProperty("done").GetString(), Is.EqualTo("RDP 10.0.0.7:3389 was open already"));
        });
    }

    //What can not be opened is refused before it is put to the user.
    [TestCase("{\"action\":\"open\",\"device\":\"both\"}", "has more than one remote desktop: rdp, vnc. Give the protocol.")]
    [TestCase("{\"action\":\"open\",\"device\":\"none\"}", "lists no RDP, VNC or RustDesk port")]
    [TestCase("{\"action\":\"open\",\"device\":\"no-such-device\"}", "No device in the devices database matches no-such-device")]
    [TestCase("{\"action\":\"open\",\"device\":\"two-logins\"}", "has more than one saved credential for RDP")]
    [TestCase("{\"action\":\"open\",\"host\":\"10.0.0.9\"}", "Give the protocol: rdp, vnc or rustdesk.")]
    [TestCase("{\"action\":\"open\",\"host\":\"10.0.0.9\",\"protocol\":\"rustdesk\"}", "You are not authorized to use RustDesk.")]
    [TestCase("{\"action\":\"open\"}", "Give a device, or a host.")]
    public async Task OpeningNeedsOneDesktop(string arguments, string error) {
        using Devices devices = new Devices();
        devices.Add("both", ("name", "both"), ("ip", "10.0.0.8"), ("ports", "3389;5900"));
        devices.Add("none", ("name", "none"), ("ip", "10.0.0.10"), ("ports", "22"));
        devices.Add("two-logins", ("name", "two-logins"), ("ip", "10.0.0.11"), ("ports", "3389"), ("credentials", "6c2f1a4e-9d3b-4f7a-8e21-3b5c7d9e1f20;0b9d2c1a-3e4f-4a5b-8c7d-6e5f4a3b2c1d"));
        SignIn(Auth.PopulateAccessPath(["ares:write", "rdp:write", "vnc:write", "devices:read", "vault:read"]));

        int asked = 0, notified = 0;
        Task<bool?[]> Approve(Ares.ToolApproval[] approvals) {
            asked += approvals.Length;
            return Task.FromResult(approvals.Select(_ => (bool?)true).ToArray());
        }

        string call = $"{{\"message\":{{\"role\":\"assistant\",\"content\":\"\",\"tool_calls\":[{{\"function\":{{\"name\":\"remote_desktop\",\"arguments\":{arguments}}}}}]}},\"done\":true}}";
        List<JsonDocument> payloads = await ChatAsync("ollama", Approve, true, _ => { notified++; return Task.CompletedTask; }, call, ANSWER);

        Assert.Multiple(() => {
            Assert.That(ToolResults(payloads[^1])[0], Does.Contain(error));
            Assert.That(asked, Is.Zero);
            Assert.That(notified, Is.Zero);
        });
    }

    //Opening a host's desktop with a vault credential sends it to the host: the call waits for the user in either mode,
    //and without anyone to ask, it does not run. A device's desktop is opened at the device's address, as usual.
    [Test]
    public async Task OpeningAHostWithACredentialAlwaysWaitsForTheUser() {
        byte[]? saved = File.Exists(Data.FILE_VAULT) ? File.ReadAllBytes(Data.FILE_VAULT) : null;
        Directory.CreateDirectory(Path.GetDirectoryName(Data.FILE_VAULT)!);
        Vault.PersistAll([new Vault.CredentialEntry { guid = Guid.NewGuid(), name = "Lab login", username = "admin", password = "s3cret" }]);

        try {
            using Devices devices = new Devices();
            devices.Add("pc1", ("name", "pc-1"), ("ip", "10.0.0.7"), ("ports", "3389"));
            SignIn(Auth.PopulateAccessPath(["ares:write", "rdp:write", "devices:read", "vault:read"]));

            List<Ares.ToolApproval> asked = new List<Ares.ToolApproval>();
            int notified = 0;
            Task<bool?[]> Deny(Ares.ToolApproval[] approvals) {
                asked.AddRange(approvals);
                return Task.FromResult(approvals.Select(_ => (bool?)false).ToArray());
            }
            Task Notify(object value) { notified++; return Task.CompletedTask; }

            object host = new { action = "open", host = "10.0.0.9", protocol = "rdp", credential = "Lab login" };
            await ChatAsync("ollama", Deny, true, Notify, Call("ollama", host), ANSWER);
            await ChatAsync("ollama", Deny, true, Notify, Call("ollama", new { action = "open", device = "pc-1", credential = "Lab login" }), ANSWER);
            List<JsonDocument> unattended = await ChatAsync("ollama", null, true, Notify, Call("ollama", host), ANSWER);

            Assert.Multiple(() => {
                Assert.That(asked.Select(approval => approval.Always), Is.EqualTo(new[] { true, false }));
                Assert.That(ToolResults(unattended[^1])[0], Does.Contain("the user can not be asked here"));
                Assert.That(notified, Is.Zero, "no window opened");
            });
        }
        finally {
            if (saved is null) File.Delete(Data.FILE_VAULT);
            else File.WriteAllBytes(Data.FILE_VAULT, saved);
        }
    }

    //The gateways log and record a window A.R.E.S. asked to open as A.R.E.S. on behalf of the user: one that names the request
    //of a call of the user's. Also once the call no longer waits for it, as when the window reconnects by itself.
    //A window the user opened, or connected again by hand, names none and is theirs.
    [Test]
    public void GatewaysLogTheWindowsAresOpensAsAres() {
        string request = Guid.NewGuid().ToString("N");
        _ = RemoteDesktop.Expect("alice", request);
        try {
            Assert.Multiple(() => {
                Assert.That(RemoteDesktop.Origin("alice", request), Is.EqualTo("A.R.E.S. o/b/o alice"));
                Assert.That(RemoteDesktop.Origin("bob", request), Is.EqualTo("bob"), "another user's request");
                Assert.That(RemoteDesktop.Origin("alice", "no-such-request"), Is.EqualTo("alice"));
                Assert.That(RemoteDesktop.Origin("alice", null), Is.EqualTo("alice"), "a window the user opened");
            });
        }
        finally {
            RemoteDesktop.Forget(request);
        }

        Assert.That(RemoteDesktop.Origin("alice", request), Is.EqualTo("A.R.E.S. o/b/o alice"), "a reconnect, once no call waits for it");
    }

    //For a device without a vault credential, the VNC gateway reads its saved password itself, so the window only names the attribute.
    //Only for the device's own address and VNC ports, so the password does not go to another host.
    [Test]
    public void TheVncGatewayReadsTheDevicesPasswordForItsOwnAddress() {
        using Devices devices = new Devices();
        devices.Add("mac1", ("name", "mac-1"), ("hostname", "mac-1.local"), (".overwriteprotocol", "uvnc:5901"), ("vnc password", "s3cret"), ("uvnc password", "u-s3cret"), ("password", "other"));
        devices.Add("mac2", ("name", "mac-2"), ("ip", "10.0.0.9"));

        Assert.Multiple(() => {
            Assert.That(Vnc.DevicePassword("mac1", "vnc password", "mac-1.local", 5900), Is.EqualTo("s3cret"));
            Assert.That(Vnc.DevicePassword("mac1", "uvnc password", "MAC-1.local", 5901), Is.EqualTo("u-s3cret"));
            Assert.That(Vnc.DevicePassword("mac1", "vnc password", "10.0.0.66", 5900), Is.Null, "another host");
            Assert.That(Vnc.DevicePassword("mac1", "vnc password", "mac-1.local", 22), Is.Null, "another port");
            Assert.That(Vnc.DevicePassword("mac1", "password", "mac-1.local", 5900), Is.Null, "only a VNC password");
            Assert.That(Vnc.DevicePassword("mac2", "vnc password", "10.0.0.9", 5900), Is.Null, "none saved");
            Assert.That(Vnc.DevicePassword("no-such-device", "vnc password", "mac-1.local", 5900), Is.Null);
        });
    }

    //Through the gateway's route: it answers the VNC server's challenge with the device's saved password.
    [Test]
    public async Task TheVncGatewayLogsInWithTheDevicesPassword() {
        using TcpListener server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        int vncPort = ((IPEndPoint)server.LocalEndpoint).Port;

        using Devices devices = new Devices();
        devices.Add("mac1", ("name", "mac-1"), ("ip", "127.0.0.1"), (".overwriteprotocol", $"vnc:{vncPort}"), ("vnc password", "s3cret"));
        SignIn(Auth.PopulateAccessPath(["ares:write", "vnc:write", "devices:read", "vault:read"]));

        //RFB 3.8 with VNC authentication
        byte[] challenge = RandomNumberGenerator.GetBytes(16);
        Task<byte[]> answered = Task.Run(async () => {
            using TcpClient client = await server.AcceptTcpClientAsync();
            NetworkStream stream = client.GetStream();
            await stream.WriteAsync("RFB 003.008\n"u8.ToArray());
            await stream.ReadExactlyAsync(new byte[12]);
            await stream.WriteAsync(new byte[] { 1, 2 });
            await stream.ReadExactlyAsync(new byte[1]);
            await stream.WriteAsync(challenge);
            byte[] response = new byte[16];
            await stream.ReadExactlyAsync(response);
            await stream.WriteAsync(new byte[4]);
            return response;
        });

        int appPort = FreePort();
        Listener app = new Listener("127.0.0.1", (ushort)appPort, Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../Protest/Front")));
        _ = app.StartAsync();
        try {
            using ClientWebSocket window = new ClientWebSocket();
            window.Options.SetRequestHeader("Cookie", $"{Auth.SESSION_COOKIE}={sessionId}");
            window.Options.SetRequestHeader("Origin", $"http://127.0.0.1:{appPort}");
            await window.ConnectAsync(new Uri($"ws://127.0.0.1:{appPort}/ws/vnc?target=127.0.0.1:{vncPort}&file=mac1&passwordattribute=vnc%20password"), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));

            Assert.That(await answered.WaitAsync(TimeSpan.FromSeconds(10)), Is.EqualTo(Vnc.EncryptChallenge("s3cret", challenge)));
        }
        finally {
            app.Stop();
        }
    }

    //RFC 2409's 1024-bit MODP group, the size of Apple's key.
    private static readonly byte[] ARD_PRIME = Convert.FromHexString(
        "FFFFFFFFFFFFFFFFC90FDAA22168C234C4C6628B80DC1CD129024E088A67CC74020BBEA63B139B22514A08798E3404DD" +
        "EF9519B3CD3A431B302B0A6DF25F14374FE1356D6D51C245E485B576625E7EC6F44C42E9A637ED6B0BFF5CB6F406B7ED" +
        "EE386BFB5A899FA5AE9F24117C4B1FE649286651ECE65381FFFFFFFFFFFFFFFF");

    //A Mac's half of Apple's authentication: its key, and what it reads from the client's answer.
    private sealed class ArdServer {
        private readonly System.Numerics.BigInteger privateKey = new System.Numerics.BigInteger(RandomNumberGenerator.GetBytes(64), isUnsigned: true, isBigEndian: true);
        private readonly System.Numerics.BigInteger prime = new System.Numerics.BigInteger(ARD_PRIME, isUnsigned: true, isBigEndian: true);

        public byte[] PublicKey => Pad(System.Numerics.BigInteger.ModPow(2, privateKey, prime));

        //The generator, the key's length, the prime and the public key.
        public byte[] KeyMessage => [0, 2, (byte)(ARD_PRIME.Length >> 8), (byte)ARD_PRIME.Length, ..ARD_PRIME, ..PublicKey];

        private static byte[] Pad(System.Numerics.BigInteger value) {
            byte[] bytes = value.ToByteArray(isUnsigned: true, isBigEndian: true);
            return [..new byte[ARD_PRIME.Length - bytes.Length], ..bytes];
        }

        //The username and the password, each up to its NUL, and the client's public key.
        public (string username, string password, byte[] login, byte[] clientKey) Read(byte[] response) {
            byte[] clientKey = response[128..];
            byte[] shared = Pad(System.Numerics.BigInteger.ModPow(new System.Numerics.BigInteger(clientKey, isUnsigned: true, isBigEndian: true), privateKey, prime));

            using Aes aes = Aes.Create();
            aes.Key = MD5.HashData(shared);
            byte[] login = aes.DecryptEcb(response[..128], PaddingMode.None);

            string Field(int offset) => Encoding.UTF8.GetString(login, offset, Array.IndexOf(login, (byte)0, offset) - offset);
            return (Field(0), Field(64), login, clientKey);
        }
    }

    //The login is encrypted for the server's key alone, and each field ends in a NUL within its 64 bytes.
    [Test]
    public void ArdLoginsAreEncryptedForTheServersKey() {
        ArdServer server = new ArdServer();
        byte[] response = Vnc.ArdResponse(2, ARD_PRIME, server.PublicKey, "alice", "s3cret é")!;
        (string username, string password, _, byte[] clientKey) = server.Read(response);

        string longName = new string('n', 80);
        (string truncated, _, byte[] login, _) = server.Read(Vnc.ArdResponse(2, ARD_PRIME, server.PublicKey, longName, "")!);

        Assert.Multiple(() => {
            Assert.That(response, Has.Length.EqualTo(128 + ARD_PRIME.Length));
            Assert.That(username, Is.EqualTo("alice"));
            Assert.That(password, Is.EqualTo("s3cret é"));
            Assert.That(clientKey, Is.Not.EqualTo(server.PublicKey));
            Assert.That(truncated, Is.EqualTo(longName[..63]), "63 bytes and its NUL");
            Assert.That(login[63], Is.EqualTo(0));
            Assert.That(login[64], Is.EqualTo(0), "an empty password");
        });
    }

    [Test]
    public void ArdKeysThatCanNotBeAreRefused() {
        Assert.Multiple(() => {
            Assert.That(Vnc.ArdResponse(2, ARD_PRIME, new byte[ARD_PRIME.Length], "alice", "s3cret"), Is.Null, "a key of 0");
            Assert.That(Vnc.ArdResponse(2, ARD_PRIME, ARD_PRIME, "alice", "s3cret"), Is.Null, "a key of the prime");
            Assert.That(Vnc.ArdResponse(2, [0, 0, 2], [1], "alice", "s3cret"), Is.Null, "a prime too small");
        });
    }

    //A login with a username is a Mac account's: Apple's authentication where the server offers it, the VNC password otherwise.
    [Test]
    public void TheGatewayChoosesApplesAuthenticationForAUsername() {
        Assert.Multiple(() => {
            Assert.That(Vnc.ChooseSecurityType([30, 33, 36, 35], true), Is.EqualTo(30));
            Assert.That(Vnc.ChooseSecurityType([30, 2], true), Is.EqualTo(30));
            Assert.That(Vnc.ChooseSecurityType([30, 2], false), Is.EqualTo(2));
            Assert.That(Vnc.ChooseSecurityType([2, 1], true), Is.EqualTo(2));
            Assert.That(Vnc.ChooseSecurityType([1], false), Is.EqualTo(1));
            Assert.That(Vnc.ChooseSecurityType([30, 33], false), Is.EqualTo(0));
            Assert.That(Vnc.ChooseSecurityType([16, 19], true), Is.EqualTo(0));
        });
    }

    //Logs in to a server on a loopback port, as the gateway does, while serve plays the server's part.
    private static async Task<string> AuthenticateAgainst(string? username, string password, Func<NetworkStream, Task> serve) {
        using TcpListener server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        Task serving = Task.Run(async () => {
            using TcpClient client = await server.AcceptTcpClientAsync();
            await serve(client.GetStream());
        });

        using TcpClient tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)server.LocalEndpoint).Port);
        using CancellationTokenSource timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        string error = await Vnc.AuthenticateUpstream(tcp.GetStream(), username!, password, timeout.Token);
        tcp.Close();
        await serving.WaitAsync(TimeSpan.FromSeconds(10));
        return error;
    }

    [Test]
    public async Task MacsTellWhyTheLoginFailed() {
        ArdServer mac = new ArdServer();
        string error = await AuthenticateAgainst("alice", "wrong", async stream => {
            await stream.WriteAsync("RFB 003.889\n"u8.ToArray());
            await stream.ReadExactlyAsync(new byte[12]);
            await stream.WriteAsync(new byte[] { 4, 30, 33, 36, 35 });
            await stream.ReadExactlyAsync(new byte[1]);
            await stream.WriteAsync(mac.KeyMessage);
            await stream.ReadExactlyAsync(new byte[128 + ARD_PRIME.Length]);
            await stream.WriteAsync((byte[])[0, 0, 0, 1, 0, 0, 0, 21, .."Authentication failed"u8]);
        });

        Assert.That(error, Is.EqualTo("Authentication failed"));
    }

    [Test]
    public async Task MacsThatOnlyTakeAnAccountNeedAUsername() {
        string error = await AuthenticateAgainst(null, "s3cret", async stream => {
            await stream.WriteAsync("RFB 003.889\n"u8.ToArray());
            await stream.ReadExactlyAsync(new byte[12]);
            await stream.WriteAsync(new byte[] { 2, 30, 33 });
        });

        Assert.That(error, Does.Contain("username"));
    }

    //Through the gateway's route: a vault credential with a username logs in to a Mac's account with Apple's authentication.
    [Test]
    public async Task TheVncGatewayLogsInToAMacWithAVaultCredential() {
        using TcpListener server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        int vncPort = ((IPEndPoint)server.LocalEndpoint).Port;

        Vault.CredentialEntry login = new Vault.CredentialEntry { guid = Guid.NewGuid(), name = "Mac login", username = "alice", password = "s3cret" };
        using SavedVault vault = new SavedVault(login);
        SignIn(Auth.PopulateAccessPath(["vnc:write", "vault:read"]));

        ArdServer mac = new ArdServer();
        Task<(byte chosen, string username, string password)> answered = Task.Run(async () => {
            using TcpClient client = await server.AcceptTcpClientAsync();
            NetworkStream stream = client.GetStream();
            await stream.WriteAsync("RFB 003.889\n"u8.ToArray());
            await stream.ReadExactlyAsync(new byte[12]);
            await stream.WriteAsync(new byte[] { 3, 30, 33, 2 });
            byte[] chosen = new byte[1];
            await stream.ReadExactlyAsync(chosen);
            await stream.WriteAsync(mac.KeyMessage);
            byte[] response = new byte[128 + ARD_PRIME.Length];
            await stream.ReadExactlyAsync(response);
            await stream.WriteAsync(new byte[4]);
            (string username, string password, _, _) = mac.Read(response);
            return (chosen[0], username, password);
        });

        int appPort = FreePort();
        Listener app = new Listener("127.0.0.1", (ushort)appPort, Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../Protest/Front")));
        _ = app.StartAsync();
        try {
            using ClientWebSocket window = new ClientWebSocket();
            window.Options.SetRequestHeader("Cookie", $"{Auth.SESSION_COOKIE}={sessionId}");
            window.Options.SetRequestHeader("Origin", $"http://127.0.0.1:{appPort}");
            await window.ConnectAsync(new Uri($"ws://127.0.0.1:{appPort}/ws/vnc?target=127.0.0.1:{vncPort}&credential={login.guid}"), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));

            (byte chosen, string username, string password) = await answered.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Multiple(() => {
                Assert.That(chosen, Is.EqualTo(30));
                Assert.That(username, Is.EqualTo("alice"));
                Assert.That(password, Is.EqualTo("s3cret"));
            });
        }
        finally {
            app.Stop();
        }
    }

    private static async Task<(WebSocketMessageType type, byte[] data)> ReceiveWhole(WebSocket socket) {
        using MemoryStream message = new MemoryStream();
        byte[] buffer = new byte[8192];
        WebSocketReceiveResult result;
        do {
            result = await socket.ReceiveAsync(buffer, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
            message.Write(buffer, 0, result.Count);
        } while (!result.EndOfMessage && result.MessageType != WebSocketMessageType.Close);
        return (result.MessageType, message.ToArray());
    }

    //A remote desktop window's socket to a gateway of a Pro-test of its own, which stops with it.
    private sealed class GatewayWindow(ClientWebSocket socket, Listener app) : IDisposable {
        public ClientWebSocket Socket => socket;

        public void Dispose() {
            socket.Dispose();
            app.Stop();
        }
    }

    //A Pro-test of its own, for a test's browser.
    private static (Listener app, int port) StartApp() {
        int appPort = FreePort();
        Listener app = new Listener("127.0.0.1", (ushort)appPort, Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../Protest/Front")));
        _ = app.StartAsync();
        return (app, appPort);
    }

    private async Task<GatewayWindow> OpenWindow(string protocol, string query = "") {
        (Listener app, int appPort) = StartApp();

        ClientWebSocket socket = new ClientWebSocket();
        GatewayWindow window = new GatewayWindow(socket, app);
        socket.Options.SetRequestHeader("Cookie", $"{Auth.SESSION_COOKIE}={sessionId}");
        socket.Options.SetRequestHeader("Origin", $"http://127.0.0.1:{appPort}");
        await socket.ConnectAsync(new Uri($"ws://127.0.0.1:{appPort}/ws/{protocol}{query}"), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        return window;
    }

    //The VM's id goes to the host in a preconnection blob before TLS. The window approves the host's certificate, gets it
    //with the host's address and no X.224 confirm, and the TLS connection then carries the client's CredSSP and the rest.
    [Test]
    public async Task TheRdpGatewayOpensAHyperVConsole() {
        using X509Certificate2 certificate = MockCamera.CreateCertificate("CN=hyperv01");
        using TcpListener server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        int hostPort = ((IPEndPoint)server.LocalEndpoint).Port;
        SignIn(Auth.PopulateAccessPath(["rdp:write"]));

        Guid vm = Guid.NewGuid();
        TaskCompletionSource<byte[]> blobReceived = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task hyperV = Task.Run(async () => {
            using TcpClient client = await server.AcceptTcpClientAsync();
            NetworkStream network = client.GetStream();

            byte[] size = new byte[4];
            await network.ReadExactlyAsync(size);
            byte[] blob = new byte[BitConverter.ToUInt32(size)];
            size.CopyTo(blob, 0);
            await network.ReadExactlyAsync(blob.AsMemory(4));
            blobReceived.SetResult(blob);

            using SslStream tls = new SslStream(network, false);
            await tls.AuthenticateAsServerAsync(certificate);

            byte[] buffer = new byte[4096];
            int read;
            while ((read = await tls.ReadAsync(buffer)) > 0) { //the console answers in kind
                await tls.WriteAsync(buffer.AsMemory(0, read));
                await tls.FlushAsync();
            }
        });

        GatewayWindow window = await OpenWindow("rdp");
        ClientWebSocket socket = window.Socket;
        try {
            await socket.SendAsync(RdpTests.EncodeRequest(3390, $"127.0.0.1:{hostPort}", blob: $"{vm};EnhancedMode=1"), WebSocketMessageType.Binary, true, CancellationToken.None);

            byte[] blob = await blobReceived.Task.WaitAsync(TimeSpan.FromSeconds(10));

            //a self-signed certificate is the user's to approve
            (WebSocketMessageType type, byte[] data) = await ReceiveWhole(socket);
            Assert.That(type, Is.EqualTo(WebSocketMessageType.Text));
            using JsonDocument confirmation = JsonDocument.Parse(data);
            JsonElement prompt = confirmation.RootElement.GetProperty("certificateConfirmation");
            Assert.That(prompt.GetProperty("destination").GetString(), Is.EqualTo($"127.0.0.1:{hostPort}"));
            await socket.SendAsync(Encoding.ASCII.GetBytes(prompt.GetProperty("id").GetString()!), WebSocketMessageType.Text, true, CancellationToken.None);

            do {
                (type, data) = await ReceiveWhole(socket);
            } while (type == WebSocketMessageType.Text);

            AsnReader response = new AsnReader(data, AsnEncodingRules.DER).ReadSequence();
            List<int> tags = new List<int>();
            byte[]? chainLeaf = null;
            while (response.HasData) {
                Asn1Tag tag = response.PeekTag();
                tags.Add(tag.TagValue);
                AsnReader field = response.ReadSequence(tag);
                if (tag.TagValue == 7) chainLeaf = field.ReadSequence().ReadOctetString();
            }

            byte[] credSsp = { 0x30, 0x05, 0xa0, 0x03, 0x02, 0x01, 0x06 };
            await socket.SendAsync(credSsp, WebSocketMessageType.Binary, true, CancellationToken.None);
            (WebSocketMessageType echoType, byte[] echo) = await ReceiveWhole(socket);

            string payload = Encoding.Unicode.GetString(blob, 18, blob.Length - 20);
            Assert.Multiple(() => {
                Assert.That(BitConverter.ToUInt32(blob, 8), Is.EqualTo(2), "a version 2 blob");
                Assert.That(payload, Is.EqualTo($"{vm.ToString().ToUpperInvariant()};EnhancedMode=1"));
                Assert.That(tags, Is.EqualTo(new[] { 0, 7, 9 }), "no X.224 confirm");
                Assert.That(chainLeaf, Is.EqualTo(certificate.RawData));
                Assert.That(echoType, Is.EqualTo(WebSocketMessageType.Binary));
                Assert.That(echo, Is.EqualTo(credSsp));
            });
        }
        finally {
            window.Dispose(); //the gateway then closes the console's connection
            server.Stop();
            await Task.WhenAny(hyperV, Task.Delay(5_000));
        }
    }

    //The console's CredSSP runs in the browser, a vault credential would have to go there: it is refused, as is a blob
    //that isn't a VM's id, before anything reaches the host.
    [TestCase("?credential=4f9d1c2e-0000-4000-8000-000000000001", "6c3b2a1d-2f4e-4a5b-8c7d-9e0f1a2b3c4d", "vault credentials")]
    [TestCase("", "Cookie: mstshash=admin", "VM's id is not valid")]
    public async Task TheRdpGatewayRefusesConsolesItCanNotOpen(string query, string blob, string reason) {
        using TcpListener server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        int hostPort = ((IPEndPoint)server.LocalEndpoint).Port;
        SignIn(Auth.PopulateAccessPath(["rdp:write", "vault:read"]));

        using GatewayWindow window = await OpenWindow("rdp", query);
        await window.Socket.SendAsync(RdpTests.EncodeRequest(3390, $"127.0.0.1:{hostPort}", blob: blob), WebSocketMessageType.Binary, true, CancellationToken.None);
        (WebSocketMessageType type, _) = await ReceiveWhole(window.Socket);

        Assert.Multiple(() => {
            Assert.That(type, Is.EqualTo(WebSocketMessageType.Close));
            Assert.That(window.Socket.CloseStatusDescription, Does.Contain(reason));
            Assert.That(server.Pending(), Is.False, "nothing reached the host");
        });
    }

    private const string PROXMOX_COOKIE = "PVEAuthCookie=PVE:root@pam:65F00000::c2lnbmF0dXJl";
    private static readonly byte[] PROXMOX_LOGIN = """{"username":"root","password":"pve-pass"}"""u8.ToArray();

    //Proxmox VE: an account's ticket, the cluster's resources, a VNC proxy on the VM's node, and its websocket, for the VM's
    //VNC server.
    private static FakeHttpsHost FakeProxmox(Func<WebSocket, Task> console) => new FakeHttpsHost("CN=pve01", async request => {
        switch (request.Method, request.Path) {
        case ("POST", "/api2/json/access/ticket"):
            return request.Text == "username=root%40pam&password=pve-pass"
                ? new FakeHttpsHost.Response(200, """{"data":{"ticket":"PVE:root@pam:65F00000::c2lnbmF0dXJl","CSRFPreventionToken":"65F00000:csrf","username":"root@pam"}}""")
                : new FakeHttpsHost.Response(401, """{"data":null}""", "authentication failure");

        case ("GET", "/api2/json/cluster/resources") when request.Header("Cookie") == PROXMOX_COOKIE:
            return new FakeHttpsHost.Response(200, """{"data":[{"id":"node/pve1","type":"node","node":"pve1"},{"id":"qemu/100","vmid":100,"name":"web01","node":"pve2","type":"qemu","status":"running","template":0}]}""");

        case ("POST", "/api2/json/nodes/pve2/qemu/100/vncproxy") when request.Header("Cookie") == PROXMOX_COOKIE && request.Header("CSRFPreventionToken") == "65F00000:csrf" && request.Text == "websocket=1":
            return new FakeHttpsHost.Response(200, """{"data":{"port":"5901","ticket":"PVEVNC:65F00000::dGlja2V0","password":"x7Kp2QmZ","user":"root@pam","upid":"UPID:pve2"}}""");

        case ("GET", "/api2/json/nodes/pve2/qemu/100/vncwebsocket") when request.Header("Cookie") == PROXMOX_COOKIE && request.Target.EndsWith("?port=5901&vncticket=PVEVNC%3A65F00000%3A%3AdGlja2V0"):
            using (WebSocket socket = await FakeHttpsHost.AcceptWebSocket(request)) {
                await console(socket);
            }
            return null;

        default:
            return new FakeHttpsHost.Response(403, """{"data":null}""", "Permission check failed");
        }
    });

    //The VM's VNC server behind Proxmox's websocket, which takes whole messages only: VNC authentication, then ClientInit.
    private static async Task<(bool authenticated, bool fragmented, byte[] clientInit)> ServeVncOverWebSocket(WebSocket socket, string password) {
        bool fragmented = false;
        List<byte> pending = new List<byte>();
        byte[] buffer = new byte[65536];

        async Task<byte[]> Receive(int count) {
            while (pending.Count < count) {
                ValueWebSocketReceiveResult result = await socket.ReceiveAsync(buffer.AsMemory(), CancellationToken.None).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
                if (result.MessageType == WebSocketMessageType.Close) throw new EndOfStreamException();
                if (!result.EndOfMessage) fragmented = true;
                pending.AddRange(buffer.AsSpan(0, result.Count).ToArray());
            }
            byte[] taken = pending.GetRange(0, count).ToArray();
            pending.RemoveRange(0, count);
            return taken;
        }

        Task Send(byte[] data) => socket.SendAsync(data, WebSocketMessageType.Binary, true, CancellationToken.None);

        await Send("RFB 003.008\n"u8.ToArray());
        await Receive(12);
        await Send([1, 2]);
        await Receive(1);
        byte[] challenge = RandomNumberGenerator.GetBytes(16);
        await Send(challenge);
        bool authenticated = (await Receive(16)).SequenceEqual(Vnc.EncryptChallenge(password, challenge));
        await Send([0, 0, 0, (byte)(authenticated ? 0 : 1)]);
        byte[] clientInit = await Receive(1);
        await Send("hello"u8.ToArray());
        return (authenticated, fragmented, clientInit);
    }

    //The window's side of RFB: the gateway's binary messages, its text is the window's own.
    private static async Task<byte[]> ReceiveRfb(WebSocket socket, int count) {
        List<byte> received = new List<byte>();
        while (received.Count < count) {
            (WebSocketMessageType type, byte[] data) = await ReceiveWhole(socket);
            if (type == WebSocketMessageType.Close) break;
            if (type == WebSocketMessageType.Binary) received.AddRange(data);
        }
        return received.ToArray();
    }

    //noVNC's handshake, with a gateway that logged in for it: version, security type and result.
    private static async Task<byte[]> HandshakeAsNoVnc(WebSocket socket) {
        byte[] version = await ReceiveRfb(socket, 12);
        await socket.SendAsync("RFB 003.008\n"u8.ToArray(), WebSocketMessageType.Binary, true, CancellationToken.None);
        byte[] types = await ReceiveRfb(socket, 2);
        await socket.SendAsync(new byte[] { 1 }, WebSocketMessageType.Binary, true, CancellationToken.None);
        byte[] result = await ReceiveRfb(socket, 4);
        return [.. version, .. types, .. result];
    }

    private static readonly byte[] NO_AUTHENTICATION = [.. "RFB 003.008\n"u8, 1, 1, 0, 0, 0, 0];

    //Proxmox VE: the gateway logs in with the account the window sends first, opens a VNC proxy on the VM's node and its
    //websocket, and logs in to the VM's VNC server with the proxy's password. The window sees a server without one.
    [Test]
    public async Task TheVncGatewayOpensAProxmoxConsole() {
        SignIn(Auth.PopulateAccessPath(["vnc:write"]));

        TaskCompletionSource<(bool authenticated, bool fragmented, byte[] clientInit)> served = new TaskCompletionSource<(bool, bool, byte[])>(TaskCreationOptions.RunContinuationsAsynchronously);
        using FakeHttpsHost proxmox = FakeProxmox(async socket => {
            served.SetResult(await ServeVncOverWebSocket(socket, "x7Kp2QmZ"));
            try {
                await socket.ReceiveAsync(new byte[1], CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10)); //until the console closes
            }
            catch { }
        });

        using GatewayWindow window = await OpenWindow("vnc", $"?console=proxmox&target=127.0.0.1:{proxmox.Port}&vm=qemu/100&thumbprint={proxmox.Thumbprint}");
        await window.Socket.SendAsync(PROXMOX_LOGIN, WebSocketMessageType.Text, true, CancellationToken.None);

        byte[] handshake = await HandshakeAsNoVnc(window.Socket);
        await window.Socket.SendAsync(new byte[] { 1 }, WebSocketMessageType.Binary, true, CancellationToken.None); //ClientInit
        byte[] serverInit = await ReceiveRfb(window.Socket, 5);
        (bool authenticated, bool fragmented, byte[] clientInit) = await served.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Multiple(() => {
            Assert.That(handshake, Is.EqualTo(NO_AUTHENTICATION));
            Assert.That(authenticated, Is.True, "with the proxy's password");
            Assert.That(fragmented, Is.False, "whole messages");
            Assert.That(clientInit, Is.EqualTo(new byte[] { 1 }));
            Assert.That(serverInit, Is.EqualTo("hello"u8.ToArray()));
        });
    }

    private const string ESXI_COOKIE = "vmware_soap_session=\"52a7c1\"";

    //ESXi: vSphere's SOAP, a session in a cookie that the login replaces, the VMs in two pages, and a WebMKS ticket for the
    //websocket of a VM that runs.
    private static FakeHttpsHost FakeEsxi(string apiType, ConcurrentQueue<string> calls, Func<WebSocket, FakeHttpsHost.Request, Task> console) => new FakeHttpsHost("CN=esxi1", async request => {
        if (request.Method == "GET" && request.Path == "/sdk/vimServiceVersions.xml") {
            return new FakeHttpsHost.Response(200, """<?xml version="1.0" encoding="UTF-8"?><namespaces version="1.0"><namespace><name>urn:vim25</name><version>8.0.3.0</version><priorVersions><version>8.0.2.0</version></priorVersions></namespace></namespaces>""", ContentType: "text/xml");
        }

        if (request.Method == "GET" && request.Path == "/ticket/9f1c2ab4") {
            using WebSocket socket = await FakeHttpsHost.AcceptWebSocket(request);
            await console(socket, request);
            return null;
        }

        if (request.Method != "POST" || request.Path != "/sdk" || request.Header("SOAPAction") != "\"urn:vim25/8.0.3.0\"") return new FakeHttpsHost.Response(404, "", "Not Found");

        XNamespace vim = "urn:vim25";
        XElement call = XElement.Parse(request.Text).Elements().Single().Elements().Single();
        string method = call.Name.LocalName;
        string self = call.Element(vim + "_this")!.Value;
        bool loggedIn = request.Header("Cookie") == ESXI_COOKIE;
        calls.Enqueue(method);

        static string Vm(string id, string name, string state) => $"""<objects><obj type="VirtualMachine">{id}</obj><propSet><name>name</name><val>{name}</val></propSet><propSet><name>runtime.powerState</name><val>{state}</val></propSet></objects>""";

        (string?, string?) result = (method, self) switch {
            ("RetrieveServiceContent", "ServiceInstance") => ($"""<returnval><rootFolder type="Folder">ha-folder-root</rootFolder><propertyCollector type="PropertyCollector">ha-property-collector</propertyCollector><viewManager type="ViewManager">ViewManager</viewManager><about><apiType>{apiType}</apiType></about><sessionManager type="SessionManager">ha-sessionmgr</sessionManager></returnval>""", null),
            ("Login", "ha-sessionmgr") when call.Element(vim + "userName")!.Value == "root" && call.Element(vim + "password")!.Value == "esx<&>pass" => ("<returnval><key>52a7c1</key></returnval>", null),
            ("Login", _)                                                    => (null, "InvalidLogin"),
            _ when !loggedIn                                                => (null, "NotAuthenticated"),
            ("CreateContainerView", "ViewManager")                          => ("""<returnval type="ContainerView">session[52a7c1]view</returnval>""", null),
            ("RetrievePropertiesEx", "ha-property-collector")               => ($"<returnval><token>1</token>{Vm("12", "web01", "poweredOn")}</returnval>", null),
            ("ContinueRetrievePropertiesEx", "ha-property-collector")       => ($"<returnval>{Vm("7", "backup", "poweredOff")}</returnval>", null),
            ("AcquireTicket", "12") when call.Element(vim + "ticketType")!.Value == "webmks" => ("<returnval><ticket>9f1c2ab4</ticket><cfgFile>web01.vmx</cfgFile><port>443</port></returnval>", null),
            ("AcquireTicket", "7")                                          => (null, "InvalidPowerState"),
            ("Logout", "ha-sessionmgr")                                     => ("", null),
            _                                                               => (null, "InvalidRequest")
        };
        (string? value, string? fault) = result;

        string body = fault is null
            ? $"""<{method}Response xmlns="urn:vim25">{value}</{method}Response>"""
            : $"""<soapenv:Fault><faultcode>ServerFaultCode</faultcode><faultstring>{fault}</faultstring><detail><{fault}Fault xmlns="urn:vim25"/></detail></soapenv:Fault>""";
        string cookie = method == "Login" && fault is null ? ESXI_COOKIE : "vmware_soap_session=\"anonymous\"";

        return new FakeHttpsHost.Response(fault is null ? 200 : 500, $"""<?xml version="1.0" encoding="UTF-8"?><soapenv:Envelope xmlns:soapenv="http://schemas.xmlsoap.org/soap/envelope/"><soapenv:Body>{body}</soapenv:Body></soapenv:Envelope>""", ContentType: "text/xml; charset=utf-8") {
            Cookie = method is "RetrieveServiceContent" or "Login" ? $"{cookie}; Path=/; HttpOnly; Secure;" : null
        };
    });

    private static async Task<VmConsole.Session> LoginToEsxi(FakeHttpsHost esxi, string password = "esx<&>pass") =>
        await VmConsole.Login(VmConsole.FindPlatform("esxi"), "127.0.0.1", esxi.Port, "root", password, esxi.Thumbprint, CancellationToken.None);

    //ESXi: the gateway logs in to the host, asks for the VM's ticket and opens its websocket, which has no password. It logs
    //out with the console.
    [Test]
    public async Task TheVncGatewayOpensAnEsxiConsole() {
        SignIn(Auth.PopulateAccessPath(["vnc:write"]));

        ConcurrentQueue<string> calls = new ConcurrentQueue<string>();
        TaskCompletionSource<(string protocol, byte[] clientInit)> served = new TaskCompletionSource<(string, byte[])>(TaskCreationOptions.RunContinuationsAsynchronously);
        using FakeHttpsHost esxi = FakeEsxi("HostAgent", calls, async (socket, request) => {
            Task Send(byte[] data) => socket.SendAsync(data, WebSocketMessageType.Binary, true, CancellationToken.None);

            await Send("RFB 003.008\n"u8.ToArray());
            await ReceiveRfb(socket, 12);
            await Send([1, 1]); //no authentication
            await ReceiveRfb(socket, 1);
            await Send([0, 0, 0, 0]);
            byte[] clientInit = await ReceiveRfb(socket, 1);
            await Send("hello"u8.ToArray());
            served.SetResult((request.Header("Sec-WebSocket-Protocol"), clientInit));
            try {
                await socket.ReceiveAsync(new byte[1], CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10)); //until the console closes
            }
            catch { }
        });

        byte[] handshake, serverInit, clientInit;
        string protocol;
        using (GatewayWindow window = await OpenWindow("vnc", $"?console=esxi&target=127.0.0.1:{esxi.Port}&vm=12&thumbprint={esxi.Thumbprint}")) {
            await window.Socket.SendAsync("""{"username":"root","password":"esx<&>pass"}"""u8.ToArray(), WebSocketMessageType.Text, true, CancellationToken.None);
            handshake = await HandshakeAsNoVnc(window.Socket);
            await window.Socket.SendAsync(new byte[] { 1 }, WebSocketMessageType.Binary, true, CancellationToken.None); //ClientInit
            serverInit = await ReceiveRfb(window.Socket, 5);
            (protocol, clientInit) = await served.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }

        for (int i = 0; i < 50 && !calls.Contains("Logout"); i++) await Task.Delay(100);

        Assert.Multiple(() => {
            Assert.That(handshake, Is.EqualTo(NO_AUTHENTICATION));
            Assert.That(protocol, Is.EqualTo("binary"), "the host refuses a websocket without it");
            Assert.That(clientInit, Is.EqualTo(new byte[] { 1 }));
            Assert.That(serverInit, Is.EqualTo("hello"u8.ToArray()));
            Assert.That(calls, Has.Member("Logout"), "the session ends with the console");
        });
    }

    //The list comes in pages, and a VM that is off has no console.
    [Test]
    public async Task EsxiListsItsVmsAndOpensOnlyTheRunning() {
        ConcurrentQueue<string> calls = new ConcurrentQueue<string>();
        using FakeHttpsHost esxi = FakeEsxi("HostAgent", calls, (_, _) => Task.CompletedTask);

        List<VmConsole.Machine> machines;
        VmConsole.ConsoleException? off;
        await using (VmConsole.Session session = await LoginToEsxi(esxi)) {
            machines = await session.ListMachines(CancellationToken.None);
            off = Assert.ThrowsAsync<VmConsole.ConsoleException>(() => session.OpenConsole("7", CancellationToken.None));
        }

        Assert.Multiple(() => {
            Assert.That(machines, Is.EqualTo(new[] { new VmConsole.Machine("7", "backup", "off"), new VmConsole.Machine("12", "web01", "running") }));
            Assert.That(off!.Message, Does.Contain("while it runs"));
            Assert.That(calls.Last(), Is.EqualTo("Logout"));
        });
    }

    //A wrong password is told as such, and a vCenter is refused before the account goes to it.
    [Test]
    public void EsxiRefusesAWrongPasswordAndAVCenter() {
        ConcurrentQueue<string> hostCalls = new ConcurrentQueue<string>(), vCenterCalls = new ConcurrentQueue<string>();
        using FakeHttpsHost esxi = FakeEsxi("HostAgent", hostCalls, (_, _) => Task.CompletedTask);
        using FakeHttpsHost vCenter = FakeEsxi("VirtualCenter", vCenterCalls, (_, _) => Task.CompletedTask);

        Assert.Multiple(() => {
            Assert.That(Assert.ThrowsAsync<VmConsole.ConsoleException>(() => LoginToEsxi(esxi, "nope"))!.Message, Is.EqualTo("Invalid username or password"));
            Assert.That(hostCalls, Has.No.Member("Logout"), "there is no session to end");
            Assert.That(Assert.ThrowsAsync<VmConsole.ConsoleException>(() => LoginToEsxi(vCenter))!.Message, Does.Contain("vCenter"));
            Assert.That(vCenterCalls, Has.No.Member("Login"));
        });
    }

    //XCP-ng: the gateway logs in to the pool master with a vault credential, finds the VM's RFB console, and opens it on the
    //host the VM runs on with an HTTP CONNECT. It trusts that host's certificate as the pool gives it, and logs out with the console.
    [Test]
    public async Task TheVncGatewayOpensAnXcpNgConsole() {
        const string VM = "6c3b2a1d-2f4e-4a5b-8c7d-9e0f1a2b3c4d";
        Vault.CredentialEntry login = new Vault.CredentialEntry { guid = Guid.NewGuid(), name = "XCP-ng", username = "root", password = "xcp-pass" };
        using SavedVault vault = new SavedVault(login);
        SignIn(Auth.PopulateAccessPath(["vnc:write", "vault:read"]));

        TaskCompletionSource<(string cookie, byte[] clientInit)> served = new TaskCompletionSource<(string, byte[])>(TaskCreationOptions.RunContinuationsAsynchronously);
        using FakeHttpsHost member = new FakeHttpsHost("CN=xcp2", async request => {
            if (request.Method != "CONNECT" || request.Target != "/console?ref=OpaqueRef:rfb") return new FakeHttpsHost.Response(404, "", "Not Found");

            await request.Stream.WriteAsync("HTTP/1.1 200 OK\r\n\r\n"u8.ToArray());
            await request.Stream.WriteAsync("RFB 003.003\n"u8.ToArray());
            await request.Stream.ReadExactlyAsync(new byte[12]);
            await request.Stream.WriteAsync(new byte[] { 0, 0, 0, 1 }); //no authentication
            byte[] clientInit = new byte[1];
            await request.Stream.ReadExactlyAsync(clientInit);
            await request.Stream.WriteAsync("hello"u8.ToArray());
            served.SetResult((request.Header("Cookie"), clientInit));
            try {
                await request.Stream.ReadAsync(new byte[1]).AsTask().WaitAsync(TimeSpan.FromSeconds(10)); //until the console closes
            }
            catch { }
            return null;
        });

        ConcurrentQueue<string> calls = new ConcurrentQueue<string>();
        using FakeHttpsHost master = new FakeHttpsHost("CN=xcp1", request => {
            using JsonDocument call = JsonDocument.Parse(request.Body);
            string method = call.RootElement.GetProperty("method").GetString()!;
            string[] parameters = call.RootElement.GetProperty("params").EnumerateArray().Select(parameter => parameter.GetString()!).ToArray();
            calls.Enqueue(method);

            object? result = (method, parameters) switch {
                ("session.login_with_password", ["root", "xcp-pass"])                   => "OpaqueRef:session",
                ("VM.get_by_uuid", ["OpaqueRef:session", VM])                           => "OpaqueRef:vm",
                ("VM.get_consoles", ["OpaqueRef:session", "OpaqueRef:vm"])              => new[] { "OpaqueRef:vt100", "OpaqueRef:rfb" },
                ("console.get_record", ["OpaqueRef:session", "OpaqueRef:vt100"])        => new { protocol = "vt100", location = $"https://127.0.0.1:{member.Port}/console?ref=OpaqueRef:vt100" },
                ("console.get_record", ["OpaqueRef:session", "OpaqueRef:rfb"])          => new { protocol = "rfb", location = $"https://127.0.0.1:{member.Port}/console?ref=OpaqueRef:rfb" },
                ("VM.get_resident_on", ["OpaqueRef:session", "OpaqueRef:vm"])           => "OpaqueRef:xcp2",
                ("host.get_server_certificate", ["OpaqueRef:session", "OpaqueRef:xcp2"]) => member.Certificate.ExportCertificatePem(),
                ("session.logout", ["OpaqueRef:session"])                               => "",
                _ => null
            };

            string body = result is null
                ? JsonSerializer.Serialize(new { jsonrpc = "2.0", error = new { code = 1, message = "SESSION_INVALID", data = parameters }, id = 1 })
                : JsonSerializer.Serialize(new { jsonrpc = "2.0", result, id = 1 });
            return Task.FromResult<FakeHttpsHost.Response?>(new FakeHttpsHost.Response(200, body));
        });

        GatewayWindow window = await OpenWindow("vnc", $"?console=xen&target=127.0.0.1:{master.Port}&vm={VM}&thumbprint={master.Thumbprint}&credential={login.guid}");
        byte[] handshake, serverInit;
        string cookie;
        byte[] clientInit;
        try {
            handshake = await HandshakeAsNoVnc(window.Socket);
            await window.Socket.SendAsync(new byte[] { 1 }, WebSocketMessageType.Binary, true, CancellationToken.None);
            serverInit = await ReceiveRfb(window.Socket, 5);
            (cookie, clientInit) = await served.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally {
            window.Dispose();
        }

        for (int i = 0; i < 50 && !calls.Contains("session.logout"); i++) await Task.Delay(100);

        Assert.Multiple(() => {
            Assert.That(handshake, Is.EqualTo(NO_AUTHENTICATION));
            Assert.That(cookie, Is.EqualTo("session_id=OpaqueRef:session"));
            Assert.That(clientInit, Is.EqualTo(new byte[] { 1 }));
            Assert.That(serverInit, Is.EqualTo("hello"u8.ToArray()));
            Assert.That(calls, Has.Member("session.logout"), "the session ends with the console");
        });
    }

    //The console dialog's list: a certificate this server doesn't trust comes back for the user to approve, before the
    //account goes to the host, then the host's VMs, or its reason.
    [Test]
    public async Task TheVncVmListAsksToApproveTheCertificate() {
        SignIn(Auth.PopulateAccessPath(["vnc:write"]));
        using FakeHttpsHost proxmox = FakeProxmox(_ => Task.CompletedTask);

        (Listener app, int appPort) = StartApp();
        try {
            using HttpClient browser = new HttpClient();
            browser.DefaultRequestHeaders.Add("Cookie", $"{Auth.SESSION_COOKIE}={sessionId}");
            browser.DefaultRequestHeaders.Add("Origin", $"http://127.0.0.1:{appPort}");

            async Task<JsonElement> List(string password, string? thumbprint) {
                using StringContent body = new StringContent(JsonSerializer.Serialize(new { platform = "proxmox", host = $"127.0.0.1:{proxmox.Port}", username = "root", password, thumbprint }));
                using HttpResponseMessage response = await browser.PostAsync($"http://127.0.0.1:{appPort}/vnc/vms", body);
                using JsonDocument document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                return document.RootElement.Clone();
            }

            JsonElement untrusted = await List("pve-pass", null);
            int requestsBeforeApproval = proxmox.Requests.Count;
            JsonElement wrong = await List("nope", proxmox.Thumbprint);
            JsonElement listed = await List("pve-pass", proxmox.Thumbprint);

            Assert.Multiple(() => {
                Assert.That(untrusted.GetProperty("certificate").GetProperty("fingerprint").GetString(), Is.EqualTo(proxmox.Thumbprint));
                Assert.That(untrusted.GetProperty("certificate").GetProperty("chainError").GetBoolean(), Is.True);
                Assert.That(requestsBeforeApproval, Is.Zero, "nothing went to the host");
                Assert.That(wrong.GetProperty("error").GetString(), Is.EqualTo("Invalid username or password"));
                Assert.That(listed.GetProperty("machines").GetRawText(), Is.EqualTo("""[{"id":"qemu/100","name":"web01 (100)","state":"running"}]"""));
            });
        }
        finally {
            app.Stop();
        }
    }

    //Without the approved certificate, the gateway sends nothing to the host, and tells the window why, which noVNC
    //reports as a security failure.
    [Test]
    public async Task TheVncGatewayRefusesAConsoleOnAnUntrustedHost() {
        SignIn(Auth.PopulateAccessPath(["vnc:write"]));
        using FakeHttpsHost proxmox = FakeProxmox(_ => Task.CompletedTask);

        using GatewayWindow window = await OpenWindow("vnc", $"?console=proxmox&target=127.0.0.1:{proxmox.Port}&vm=qemu/100");
        await window.Socket.SendAsync(PROXMOX_LOGIN, WebSocketMessageType.Text, true, CancellationToken.None);

        byte[] version = await ReceiveRfb(window.Socket, 12);
        await window.Socket.SendAsync("RFB 003.008\n"u8.ToArray(), WebSocketMessageType.Binary, true, CancellationToken.None);
        (_, byte[] failure) = await ReceiveWhole(window.Socket);

        Assert.Multiple(() => {
            Assert.That(version, Is.EqualTo("RFB 003.008\n"u8.ToArray()));
            Assert.That(failure[0], Is.Zero, "no security types");
            Assert.That(Encoding.UTF8.GetString(failure, 5, failure.Length - 5), Does.Contain("not the one approved"));
            Assert.That(proxmox.Requests, Is.Empty);
        });
    }

    //The vault for a test, in place of the saved one.
    private sealed class SavedVault : IDisposable {
        private readonly byte[]? previous = File.Exists(Data.FILE_VAULT) ? File.ReadAllBytes(Data.FILE_VAULT) : null;

        public SavedVault(params Vault.CredentialEntry[] entries) {
            Directory.CreateDirectory(Path.GetDirectoryName(Data.FILE_VAULT)!);
            Vault.PersistAll(entries.ToList());
        }

        public void Dispose() {
            if (previous is null) File.Delete(Data.FILE_VAULT);
            else File.WriteAllBytes(Data.FILE_VAULT, previous);
        }
    }

    //A devices database for a test, in place of the server's.
    private sealed class Devices : IDisposable {
        private readonly Database? previous = DatabaseInstances.devices;
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("ares-desktop-devices-");
        private readonly Database devices;

        public Devices() {
            devices = new Database("device", directory.FullName);
            DatabaseInstances.devices = devices;
        }

        public void Add(string file, params (string name, string value)[] attributes) =>
            devices.dictionary[file] = new Database.Entry {
                filename   = file,
                attributes = new ConcurrentDictionary<string, Database.Attribute>(attributes.Select(attribute => KeyValuePair.Create(attribute.name, new Database.Attribute { value = attribute.value }))),
                mutex      = new Lock()
            };

        public void Dispose() {
            DatabaseInstances.devices = previous;
            directory.Delete(true);
        }
    }

    //An outline is the same picture while fewer than two of its cells change much: a blinking caret is not a change.
    [Test]
    public void OutlinesDifferWhenTheScreenDoes() {
        byte[] before = new byte[160 * 90];
        byte[] caret = (byte[])before.Clone();
        caret[100] = 255;
        byte[] dialog = (byte[])before.Clone();
        for (int i = 2000; i < 2400; i++) dialog[i] = 200;
        byte[] faint = before.Select(_ => (byte)20).ToArray();

        Assert.Multiple(() => {
            Assert.That(RemoteDesktop.Differs(before, caret), Is.False, "one cell");
            Assert.That(RemoteDesktop.Differs(before, faint), Is.False, "a slight shade everywhere");
            Assert.That(RemoteDesktop.Differs(before, dialog), Is.True);
            Assert.That(RemoteDesktop.Differs(before, new byte[10]), Is.True, "another size");
            Assert.That(RemoteDesktop.Differs(null!, before), Is.True);
        });
    }

    //A point may show something else once the screen changed around it, or much of it did, but not for a line typed somewhere else.
    [Test]
    public void PointsMoveWithWhatIsAroundThem() {
        byte[] before = new byte[160 * 90];
        byte[] Changed(int column, int row, int columns, int rows) {
            byte[] outline = (byte[])before.Clone();
            for (int y = row; y < row + rows; y++) {
                for (int x = column; x < column + columns; x++) {
                    outline[y * 160 + x] = 200;
                }
            }
            return outline;
        }

        Assert.Multiple(() => {
            Assert.That(RemoteDesktop.Moved(before, before, .5, .5), Is.False);
            Assert.That(RemoteDesktop.Moved(before, Changed(10, 10, 60, 2), .5, .5), Is.False, "a line of text elsewhere");
            Assert.That(RemoteDesktop.Moved(before, Changed(79, 45, 2, 1), .5, .5), Is.True, "what is at the point");
            Assert.That(RemoteDesktop.Moved(before, Changed(10, 10, 30, 10), .9, .9), Is.True, "a dialog elsewhere");
            Assert.That(RemoteDesktop.Moved(before, Changed(158, 89, 2, 1), 1, 1), Is.True, "the last corner");
            Assert.That(RemoteDesktop.Moved(null!, before, .5, .5), Is.True, "no telling");
            Assert.That(RemoteDesktop.Moved(before, new byte[10], .5, .5), Is.True, "another size");
        });
    }

    //A drag presses at the start, moves there in steps with the button held, and releases at the end, on the host's screen.
    [Test]
    public async Task DragsHoldTheButtonOnTheWay() {
        SignIn(Auth.PopulateAccessPath(["ares:write", "rdp:write"]));
        await using Desktop desktop = await Desktop.OpenAsync(sessionId, 0, 0, 1920, 1080, 960, 540);

        List<JsonDocument> payloads = await ChatAsync("ollama", AllowEach,
            Call("ollama", new { action = "screenshot" }),
            Call("ollama", new { action = "drag", x = 100, y = 100, to_x = 200, to_y = 150, wait = 0 }),
            ANSWER);

        string[] written = desktop.Session.Written.ToArray();
        Assert.Multiple(() => {
            Assert.That(written[0], Is.EqualTo("move 200,200"));
            Assert.That(written[1], Is.EqualTo("down 200,200"));
            Assert.That(written[2..^1], Has.All.StartWith("hold "));
            Assert.That(written[^2], Is.EqualTo("hold 400,300"));
            Assert.That(written[^1], Is.EqualTo("up 400,300"));
            Assert.That(written, Has.Length.EqualTo(13), "ten steps");
            Assert.That(ToolResults(payloads[^1])[1], Does.Contain("Dragged from 100, 100 to 200, 150"));
        });
    }

    //A drag cut short still releases the button, or the host would keep it down.
    [Test]
    public async Task DragsCutShortRelease() {
        await using Desktop desktop = await Desktop.OpenAsync(sessionId, 0, 0, 1920, 1080, 1920, 1080);
        using CancellationTokenSource cut = new CancellationTokenSource(50);

        Assert.CatchAsync<OperationCanceledException>(() => desktop.Session.DragAsync(0, 0, 500, 500, cut.Token));
        Assert.That(desktop.Session.Written[^1], Does.StartWith("up "));
    }

    //Paste puts the text on the host's clipboard through the window, then presses the keys that paste it. A window that can not, says why.
    [Test]
    public async Task PasteGoesThroughTheWindowsClipboard() {
        SignIn(Auth.PopulateAccessPath(["ares:write", "rdp:write"]));
        await using Desktop desktop = await Desktop.OpenAsync(sessionId, 0, 0, 1920, 1080, 1920, 1080);

        List<JsonDocument> pasted = await ChatAsync("ollama", AllowEach,
            Call("ollama", new { action = "paste", text = "Get-Service | Where Status -eq 'Running'", wait = 0 }),
            Call("ollama", new { action = "paste", text = "on a Mac", keys = "cmd+v", wait = 0 }),
            ANSWER);

        desktop.ClipboardError = "The host takes the clipboard only while the window's clipboard sync is on.";
        int before = desktop.Session.Written.Count;
        List<JsonDocument> refused = await ChatAsync("ollama", null, Call("ollama", new { action = "paste", text = "hello", wait = 0 }), ANSWER);

        Assert.Multiple(() => {
            Assert.That(desktop.Clipboard, Is.EqualTo(new[] { "Get-Service | Where Status -eq 'Running'", "on a Mac" }));
            Assert.That(desktop.Session.Written, Is.EqualTo(new[] { "keys ctrl+v", "keys meta+v" }));
            Assert.That(JsonDocument.Parse(ToolResults(pasted[^1])[0]).RootElement.GetProperty("done").GetString(), Is.EqualTo("Pasted 40 characters with ctrl+v"));
            Assert.That(JsonDocument.Parse(ToolResults(refused[^1])[0]).RootElement.GetProperty("error").GetString(), Does.Contain("clipboard sync is on"));
            Assert.That(desktop.Session.Written.Count, Is.EqualTo(before), "no keys without the clipboard");
        });
    }

    //After an action the screen is watched until it changes and settles, or stays the same for a moment: the result says which.
    [Test]
    public async Task ActionsWaitForTheScreen() {
        SignIn(Auth.PopulateAccessPath(["ares:write", "rdp:write"]));
        await using Desktop desktop = await Desktop.OpenAsync(sessionId, 0, 0, 1920, 1080, 1920, 1080);

        byte[] before = new byte[160 * 90], after = Enumerable.Repeat((byte)200, 160 * 90).ToArray();
        desktop.Outline = () => desktop.Session.Written.Count > 0 ? after : before; //the click opens something

        System.Diagnostics.Stopwatch watch = System.Diagnostics.Stopwatch.StartNew();
        List<JsonDocument> changed = await ChatAsync("ollama", AllowEach, Call("ollama", new { action = "screenshot" }), Call("ollama", new { action = "left_click", x = 10, y = 10, wait = 10 }), ANSWER);
        long settled = watch.ElapsedMilliseconds;

        desktop.Outline = () => before;
        watch.Restart();
        List<JsonDocument> unchanged = await ChatAsync("ollama", null, Call("ollama", new { action = "left_click", x = 10, y = 10, wait = 10 }), ANSWER);
        long quiet = watch.ElapsedMilliseconds;

        Assert.Multiple(() => {
            Assert.That(JsonDocument.Parse(ToolResults(changed[^1])[1]).RootElement.GetProperty("screen").GetString(), Is.EqualTo("changed"));
            Assert.That(JsonDocument.Parse(ToolResults(unchanged[^1])[0]).RootElement.GetProperty("screen").GetString(), Is.EqualTo("unchanged"));
            Assert.That(settled, Is.LessThan(3_000), "it settled, no need to wait it out");
            Assert.That(quiet, Is.LessThan(4_000), "nothing changed for a moment");
        });
    }

    //A call goes on with the actions in its then, in order: the user is asked once, with all of them, and one screenshot shows the end.
    //Typing in a field leaves the other fields where they were.
    [Test]
    public async Task ACallRunsSeveralActions() {
        SignIn(Auth.PopulateAccessPath(["ares:write", "rdp:write"]));
        await using Desktop desktop = await Desktop.OpenAsync(sessionId, 0, 0, 1920, 1080, 960, 540);
        desktop.Outline = () => {
            byte[] outline = new byte[160 * 90];
            if (desktop.Session.Written.Contains("text admin")) { //in the first field
                Array.Fill(outline, (byte)200, 25 * 160 + 25, 20);
            }
            return outline;
        };

        List<string> asked = new List<string>();
        List<JsonDocument> payloads = await ChatAsync("ollama", approvals => {
                asked.AddRange(approvals.Select(approval => approval.Arguments));
                return AllowEach(approvals);
            },
            Call("ollama", new { action = "screenshot" }),
            "{\"message\":{\"role\":\"assistant\",\"content\":\"\",\"tool_calls\":[{\"function\":{\"name\":\"remote_desktop\",\"arguments\":"
                + "{\"action\":\"left_click\",\"x\":200,\"y\":150,\"then\":[{\"Action\":\"type\",\"TEXT\":\"admin\"},{\"action\":\"left_click\",\"x\":200,\"y\":200},{\"action\":\"keys\",\"keys\":\"enter\"}]}}}]},\"done\":true}",
            ANSWER);

        JsonElement result = JsonDocument.Parse(ToolResults(payloads[^1])[1]).RootElement;
        Assert.Multiple(() => {
            Assert.That(asked, Is.EqualTo(new[] { "{\"action\":\"left_click\",\"x\":200,\"y\":150,\"then\":[{\"action\":\"type\",\"text\":\"admin\"},{\"action\":\"left_click\",\"x\":200,\"y\":200},{\"action\":\"keys\",\"keys\":\"enter\"}]}" }),
                "asked once, by the names the card reads");
            Assert.That(desktop.Session.Written, Is.EqualTo(new[] { "move 400,300", "left 400,300 x1", "text admin", "move 400,400", "left 400,400 x1", "keys enter" }));
            Assert.That(result.GetProperty("done").GetString(), Is.EqualTo("Clicked at 200, 150; Typed 5 characters; Clicked at 200, 200; Pressed enter"));
            Assert.That(result.GetProperty("screen").GetString(), Is.EqualTo("changed"));
            Assert.That(result.TryGetProperty("notRun", out _), Is.False);
            Assert.That(desktop.Screenshots, Is.EqualTo(2), "one screenshot a call");
        });
    }

    //x and y are for the screenshot the model saw. Once something opened, an action that points is left for the model, with the ones after it.
    //Keys point at nothing: they go on, such as in what a shortcut opened.
    [Test]
    public async Task ActionsThatPointStopOnceTheScreenChanged() {
        SignIn(Auth.PopulateAccessPath(["ares:write", "rdp:write"]));
        await using Desktop desktop = await Desktop.OpenAsync(sessionId, 0, 0, 1920, 1080, 1920, 1080);
        desktop.Outline = () => {
            byte[] outline = new byte[160 * 90];
            if (desktop.Session.Written.Contains("keys meta+r")) Array.Fill(outline, (byte)200, 60 * 160, 10 * 160);
            return outline;
        };

        List<JsonDocument> payloads = await ChatAsync("ollama", AllowEach,
            Call("ollama", new { action = "screenshot" }),
            Call("ollama", new { action = "keys", keys = "win+r", then = new object[] {
                new { action = "type", text = "notepad" },
                new { action = "left_click", x = 900, y = 100 },
                new { action = "type", text = "hello" }
            } }),
            ANSWER);

        JsonElement result = JsonDocument.Parse(ToolResults(payloads[^1])[1]).RootElement;
        Assert.Multiple(() => {
            Assert.That(desktop.Session.Written, Is.EqualTo(new[] { "keys meta+r", "text notepad" }));
            Assert.That(result.GetProperty("done").GetString(), Is.EqualTo("Pressed win+r; Typed 7 characters"));
            Assert.That(result.GetProperty("screen").GetString(), Is.EqualTo("changed"));
            Assert.That(result.GetProperty("notRun").GetInt32(), Is.EqualTo(2));
            Assert.That(result.GetProperty("reason").GetString(), Does.Contain("did not run"));
            Assert.That(result.TryGetProperty("screenshot", out _), Is.True, "to go on from");
        });
    }

    //What opens while the user is asked is not on the screenshot the model saw either.
    [Test]
    public async Task ActionsThatPointStopOnceTheScreenChangedWhileTheUserIsAsked() {
        SignIn(Auth.PopulateAccessPath(["ares:write", "rdp:write"]));
        await using Desktop desktop = await Desktop.OpenAsync(sessionId, 0, 0, 1920, 1080, 1920, 1080);
        byte[] dialog = new byte[160 * 90];
        Array.Fill(dialog, (byte)200, 60 * 160, 10 * 160);

        List<JsonDocument> payloads = await ChatAsync("ollama", approvals => {
                desktop.Outline = () => dialog;
                return AllowEach(approvals);
            },
            Call("ollama", new { action = "screenshot" }),
            Call("ollama", new { action = "keys", keys = "tab", then = new object[] { new { action = "left_click", x = 900, y = 100 } } }),
            ANSWER);

        JsonElement result = JsonDocument.Parse(ToolResults(payloads[^1])[1]).RootElement;
        Assert.Multiple(() => {
            Assert.That(desktop.Session.Written, Is.EqualTo(new[] { "keys tab" }));
            Assert.That(result.GetProperty("notRun").GetInt32(), Is.EqualTo(1));
            Assert.That(result.TryGetProperty("screen", out _), Is.False, "tab changed nothing, but something did");
        });
    }

    //The user can take the desktop back between two actions: the rest does not run, and the model is told what did.
    [Test]
    public async Task ViewOnlyStopsTheActionsLeft() {
        SignIn(Auth.PopulateAccessPath(["ares:write", "rdp:write"]));
        await using Desktop desktop = await Desktop.OpenAsync(sessionId, 0, 0, 1920, 1080, 1920, 1080);
        desktop.Outline = () => {
            if (desktop.Session.Written.Count > 0) desktop.Session.ViewOnly = true;
            return new byte[160 * 90];
        };

        List<JsonDocument> payloads = await ChatAsync("ollama", AllowEach,
            Call("ollama", new { action = "type", text = "one", then = new object[] { new { action = "keys", keys = "enter" }, new { action = "type", text = "two" } } }),
            ANSWER);

        JsonElement result = JsonDocument.Parse(ToolResults(payloads[^1])[0]).RootElement;
        Assert.Multiple(() => {
            Assert.That(desktop.Session.Written, Is.EqualTo(new[] { "text one" }));
            Assert.That(result.GetProperty("done").GetString(), Is.EqualTo("Typed 3 characters"));
            Assert.That(result.GetProperty("error").GetString(), Does.StartWith("1 of 3 actions ran, then: The user set this session to view only"));
        });
    }

    //A list that can not run as given runs none of it. What the card would not show is refused before the user is asked.
    [TestCase("{\"action\":\"screenshot\",\"then\":[{\"action\":\"keys\",\"keys\":\"enter\"}]}", "Nothing can follow screenshot in the same call", false)]
    [TestCase("{\"action\":\"open\",\"device\":\"pc1\",\"then\":[{\"action\":\"keys\",\"keys\":\"enter\"}]}", "Nothing can follow open in the same call", false)]
    [TestCase("{\"then\":[{\"action\":\"keys\",\"keys\":\"enter\"}]}", "Nothing can follow screenshot in the same call", false)]
    [TestCase("{\"action\":\"type\",\"text\":\"a\",\"then\":[{\"action\":\"screenshot\"}]}", "then can not take the action screenshot", false)]
    [TestCase("{\"action\":\"type\",\"text\":\"a\",\"then\":[{\"action\":\"open\"}]}", "then can not take the action open", false)]
    [TestCase("{\"action\":\"type\",\"text\":\"a\",\"then\":[{\"action\":\"type\",\"text\":\"b\",\"Text\":\"c\"}]}", "In then: The remote_desktop parameter text is given more than once", false)]
    [TestCase("{\"action\":\"type\",\"text\":\"a\",\"then\":[{\"action\":\"type\",\"text\":\"b\",\"session\":\"rdp-9\"}]}", "In then: The remote_desktop tool has no parameter named session", false)]
    [TestCase("{\"action\":\"type\",\"text\":\"a\",\"then\":\"enter\"}", "The remote_desktop parameter then must be a list of objects", false)]
    [TestCase("{\"action\":\"type\",\"text\":\"a\",\"then\":[\"enter\"]}", "The remote_desktop parameter then must be a list of objects", false)]
    [TestCase("{\"action\":\"type\",\"text\":\"a\",\"then\":[{\"action\":\"keys\",\"keys\":\"hyper+a\"}]}", "hyper is not a key", true)]
    [TestCase("{\"action\":\"type\",\"text\":\"a\",\"then\":[{\"action\":\"left_click\",\"x\":1,\"y\":1}]}", "Take a screenshot first", true)]
    public async Task AListThatCanNotRunRunsNothing(string arguments, string error, bool asks) {
        SignIn(Auth.PopulateAccessPath(["ares:write", "rdp:write"]));
        await using Desktop desktop = await Desktop.OpenAsync(sessionId, 0, 0, 1920, 1080, 1920, 1080);

        int asked = 0;
        List<JsonDocument> payloads = await ChatAsync("ollama", approvals => {
                asked += approvals.Length;
                return AllowEach(approvals);
            },
            $"{{\"message\":{{\"role\":\"assistant\",\"content\":\"\",\"tool_calls\":[{{\"function\":{{\"name\":\"remote_desktop\",\"arguments\":{arguments}}}}}]}},\"done\":true}}",
            ANSWER);

        Assert.Multiple(() => {
            Assert.That(ToolResults(payloads[^1])[0], Does.Contain(error));
            Assert.That(asked, Is.EqualTo(asks ? 1 : 0));
            Assert.That(desktop.Session.Written, Is.Empty);
        });
    }

    [Test]
    public async Task AListIsShort() {
        SignIn(Auth.PopulateAccessPath(["ares:write", "rdp:write"]));
        await using Desktop desktop = await Desktop.OpenAsync(sessionId, 0, 0, 1920, 1080, 1920, 1080);

        List<JsonDocument> payloads = await ChatAsync("ollama", AllowEach,
            Call("ollama", new { action = "keys", keys = "tab", then = Enumerable.Repeat(new { action = "keys", keys = "tab" }, 9).ToArray() }), ANSWER);

        Assert.Multiple(() => {
            Assert.That(ToolResults(payloads[^1])[0], Does.Contain("then takes at most 8 actions."));
            Assert.That(desktop.Session.Written, Is.Empty);
        });
    }

    //The screen is outside content, which could try to steer the model. After a response's first screenshot, its actions wait for the user
    //even when the conversation runs tools without asking, while a screenshot, which only looks, still does not.
    [Test]
    public async Task ActionsAfterAScreenshotWaitForTheUser() {
        SignIn(Auth.PopulateAccessPath(["ares:write", "rdp:write"]));
        await using Desktop desktop = await Desktop.OpenAsync(sessionId, 0, 0, 1920, 1080, 1920, 1080);
        List<Ares.ToolApproval> asked = new List<Ares.ToolApproval>();

        await ChatAsync("ollama", approvals => {
                asked.AddRange(approvals);
                return Task.FromResult(approvals.Select(_ => (bool?)false).ToArray());
            },
            Call("ollama", new { action = "screenshot" }),
            Call("ollama", new { action = "screenshot" }),
            Call("ollama", new { action = "left_click", x = 10, y = 10, wait = 0 }),
            ANSWER);

        Assert.Multiple(() => {
            Assert.That(asked.Select(approval => (approval.Name, approval.Always)), Is.EqualTo(new[] { ("remote_desktop", true) }));
            Assert.That(asked.FirstOrDefault()?.Reason, Is.EqualTo("This response read outside content, from remote_desktop, which could try to steer its next calls."));
            Assert.That(desktop.Session.Written, Is.Empty);
        });
    }

    //For a model that gives points from 0 to 1000, x and y are thousandths of the screenshot's width and height, which the tool says.
    [Test]
    public async Task CoordinatesCanBeThousandths() {
        SignIn(Auth.PopulateAccessPath(["ares:write", "rdp:write"]));
        await using Desktop desktop = await Desktop.OpenAsync(sessionId, 1920, 0, 1920, 1080, 960, 540);

        thousandths = true;
        try {
            List<JsonDocument> payloads = await ChatAsync("ollama", AllowEach,
                Call("ollama", new { action = "screenshot" }),
                Call("ollama", new { action = "left_click", x = 500, y = 500, wait = 0 }),
                Call("ollama", new { action = "left_click", x = 1000, y = 1000, wait = 0 }),
                Call("ollama", new { action = "left_click", x = 1001, y = 10, wait = 0 }),
                ANSWER);

            Assert.Multiple(() => {
                Assert.That(desktop.Session.Written, Is.EqualTo(new[] { "move 2880,540", "left 2880,540 x1", "move 3839,1079", "left 3839,1079 x1" }));
                Assert.That(ToolResults(payloads[^1])[3], Does.Contain("must be 0 to 1000"));
                Assert.That(ToolDescription(payloads[1], "remote_desktop"), Does.Contain("thousandths of the newest screenshot's width and height, 0 to 1000"));
            });
        }
        finally {
            thousandths = false;
        }
    }

    //Gemini, and Qwen's vision models since Qwen3-VL, give points from 0 to 1000. Others, Qwen2.5-VL too, give pixels.
    [TestCase("google", "gemini-3.5-flash", true)]
    [TestCase("ollama", "gemini-3-pro-preview:cloud", true)]
    [TestCase("ollama", "qwen3-vl:8b", true)]
    [TestCase("ollama", "Qwen3.5:27b", true)]
    [TestCase("ollama", "qwen2.5vl:7b", false)]
    [TestCase("ollama", "llava:13b", false)]
    [TestCase("anthropic", "claude-opus-5-5", false)]
    [TestCase("openai", "gpt-5", false)]
    [TestCase("xai", "grok-4", false)]
    public void ModelsGivePointsOnTheirOwnScale(string type, string model, bool thousandths) =>
        Assert.That(Ares.PointsInThousandths(type, model), Is.EqualTo(thousandths));

    //A session for the tests: what it writes is described, and its window answers with an image of the given size, which shows the
    //host's screen at x, y, of width by height.
    private sealed class Desktop : IAsyncDisposable {
        private readonly TcpClient server, client;
        private readonly WebSocket window;
        private readonly CancellationTokenSource stop = new CancellationTokenSource();
        private readonly Task answering;
        private readonly int x, y, width, height;

        public readonly FakeSession Session;
        public readonly string Image;
        public readonly List<string> Requests = new List<string>();
        public int Screenshots => Requests.Count(request => request.Contains("screenshot") && !request.Contains("outline"));
        public readonly List<bool> Controlled = new List<bool>(); //what the gateway told the window of A.R.E.S.'s control, which asks for no answer
        public readonly List<string> Clipboard = new List<string>();
        public volatile string? Error;
        public volatile string? ClipboardError;

        //the outline the window gives, the same picture unless a test changes it
        public Func<byte[]> Outline = () => new byte[160 * 90];

        private Desktop(TcpClient server, TcpClient client, string owner, int x, int y, int width, int height, int imageWidth, int imageHeight, string? device, string? request) {
            this.server = server;
            this.client = client;
            (this.x, this.y, this.width, this.height) = (x, y, width, height);
            Image = $"data:image/png;base64,{Convert.ToBase64String(Png(imageWidth, imageHeight))}";

            Session = new FakeSession(owner, WebSocket.CreateFromStream(server.GetStream(), new WebSocketCreationOptions { IsServer = true })) { Device = device, Request = request };
            window = WebSocket.CreateFromStream(client.GetStream(), new WebSocketCreationOptions { IsServer = false });
            RemoteDesktop.Open(Session);
            answering = Task.Run(AnswerAsync);
        }

        public static async Task<Desktop> OpenAsync(string owner, int x, int y, int width, int height, int imageWidth, int imageHeight, string? device = null, string? request = null) {
            using TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            TcpClient client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
            return new Desktop(await listener.AcceptTcpClientAsync(), client, owner, x, y, width, height, imageWidth, imageHeight, device, request);
        }

        //the gateway hands the window's answer to the session
        private async Task AnswerAsync() {
            byte[] buffer = new byte[4096];
            try {
                while (!stop.IsCancellationRequested) {
                    WebSocketReceiveResult received = await window.ReceiveAsync(buffer, stop.Token);
                    if (received.MessageType == WebSocketMessageType.Close) return;

                    string text = Encoding.UTF8.GetString(buffer, 0, received.Count);
                    JsonElement request = JsonDocument.Parse(text).RootElement;
                    if (request.GetProperty("ares").GetString() == "control") {
                        lock (Controlled) Controlled.Add(request.GetProperty("controlled").GetBoolean());
                        continue;
                    }

                    lock (Requests) Requests.Add(text);
                    int id = request.GetProperty("id").GetInt32();

                    object answer = request.GetProperty("ares").GetString() switch {
                        "clipboard" when ClipboardError is string error => new { ares = "clipboard", id, error },
                        "clipboard" => Clipboarded(request.GetProperty("text").GetString()!, id),
                        _ when request.TryGetProperty("outline", out _) => new { ares = "screenshot", id, outline = Convert.ToBase64String(Outline()) },
                        _ when Error is string error => new { ares = "screenshot", id, error },
                        _ => new { ares = "screenshot", id, image = Image, x, y, width, height }
                    };
                    Session.OnWindowMessage(JsonSerializer.SerializeToUtf8Bytes(answer));
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or WebSocketException) { }
        }

        private object Clipboarded(string text, int id) {
            lock (Clipboard) Clipboard.Add(text);
            return new { ares = "clipboard", id };
        }

        public async ValueTask DisposeAsync() {
            RemoteDesktop.Close(Session);
            stop.Cancel();
            await answering;
            server.Dispose();
            client.Dispose();
        }
    }

    private sealed class FakeSession(string owner, WebSocket ws) : RemoteDesktop.Session("rdp", owner, "10.0.0.5:3389", ws) {
        public readonly List<string> Written = new List<string>();
        public int Interactions;
        public volatile string? Refused;

        protected override string? Refusal => Refused;

        private static byte[][] Describe(string text) => [Encoding.UTF8.GetBytes(text)];

        protected override byte[][] Move(int x, int y) => Describe($"move {x},{y}");
        protected override byte[][] Click(int x, int y, RemoteDesktop.Button button, int count) => [.. Move(x, y), .. Describe($"{button.ToString().ToLowerInvariant()} {x},{y} x{count}")];
        protected override byte[][] Scroll(int x, int y, int horizontal, int vertical) => Describe($"scroll {x},{y} {horizontal},{vertical}");
        protected override byte[][] Keys(string[] combination) => Describe($"keys {String.Join("+", combination)}");
        protected override byte[][] Text(string text) => Describe($"text {text}");
        protected override byte[] Press(int x, int y, RemoteDesktop.Button button, bool down) => Encoding.UTF8.GetBytes($"{(down ? "down" : "up")} {x},{y}");
        protected override byte[] Hold(int x, int y, RemoteDesktop.Button button) => Encoding.UTF8.GetBytes($"hold {x},{y}");

        protected override Task WriteAsync(byte[][] messages, CancellationToken token) {
            lock (Written) Written.AddRange(messages.Select(message => Encoding.UTF8.GetString(message)));
            return Task.CompletedTask;
        }

        protected override void Interacted() => Interactions++;
    }

    //The signature and the IHDR of a PNG image.
    private static byte[] Png(int width, int height) => [
        0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, (byte)'I', (byte)'H', (byte)'D', (byte)'R',
        (byte)(width >> 24), (byte)(width >> 16), (byte)(width >> 8), (byte)width,
        (byte)(height >> 24), (byte)(height >> 16), (byte)(height >> 8), (byte)height,
        8, 2, 0, 0, 0
    ];

    //SOI, an APP0 segment, then a baseline start of frame.
    private static byte[] Jpeg(int width, int height) => [
        0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x04, 0x4A, 0x46,
        0xFF, 0xC0, 0x00, 0x11, 0x08, (byte)(height >> 8), (byte)height, (byte)(width >> 8), (byte)width, 0x03
    ];

    private void SignIn(HashSet<string> accessPath) {
        Auth.sessions[sessionId] = new Auth.Session {
            access    = new Auth.AccessControl { username = sessionId, authorization = [], accessPath = accessPath },
            ip        = IPAddress.Loopback,
            sessionId = sessionId,
            guid      = Guid.NewGuid(),
            loginDate = DateTime.UtcNow.Ticks,
            ttl       = TimeSpan.TicksPerHour
        };
    }

    //A user who allows every call. The screen is outside content, so after a response's first screenshot, each action waits for the user
    //in either mode, and without anyone to ask, it does not run.
    private static Task<bool?[]> AllowEach(Ares.ToolApproval[] approvals) => Task.FromResult(approvals.Select(_ => (bool?)true).ToArray());

    private Task<List<JsonDocument>> ChatAsync(string type, Func<Ares.ToolApproval[], Task<bool?[]>>? approve, params string[] replies) => ChatAsync(type, approve, true, null, replies);

    private Task<List<JsonDocument>> ChatAsync(string type, Func<Ares.ToolApproval[], Task<bool?[]>>? approve, bool vision, params string[] replies) => ChatAsync(type, approve, vision, null, replies);

    private Task<List<JsonDocument>> ChatAsync(string type, Func<Ares.ToolApproval[], Task<bool?[]>>? approve, bool vision, Func<object, Task>? notify, params string[] replies) =>
        ChatAsync(type, approve, vision, notify, null, false, replies);

    private bool thousandths; //whether the model of the next chat gives points from 0 to 1000

    //Sends a chat request with the session cookie, and answers each provider request with the next reply.
    //notify takes what the call tells the user's A.R.E.S. window. streaming asks the provider to stream its replies.
    private async Task<List<JsonDocument>> ChatAsync(string type, Func<Ares.ToolApproval[], Task<bool?[]>>? approve, bool vision, Func<object, Task>? notify, string? reasoning, bool streaming, string[] replies) {
        using HttpClient browser = new HttpClient();
        using HttpRequestMessage chat = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{port}/ares/chat");
        chat.Headers.Add("Cookie", $"{Auth.SESSION_COOKIE}={sessionId}");
        Task<HttpResponseMessage> response = browser.SendAsync(chat);
        HttpListenerContext ctx = await listener.GetContextAsync();

        List<JsonDocument> payloads = new List<JsonDocument>();
        Queue<string> pending = new Queue<string>(replies);
        using HttpClient provider = new HttpClient(new ProviderHandler(body => {
            payloads.Add(JsonDocument.Parse(body));
            return pending.Dequeue();
        }));

        try {
            await Ares.FetchReplyAsync(type, "test-key", "test-model", [new("user", "Open the settings")], provider, endpoint: "http://127.0.0.1:11434", ctx: ctx, approve: approve, vision: vision, notify: notify,
                reasoning: reasoning!, onText: streaming ? _ => Task.CompletedTask : null!, thousandths: thousandths);
            return payloads;
        }
        finally {
            ctx.Response.Close();
            (await response).Dispose();
        }
    }

    private static int callCount;

    //A call to remote_desktop in the provider's format.
    private static string Call(string type, object arguments) {
        string json = JsonSerializer.Serialize(arguments);
        string id = $"call_{Interlocked.Increment(ref callCount)}";
        return type switch {
            "anthropic" => $"{{\"content\":[{{\"type\":\"tool_use\",\"id\":\"{id}\",\"name\":\"remote_desktop\",\"input\":{json}}}]}}",
            "openai"    => JsonSerializer.Serialize(new { status = "completed", error = (object?)null, output = new[] { new { type = "function_call", id = $"fc_{id}", call_id = id, name = "remote_desktop", arguments = json } } }),
            "xai"       => $"{{\"choices\":[{{\"message\":{{\"role\":\"assistant\",\"content\":null,\"tool_calls\":[{{\"id\":\"{id}\",\"type\":\"function\",\"function\":{{\"name\":\"remote_desktop\",\"arguments\":{JsonSerializer.Serialize(json)}}}}}]}}}}]}}",
            _           => $"{{\"message\":{{\"role\":\"assistant\",\"content\":\"\",\"tool_calls\":[{{\"function\":{{\"name\":\"remote_desktop\",\"arguments\":{json}}}}}]}},\"done\":true}}"
        };
    }

    private static string[] OfferedTools(JsonDocument payload) =>
        payload.RootElement.TryGetProperty("tools", out JsonElement tools)
            ? tools.EnumerateArray().Select(tool => tool.GetProperty("function").GetProperty("name").GetString()!).ToArray()
            : [];

    private static string ToolDescription(JsonDocument payload, string name) => payload.RootElement.GetProperty("tools").EnumerateArray()
        .First(tool => tool.GetProperty("function").GetProperty("name").GetString() == name)
        .GetProperty("function").GetProperty("description").GetString()!;

    //The user's message as the request sends it, the first after the persona.
    private static string UserMessage(JsonDocument payload) => payload.RootElement.GetProperty("messages").EnumerateArray()
        .First(message => message.GetProperty("role").GetString() == "user").GetProperty("content").GetString()!;

    private static string[] ToolResults(JsonDocument payload) =>
        payload.RootElement.GetProperty("messages").EnumerateArray()
            .Where(message => message.GetProperty("role").GetString() == "tool")
            .Select(message => message.GetProperty("content").GetString()!).ToArray();

    private static int FreePort() {
        using TcpListener probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        return ((IPEndPoint)probe.LocalEndpoint).Port;
    }

    private sealed class ProviderHandler(Func<string, string> respond) : HttpMessageHandler {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) {
            string body = await request.Content!.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body.Length == 0 ? "" : respond(body), Encoding.UTF8) };
        }
    }
}
