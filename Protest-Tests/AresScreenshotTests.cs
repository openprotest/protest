using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Protest.Http;

namespace Protest.Tests;

using Ares = global::Protest.Ares.Core;

//A chat message can come with screenshots of a screen the user shares, which the guidance engine reads, wherever they come from.
//They are not stored: the history only says how many a message had.
public class AresScreenshotTests {
    private static readonly byte[] JPEG = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46];
    private static readonly byte[] PNG  = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00];

    private static string DataUrl(string type, byte[] data) => $"data:{type};base64,{Convert.ToBase64String(data)}";

    //A frame is a JPEG or PNG image, whatever its URL says, of up to MAX_FRAME_BYTES.
    [Test]
    public void FramesAreJpegOrPngImages() {
        byte[] largest = new byte[Ares.MAX_FRAME_BYTES];
        JPEG.CopyTo(largest, 0);
        byte[] larger = new byte[Ares.MAX_FRAME_BYTES + 1];
        JPEG.CopyTo(larger, 0);

        Assert.Multiple(() => {
            Assert.That(Ares.ReadFrame(DataUrl("image/jpeg", JPEG))?.MediaType, Is.EqualTo("image/jpeg"));
            Assert.That(Ares.ReadFrame(DataUrl("image/png", PNG))?.MediaType, Is.EqualTo("image/png"));
            Assert.That(Ares.ReadFrame(DataUrl("image/jpeg", PNG))?.MediaType, Is.EqualTo("image/png"), "read from its bytes");
            Assert.That(Ares.ReadFrame(DataUrl("image/jpeg", JPEG))?.Data, Is.EqualTo(JPEG));
            Assert.That(Ares.ReadFrame(DataUrl("image/jpeg", largest)), Is.Not.Null);
            Assert.That(Ares.ReadFrame(DataUrl("image/jpeg", larger)), Is.Null, "too large");
            Assert.That(Ares.ReadFrame(DataUrl("image/png", Encoding.ASCII.GetBytes("GIF89a----"))), Is.Null, "not a JPEG or PNG");
            Assert.That(Ares.ReadFrame(DataUrl("image/gif", JPEG)), Is.Null);
            Assert.That(Ares.ReadFrame(DataUrl("text/plain", JPEG)), Is.Null);
            Assert.That(Ares.ReadFrame("data:image/jpeg;base64,not base64!"), Is.Null);
            Assert.That(Ares.ReadFrame(null!), Is.Null);
        });
    }

    //The frames go with the last message, in the provider's format, under the guidance persona. Earlier turns stay text.
    [TestCase("ollama")]
    [TestCase("openai")]
    [TestCase("xai")]
    [TestCase("anthropic")]
    public async Task FramesGoWithTheMessageInEachProvidersFormat(string type) {
        string base64 = Convert.ToBase64String(JPEG);
        JsonElement sent = default;

        using HttpClient client = new HttpClient(new ProviderHandler(body => {
            sent = JsonDocument.Parse(body).RootElement.Clone();
            return type switch {
                "ollama"    => """{"message":{"role":"assistant","content":"Click Start."},"done":true}""",
                "anthropic" => """{"content":[{"type":"text","text":"Click Start."}]}""",
                "openai"    => """{"error":null,"output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":"Click Start."}]}]}""",
                _           => """{"choices":[{"message":{"role":"assistant","content":"Click Start."}}]}"""
            };
        }));

        Ares.Message[] messages = [new("user", "How do I open settings?"), new("assistant", "Open the Start menu."), new("user", "What now?")];
        string reply = await Ares.FetchReplyAsync(type, "test-key", "vision-model", messages, client, endpoint: "http://127.0.0.1:11434",
            persona: Ares.GUIDANCE_PERSONA, frames: [new Ares.Frame("image/jpeg", JPEG)]);

        JsonElement chat = sent.GetProperty(type == "openai" ? "input" : "messages");
        JsonElement last = chat[chat.GetArrayLength() - 1];

        Assert.Multiple(() => {
            Assert.That(reply, Is.EqualTo("Click Start."));
            Assert.That(Ares.GUIDANCE_PERSONA, Does.StartWith(Ares.PERSONA).And.EndWith(Ares.SCREEN_GUIDANCE));
            Assert.That(type == "anthropic" ? sent.GetProperty("system").GetString() : chat[0].GetProperty("content").GetString(), Is.EqualTo(Ares.GUIDANCE_PERSONA));
            Assert.That(chat[type == "anthropic" ? 1 : 2].GetProperty("content").GetString(), Is.EqualTo("Open the Start menu."));

            switch (type) {
            case "ollama":
                Assert.That(last.GetProperty("content").GetString(), Is.EqualTo("What now?"));
                Assert.That(last.GetProperty("images")[0].GetString(), Is.EqualTo(base64));
                break;

            case "anthropic":
                Assert.That(last.GetProperty("content")[0].GetProperty("type").GetString(), Is.EqualTo("image"));
                Assert.That(last.GetProperty("content")[0].GetProperty("source").GetProperty("media_type").GetString(), Is.EqualTo("image/jpeg"));
                Assert.That(last.GetProperty("content")[0].GetProperty("source").GetProperty("data").GetString(), Is.EqualTo(base64));
                Assert.That(last.GetProperty("content")[1].GetProperty("text").GetString(), Is.EqualTo("What now?"));
                break;

            case "openai":
                Assert.That(last.GetProperty("content")[0].GetProperty("type").GetString(), Is.EqualTo("input_text"));
                Assert.That(last.GetProperty("content")[0].GetProperty("text").GetString(), Is.EqualTo("What now?"));
                Assert.That(last.GetProperty("content")[1].GetProperty("type").GetString(), Is.EqualTo("input_image"));
                Assert.That(last.GetProperty("content")[1].GetProperty("image_url").GetString(), Is.EqualTo($"data:image/jpeg;base64,{base64}"));
                break;

            default:
                Assert.That(last.GetProperty("content")[0].GetProperty("text").GetString(), Is.EqualTo("What now?"));
                Assert.That(last.GetProperty("content")[1].GetProperty("image_url").GetProperty("url").GetString(), Is.EqualTo($"data:image/jpeg;base64,{base64}"));
                break;
            }
        });
    }

    //A message of images alone has no text part: providers refuse an empty one.
    [TestCase("openai")]
    [TestCase("xai")]
    [TestCase("anthropic")]
    public async Task ImagesAloneHaveNoTextPart(string type) {
        JsonElement sent = default;
        using HttpClient client = new HttpClient(new ProviderHandler(body => {
            sent = JsonDocument.Parse(body).RootElement.Clone();
            return type switch {
                "anthropic" => """{"content":[{"type":"text","text":"An error."}]}""",
                "openai"    => """{"error":null,"output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":"An error."}]}]}""",
                _           => """{"choices":[{"message":{"role":"assistant","content":"An error."}}]}"""
            };
        }));

        await Ares.FetchReplyAsync(type, "test-key", "vision-model", [new("user", "")], client, persona: Ares.GUIDANCE_PERSONA, frames: [new Ares.Frame("image/png", PNG)]);

        JsonElement chat = sent.GetProperty(type == "openai" ? "input" : "messages");
        JsonElement content = chat[chat.GetArrayLength() - 1].GetProperty("content");
        Assert.Multiple(() => {
            Assert.That(content.GetArrayLength(), Is.EqualTo(1));
            Assert.That(content[0].GetProperty("type").GetString(), Is.EqualTo(type switch { "anthropic" => "image", "openai" => "input_image", _ => "image_url" }));
        });
    }

    //A chat message with a screenshot is guided from it and saved without it. A model that does not see is refused only
    //when there is a screenshot, and a screenshot that is not an image is refused before anything is saved.
    [Test, NonParallelizable]
    public async Task ChatMessagesCarryScreenshots() {
        int providerPort = FreePort();
        int appPort = FreePort();

        using HttpListener provider = new HttpListener();
        provider.Prefixes.Add($"http://127.0.0.1:{providerPort}/");
        provider.Start();

        List<JsonElement> chats = new List<JsonElement>();
        CancellationTokenSource stop = new CancellationTokenSource();

        //a vision model, and one without
        async Task Serve() {
            while (!stop.IsCancellationRequested) {
                HttpListenerContext ctx;
                try { ctx = await provider.GetContextAsync(); } catch { return; }

                using JsonDocument payload = await JsonDocument.ParseAsync(ctx.Request.InputStream);
                string model = payload.RootElement.GetProperty("model").GetString()!;
                string body;

                if (ctx.Request.Url!.AbsolutePath == "/api/show") {
                    body = JsonSerializer.Serialize(new { capabilities = model == "seeing" ? new[] { "completion", "vision" } : new[] { "completion" } });
                }
                else {
                    lock (chats) chats.Add(payload.RootElement.Clone());
                    body = "{\"message\":{\"content\":\"Click \"},\"done\":false}\n{\"message\":{\"content\":\"Start.\"},\"done\":true}\n";
                }

                await ctx.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(body));
                ctx.Response.Close();
            }
        }

        Task serving = Serve();

        string agentId = Guid.NewGuid().ToString();
        byte[] agent = JsonSerializer.SerializeToUtf8Bytes(new { id = agentId, type = "ollama", name = "Screenshot test", enabled = true, secret = "", endpoint = $"http://127.0.0.1:{providerPort}" });
        Directory.CreateDirectory(Data.DIR_ARES_AGENTS);
        string agentPath = Path.Combine(Data.DIR_ARES_AGENTS, agentId + ".json");
        File.WriteAllBytes(agentPath, agent);
        string agentRevision = Convert.ToHexString(SHA256.HashData(agent));

        string owner = "screenshots-" + Guid.NewGuid();
        Auth.sessions[owner] = new Auth.Session {
            access    = new Auth.AccessControl { username = owner, authorization = ["ares:write"], accessPath = Auth.PopulateAccessPath(["ares:write"]) },
            ip        = IPAddress.Loopback,
            sessionId = owner,
            loginDate = DateTime.UtcNow.Ticks,
            ttl       = TimeSpan.FromHours(1).Ticks
        };

        Listener listener = new Listener("127.0.0.1", (ushort)appPort, Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../Protest/Front")));
        _ = listener.StartAsync();
        using HttpClient client = new HttpClient();
        List<string> conversations = new List<string>();

        async Task<string> Send(string model, string text, string[] frames, string? conversation = null, int revision = 0) {
            if (conversation is null) {
                conversation = Guid.NewGuid().ToString();
                conversations.Add(conversation);
            }

            using HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{appPort}/ares/chat?id={agentId}");
            request.Headers.Add("Cookie", $"{Auth.SESSION_COOKIE}={owner}");
            request.Headers.Add("Origin", $"http://127.0.0.1:{appPort}");
            request.Content = new StringContent(JsonSerializer.Serialize(new {
                model, revision = agentRevision, text, conversationId = conversation, conversationRevision = revision, requestId = Guid.NewGuid().ToString(), frames
            }));

            using HttpResponseMessage response = await client.SendAsync(request).WaitAsync(TimeSpan.FromSeconds(20));
            return await response.Content.ReadAsStringAsync();
        }

        try {
            const string QUESTION = "How do I open settings?";
            string frame = DataUrl("image/jpeg", JPEG);
            string guided = await Send("seeing", QUESTION, [frame]);
            string blind = await Send("blind", QUESTION, [frame]);
            string text = await Send("blind", QUESTION, []);
            string broken = await Send("seeing", QUESTION, ["data:image/jpeg;base64,AAAA"]);
            string empty = await Send("seeing", "", []);

            //an image alone, then a question about it, which reads the image's message again
            string alone = await Send("seeing", "", [frame]);
            string follow = await Send("seeing", "And then?", [], conversations[^1], 1);

            string[] events = guided.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => JsonDocument.Parse(line).RootElement.GetProperty("type").GetString()!).ToArray();
            Ares.Conversation saved = Ares.history.Get(owner, conversations[0]);
            Ares.Conversation imageOnly = Ares.history.Get(owner, conversations[^1]);

            Assert.Multiple(() => {
                Assert.That(events, Is.EqualTo(new[] { "accepted", "delta", "delta", "usage", "done" }));
                Assert.That(chats, Has.Count.EqualTo(4), "the vision model with the screenshot, the other one without, then the image alone and its question");
                Assert.That(chats[0].GetProperty("messages")[0].GetProperty("content").GetString(), Is.EqualTo(Ares.GUIDANCE_PERSONA));
                Assert.That(chats[0].GetProperty("messages")[1].GetProperty("images")[0].GetString(), Is.EqualTo(Convert.ToBase64String(JPEG)));
                Assert.That(chats[1].GetProperty("messages")[0].GetProperty("content").GetString(), Is.EqualTo(Ares.PERSONA));
                Assert.That(chats[1].GetProperty("messages")[1].TryGetProperty("images", out _), Is.False);

                Assert.That(saved.Messages.Select(message => message.Content), Is.EqualTo(new[] { "How do I open settings?", "Click Start." }));
                Assert.That(saved.Messages[0].Screenshots, Is.EqualTo(1));
                Assert.That(saved.Messages[1].Screenshots, Is.Null);
                Assert.That(JsonSerializer.Serialize(saved), Does.Not.Contain(Convert.ToBase64String(JPEG)), "not stored");

                Assert.That(blind, Does.Contain("\"type\":\"error\"").And.Contain("blind can not read images"));
                Assert.That(text, Does.Contain("\"type\":\"done\""));
                Assert.That(broken, Does.Contain("Each image must be a JPEG or PNG"));
                Assert.That(Ares.history.Get(owner, conversations[3]), Is.Null, "refused before it was saved");
                Assert.That(empty, Does.Contain("Enter a text message"), "no text and no image");

                Assert.That(alone, Does.Contain("\"type\":\"done\""));
                Assert.That(follow, Does.Contain("\"type\":\"done\""));
                Assert.That(chats[2].GetProperty("messages")[1].GetProperty("content").GetString(), Is.Empty, "nothing added to the image");
                Assert.That(chats[2].GetProperty("messages")[1].GetProperty("images").GetArrayLength(), Is.EqualTo(1));
                Assert.That(chats[3].GetProperty("messages")[1].GetProperty("content").GetString(), Is.EqualTo("[1 image]"), "the image is not kept");
                Assert.That(imageOnly.Title, Is.EqualTo("1 image"));
                Assert.That(imageOnly.Messages[0].Content, Is.Empty);
                Assert.That(imageOnly.Messages[0].Screenshots, Is.EqualTo(1));
            });
        }
        finally {
            stop.Cancel();
            provider.Stop();
            listener.Stop();
            Auth.sessions.TryRemove(owner, out _);
            File.Delete(agentPath);
            foreach (string conversation in conversations) Ares.history.Delete(owner, conversation);
        }
    }

    //A message can come with the user's connected windows attached, by the tool that works in each: the model reads them after its text,
    //also when the message comes back as context, and the conversation keeps them apart from the text. Each is read once. A tool that works
    //in no window, a protocol on a tool that is not a remote desktop, or too many, refuse the message before anything is saved.
    [Test, NonParallelizable]
    public async Task ChatMessagesCarryAttachedConnections() {
        int providerPort = FreePort();
        int appPort = FreePort();

        using HttpListener provider = new HttpListener();
        provider.Prefixes.Add($"http://127.0.0.1:{providerPort}/");
        provider.Start();

        List<JsonElement> chats = new List<JsonElement>();
        CancellationTokenSource stop = new CancellationTokenSource();

        async Task Serve() {
            while (!stop.IsCancellationRequested) {
                HttpListenerContext ctx;
                try { ctx = await provider.GetContextAsync(); } catch { return; }

                using JsonDocument payload = await JsonDocument.ParseAsync(ctx.Request.InputStream);
                lock (chats) chats.Add(payload.RootElement.Clone());
                await ctx.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes("{\"message\":{\"content\":\"Done.\"},\"done\":true}\n"));
                ctx.Response.Close();
            }
        }

        Task serving = Serve();

        string agentId = Guid.NewGuid().ToString();
        byte[] agent = JsonSerializer.SerializeToUtf8Bytes(new { id = agentId, type = "ollama", name = "Connections test", enabled = true, secret = "", endpoint = $"http://127.0.0.1:{providerPort}" });
        Directory.CreateDirectory(Data.DIR_ARES_AGENTS);
        string agentPath = Path.Combine(Data.DIR_ARES_AGENTS, agentId + ".json");
        File.WriteAllBytes(agentPath, agent);
        string agentRevision = Convert.ToHexString(SHA256.HashData(agent));

        string owner = "connections-" + Guid.NewGuid();
        Auth.sessions[owner] = new Auth.Session {
            access    = new Auth.AccessControl { username = owner, authorization = ["ares:write"], accessPath = Auth.PopulateAccessPath(["ares:write"]) },
            ip        = IPAddress.Loopback,
            sessionId = owner,
            loginDate = DateTime.UtcNow.Ticks,
            ttl       = TimeSpan.FromHours(1).Ticks
        };

        Listener listener = new Listener("127.0.0.1", (ushort)appPort, Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../Protest/Front")));
        _ = listener.StartAsync();
        using HttpClient client = new HttpClient();
        List<string> conversations = new List<string>();

        async Task<string> Send(string text, object[] connections, string? conversation = null, int revision = 0) {
            if (conversation is null) {
                conversation = Guid.NewGuid().ToString();
                conversations.Add(conversation);
            }

            using HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{appPort}/ares/chat?id={agentId}");
            request.Headers.Add("Cookie", $"{Auth.SESSION_COOKIE}={owner}");
            request.Headers.Add("Origin", $"http://127.0.0.1:{appPort}");
            request.Content = new StringContent(JsonSerializer.Serialize(new {
                model = "any", revision = agentRevision, text, conversationId = conversation, conversationRevision = revision, requestId = Guid.NewGuid().ToString(), connections
            }));

            using HttpResponseMessage response = await client.SendAsync(request).WaitAsync(TimeSpan.FromSeconds(20));
            return await response.Content.ReadAsStringAsync();
        }

        try {
            const string NOTE = "[The user attached their open windows for you to use: ssh_session to root@10.0.0.5; remote_desktop (RDP) to pc1]";
            string attached = await Send("Restart nginx", [
                new { tool = "ssh_session", target = " root@10.0.0.5 " },
                new { tool = "ssh_session", target = "root@10.0.0.5" },
                new { tool = "remote_desktop", kind = "rdp", target = "pc1" }
            ]);
            string follow = await Send("And then?", [], conversations[0], 1);
            string terminal = await Send("List the files", [new { tool = "terminal_session", target = "" }]);

            string unknown = await Send("Ping it", [new { tool = "ping", target = "pc1" }]);
            string kind = await Send("Use it", [new { tool = "ssh_session", kind = "rdp", target = "pc1" }]);
            string many = await Send("Use them", Enumerable.Range(1, Ares.MAX_ATTACHED_CONNECTIONS + 1).Select(i => (object)new { tool = "telnet_session", target = $"host{i}" }).ToArray());

            Ares.Conversation saved = Ares.history.Get(owner, conversations[0]);

            Assert.Multiple(() => {
                Assert.That(attached, Does.Contain("\"type\":\"done\""));
                Assert.That(follow, Does.Contain("\"type\":\"done\""));
                Assert.That(terminal, Does.Contain("\"type\":\"done\""));
                Assert.That(chats, Has.Count.EqualTo(3), "the refused messages reach no model");

                Assert.That(chats[0].GetProperty("messages")[1].GetProperty("content").GetString(), Is.EqualTo($"Restart nginx\n\n{NOTE}"));
                Assert.That(chats[1].GetProperty("messages")[1].GetProperty("content").GetString(), Is.EqualTo($"Restart nginx\n\n{NOTE}"), "as context too");
                Assert.That(chats[1].GetProperty("messages")[3].GetProperty("content").GetString(), Is.EqualTo("And then?"));
                Assert.That(chats[2].GetProperty("messages")[1].GetProperty("content").GetString(), Is.EqualTo("List the files\n\n[The user attached their open window for you to use: terminal_session]"));

                Assert.That(saved.Messages[0].Content, Is.EqualTo("Restart nginx"), "the text alone");
                Assert.That(saved.Messages[0].Connections, Is.EqualTo(new[] { new Ares.AttachedConnection("ssh_session", null, "root@10.0.0.5"), new Ares.AttachedConnection("remote_desktop", "rdp", "pc1") }));
                Assert.That(saved.Messages[1].Connections, Is.Null);
                Assert.That(saved.Messages[2].Connections, Is.Null);

                Assert.That(unknown, Does.Contain("invalid argument"));
                Assert.That(kind, Does.Contain("invalid argument"));
                Assert.That(many, Does.Contain("invalid argument"));
                foreach (string conversation in conversations.Skip(2)) Assert.That(Ares.history.Get(owner, conversation), Is.Null, "refused before it was saved");
            });
        }
        finally {
            stop.Cancel();
            provider.Stop();
            listener.Stop();
            Auth.sessions.TryRemove(owner, out _);
            File.Delete(agentPath);
            foreach (string conversation in conversations) Ares.history.Delete(owner, conversation);
        }
    }

    private static int FreePort() {
        using TcpListener socket = new TcpListener(IPAddress.Loopback, 0);
        socket.Start();
        return ((IPEndPoint)socket.LocalEndpoint).Port;
    }

    private sealed class ProviderHandler(Func<string, string> respond) : HttpMessageHandler {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(respond(await request.Content!.ReadAsStringAsync(cancellationToken)), Encoding.UTF8) };
    }
}
