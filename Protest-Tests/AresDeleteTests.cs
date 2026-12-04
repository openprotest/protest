using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Protest.Http;
using Protest.Tools;

namespace Protest.Tests;

using Ares = global::Protest.Ares.Core;

//A conversation can be deleted while it answers: its response stops first, with what it runs, and nothing of it is saved.
public class AresDeleteTests {
    private string directory = null!;
    private Ares.HistoryStore store = null!;

    [SetUp]
    public void Setup() {
        directory = Path.Combine(Path.GetTempPath(), "ares-delete-" + Guid.NewGuid());
        store = new(directory);
    }

    [TearDown]
    public void Cleanup() {
        if (Directory.Exists(directory)) Directory.Delete(directory, true);
    }

    //Deleted as it waits for the user or not: its response stops, and so does its title. It is not listed meanwhile, its conversation can not
    //take another message, and nothing of it is saved as it ends, a first message nor a later one.
    [Test]
    public void DeletingAConversationThatAnswersStopsItAndSavesNothing() {
        Ares.HistoryTurn first = store.Begin("alice", null!, 0, Guid.NewGuid().ToString(), "Question");
        Ares.Conversation saved = store.Complete(first, "Answer", "completed", "agent", "Agent", "openai", "model", null!);
        store.Release(first);

        Ares.HistoryTurn running = store.Begin("alice", saved.Id, saved.Revision, Guid.NewGuid().ToString(), "Next question");
        Task<bool> waiting = store.RequestApproval(running, new Ares.ToolApproval("call", "ping", "{}")).WaitAsync(TimeSpan.FromMinutes(1), running.Generation.Token);

        bool others = store.Delete("bob", saved.Id, out _);
        bool deleted = store.Delete("alice", saved.Id, out Task ended);
        bool stopped = running.Generation.IsCancellationRequested, titleStopped = running.Deletion.IsCancellationRequested;
        bool endedEarly = ended.IsCompleted;

        Ares.Conversation[] listed = store.List("alice");
        bool active = store.IsActive("alice", saved.Id), asks = store.IsWaiting("alice", saved.Id);
        Ares.HistoryState state = store.GetState("alice", saved.Id);
        bool answered = store.Approve("alice", saved.Id, running.RequestId, "call", true);
        string renamed = store.Rename("alice", saved.Id, "Renamed");
        InvalidOperationException again = Assert.Throws<InvalidOperationException>(() => store.Begin("alice", saved.Id, 0, Guid.NewGuid().ToString(), "Again"))!;

        Ares.Conversation completed = store.Complete(running, String.Empty, "interrupted", "agent", "Agent", "openai", "model", null!, "Response stopped.");
        store.Release(running);

        Ares.HistoryTurn unsaved = store.Begin("alice", null!, 0, Guid.NewGuid().ToString(), "First question");
        bool deletedUnsaved = store.Delete("alice", unsaved.Conversation.Id);
        Ares.Conversation unsavedCompleted = store.Complete(unsaved, "Answer", "completed", "agent", "Agent", "openai", "model", null!);
        store.Release(unsaved);

        Assert.CatchAsync<OperationCanceledException>(async () => await waiting, "the call that waited stops");
        Assert.Multiple(() => {
            Assert.That(others, Is.False, "only its owner");
            Assert.That(deleted && stopped && titleStopped, Is.True);
            Assert.That(endedEarly, Is.False, "until its response ends");
            Assert.That(ended.IsCompletedSuccessfully, Is.True);
            Assert.That(listed, Is.Empty);
            Assert.That(active || asks, Is.False);
            Assert.That(state, Is.Null);
            Assert.That(answered, Is.False);
            Assert.That(renamed, Is.Null);
            Assert.That(again.Message, Does.Contain("deleted"));
            Assert.That(completed, Is.Null, "nothing saved");
            Assert.That(store.Get("alice", saved.Id), Is.Null);
            Assert.That(deletedUnsaved, Is.True, "a first message, not saved yet");
            Assert.That(unsavedCompleted, Is.Null);
            Assert.That(store.List("alice"), Is.Empty);
            Assert.That(Directory.GetFiles(directory, "*.json", SearchOption.AllDirectories), Is.Empty);
            Assert.That(store.Delete("alice", saved.Id), Is.False, "gone");
        });
    }

    //Through the routes, the user's case: a response that waits for the user to allow a call. The deletion answers once the response ended,
    //which tells its stream the conversation was deleted, and nothing of it is left to list, answer, or save.
    [Test, NonParallelizable]
    public async Task DeletingAConversationThatWaitsForApprovalEndsItsResponseFirst() {
        int providerPort = FreePort();
        int appPort = FreePort();

        using HttpListener provider = new HttpListener();
        provider.Prefixes.Add($"http://127.0.0.1:{providerPort}/");
        provider.Start();

        //Ollama: load the network tools, then call mac_lookup, which a supervised conversation puts to the user
        _ = Task.Run(async () => {
            while (provider.IsListening) {
                HttpListenerContext context;
                try { context = await provider.GetContextAsync(); } catch { return; }

                using StreamReader input = new StreamReader(context.Request.InputStream);
                using JsonDocument payload = JsonDocument.Parse(await input.ReadToEndAsync());
                bool loaded = payload.RootElement.TryGetProperty("tools", out JsonElement offered)
                    && offered.EnumerateArray().Any(tool => tool.GetProperty("function").GetProperty("name").GetString() == "mac_lookup");

                string line = JsonSerializer.Serialize(new { message = new { role = "assistant", content = "", tool_calls = new[] { new { function = new {
                    name = loaded ? "mac_lookup" : "load_network",
                    arguments = loaded ? (object)new { query = "00:1A:2B:3C:4D:5E" } : new { } } } } }, done = true });

                context.Response.ContentType = "application/x-ndjson";
                await context.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(line + "\n"));
                context.Response.Close();
            }
        });

        string id = Guid.NewGuid().ToString();
        byte[] agent = JsonSerializer.SerializeToUtf8Bytes(new { id, type = "ollama", name = $"Delete test {id}", enabled = true, secret = "", endpoint = $"http://127.0.0.1:{providerPort}" });
        Directory.CreateDirectory(Data.DIR_ARES_AGENTS);
        string agentPath = Path.Combine(Data.DIR_ARES_AGENTS, $"{id}.json");
        File.WriteAllBytes(agentPath, agent);

        string revision = Convert.ToHexString(SHA256.HashData(agent));
        string sessionId = Guid.NewGuid().ToString();
        string owner = $"delete-test-{id}";
        string[] permissions = ["ares:write", "network utilities:write"];
        Auth.sessions[sessionId] = new Auth.Session {
            access    = new Auth.AccessControl { username = owner, authorization = permissions, accessPath = Auth.PopulateAccessPath(permissions) },
            ip        = IPAddress.Loopback,
            sessionId = sessionId,
            loginDate = DateTime.UtcNow.Ticks,
            ttl       = TimeSpan.FromHours(1).Ticks
        };

        Listener listener = new Listener("127.0.0.1", (ushort)appPort, Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../Protest/Front")));
        _ = listener.StartAsync();

        using HttpClient client = new HttpClient();
        HttpRequestMessage Request(HttpMethod method, string path) {
            HttpRequestMessage request = new HttpRequestMessage(method, $"http://127.0.0.1:{appPort}/{path}");
            request.Headers.Add("Cookie", $"{Auth.SESSION_COOKIE}={sessionId}");
            request.Headers.Add("Origin", $"http://127.0.0.1:{appPort}");
            return request;
        }

        async Task<string> Send(HttpMethod method, string path) {
            using HttpRequestMessage request = Request(method, path);
            using HttpResponseMessage response = await client.SendAsync(request).WaitAsync(TimeSpan.FromSeconds(30));
            return await response.Content.ReadAsStringAsync();
        }

        //the events of the response, without the tokens of its calls
        static async Task<JsonElement> Next(StreamReader reader) {
            while (true) {
                JsonElement next = JsonDocument.Parse((await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)))!).RootElement;
                if (next.GetProperty("type").GetString() != "usage") return next;
            }
        }

        string conversationId = Guid.NewGuid().ToString(), requestId = Guid.NewGuid().ToString();
        try {
            using HttpRequestMessage chat = Request(HttpMethod.Post, $"ares/chat?id={id}");
            chat.Content = new StringContent(JsonSerializer.Serialize(new { model = "selected", revision, conversationId, requestId, text = "Look up 00:1A:2B:3C:4D:5E" }));
            using HttpResponseMessage response = await client.SendAsync(chat, HttpCompletionOption.ResponseHeadersRead).WaitAsync(TimeSpan.FromSeconds(10));
            using StreamReader stream = new StreamReader(await response.Content.ReadAsStreamAsync());

            Assert.That((await Next(stream)).GetProperty("type").GetString(), Is.EqualTo("accepted"));
            JsonElement approval = await Next(stream);
            string call = approval.GetProperty("id").GetString()!;
            Assert.Multiple(() => {
                Assert.That(approval.GetProperty("type").GetString(), Is.EqualTo("approval"));
                Assert.That(Ares.history.IsWaiting(owner, conversationId), Is.True);
            });

            string deleted = await Send(HttpMethod.Post, $"ares/history/delete?id={conversationId}");

            //its response had ended: the conversation can begin again, which a response that still ran would refuse
            bool ended = !Ares.history.IsActive(owner, conversationId);
            Ares.HistoryTurn again = Ares.history.Begin(owner, conversationId, 0, Guid.NewGuid().ToString(), "Again");
            Ares.history.Release(again);

            JsonElement end = await Next(stream);
            string? after = await stream.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10));
            string answered = await Send(HttpMethod.Post, $"ares/history/approve?id={conversationId}&requestId={requestId}&call={call}&allow=true");
            string list = await Send(HttpMethod.Get, "ares/history/list");
            string deletedAgain = await Send(HttpMethod.Post, $"ares/history/delete?id={conversationId}");

            Assert.Multiple(() => {
                Assert.That(deleted, Does.Contain("ok"));
                Assert.That(ended, Is.True);
                Assert.That(end.GetProperty("type").GetString(), Is.EqualTo("error"));
                Assert.That(end.GetProperty("error").GetString(), Is.EqualTo("This conversation was deleted."));
                Assert.That(end.GetProperty("historySaved").GetBoolean(), Is.False);
                Assert.That(after, Is.Null, "nothing comes after its end");
                Assert.That(answered, Does.Contain("\"answered\":false"));
                Assert.That(Ares.history.Get(owner, conversationId), Is.Null);
                Assert.That(list, Is.EqualTo("[]"));
                Assert.That(deletedAgain, Does.Contain("not found"));
            });
        }
        finally {
            listener.Stop();
            provider.Stop();
            Auth.sessions.TryRemove(sessionId, out _);
            File.Delete(agentPath);
            Ares.history.Delete(owner, conversationId);
        }
    }

    //A command of a stopped response does not run on to its time limit: its process ends, and the call throws.
    [Test]
    public void AStoppedCommandEndsItsProcess() {
        using CancellationTokenSource stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
        string command = OperatingSystem.IsWindows() ? "ping -n 30 127.0.0.1" : "sleep 30";
        Stopwatch watch = Stopwatch.StartNew();

        Assert.Catch<OperationCanceledException>(() => Terminal.RunCommand(command, 60_000, "stop-test", stop.Token));
        Assert.That(watch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(10)));
    }

    private static int FreePort() {
        using TcpListener socket = new TcpListener(IPAddress.Loopback, 0);
        socket.Start();
        return ((IPEndPoint)socket.LocalEndpoint).Port;
    }
}
