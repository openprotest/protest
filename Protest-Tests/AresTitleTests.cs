using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Protest.Http;

namespace Protest.Tests;

using Ares = global::Protest.Ares.Core;

//An agent's title model titles a new conversation in a few words, summarized from its first message while it is answered.
public class AresTitleTests {
    private const string TITLE_MODEL = "title-model";

    //A model's reply is cut to its title: the first line, without its reasoning, quotes, label, markup, or period, of at most six words.
    [TestCase("Restarting nginx on web1", "Restarting nginx on web1")]
    [TestCase("\"Restarting nginx on web1.\"", "Restarting nginx on web1")]
    [TestCase("**Title:** Printer queue stuck", "Printer queue stuck")]
    [TestCase("Title: “DNS lookups fail”", "DNS lookups fail")]
    [TestCase("# Learning C#", "Learning C#")]
    [TestCase("<think>The user asks about backups.</think>\nBackup job failures", "Backup job failures")]
    [TestCase("\n\n  Disk space on SRV01  \nA second line", "Disk space on SRV01")]
    [TestCase("One two three four five six seven eight", "One two three four five six")]
    [TestCase("One two three four five six, seven", "One two three four five six")]
    [TestCase("¿Por qué falla el DNS?", "¿Por qué falla el DNS?")]
    [TestCase("「プリンターの問題」", "プリンターの問題")]
    [TestCase("", null)]
    [TestCase("   ", null)]
    [TestCase("\"\"", null)]
    [TestCase("<think>No title yet", null)]
    public void RepliesBecomeTitles(string reply, string? title) => Assert.That(Ares.SummarizedTitle(reply), Is.EqualTo(title));

    //A title asks for as little reasoning as the model takes: off, or its lowest level, or its default when it names none.
    [TestCase(new[] { "low", "medium", "high" }, "low")]
    [TestCase(new[] { "high", "minimal", "low" }, "minimal")]
    [TestCase(new[] { "none", "low", "medium" }, "none")]
    [TestCase(new[] { "true", "false" }, "false")]
    [TestCase(new[] { "custom" }, null)]
    [TestCase(new string[0], null)]
    public void TitlesReasonLeast(string[] levels, string? least) => Assert.That(Ares.LeastReasoning(levels), Is.EqualTo(least));

    //The title model is asked once, for a new conversation, with the first message alone, apart from the response. The title comes before the
    //response's end, is saved with the conversation, and its tokens count as the user's. A title model that fails leaves the message as the title.
    [Test, NonParallelizable]
    public async Task NewConversationsAreTitledWhileAnswered() {
        int providerPort = FreePort();
        int appPort = FreePort();

        using HttpListener provider = new HttpListener();
        provider.Prefixes.Add($"http://127.0.0.1:{providerPort}/");
        provider.Start();

        List<JsonElement> titleRequests = new List<JsonElement>();
        TaskCompletionSource titled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationTokenSource stop = new CancellationTokenSource();

        async Task Handle(HttpListenerContext ctx) {
            using JsonDocument payload = await JsonDocument.ParseAsync(ctx.Request.InputStream);
            string body;

            if (ctx.Request.Url!.AbsolutePath == "/api/show") {
                body = "{}";
            }
            else if (payload.RootElement.GetProperty("model").GetString() == TITLE_MODEL) {
                lock (titleRequests) titleRequests.Add(payload.RootElement.Clone());
                string first = payload.RootElement.GetProperty("messages")[1].GetProperty("content").GetString()!;

                if (first.Contains("FAIL")) {
                    ctx.Response.StatusCode = 500;
                    body = "{\"error\":\"title model failed\"}";
                }
                else {
                    body = "{\"message\":{\"content\":\"**Title:** \\\"Restarting nginx on web1.\\\"\"},\"done\":true}";
                }
            }
            else {
                //the response ends once the title model answered, which the title then comes before
                await titled.Task.WaitAsync(TimeSpan.FromSeconds(10)).ContinueWith(_ => { });
                body = "{\"message\":{\"content\":\"Done.\"},\"done\":true}\n";
            }

            await ctx.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(body));
            ctx.Response.Close();
            if (ctx.Request.Url.AbsolutePath != "/api/show" && payload.RootElement.GetProperty("model").GetString() == TITLE_MODEL) titled.TrySetResult();
        }

        async Task Serve() {
            while (!stop.IsCancellationRequested) {
                HttpListenerContext ctx;
                try { ctx = await provider.GetContextAsync(); } catch { return; }
                _ = Task.Run(() => Handle(ctx)); //the title and the response are asked at once
            }
        }

        Task serving = Serve();

        string agentId = Guid.NewGuid().ToString();
        byte[] agent = JsonSerializer.SerializeToUtf8Bytes(new { id = agentId, type = "ollama", name = "Titles test", enabled = true, secret = "", endpoint = $"http://127.0.0.1:{providerPort}", titleModel = TITLE_MODEL });
        Directory.CreateDirectory(Data.DIR_ARES_AGENTS);
        string agentPath = Path.Combine(Data.DIR_ARES_AGENTS, agentId + ".json");
        File.WriteAllBytes(agentPath, agent);
        string agentRevision = Convert.ToHexString(SHA256.HashData(agent));

        string owner = "titles-" + Guid.NewGuid();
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

        async Task<JsonElement[]> Send(string text, string? conversation = null, int revision = 0) {
            if (conversation is null) {
                conversation = Guid.NewGuid().ToString();
                conversations.Add(conversation);
            }

            using HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{appPort}/ares/chat?id={agentId}");
            request.Headers.Add("Cookie", $"{Auth.SESSION_COOKIE}={owner}");
            request.Headers.Add("Origin", $"http://127.0.0.1:{appPort}");
            request.Content = new StringContent(JsonSerializer.Serialize(new {
                model = "any", revision = agentRevision, text, conversationId = conversation, conversationRevision = revision, requestId = Guid.NewGuid().ToString()
            }));

            using HttpResponseMessage response = await client.SendAsync(request).WaitAsync(TimeSpan.FromSeconds(30));
            string stream = await response.Content.ReadAsStringAsync();
            return stream.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => JsonDocument.Parse(line).RootElement.Clone()).ToArray();
        }

        static int IndexOf(JsonElement[] events, string type) => Array.FindIndex(events, entry => entry.GetProperty("type").GetString() == type);

        try {
            const string FIRST = "Restart nginx on web1, it keeps failing after the update";
            JsonElement[] first = await Send(FIRST);
            JsonElement[] follow = await Send("And then?", conversations[0], 1);
            Ares.Conversation saved = Ares.history.Get(owner, conversations[0]);

            JsonElement[] failed = await Send("FAIL to title this one, please");
            Ares.Conversation untitled = Ares.history.Get(owner, conversations[1]);

            int title = IndexOf(first, "title");
            JsonElement request = titleRequests[0];
            Ares.UsageRecord[] usage = Ares.ReadUsage(DateTime.Today).Where(record => record.User == owner && record.Model == TITLE_MODEL).ToArray();

            Assert.Multiple(() => {
                Assert.That(title, Is.GreaterThan(IndexOf(first, "accepted")));
                Assert.That(title, Is.LessThan(IndexOf(first, "done")), "the title comes before the end");
                Assert.That(first[title].GetProperty("title").GetString(), Is.EqualTo("Restarting nginx on web1"));
                Assert.That(first[title].GetProperty("conversationId").GetString(), Is.EqualTo(conversations[0]));
                Assert.That(saved.Title, Is.EqualTo("Restarting nginx on web1"), "saved with the conversation");
                Assert.That(saved.Messages[0].Content, Is.EqualTo(FIRST), "the message stays as it was");

                Assert.That(IndexOf(follow, "done"), Is.GreaterThan(0));
                Assert.That(IndexOf(follow, "title"), Is.EqualTo(-1), "a later message is not titled");
                Assert.That(titleRequests, Has.Count.EqualTo(2), "once for each new conversation");

                Assert.That(request.GetProperty("messages").GetArrayLength(), Is.EqualTo(2));
                Assert.That(request.GetProperty("messages")[0].GetProperty("content").GetString(), Is.EqualTo(Ares.TITLE_PERSONA));
                Assert.That(request.GetProperty("messages")[1].GetProperty("content").GetString(), Is.EqualTo(FIRST), "the first message alone");
                Assert.That(request.GetProperty("stream").GetBoolean(), Is.False);
                Assert.That(request.TryGetProperty("tools", out _), Is.False, "no tools");
                Assert.That(usage, Has.Length.EqualTo(1), "its tokens count as the user's");

                Assert.That(IndexOf(failed, "done"), Is.GreaterThan(0), "a title model that fails leaves the response alone");
                Assert.That(IndexOf(failed, "title"), Is.EqualTo(-1));
                Assert.That(untitled.Title, Is.EqualTo("FAIL to title this one, please"));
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
}
