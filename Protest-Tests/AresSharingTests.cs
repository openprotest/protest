using System.Net;
using System.Net.Sockets;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Protest.Http;

namespace Protest.Tests;

using Ares = global::Protest.Ares.Core;

//A shared conversation is read and continued by everyone who can use A.R.E.S. Its owner manages it, and a message's calls belong to who sent it.
public class AresSharingTests {
    private string directory = null!;
    private Ares.HistoryStore store = null!;
    private HashSet<string> accounts = null!;

    [SetUp]
    public void Setup() {
        directory = Path.Combine(Path.GetTempPath(), "ares-sharing-" + Guid.NewGuid());
        accounts = ["alice", "bob", "carol"];
        store = new(directory, accounts.Contains);
    }

    [TearDown]
    public void Cleanup() {
        if (Directory.Exists(directory)) {
            Directory.Delete(directory, true);
        }
    }

    private Ares.HistoryTurn Begin(string user, string? id = null, int revision = 0, string text = "Question", bool autonomous = false) =>
        store.Begin(user, id, revision, Guid.NewGuid().ToString(), text, autonomous: autonomous);

    private Ares.Conversation Finish(Ares.HistoryTurn turn, string status = "completed") {
        Ares.Conversation saved = store.Complete(turn, "Answer", status, "agent", "Agent", "openai", "model", null!);
        store.Release(turn);
        return saved;
    }

    private Ares.Conversation Shared(string owner = "alice", string? id = null) {
        Ares.Conversation saved = Finish(Begin(owner, id));
        store.SetShared(owner, saved.Id, true);
        return saved;
    }

    [Test]
    public void OnlyASharedConversationIsOpenToOthers() {
        Ares.Conversation saved = Finish(Begin("alice"));
        Ares.HistoryState before = store.GetState("bob", saved.Id);
        string byOther = store.SetShared("bob", saved.Id, true);

        string title = store.SetShared("alice", saved.Id, true);
        Ares.HistoryState during = store.GetState("bob", saved.Id);
        Ares.Conversation[] listed = store.List("bob");
        Ares.HistoryMatch[] found = store.Search("bob", "answer");

        store.SetShared("alice", saved.Id, false);

        Assert.Multiple(() => {
            Assert.That(before, Is.Null);
            Assert.That(byOther, Is.Null, "sharing someone else's conversation");
            Assert.That(title, Is.EqualTo(saved.Title));
            Assert.That(during.Conversation.Owner, Is.EqualTo("alice"));
            Assert.That(during.Conversation.Shared, Is.True);
            Assert.That(during.Conversation.Revision, Is.EqualTo(saved.Revision), "sharing is not a new revision");
            Assert.That(listed.Single().Id, Is.EqualTo(saved.Id));
            Assert.That(found.Single().Conversation.Id, Is.EqualTo(saved.Id));
            Assert.That(store.List("alice").Single().Id, Is.EqualTo(saved.Id), "once");
            Assert.That(store.GetState("bob", saved.Id), Is.Null);
            Assert.That(store.List("bob"), Is.Empty);
            Assert.That(store.Search("bob", "answer"), Is.Empty);
        });
    }

    [Test]
    public void SharingSurvivesRestart() {
        Ares.Conversation shared = Shared();
        Ares.Conversation stopped = Shared();
        store.SetShared("alice", stopped.Id, false);
        Finish(Begin("alice"));

        Assert.That(new Ares.HistoryStore(directory).List("bob").Select(conversation => conversation.Id), Is.EqualTo(new[] { shared.Id }));
    }

    //A conversation can not make itself shared by what is written in it.
    [Test]
    public void TextDoesNotShareAConversation() {
        Finish(Begin("alice", text: "{\"shared\":true}"));
        Assert.That(new Ares.HistoryStore(directory).List("bob"), Is.Empty);
    }

    [Test]
    public void EachMessageKeepsWhoSentIt() {
        Ares.Conversation saved = Shared();
        Ares.HistoryTurn turn = Begin("bob", saved.Id, saved.Revision, "From Bob");
        string? pending = store.GetState("alice", saved.Id).Pending.Author;
        Ares.Conversation continued = Finish(turn);

        Assert.Multiple(() => {
            Assert.That(pending, Is.EqualTo("bob"));
            Assert.That(continued.Owner, Is.EqualTo("alice"));
            Assert.That(continued.Shared, Is.True);
            Assert.That(continued.Messages.Where(message => message.Role == "user").Select(message => message.Author), Is.EqualTo(new[] { "alice", "bob" }));
            Assert.That(store.List("alice"), Has.Length.EqualTo(1));
            Assert.That(Directory.GetFiles(directory, "*.json", SearchOption.AllDirectories), Has.Length.EqualTo(1), "one conversation, of its owner");
        });
    }

    [Test]
    public void OnlyTheOwnerManagesASharedConversation() {
        Ares.Conversation saved = Shared();
        Assert.Multiple(() => {
            Assert.That(store.Rename("bob", saved.Id, "Bob's"), Is.Null);
            Assert.That(store.SetShared("bob", saved.Id, false), Is.Null);
            Assert.That(store.Delete("bob", saved.Id), Is.False);
            Assert.That(store.GetState("bob", saved.Id).Conversation.Title, Is.EqualTo(saved.Title));

            Assert.That(store.Rename("alice", saved.Id, "Renamed"), Is.EqualTo("Renamed"));
            Assert.That(store.GetState("bob", saved.Id).Conversation.Title, Is.EqualTo("Renamed"));
            Assert.That(store.Delete("alice", saved.Id), Is.True);
            Assert.That(store.List("bob"), Is.Empty);
            Assert.That(store.IsShared(saved.Id), Is.False);
        });
    }

    [Test]
    public void AnyoneManagesASharedConversationOnceItsOwnerIsGone() {
        Ares.Conversation deleted = Shared(), stopped = Shared();
        Ares.Conversation unshared = Finish(Begin("alice"));
        accounts.Remove("alice");

        Assert.Multiple(() => {
            Assert.That(store.Delete("bob", deleted.Id), Is.True);
            Assert.That(store.SetShared("bob", stopped.Id, false), Is.EqualTo(stopped.Title));
            Assert.That(store.Delete("bob", unshared.Id), Is.False, "one that was not shared stays closed");
            Assert.That(store.List("bob"), Is.Empty);
        });
    }

    [Test, NonParallelizable]
    public void AnAccountThatDidNotLoadIsNotADeletedOne() {
        string username = $"unloaded-{Guid.NewGuid()}", path = Path.Join(Data.DIR_RBAC, username);
        Assert.That(Ares.HasAccount(username), Is.False);

        Directory.CreateDirectory(Data.DIR_RBAC);
        File.WriteAllText(path, "not an account");
        try {
            Assert.That(Ares.HasAccount(username), Is.True);
        }
        finally {
            File.Delete(path);
        }
    }

    [Test, Platform("Win")]
    public void AFileThatCanNotBeReadHidesOnlyItself() {
        if (!OperatingSystem.IsWindows()) return;

        Ares.Conversation unreadable = Shared(), readable = Shared("carol");
        FileInfo file = new FileInfo(Directory.GetFiles(directory, unreadable.Id + ".json", SearchOption.AllDirectories).Single());
        FileSystemAccessRule deny = new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.ReadData, AccessControlType.Deny);

        FileSecurity security = file.GetAccessControl();
        security.AddAccessRule(deny);
        file.SetAccessControl(security);

        try {
            Assert.Throws<UnauthorizedAccessException>(() => File.ReadAllBytes(file.FullName));
            Assert.Multiple(() => {
                Assert.That(store.List("bob").Select(conversation => conversation.Id), Is.EqualTo(new[] { readable.Id }), "already indexed");
                Assert.That(new Ares.HistoryStore(directory).List("bob").Select(conversation => conversation.Id), Is.EqualTo(new[] { readable.Id }), "after a restart");
            });
        }
        finally {
            security.RemoveAccessRule(deny);
            file.SetAccessControl(security);
        }
    }

    //Once it is not shared, the owner sets its mode again, but not that of a response to someone else, which is still ending.
    [Test]
    public void TheOwnersModeDoesNotReachAResponseToSomeoneElse() {
        Ares.Conversation saved = Shared();
        Ares.HistoryTurn turn = Begin("bob", saved.Id, saved.Revision);
        Task<bool> call = store.RequestApproval(turn, new Ares.ToolApproval("call", "ping", "{}"));
        store.SetShared("alice", saved.Id, false);
        bool set = store.SetMode("alice", saved.Id, true);

        Assert.Multiple(() => {
            Assert.That(set, Is.True);
            Assert.That(turn.Autonomous, Is.False);
            Assert.That(call.IsCompleted, Is.False);
        });
        store.Release(turn);
    }

    //A call runs with the permissions of who sent the message: no one else answers it, not even the conversation's owner.
    [Test]
    public async Task OnlyWhoSentTheMessageAnswersItsCalls() {
        Ares.Conversation saved = Shared();
        Ares.HistoryTurn turn = Begin("bob", saved.Id, saved.Revision);
        Task<bool> call = store.RequestApproval(turn, new Ares.ToolApproval("call", "ping", "{}"));

        Assert.Multiple(() => {
            Assert.That(store.IsWaiting("bob", saved.Id), Is.True);
            Assert.That(store.IsWaiting("alice", saved.Id), Is.False);
            Assert.That(store.Approve("alice", saved.Id, turn.RequestId, "call", true), Is.False);
            Assert.That(store.Approve("alice", saved.Id, turn.RequestId, "call", true, rest: true), Is.False);
            Assert.That(store.Approve("carol", saved.Id, turn.RequestId, "call", false), Is.False);
            Assert.That(call.IsCompleted, Is.False);
            Assert.That(store.Approve("bob", saved.Id, turn.RequestId, "call", true), Is.True);
        });
        Assert.That(await call.WaitAsync(TimeSpan.FromSeconds(5)), Is.True);
        store.Release(turn);
    }

    [Test]
    public void ASharedConversationIsNeverAutonomous() {
        Ares.Conversation saved = Finish(Begin("alice", autonomous: true));
        Ares.HistoryTurn running = Begin("alice", saved.Id, saved.Revision, autonomous: true);
        store.SetShared("alice", saved.Id, true);
        bool stillAutonomous = running.Autonomous;
        bool set = store.SetMode("alice", saved.Id, true);
        Ares.Conversation continued = Finish(running);

        Ares.HistoryTurn next = Begin("bob", saved.Id, continued.Revision, autonomous: true);
        bool nextAutonomous = next.Autonomous;
        store.Release(next);

        Assert.Multiple(() => {
            Assert.That(saved.Autonomous, Is.True);
            Assert.That(stillAutonomous, Is.False);
            Assert.That(set, Is.False);
            Assert.That(continued.Autonomous, Is.Null);
            Assert.That(continued.Shared, Is.True, "shared while it answered");
            Assert.That(nextAutonomous, Is.False);
        });
    }

    [Test]
    public void OneMessageIsAnsweredAtATime() {
        Ares.Conversation saved = Shared();
        Ares.HistoryTurn turn = Begin("bob", saved.Id, saved.Revision);
        InvalidOperationException during = Assert.Throws<InvalidOperationException>(() => Begin("alice", saved.Id, saved.Revision))!;
        Finish(turn);
        InvalidOperationException after = Assert.Throws<InvalidOperationException>(() => Begin("alice", saved.Id, saved.Revision))!;

        Assert.Multiple(() => {
            Assert.That(during.Message, Is.EqualTo("Another message came first. Send yours once its response ends."));
            Assert.That(after.Message, Is.EqualTo("Another message came first. Read it, then send yours."));
        });
    }

    [Test]
    public void AnyoneStopsAResponseAndUnsharingStopsTheOthers() {
        Ares.Conversation saved = Shared();
        Ares.HistoryTurn owners = Begin("alice", saved.Id, saved.Revision);
        bool stopped = store.Stop("bob", saved.Id, owners.RequestId);
        saved = Finish(owners, "interrupted");

        Ares.HistoryTurn others = Begin("bob", saved.Id, saved.Revision);
        store.SetShared("alice", saved.Id, false);
        bool stoppedAsUnshared = others.Generation.IsCancellationRequested;
        bool stopsAfter = store.Stop("bob", saved.Id, others.RequestId);
        saved = Finish(others, "interrupted");

        store.SetShared("alice", saved.Id, true);
        Ares.HistoryTurn own = Begin("alice", saved.Id, saved.Revision);
        store.SetShared("alice", saved.Id, false);
        bool ownStopped = own.Generation.IsCancellationRequested;
        store.Release(own);

        Assert.Multiple(() => {
            Assert.That(stopped, Is.True);
            Assert.That(stoppedAsUnshared, Is.True);
            Assert.That(stopsAfter, Is.False);
            Assert.That(saved.Shared, Is.Null, "it ended after it was unshared");
            Assert.That(ownStopped, Is.False);
        });
    }

    [Test]
    public void ABranchIsAPrivateCopyThatKeepsTheAuthors() {
        Ares.Conversation saved = Shared();
        Ares.Conversation continued = Finish(Begin("bob", saved.Id, saved.Revision));

        //as saved before messages said who sent them
        string path = Directory.GetFiles(directory, saved.Id + ".json", SearchOption.AllDirectories).Single();
        File.WriteAllText(path, File.ReadAllText(path).Replace(",\"author\":\"alice\"", String.Empty));

        Ares.Conversation branch = store.Branch("bob", saved.Id, continued.Messages[^1].RequestId);

        Assert.Multiple(() => {
            Assert.That(branch.Owner, Is.EqualTo("bob"));
            Assert.That(branch.Shared, Is.Null);
            Assert.That(branch.Messages.Where(message => message.Role == "user").Select(message => message.Author), Is.EqualTo(new[] { "alice", "bob" }));
            Assert.That(store.GetState("alice", branch.Id), Is.Null);
            Assert.That(store.Branch("bob", Finish(Begin("alice")).Id, continued.Messages[^1].RequestId), Is.Null, "of one that is not shared");
        });
    }

    //Windows choose their conversations' ids. One's own is never hidden by a shared one, nor takes its place.
    [Test]
    public void ConversationsWithTheSameIdStayApart() {
        string id = Guid.NewGuid().ToString();
        Finish(Begin("bob", id, text: "Bob's own"));
        Shared("alice", id);

        Assert.Multiple(() => {
            Assert.That(store.GetState("bob", id).Conversation.Owner, Is.EqualTo("bob"));
            Assert.That(store.List("bob").Single().Owner, Is.EqualTo("bob"));
            Assert.That(store.GetState("carol", id).Conversation.Owner, Is.EqualTo("alice"));
            Assert.Throws<InvalidOperationException>(() => store.SetShared("bob", id, true));
            Assert.That(store.SetShared("bob", id, false), Is.Not.Null, "his own, not shared as it was");
            Assert.That(store.GetState("carol", id)?.Conversation.Owner, Is.EqualTo("alice"), "which leaves the shared one");
            Assert.That(store.Delete("bob", id), Is.True);
            Assert.That(store.GetState("bob", id)?.Conversation.Owner, Is.EqualTo("alice"));
        });
    }

    //Through the routes, with two users: Alice's permissions cover the network tools, Bob's do not.
    [Test, NonParallelizable]
    public async Task TwoUsersContinueASharedConversation() {
        int providerPort = FreePort(), appPort = FreePort();
        List<JsonElement> payloads = [];

        using HttpListener provider = new HttpListener();
        provider.Prefixes.Add($"http://127.0.0.1:{providerPort}/");
        provider.Start();

        //Ollama: a message about a MAC address loads the network tools, then calls mac_lookup, and any other is answered
        _ = Task.Run(async () => {
            while (provider.IsListening) {
                HttpListenerContext context;
                try { context = await provider.GetContextAsync(); } catch { return; }

                using StreamReader input = new StreamReader(context.Request.InputStream);
                JsonElement payload = JsonDocument.Parse(await input.ReadToEndAsync()).RootElement;
                lock (payloads) payloads.Add(payload);

                JsonElement[] messages = payload.GetProperty("messages").EnumerateArray().ToArray();
                bool looksUp = messages.Last(message => message.GetProperty("role").GetString() == "user").GetProperty("content").GetString()!.Contains("MAC");
                string[] offered = OfferedTools(payload);
                bool answered = messages.Any(message => message.GetProperty("role").GetString() == "tool" && message.GetRawText().Contains("mac_lookup"));

                string? tool = !looksUp || answered ? null : offered.Contains("mac_lookup") ? "mac_lookup" : offered.Contains("load_network") ? "load_network" : null;
                object message = tool is null
                    ? new { role = "assistant", content = "Answer" }
                    : new { role = "assistant", content = "", tool_calls = new[] { new { function = new { name = tool, arguments = tool == "mac_lookup" ? (object)new { query = "00:1A:2B:3C:4D:5E" } : new { } } } } };

                context.Response.ContentType = "application/x-ndjson";
                await context.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { message, done = true }) + "\n"));
                context.Response.Close();
            }
        });

        string id = Guid.NewGuid().ToString();
        byte[] agent = JsonSerializer.SerializeToUtf8Bytes(new { id, type = "ollama", name = $"Sharing test {id}", enabled = true, secret = "", endpoint = $"http://127.0.0.1:{providerPort}" });
        Directory.CreateDirectory(Data.DIR_ARES_AGENTS);
        string agentPath = Path.Combine(Data.DIR_ARES_AGENTS, $"{id}.json");
        File.WriteAllBytes(agentPath, agent);
        string agentRevision = Convert.ToHexString(SHA256.HashData(agent));

        string alice = $"alice-{id}", bob = $"bob-{id}", dave = $"dave-{id}";
        SignIn(alice, "Alice A.", "#C04020", ["ares:write", "network utilities:write"]);
        SignIn(bob, "Bobby", "#2040C0", ["ares:write"]);
        SignIn(dave, "Dave", "#20C040", ["network utilities:write"]);

        Listener listener = new Listener("127.0.0.1", (ushort)appPort, Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../Protest/Front")));
        _ = listener.StartAsync();
        using HttpClient client = new HttpClient();

        HttpRequestMessage Request(string user, HttpMethod method, string path) {
            HttpRequestMessage request = new HttpRequestMessage(method, $"http://127.0.0.1:{appPort}/ares/{path}");
            request.Headers.Add("Cookie", $"{Auth.SESSION_COOKIE}={user}");
            request.Headers.Add("Origin", $"http://127.0.0.1:{appPort}");
            return request;
        }

        async Task<(HttpStatusCode Status, string Body)> Send(string user, HttpMethod method, string path) {
            using HttpRequestMessage request = Request(user, method, path);
            using HttpResponseMessage response = await client.SendAsync(request).WaitAsync(TimeSpan.FromSeconds(15));
            return (response.StatusCode, await response.Content.ReadAsStringAsync());
        }

        async Task<JsonElement> Json(string user, HttpMethod method, string path) => JsonDocument.Parse((await Send(user, method, path)).Body).RootElement;

        string conversationId = Guid.NewGuid().ToString();
        async Task<JsonElement[]> Chat(string user, string text, int revision, Func<string, JsonElement, Task>? onApproval = null) {
            string requestId = Guid.NewGuid().ToString();
            using HttpRequestMessage chat = Request(user, HttpMethod.Post, $"chat?id={id}");
            chat.Content = new StringContent(JsonSerializer.Serialize(new { model = "selected", revision = agentRevision, conversationId, conversationRevision = revision, requestId, text }));
            using HttpResponseMessage response = await client.SendAsync(chat, HttpCompletionOption.ResponseHeadersRead).WaitAsync(TimeSpan.FromSeconds(15));
            using StreamReader stream = new StreamReader(await response.Content.ReadAsStreamAsync());

            List<JsonElement> events = [];
            while (await stream.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15)) is string line) {
                events.Add(JsonDocument.Parse(line).RootElement);
                if (onApproval is not null && events[^1].TryGetProperty("type", out JsonElement type) && type.GetString() == "approval") await onApproval(requestId, events[^1]);
            }
            return events.ToArray();
        }

        //the messages of the last request to the model that has the text, as a title's request does not have the conversation's
        string[] Written(string text) {
            lock (payloads) {
                return payloads.Select(payload => payload.GetProperty("messages").EnumerateArray().Where(message => message.GetProperty("role").GetString() == "user").Select(message => message.GetProperty("content").GetString()!).ToArray())
                    .Last(contents => contents.Length > 0 && contents[^1].EndsWith(text));
            }
        }

        try {
            JsonElement[] first = await Chat(alice, "First", 0);
            string[] alone = Written("First");
            string privately = (await Send(bob, HttpMethod.Get, $"history/get?id={conversationId}")).Body;
            string byBob = (await Send(bob, HttpMethod.Post, $"history/share?id={conversationId}&shared=true")).Body;
            HttpStatusCode withoutAccess = (await Send(dave, HttpMethod.Post, $"history/share?id={conversationId}&shared=true")).Status;
            HttpStatusCode asGet = (await Send(alice, HttpMethod.Get, $"history/share?id={conversationId}&shared=true")).Status;
            bool sharedEarly = Ares.history.IsShared(conversationId);
            string shared = (await Send(alice, HttpMethod.Post, $"history/share?id={conversationId}&shared=true")).Body;

            JsonElement bobs = (await Json(bob, HttpMethod.Get, "history/list")).EnumerateArray().Single(entry => entry.GetProperty("id").GetString() == conversationId);
            JsonElement alices = (await Json(alice, HttpMethod.Get, "history/list")).EnumerateArray().Single(entry => entry.GetProperty("id").GetString() == conversationId);

            JsonElement[] second = await Chat(bob, "Second", 1);
            string[] together = Written("Second");
            JsonElement bobPayload;
            lock (payloads) bobPayload = payloads.Last(payload => payload.GetRawText().Contains("Second"));

            string? bobAnswers = null, aliceAnswers = null;
            JsonElement[] third = await Chat(alice, "Look up a MAC", 2, async (requestId, approval) => {
                string answer = $"history/approve?id={conversationId}&requestId={requestId}&call={approval.GetProperty("id").GetString()}&allow=true";
                bobAnswers = (await Send(bob, HttpMethod.Post, answer)).Body;
                aliceAnswers = (await Send(alice, HttpMethod.Post, answer)).Body;
            });

            JsonElement[] fourth = await Chat(bob, "Look up another MAC", 3);
            JsonElement saved = await Json(bob, HttpMethod.Get, $"history/get?id={conversationId}");
            JsonElement[] messages = saved.GetProperty("messages").EnumerateArray().ToArray();

            string renamed = (await Send(bob, HttpMethod.Post, $"history/rename?id={conversationId}")).Body;
            string deleted = (await Send(bob, HttpMethod.Post, $"history/delete?id={conversationId}")).Body;
            string stopped = (await Send(alice, HttpMethod.Post, $"history/share?id={conversationId}&shared=false")).Body;
            string after = (await Send(bob, HttpMethod.Get, $"history/get?id={conversationId}")).Body;

            Assert.Multiple(() => {
                Assert.That(first[^1].GetProperty("type").GetString(), Is.EqualTo("done"));
                Assert.That(alone, Is.EqualTo(new[] { "First" }), "no names in a conversation of one");
                Assert.That(privately, Does.Contain("not found"));
                Assert.That(byBob, Does.Contain("not found"));
                Assert.That(withoutAccess, Is.Not.EqualTo(HttpStatusCode.OK));
                Assert.That(asGet, Is.Not.EqualTo(HttpStatusCode.OK));
                Assert.That(sharedEarly, Is.False);
                Assert.That(shared, Is.EqualTo("{\"shared\":true}"));

                Assert.That(bobs.GetProperty("shared").GetBoolean(), Is.True);
                Assert.That(bobs.GetProperty("manage").GetBoolean(), Is.False);
                Assert.That(alices.GetProperty("manage").GetBoolean(), Is.True);

                Assert.That(second[^1].GetProperty("type").GetString(), Is.EqualTo("done"));
                Assert.That(together, Is.EqualTo(new[] { "[Message from Alice A.]\n\nFirst", "[Message from Bobby]\n\nSecond" }));
                Assert.That(OfferedTools(bobPayload), Has.None.Contains("network"), "Bob's message gets Bob's tools");

                Assert.That(bobAnswers, Does.Contain("\"answered\":false"));
                Assert.That(aliceAnswers, Does.Contain("\"answered\":true"));
                Assert.That(third.Count(value => value.GetProperty("type").GetString() == "approval"), Is.EqualTo(1));
                Assert.That(third[^1].GetProperty("type").GetString(), Is.EqualTo("done"));
                Assert.That(fourth.Any(value => value.GetProperty("type").GetString() == "approval"), Is.False);
                Assert.That(fourth[^1].GetProperty("type").GetString(), Is.EqualTo("done"));

                Assert.That(messages.Where(message => message.GetProperty("role").GetString() == "user").Select(message => message.GetProperty("author").GetString()), Is.EqualTo(new[] { alice, bob, alice, bob }));
                Assert.That(saved.GetProperty("shared").GetBoolean(), Is.True);
                Assert.That(saved.GetProperty("authors").GetProperty(bob).GetProperty("alias").GetString(), Is.EqualTo("Bobby"));
                Assert.That(saved.GetProperty("authors").GetProperty(alice).GetProperty("color").GetString(), Is.EqualTo("#C04020"));

                Assert.That(renamed, Does.Not.Contain("\"title\""));
                Assert.That(deleted, Does.Contain("not found"));
                Assert.That(stopped, Is.EqualTo("{\"shared\":false}"));
                Assert.That(after, Does.Contain("not found"));
            });
        }
        finally {
            listener.Stop();
            provider.Stop();
            foreach (string user in new[] { alice, bob, dave }) {
                Auth.sessions.TryRemove(user, out _);
                Auth.rbac.TryRemove(user, out _);
            }
            File.Delete(agentPath);
            Ares.history.Delete(alice, conversationId);
        }
    }

    //The session's id is the username, which is unique to the test.
    private static void SignIn(string username, string alias, string color, string[] permissions) {
        Auth.AccessControl access = new Auth.AccessControl { username = username, alias = alias, color = color, authorization = permissions, accessPath = Auth.PopulateAccessPath(permissions) };
        Auth.rbac[username] = access;
        Auth.sessions[username] = new Auth.Session { access = access, ip = IPAddress.Loopback, sessionId = username, loginDate = DateTime.UtcNow.Ticks, ttl = TimeSpan.FromHours(1).Ticks };
    }

    private static string[] OfferedTools(JsonElement payload) =>
        payload.TryGetProperty("tools", out JsonElement tools) ? tools.EnumerateArray().Select(tool => tool.GetProperty("function").GetProperty("name").GetString()!).ToArray() : [];

    private static int FreePort() {
        using TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
