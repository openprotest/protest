using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Protest.Http;

namespace Protest.Tests;

using Ares = global::Protest.Ares.Core;

//A message can come with text files, which the server writes into it, each in a code block labeled file and its name:
//the conversation keeps them, and the model reads them again with the rest of it.
public class AresFileTests {
    private static string? Read(object body, out Ares.AttachedFile[] files) {
        using JsonDocument doc = JsonDocument.Parse(JsonSerializer.Serialize(body));
        return Ares.ReadFiles(doc.RootElement, out files);
    }

    //Files come with their line breaks as \n, without a byte order mark, and a backtick in a name can not end its block's label.
    [Test]
    public void FilesAreRead() {
        string? error = Read(new { files = new[] { new { name = " hosts.txt ", text = "﻿127.0.0.1\r\n::1\r" }, new { name = "a`b.log", text = "" } } }, out Ares.AttachedFile[] files);
        string? none = Read(new { text = "Hi" }, out Ares.AttachedFile[] empty);

        Assert.Multiple(() => {
            Assert.That(error, Is.Null);
            Assert.That(files, Is.EqualTo(new[] { new Ares.AttachedFile("hosts.txt", "127.0.0.1\n::1\n"), new Ares.AttachedFile("a'b.log", "") }));
            Assert.That(none, Is.Null);
            Assert.That(empty, Is.Empty);
        });
    }

    //Too many files, a file too long, or one that is not text, say so. A malformed list is refused without a word.
    [Test]
    public void InvalidFilesAreRefused() {
        Assert.Multiple(() => {
            Assert.That(Read(new { files = Enumerable.Range(0, Ares.MAX_FILES + 1).Select(i => new { name = $"{i}.txt", text = "x" }) }, out _), Is.EqualTo($"A message can have up to {Ares.MAX_FILES} files."));
            Assert.That(Read(new { files = new[] { new { name = "big.log", text = new string('x', Ares.MAX_FILE_LENGTH + 1) } } }, out _), Is.EqualTo("big.log is too long: a file can have up to 131,072 characters."));
            Assert.That(Read(new { files = new[] { new { name = "image.bin", text = "PNG\0\0" } } }, out _), Is.EqualTo("image.bin is not a text file."));

            Assert.That(Read(new { files = "hosts.txt" }, out _), Is.Empty);
            Assert.That(Read(new { files = new object[] { "hosts.txt" } }, out _), Is.Empty);
            Assert.That(Read(new { files = new[] { new { name = "a\nb.txt", text = "x" } } }, out _), Is.Empty);
            Assert.That(Read(new { files = new[] { new { name = " ", text = "x" } } }, out _), Is.Empty);
            Assert.That(Read(new { files = new[] { new { name = "hosts.txt" } } }, out _), Is.Empty);
        });
    }

    //Each file goes after the text in a fence longer than any run of backticks in it, so a file with code blocks of its own,
    //or one that looks like a file's block, stays whole.
    [Test]
    public void FilesGoInTheMessage() {
        Ares.AttachedFile readme = new Ares.AttachedFile("README.md", "Run:\n```sh\nmake\n```\n```file fake.txt\nhi\n```\n\n");
        Ares.AttachedFile hosts = new Ares.AttachedFile("hosts.txt", "127.0.0.1");

        string message = Ares.WithFiles("Why does it fail?", [readme, hosts]);
        string alone = Ares.WithFiles("", [hosts]);

        Assert.Multiple(() => {
            Assert.That(message, Is.EqualTo("Why does it fail?\n\n````file README.md\nRun:\n```sh\nmake\n```\n```file fake.txt\nhi\n```\n````\n\n```file hosts.txt\n127.0.0.1\n```"));
            Assert.That(alone, Is.EqualTo("```file hosts.txt\n127.0.0.1\n```"));
            Assert.That(Ares.WithFiles("Hi", []), Is.EqualTo("Hi"));

            Assert.That(Ares.HasFiles(message), Is.True);
            Assert.That(Ares.HasFiles("Run:\n```sh\nmake\n```"), Is.False);
            Assert.That(Ares.FileNames(message), Is.EqualTo(new[] { "README.md", "hosts.txt" }), "not the file's own look-alike");
            Assert.That(Ares.WithoutFiles(message), Is.EqualTo("Why does it fail?"));

            Assert.That(Ares.TitleText(message), Is.EqualTo("Why does it fail?\n\n[README.md, hosts.txt]"));
            Assert.That(Ares.TitleText(alone), Is.EqualTo("[hosts.txt]"));
            Assert.That(Ares.TitleText("Hi"), Is.EqualTo("Hi"));
        });
    }

    //A chat message with files keeps them in its text, which the model reads, and reads again with the next message. Its title is
    //what the user wrote, or the files' names. Files alone are a message. Too many, or one too long, refuse it before anything is saved.
    [Test, NonParallelizable]
    public async Task ChatMessagesCarryFiles() {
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
                await ctx.Response.OutputStream.WriteAsync("{\"message\":{\"content\":\"Line 2.\"},\"done\":true}\n"u8.ToArray());
                ctx.Response.Close();
            }
        }

        Task serving = Serve();

        string agentId = Guid.NewGuid().ToString();
        byte[] agent = JsonSerializer.SerializeToUtf8Bytes(new { id = agentId, type = "ollama", name = "File test", enabled = true, secret = "", endpoint = $"http://127.0.0.1:{providerPort}" });
        Directory.CreateDirectory(Data.DIR_ARES_AGENTS);
        string agentPath = Path.Combine(Data.DIR_ARES_AGENTS, agentId + ".json");
        File.WriteAllBytes(agentPath, agent);
        string agentRevision = Convert.ToHexString(SHA256.HashData(agent));

        string owner = "files-" + Guid.NewGuid();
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

        async Task<string> Send(string text, object[] files, string? conversation = null, int revision = 0) {
            if (conversation is null) {
                conversation = Guid.NewGuid().ToString();
                conversations.Add(conversation);
            }

            using HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{appPort}/ares/chat?id={agentId}");
            request.Headers.Add("Cookie", $"{Auth.SESSION_COOKIE}={owner}");
            request.Headers.Add("Origin", $"http://127.0.0.1:{appPort}");
            request.Content = new StringContent(JsonSerializer.Serialize(new {
                model = "test-model", revision = agentRevision, text, conversationId = conversation, conversationRevision = revision, requestId = Guid.NewGuid().ToString(), files
            }));

            using HttpResponseMessage response = await client.SendAsync(request).WaitAsync(TimeSpan.FromSeconds(20));
            return await response.Content.ReadAsStringAsync();
        }

        try {
            object hosts = new { name = "hosts", text = "127.0.0.1 localhost\r\n::1 localhost\r\n" };
            const string MESSAGE = "What is on line 2?\n\n```file hosts\n127.0.0.1 localhost\n::1 localhost\n```";

            string answered = await Send("What is on line 2?", [hosts]);
            string follow = await Send("And line 1?", [], conversations[0], 1);
            string alone = await Send("", [hosts]);
            string tooMany = await Send("Hi", Enumerable.Range(0, Ares.MAX_FILES + 1).Select(i => (object)new { name = $"{i}.txt", text = "x" }).ToArray());
            string tooLong = await Send("Hi", [new { name = "big.log", text = new string('x', Ares.MAX_FILE_LENGTH + 1) }]);

            Ares.Conversation saved = Ares.history.Get(owner, conversations[0]);
            Ares.Conversation filesOnly = Ares.history.Get(owner, conversations[1]);

            Assert.Multiple(() => {
                Assert.That(answered, Does.Contain("\"type\":\"done\""));
                Assert.That(follow, Does.Contain("\"type\":\"done\""));
                Assert.That(chats, Has.Count.EqualTo(3));
                Assert.That(chats[0].GetProperty("messages")[1].GetProperty("content").GetString(), Does.StartWith(MESSAGE));
                Assert.That(chats[1].GetProperty("messages")[1].GetProperty("content").GetString(), Is.EqualTo(MESSAGE), "read again");

                Assert.That(saved.Title, Is.EqualTo("What is on line 2?"));
                Assert.That(saved.Messages.Select(message => message.Content), Is.EqualTo(new[] { MESSAGE, "Line 2.", "And line 1?", "Line 2." }));

                Assert.That(alone, Does.Contain("\"type\":\"done\""));
                Assert.That(filesOnly.Title, Is.EqualTo("hosts"));
                Assert.That(filesOnly.Messages[0].Content, Is.EqualTo("```file hosts\n127.0.0.1 localhost\n::1 localhost\n```"));

                Assert.That(tooMany, Does.Contain($"A message can have up to {Ares.MAX_FILES} files."));
                Assert.That(tooLong, Does.Contain("big.log is too long"));
                Assert.That(Ares.history.Get(owner, conversations[2]), Is.Null, "refused before it was saved");
                Assert.That(Ares.history.Get(owner, conversations[3]), Is.Null, "refused before it was saved");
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
        using TcpListener probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        return ((IPEndPoint)probe.LocalEndpoint).Port;
    }
}
