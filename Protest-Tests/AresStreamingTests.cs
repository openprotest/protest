using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Protest.Http;

namespace Protest.Tests;

using Ares = global::Protest.Ares.Core;

public class AresStreamingTests {
    [TestCase("openai")]
    [TestCase("xai")]
    [TestCase("google")]
    [TestCase("anthropic")]
    [TestCase("ollama")]
    public async Task ProviderStreamsEmitOnlyTextAndRequestStreaming(string provider) {
        string body = provider switch {
            "xai" or "google" => ": keep-alive\r\ndata: {\"choices\":[{\"delta\":{\"role\":\"assistant\"}}]}\r\n\r\ndata: {\"choices\":\n" +
                "data: [{\"delta\":{\"content\":\"Hello 🌍\"}}]}\n\ndata: {\"choices\":[{\"delta\":{\"content\":\"!\"}}]}\n\ndata: [DONE]\n\n",
            "openai" => ": keep-alive\r\nevent: response.created\r\ndata: {\"type\":\"response.created\",\"response\":{\"status\":\"in_progress\",\"error\":null,\"output\":[]}}\r\n\r\n" +
                "event: response.output_item.done\ndata: {\"type\":\"response.output_item.done\",\"output_index\":0,\"item\":{\"type\":\"reasoning\",\"id\":\"rs_1\",\"summary\":[],\"encrypted_content\":\"private\"}}\n\n" +
                "data: {\"type\":\"response.content_part.added\",\"output_index\":1,\"content_index\":0,\"part\":{\"type\":\"output_text\",\"text\":\"\"}}\n\n" +
                "data: {\"type\":\"response.output_text.delta\",\n" +
                "data: \"delta\":\"Hello 🌍\"}\n\ndata: {\"type\":\"response.output_text.delta\",\"delta\":\"!\"}\n\n" +
                "data: {\"type\":\"response.completed\",\"response\":{\"status\":\"completed\",\"error\":null}}\n\n",
            "anthropic" => "event: content_block_start\ndata: {\"type\":\"content_block_start\",\"content_block\":{\"type\":\"text\",\"text\":\"Hello 🌍\"}}\n\n" +
                "data: {\"type\":\"content_block_delta\",\"delta\":{\"type\":\"thinking_delta\",\"thinking\":\"private\"}}\n\n" +
                "data: {\"type\":\"content_block_delta\",\"delta\":{\"type\":\"text_delta\",\"text\":\"!\"}}\n\n" +
                "data: {\"type\":\"message_stop\"}\n\n",
            _ => "{\"message\":{\"content\":\"Hello 🌍\",\"thinking\":\"private\"},\"done\":false}\n{\"message\":{\"content\":\"!\"},\"done\":true}\n"
        };

        using HttpClient client = new HttpClient(new StreamHandler(request => {
            using JsonDocument payload = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            Assert.That(payload.RootElement.GetProperty("stream").GetBoolean(), Is.True);
            return body;
        }));

        List<string> deltas = [];
        string result = await Ares.FetchReplyAsync(provider, "test-key", "selected-model", [new("user", "Hello")], client,
            onText: text => {
                deltas.Add(text);
                return Task.CompletedTask;
            });

        Assert.Multiple(() => {
            Assert.That(deltas, Is.EqualTo(new[] { "Hello 🌍", "!" }));
            Assert.That(result, Is.EqualTo("Hello 🌍!"));
        });
    }

    [TestCase("openai", "data: {\"type\":\"response.output_text.delta\",\"delta\":\"Partial\"}\n\n")]
    [TestCase("anthropic", "data: {\"type\":\"content_block_delta\",\"delta\":{\"type\":\"text_delta\",\"text\":\"Partial\"}}\n\n")]
    [TestCase("ollama", "{\"message\":{\"content\":\"Partial\"},\"done\":false}\n")]
    [TestCase("openai", "data: {\"type\":\"response.completed\",\"response\":{\"status\":\"completed\",\"error\":null,\"output\":[]}}\n\n")]
    [TestCase("xai", "data: [DONE]\n\n")]
    [TestCase("google", "data: [DONE]\n\n")]
    [TestCase("xai", "data: {\"choices\":[{\"delta\":{\"content\":\"Partial\"}}]}\n\n")]
    [TestCase("google", "data: {\"choices\":[{\"delta\":{\"content\":\"Partial\"}}]}\n\n")]
    [TestCase("anthropic", "data: {\"type\":\"message_stop\"}\n\n")]
    [TestCase("ollama", "{\"done\":true}\n")]
    public void EmptyAndInterruptedStreamsAreRejected(string provider, string body) {
        using HttpClient client = new HttpClient(new StreamHandler(_ => body));
        Assert.ThrowsAsync<JsonException>(() => Ares.FetchReplyAsync(provider, "test-key", "selected-model", [new("user", "Hello")], client,
            onText: _ => Task.CompletedTask));
    }

    [TestCase("anthropic", "data: {\"type\":\"error\",\"error\":{\"message\":\"Overloaded. Try again. sk-private test-key\"}}\n\n")]
    [TestCase("xai", "data: {\"type\":\"error\",\"message\":\"Overloaded. Try again. sk-private test-key\"}\n\n")]
    [TestCase("openai", "event: error\ndata: {\"type\":\"error\",\"code\":\"server_error\",\"message\":\"Overloaded. Try again. sk-private test-key\"}\n\n")]
    [TestCase("openai", "data: {\"type\":\"response.output_text.delta\",\"delta\":\"Partial\"}\n\n" +
        "data: {\"type\":\"response.failed\",\"response\":{\"status\":\"failed\",\"error\":{\"code\":\"server_error\",\"message\":\"Overloaded. Try again. sk-private test-key\"}}}\n\n")]
    [TestCase("ollama", "{\"error\":\"Overloaded. Try again. sk-private test-key\"}\n")]
    public void StreamingErrorsKeepProviderDetailsWithoutCredentials(string provider, string body) {
        using HttpClient client = new(new StreamHandler(_ => body));
        InvalidOperationException? error = Assert.ThrowsAsync<InvalidOperationException>(() => Ares.FetchReplyAsync(provider, "test-key", "selected-model", [new("user", "Hello")], client,
            onText: _ => Task.CompletedTask));
        Assert.That(error?.Message, Does.Contain("stopped the response").And.Contain("Overloaded. Try again.").And.Not.Contain("sk-private").And.Not.Contain("test-key"));
    }

    [TestCase(null)]
    [TestCase("thinking")]
    [TestCase("streaming")]
    [NonParallelizable]
    public async Task ChatAcknowledgesImmediatelyAndCanStopAnActiveResponse(string? stopAt) {
        int providerPort = FreePort();
        int appPort = FreePort();

        using HttpListener provider = new HttpListener();
        provider.Prefixes.Add($"http://127.0.0.1:{providerPort}/");
        provider.Start();

        TaskCompletionSource headers = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource finish = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource upstreamStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task generation = Task.Run(async () => {
            HttpListenerContext context = await provider.GetContextAsync();
            using StreamReader input = new StreamReader(context.Request.InputStream);
            using JsonDocument payload = JsonDocument.Parse(await input.ReadToEndAsync());
            Assert.That(payload.RootElement.GetProperty("stream").GetBoolean(), Is.True);
            upstreamStarted.SetResult();
            await headers.Task;
            if (stopAt == "thinking") {
                context.Response.Close();
                return;
            }
            context.Response.SendChunked = true;
            context.Response.ContentType = "application/x-ndjson";
            await context.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes("{\"message\":{\"thinking\":\"Inspecting the input.\"},\"done\":false}\n"));
            await context.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes("{\"message\":{\"content\":\"Hello 🌍\"},\"done\":false}\n"));
            await context.Response.OutputStream.FlushAsync();
            await finish.Task;
            if (stopAt is null) await context.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes("{\"message\":{\"content\":\"!\"},\"done\":true}\n"));
            context.Response.Close();
        });

        string id = Guid.NewGuid().ToString();
        byte[] agent = JsonSerializer.SerializeToUtf8Bytes(new {
            id,
            type = "ollama",
            name = $"Streaming test {id}",
            enabled = true,
            secret = "",
            endpoint = $"http://127.0.0.1:{providerPort}"
        });

        Directory.CreateDirectory(Data.DIR_ARES_AGENTS);
        string agentPath = Path.Combine(Data.DIR_ARES_AGENTS, $"{id}.json");
        File.WriteAllBytes(agentPath, agent);

        string revision = Convert.ToHexString(SHA256.HashData(agent));
        string sessionId = Guid.NewGuid().ToString();
        string owner = $"stream-test-{id}";
        string conversationId = Guid.NewGuid().ToString();
        string requestId = Guid.NewGuid().ToString();
        Auth.sessions[sessionId] = new Auth.Session {
            access = new Auth.AccessControl { username = owner, authorization = ["ares:write"], accessPath = Auth.PopulateAccessPath(["ares:write"]) },
            ip = IPAddress.Loopback,
            sessionId = sessionId,
            loginDate = DateTime.UtcNow.Ticks,
            ttl = TimeSpan.FromHours(1).Ticks
        };

        string front = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../Protest/Front"));
        Listener listener = new Listener("127.0.0.1", (ushort)appPort, front);
        _ = listener.StartAsync();
        try {
            using HttpClient client = new HttpClient();
            using HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{appPort}/ares/chat?id={id}");
            request.Headers.Add("Cookie", $"{Auth.SESSION_COOKIE}={sessionId}");
            request.Headers.Add("Origin", $"http://127.0.0.1:{appPort}");
            request.Content = new StringContent(JsonSerializer.Serialize(new {
                model = "selected",
                revision,
                conversationId,
                requestId,
                messages = new[] { new { role = "user", content = "Hello" } }
            }));

            using HttpResponseMessage response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead).WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Multiple(() => {
                Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
                Assert.That(response.Content.Headers.ContentType?.MediaType, Is.EqualTo("application/x-ndjson"));
                Assert.That(response.Headers.CacheControl?.NoStore, Is.True);
            });

            using StreamReader reader = new StreamReader(await response.Content.ReadAsStreamAsync());
            using JsonDocument accepted = JsonDocument.Parse((await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)))!);
            Assert.That(accepted.RootElement.GetProperty("type").GetString(), Is.EqualTo("accepted"));
            Assert.That(headers.Task.IsCompleted, Is.False, "Acceptance must not wait for upstream headers");
            await upstreamStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            async Task<bool> Stop(string target) {
                using HttpRequestMessage stop = new(HttpMethod.Post, $"http://127.0.0.1:{appPort}/ares/history/stop?id={conversationId}&requestId={target}");
                stop.Headers.Add("Cookie", $"{Auth.SESSION_COOKIE}={sessionId}");
                stop.Headers.Add("Origin", $"http://127.0.0.1:{appPort}");
                using HttpResponseMessage result = await client.SendAsync(stop).WaitAsync(TimeSpan.FromSeconds(5));
                Assert.That(result.StatusCode, Is.EqualTo(HttpStatusCode.OK));
                using JsonDocument body = JsonDocument.Parse(await result.Content.ReadAsStringAsync());
                return body.RootElement.GetProperty("stopping").GetBoolean();
            }

            async Task VerifyStop() {
                Assert.That(Ares.history.Stop(owner + "-other", conversationId, requestId), Is.False);
                Assert.That(await Stop(Guid.NewGuid().ToString()), Is.False);
                Assert.That(await Stop(requestId), Is.True);

                //a call that got its response is counted, stopped or not
                if (stopAt == "streaming") {
                    using JsonDocument usage = JsonDocument.Parse((await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)))!);
                    Assert.That(usage.RootElement.GetProperty("type").GetString(), Is.EqualTo("usage"));
                }

                using JsonDocument stopped = JsonDocument.Parse((await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)))!);
                Assert.That(stopped.RootElement.GetProperty("type").GetString(), Is.EqualTo("error"));
                Assert.That(stopped.RootElement.GetProperty("error").GetString(), Is.EqualTo("Response stopped."));
                Assert.That(stopped.RootElement.GetProperty("historySaved").GetBoolean(), Is.True);
                Assert.That(Ares.history.Get(owner, conversationId).Messages.Single().Status, Is.EqualTo("interrupted"));
                Assert.That(Ares.history.Get(owner, conversationId).Messages.Single().Usage?.Calls, stopAt == "streaming" ? Is.EqualTo(1) : Is.Null, "a stopped response keeps the tokens it spent");
                Assert.That(await Stop(requestId), Is.False, "The completed cancellation must release the active turn");
            }

            if (stopAt == "thinking") {
                await VerifyStop();
                return;
            }

            headers.SetResult();
            using JsonDocument reasoning = JsonDocument.Parse((await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)))!);
            Assert.Multiple(() => {
                Assert.That(reasoning.RootElement.GetProperty("type").GetString(), Is.EqualTo("reasoning"));
                Assert.That(reasoning.RootElement.GetProperty("text").GetString(), Is.EqualTo("Inspecting the input."));
                Assert.That(Ares.history.GetState(owner, conversationId).Pending.ReasoningText, Is.EqualTo("Inspecting the input."));
                Assert.That(generation.IsCompleted, Is.False);
            });
            using JsonDocument delta = JsonDocument.Parse((await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)))!);
            Assert.Multiple(() => {
                Assert.That(delta.RootElement.GetProperty("type").GetString(), Is.EqualTo("delta"));
                Assert.That(delta.RootElement.GetProperty("text").GetString(), Is.EqualTo("Hello 🌍"));
                Assert.That(generation.IsCompleted, Is.False, "Text must arrive before generation finishes");
            });

            if (stopAt == "streaming") {
                await VerifyStop();
                return;
            }

            finish.SetResult();

            using JsonDocument lastDelta = JsonDocument.Parse((await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)))!);
            Assert.That(lastDelta.RootElement.GetProperty("text").GetString(), Is.EqualTo("!"));

            using JsonDocument usage = JsonDocument.Parse((await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)))!);
            Assert.That(usage.RootElement.GetProperty("type").GetString(), Is.EqualTo("usage"), "the call's tokens, as it ends");
            Assert.That(usage.RootElement.GetProperty("usage").GetProperty("calls").GetInt32(), Is.EqualTo(1));
            long context = usage.RootElement.GetProperty("context").GetInt64();
            Assert.That(context, Is.EqualTo(usage.RootElement.GetProperty("usage").GetProperty("total").GetInt64()), "one call: the context it filled is its own tokens");

            using JsonDocument done = JsonDocument.Parse((await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)))!);
            Assert.That(done.RootElement.GetProperty("type").GetString(), Is.EqualTo("done"));
            Assert.That(await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)), Is.Null);
            await generation;
            Assert.That(Ares.history.Get(owner, conversationId).Messages.Last().ReasoningText, Is.EqualTo("Inspecting the input."));
            Assert.That(Ares.history.Get(owner, conversationId).Messages.Last().Usage?.Calls, Is.EqualTo(1), "the reply keeps its tokens");
            Assert.That(Ares.history.Get(owner, conversationId).Messages.Last().Context, Is.EqualTo(context), "and the context its last call filled");
        }
        finally {
            headers.TrySetResult();
            finish.TrySetResult();
            listener.Stop();
            Auth.sessions.TryRemove(sessionId, out _);
            File.Delete(agentPath);
            if (!Ares.history.IsActive(owner, conversationId)) Ares.history.Delete(owner, conversationId);
        }
    }

    //Through the chat and approval routes: supervised, the stream asks before the tool runs and the user's answer decides.
    //Autonomous, the same request runs the tool without asking, but a call that sends a vault credential to a host still asks.
    [Test]
    [NonParallelizable]
    public async Task SupervisedChatWaitsForTheUsersAnswer() {
        int providerPort = FreePort();
        int appPort = FreePort();

        using HttpListener provider = new HttpListener();
        provider.Prefixes.Add($"http://127.0.0.1:{providerPort}/");
        provider.Start();

        //Ollama, by what each request holds: load the network tools, call mac_lookup, then answer with the tool's result.
        Task model = Task.Run(async () => {
            while (provider.IsListening) {
                HttpListenerContext context;
                try { context = await provider.GetContextAsync(); } catch { return; }

                using StreamReader input = new StreamReader(context.Request.InputStream);
                using JsonDocument payload = JsonDocument.Parse(await input.ReadToEndAsync());
                string[] tools = payload.RootElement.TryGetProperty("tools", out JsonElement offered)
                    ? offered.EnumerateArray().Select(tool => tool.GetProperty("function").GetProperty("name").GetString()!).ToArray()
                    : [];
                JsonElement last = payload.RootElement.GetProperty("messages").EnumerateArray().Last();

                //asked about SSH: load the remote access tools, then log in to a host with a vault credential
                bool ssh = payload.RootElement.GetProperty("messages").EnumerateArray().Any(message => message.GetProperty("role").GetString() == "user"
                    && message.TryGetProperty("content", out JsonElement content) && content.ValueKind == JsonValueKind.String && content.GetString()!.Contains("SSH"));
                (string tool, string gateway, object arguments) = ssh
                    ? ("ssh_command", "load_remote_access", (object)new { host = "127.0.0.1:1", credential = "Lab login", command = "uptime" })
                    : ("mac_lookup", "load_network", new { query = "00:1A:2B:3C:4D:5E" });

                string line = last.GetProperty("role").GetString() == "tool"
                    ? JsonSerializer.Serialize(new { message = new { role = "assistant", content = $"Result: {last.GetProperty("content").GetString()}" }, done = true })
                    : JsonSerializer.Serialize(new { message = new { role = "assistant", content = "", tool_calls = new[] { new { function = new {
                        name = tools.Contains(tool) ? tool : gateway,
                        arguments = tools.Contains(tool) ? arguments : new { } } } } }, done = true });

                context.Response.ContentType = "application/x-ndjson";
                await context.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(line + "\n"));
                context.Response.Close();
            }
        });

        string id = Guid.NewGuid().ToString();
        byte[] agent = JsonSerializer.SerializeToUtf8Bytes(new { id, type = "ollama", name = $"Approval test {id}", enabled = true, secret = "", endpoint = $"http://127.0.0.1:{providerPort}" });
        Directory.CreateDirectory(Data.DIR_ARES_AGENTS);
        string agentPath = Path.Combine(Data.DIR_ARES_AGENTS, $"{id}.json");
        File.WriteAllBytes(agentPath, agent);

        string revision = Convert.ToHexString(SHA256.HashData(agent));
        string sessionId = Guid.NewGuid().ToString();
        string owner = $"approval-test-{id}";
        string[] permissions = ["ares:write", "network utilities:write", "secure shell:write", "vault:read"];

        byte[]? savedVault = File.Exists(Data.FILE_VAULT) ? File.ReadAllBytes(Data.FILE_VAULT) : null;
        Directory.CreateDirectory(Path.GetDirectoryName(Data.FILE_VAULT)!);
        Vault.PersistAll([new Vault.CredentialEntry { guid = Guid.NewGuid(), name = "Lab login", username = "admin", password = "s3cret" }]);
        Auth.sessions[sessionId] = new Auth.Session {
            access = new Auth.AccessControl { username = owner, authorization = permissions, accessPath = Auth.PopulateAccessPath(permissions) },
            ip = IPAddress.Loopback,
            sessionId = sessionId,
            loginDate = DateTime.UtcNow.Ticks,
            ttl = TimeSpan.FromHours(1).Ticks
        };

        string front = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../Protest/Front"));
        Listener listener = new Listener("127.0.0.1", (ushort)appPort, front);
        _ = listener.StartAsync();
        List<string> conversations = new List<string>();

        using HttpClient client = new HttpClient();
        HttpRequestMessage Request(HttpMethod method, string path) {
            HttpRequestMessage request = new HttpRequestMessage(method, $"http://127.0.0.1:{appPort}/{path}");
            request.Headers.Add("Cookie", $"{Auth.SESSION_COOKIE}={sessionId}");
            request.Headers.Add("Origin", $"http://127.0.0.1:{appPort}");
            return request;
        }

        async Task<(StreamReader reader, string conversationId, string requestId)> Chat(bool autonomous, string text = "Look up 00:1A:2B:3C:4D:5E") {
            string conversationId = Guid.NewGuid().ToString(), requestId = Guid.NewGuid().ToString();
            conversations.Add(conversationId);
            HttpRequestMessage request = Request(HttpMethod.Post, $"ares/chat?id={id}");
            request.Content = new StringContent(JsonSerializer.Serialize(new { model = "selected", revision, conversationId, requestId, text, autonomous }));
            HttpResponseMessage response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead).WaitAsync(TimeSpan.FromSeconds(10));
            return (new StreamReader(await response.Content.ReadAsStreamAsync()), conversationId, requestId);
        }

        //the events of the response, without the tokens of its calls
        static async Task<JsonElement> Next(StreamReader reader) {
            while (true) {
                JsonElement next = JsonDocument.Parse((await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)))!).RootElement;
                if (next.GetProperty("type").GetString() != "usage") return next;
            }
        }

        try {
            (StreamReader supervised, string conversationId, string requestId) = await Chat(false);
            Assert.That((await Next(supervised)).GetProperty("type").GetString(), Is.EqualTo("accepted"));

            JsonElement approval = await Next(supervised);
            string call = approval.GetProperty("id").GetString()!;
            Assert.Multiple(() => {
                Assert.That(approval.GetProperty("type").GetString(), Is.EqualTo("approval"));
                Assert.That(approval.GetProperty("name").GetString(), Is.EqualTo("mac_lookup"));
                Assert.That(Ares.history.GetState(owner, conversationId).Pending.Approvals.Single().Id, Is.EqualTo(call), "a reload shows the call that waits");
            });

            using (HttpResponseMessage answered = await client.SendAsync(Request(HttpMethod.Post, $"ares/history/approve?id={conversationId}&requestId={requestId}&call={call}&allow=false"))) {
                Assert.That(JsonDocument.Parse(await answered.Content.ReadAsStringAsync()).RootElement.GetProperty("answered").GetBoolean(), Is.True);
            }

            JsonElement denied = await Next(supervised);
            Assert.Multiple(() => {
                Assert.That(denied.GetProperty("type").GetString(), Is.EqualTo("tool"));
                Assert.That(denied.GetProperty("id").GetString(), Is.EqualTo(call));
                Assert.That(denied.GetProperty("result").GetString(), Does.Contain("\"denied\":true"));
            });
            Assert.That((await Next(supervised)).GetProperty("text").GetString(), Does.StartWith("Result: {\"error\""));
            Assert.That((await Next(supervised)).GetProperty("type").GetString(), Is.EqualTo("done"));

            (StreamReader autonomous, _, _) = await Chat(true);
            Assert.That((await Next(autonomous)).GetProperty("type").GetString(), Is.EqualTo("accepted"));
            JsonElement ran = await Next(autonomous);
            Assert.Multiple(() => {
                Assert.That(ran.GetProperty("type").GetString(), Is.EqualTo("tool"), "no approval asked");
                Assert.That(ran.GetProperty("result").GetString(), Does.StartWith("[").And.Not.Contain("denied"));
            });
            Assert.That((await Next(autonomous)).GetProperty("type").GetString(), Is.EqualTo("delta"));
            Assert.That((await Next(autonomous)).GetProperty("type").GetString(), Is.EqualTo("done"));

            //a vault credential sent to a host waits for the user even in autonomous mode, and switching to it again does not answer it
            (StreamReader credential, string sshConversation, string sshRequest) = await Chat(true, "Check the uptime over SSH");
            Assert.That((await Next(credential)).GetProperty("type").GetString(), Is.EqualTo("accepted"));
            JsonElement asked = await Next(credential);
            string sshCall = asked.GetProperty("id").GetString()!;

            using (HttpResponseMessage mode = await client.SendAsync(Request(HttpMethod.Post, $"ares/history/mode?id={sshConversation}&autonomous=true"))) {
                Assert.That(mode.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            }

            Assert.Multiple(() => {
                Assert.That(asked.GetProperty("type").GetString(), Is.EqualTo("approval"));
                Assert.That(asked.GetProperty("name").GetString(), Is.EqualTo("ssh_command"));
                Assert.That(asked.GetProperty("always").GetBoolean(), Is.True);
                Assert.That(asked.GetProperty("arguments").GetString(), Does.Contain("\"credential\":\"Lab login\""));
                Assert.That(Ares.history.GetState(owner, sshConversation).Pending.Approvals.Single().Allowed, Is.Null, "still waits");
            });

            using (HttpResponseMessage answered = await client.SendAsync(Request(HttpMethod.Post, $"ares/history/approve?id={sshConversation}&requestId={sshRequest}&call={sshCall}&allow=false"))) {
                Assert.That(JsonDocument.Parse(await answered.Content.ReadAsStringAsync()).RootElement.GetProperty("answered").GetBoolean(), Is.True);
            }

            JsonElement refused = await Next(credential);
            Assert.That(refused.GetProperty("result").GetString(), Does.Contain("\"denied\":true"));
            Assert.That((await Next(credential)).GetProperty("type").GetString(), Is.EqualTo("delta"));
            Assert.That((await Next(credential)).GetProperty("type").GetString(), Is.EqualTo("done"));
        }
        finally {
            listener.Stop();
            provider.Stop();
            Auth.sessions.TryRemove(sessionId, out _);
            File.Delete(agentPath);
            if (savedVault is null) File.Delete(Data.FILE_VAULT);
            else File.WriteAllBytes(Data.FILE_VAULT, savedVault);
            foreach (string conversationId in conversations) {
                if (!Ares.history.IsActive(owner, conversationId)) Ares.history.Delete(owner, conversationId);
            }
        }
    }

    private static int FreePort() {
        using TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private sealed class StreamHandler(Func<HttpRequestMessage, string> respond) : HttpMessageHandler {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(respond(request), Encoding.UTF8) });
    }
}
