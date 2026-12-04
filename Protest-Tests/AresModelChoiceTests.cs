using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Protest.Http;

namespace Protest.Tests;

using Ares = global::Protest.Ares.Core;

//An agent's chat starts with its default model, and does not offer the models its keywords exclude.
public class AresModelChoiceTests {
    //A keyword excludes the models whose id has a word that begins with it, apart from case; one that begins with a symbol, anywhere.
    [TestCase("gpt-5-mini", "mini", true)]
    [TestCase("GPT-5-Mini", "MINI", true)]
    [TestCase("gemini-2.5-pro", "mini", false)]
    [TestCase("text-embedding-3-large", "embed", true)]
    [TestCase("gpt-4o", "gpt-4", true)]
    [TestCase("chatgpt-4o-latest", "gpt-4", false)]
    [TestCase("gpt-4o-2024-08-06", "2024", true)]
    [TestCase("codellama:7b", "llama", false)]
    [TestCase("llama3.2:latest", "llama", true)]
    [TestCase("llama3.2:latest", ":latest", true)]
    [TestCase("gpt-5-mini", "-mini", true)]
    [TestCase("gemini-2.5-pro", "flash, pro", true)]
    [TestCase("gemini-2.5-pro", "", false)]
    public void KeywordsExcludeWhereAWordBegins(string model, string keywords, bool excluded) =>
        Assert.That(Ares.IsExcluded(model, Ares.ExcludedKeywords(keywords)), Is.EqualTo(excluded));

    [Test]
    public void KeywordsAreSeparatedByCommasOrLines() {
        Assert.Multiple(() => {
            Assert.That(Ares.ExcludedKeywords(" mini, ,Embed\nMINI\r\ntts "), Is.EqualTo(new[] { "mini", "Embed", "tts" }));
            Assert.That(Ares.ExcludedKeywords(null!), Is.Empty);
            Assert.That(Ares.ExcludedKeywords(" , "), Is.Empty);
        });
    }

    [Test]
    public void TheSettingsListAllModelsToTheirManagers() {
        Assert.Multiple(() => {
            Assert.That(Auth.PopulateAccessPath(["infrastructure:write"]), Does.Contain("/config/ares/models"));
            Assert.That(Auth.PopulateAccessPath(["ares:write"]), Does.Not.Contain("/config/ares/models"));
        });
    }

    //The chat lists the models the agent does not exclude, with its default while it is one of them, and refuses the others. The settings
    //list them all. A default the keywords exclude is refused, and a request that leaves both out keeps the agent's.
    [Test, NonParallelizable]
    public async Task ChatsOfferTheDefaultAndNoExcludedModel() {
        int providerPort = FreePort();
        int appPort = FreePort();

        using HttpListener provider = new HttpListener();
        provider.Prefixes.Add($"http://127.0.0.1:{providerPort}/");
        provider.Start();

        async Task Serve() {
            while (true) {
                HttpListenerContext ctx;
                try { ctx = await provider.GetContextAsync(); } catch { return; }
                byte[] body = Encoding.UTF8.GetBytes(ctx.Request.Url!.AbsolutePath == "/api/tags"
                    ? """{"models":[{"model":"qwen3:8b"},{"model":"nomic-embed-text:latest"},{"model":"llama3.2:latest"},{"model":"gpt-oss:20b"}]}"""
                    : "{}");
                await ctx.Response.OutputStream.WriteAsync(body);
                ctx.Response.Close();
            }
        }

        _ = Serve();

        string owner = "models-" + Guid.NewGuid();
        string[] authorization = ["infrastructure:write", "ares:write"];
        Auth.sessions[owner] = new Auth.Session {
            access    = new Auth.AccessControl { username = owner, authorization = authorization, accessPath = Auth.PopulateAccessPath(authorization) },
            ip        = IPAddress.Loopback,
            sessionId = owner,
            loginDate = DateTime.UtcNow.Ticks,
            ttl       = TimeSpan.FromHours(1).Ticks
        };

        Listener listener = new Listener("127.0.0.1", (ushort)appPort, Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../Protest/Front")));
        _ = listener.StartAsync();
        using HttpClient client = new HttpClient();
        string? agentId = null;
        string name = $"Models test {Guid.NewGuid()}";
        string endpoint = $"http://127.0.0.1:{providerPort}";

        async Task<JsonElement> Send(string path, object? body = null) {
            using HttpRequestMessage request = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post, $"http://127.0.0.1:{appPort}{path}");
            request.Headers.Add("Cookie", $"{Auth.SESSION_COOKIE}={owner}");
            request.Headers.Add("Origin", $"http://127.0.0.1:{appPort}");
            if (body is not null) request.Content = new StringContent(JsonSerializer.Serialize(body));
            using HttpResponseMessage response = await client.SendAsync(request).WaitAsync(TimeSpan.FromSeconds(30));
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), path);
            using JsonDocument doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            return doc.RootElement.Clone();
        }

        static string[] Ids(JsonElement catalog) => catalog.GetProperty("models").EnumerateArray().Select(model => model.GetProperty("id").GetString()!).ToArray();
        static string? Error(JsonElement result) => result.TryGetProperty("error", out JsonElement error) ? error.GetString() : null;

        try {
            JsonElement created = await Send("/config/ares/save", new { type = "ollama", name, enabled = true, endpoint, defaultModel = " qwen3:8b ", exclude = " embed, ,EMBED\nllama " });
            agentId = created.GetProperty("id").GetString()!;
            string path = Path.Join(Data.DIR_ARES_AGENTS, $"{agentId}.json");

            using JsonDocument stored = JsonDocument.Parse(File.ReadAllText(path));
            JsonElement settings = await Send($"/config/ares/get?id={agentId}");
            JsonElement offered = await Send($"/ares/models?id={agentId}");
            JsonElement all = await Send($"/config/ares/models?id={agentId}");

            JsonElement agents = await Send("/ares/agents");
            string revision = agents.EnumerateArray().Single(entry => entry.GetProperty("id").GetString() == agentId).GetProperty("revision").GetString()!;
            JsonElement excludedChat = await Send($"/ares/chat?id={agentId}", new { model = "llama3.2:latest", revision, text = "Hello", requestId = Guid.NewGuid().ToString() });

            Assert.Multiple(() => {
                Assert.That(stored.RootElement.GetProperty("defaultModel").GetString(), Is.EqualTo("qwen3:8b"));
                Assert.That(stored.RootElement.GetProperty("exclude").GetString(), Is.EqualTo("embed, llama"), "trimmed, once each");
                Assert.That(settings.GetProperty("defaultModel").GetString(), Is.EqualTo("qwen3:8b"));
                Assert.That(settings.GetProperty("exclude").GetString(), Is.EqualTo("embed, llama"));

                Assert.That(Ids(offered), Is.EqualTo(new[] { "gpt-oss:20b", "qwen3:8b" }));
                Assert.That(offered.GetProperty("defaultModel").GetString(), Is.EqualTo("qwen3:8b"));
                Assert.That(Ids(all), Is.EqualTo(new[] { "gpt-oss:20b", "llama3.2:latest", "nomic-embed-text:latest", "qwen3:8b" }), "the settings list them all");
                Assert.That(Error(excludedChat), Does.Contain("excludes the selected model"));
            });

            string before = File.ReadAllText(path);
            JsonElement excludedDefault = await Send("/config/ares/save", new { id = agentId, name, defaultModel = "nomic-embed-text:latest" });
            Assert.Multiple(() => {
                Assert.That(Error(excludedDefault), Does.Contain("default model"));
                Assert.That(File.ReadAllText(path), Is.EqualTo(before));
            });

            await Send("/config/ares/save", new { id = agentId, name });
            Assert.That(File.ReadAllText(path), Is.EqualTo(before), "a request that leaves them out keeps them");

            await Send("/config/ares/save", new { id = agentId, name, defaultModel = "", exclude = "gpt, llama, nomic, qwen" });
            JsonElement none = await Send($"/ares/models?id={agentId}");
            Assert.That(Error(none), Does.Contain("Every model of this agent is excluded"));

            await Send("/config/ares/save", new { id = agentId, name, defaultModel = "missing-model", exclude = " " });
            using JsonDocument cleared = JsonDocument.Parse(File.ReadAllText(path));
            JsonElement unlisted = await Send($"/ares/models?id={agentId}");
            Assert.Multiple(() => {
                Assert.That(cleared.RootElement.TryGetProperty("exclude", out _), Is.False, "none is left out of the file");
                Assert.That(Ids(unlisted), Has.Length.EqualTo(4));
                Assert.That(unlisted.GetProperty("defaultModel").ValueKind, Is.EqualTo(JsonValueKind.Null), "a default the provider does not list");
            });

            //an Ollama agent's models run with its context size, which the chat reads with the selected model
            JsonElement tooSmall = await Send("/config/ares/save", new { id = agentId, name, context = 100 });
            await Send("/config/ares/save", new { id = agentId, name, context = 8192 });
            JsonElement sized = await Send($"/ares/models?id={agentId}&model=qwen3:8b");
            await Send("/config/ares/save", new { id = agentId, name });
            using JsonDocument kept = JsonDocument.Parse(File.ReadAllText(path));
            JsonElement sizedSettings = await Send($"/config/ares/get?id={agentId}");
            await Send("/config/ares/save", new { id = agentId, name, context = (int?)null });
            using JsonDocument unsized = JsonDocument.Parse(File.ReadAllText(path));
            Assert.Multiple(() => {
                Assert.That(Error(tooSmall), Does.Contain("context size"));
                Assert.That(sized.GetProperty("context").GetInt64(), Is.EqualTo(8192));
                Assert.That(kept.RootElement.GetProperty("context").GetInt32(), Is.EqualTo(8192), "a request that leaves it out keeps it");
                Assert.That(sizedSettings.GetProperty("context").GetInt32(), Is.EqualTo(8192));
                Assert.That(unsized.RootElement.TryGetProperty("context", out _), Is.False, "none is left out of the file");
            });
        }
        finally {
            provider.Stop();
            listener.Stop();
            Auth.sessions.TryRemove(owner, out _);
            if (agentId is not null) File.Delete(Path.Join(Data.DIR_ARES_AGENTS, $"{agentId}.json"));
        }
    }

    private static int FreePort() {
        using TcpListener socket = new TcpListener(IPAddress.Loopback, 0);
        socket.Start();
        return ((IPEndPoint)socket.LocalEndpoint).Port;
    }
}
