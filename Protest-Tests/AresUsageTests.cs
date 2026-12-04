using System.Net;
using System.Text;
using System.Text.Json;
using Protest.Ares;

namespace Protest.Tests;

using Ares = global::Protest.Ares.Core;

public class AresUsageTests {
    private static TokenUsage Read(string type, params string[] events) {
        UsageReader reader = new UsageReader(type);
        foreach (string json in events) {
            using JsonDocument doc = JsonDocument.Parse(json);
            reader.Read(doc.RootElement);
        }
        return reader.Build()!;
    }

    //Each provider's own usage, made the same: cached and cache writes are parts of the input, reasoning a part of the output.
    [Test]
    public void ProvidersUsageIsUnified() {
        Assert.Multiple(() => {
            Assert.That(Read("openai", """{"output":[],"usage":{"input_tokens":1200,"input_tokens_details":{"cached_tokens":1000},"output_tokens":300,"output_tokens_details":{"reasoning_tokens":200},"total_tokens":1500}}"""),
                Is.EqualTo(new TokenUsage(1200, 300, CachedInput: 1000, Reasoning: 200)));

            Assert.That(Read("anthropic", """{"content":[],"usage":{"input_tokens":50,"cache_creation_input_tokens":2000,"cache_read_input_tokens":3000,"output_tokens":400}}"""),
                Is.EqualTo(new TokenUsage(5050, 400, CachedInput: 3000, CacheWrite: 2000)), "Anthropic's input_tokens leaves the cache out");

            Assert.That(Read("google", """{"choices":[],"usage":{"prompt_tokens":800,"completion_tokens":120,"total_tokens":920,"prompt_tokens_details":{"cached_tokens":600},"completion_tokens_details":{"reasoning_tokens":70}}}"""),
                Is.EqualTo(new TokenUsage(800, 120, CachedInput: 600, Reasoning: 70)), "reasoning counted in completion_tokens");

            Assert.That(Read("xai", """{"choices":[],"usage":{"prompt_tokens":800,"completion_tokens":50,"total_tokens":920,"completion_tokens_details":{"reasoning_tokens":70}}}"""),
                Is.EqualTo(new TokenUsage(800, 120, Reasoning: 70)), "reasoning left out of completion_tokens, added to total_tokens");

            Assert.That(Read("ollama", """{"message":{"content":"Hi"},"done":true,"prompt_eval_count":42,"eval_count":7,"total_duration":123456}"""),
                Is.EqualTo(new TokenUsage(42, 7)));
        });
    }

    //Streams repeat the usage or carry running totals: the latest count stands, nothing is added twice.
    [Test]
    public void StreamedUsageIsNotCountedTwice() {
        Assert.Multiple(() => {
            Assert.That(Read("anthropic",
                """{"type":"message_start","message":{"usage":{"input_tokens":25,"cache_read_input_tokens":100,"output_tokens":1}}}""",
                """{"type":"content_block_delta","delta":{"type":"text_delta","text":"Hi"}}""",
                """{"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":15}}""",
                """{"type":"message_delta","delta":{},"usage":{"output_tokens":42}}"""),
                Is.EqualTo(new TokenUsage(125, 42, CachedInput: 100)), "message_delta's output_tokens is a running total, the input stays from message_start");

            Assert.That(Read("google",
                """{"choices":[{"delta":{"content":"a"}}],"usage":{"prompt_tokens":10,"completion_tokens":1,"total_tokens":11}}""",
                """{"choices":[{"delta":{"content":"b"}}],"usage":{"prompt_tokens":10,"completion_tokens":2,"total_tokens":12}}""",
                """{"choices":[],"usage":{"prompt_tokens":10,"completion_tokens":3,"total_tokens":13}}"""),
                Is.EqualTo(new TokenUsage(10, 3)), "usage in every chunk");

            Assert.That(Read("openai",
                """{"type":"response.created","response":{"status":"in_progress","usage":null}}""",
                """{"type":"response.output_text.delta","delta":"Hi"}""",
                """{"type":"response.completed","response":{"status":"completed","usage":{"input_tokens":30,"output_tokens":5}}}"""),
                Is.EqualTo(new TokenUsage(30, 5)));

            Assert.That(Read("ollama",
                """{"message":{"content":"a"},"done":false}""",
                """{"message":{"content":"b"},"done":true,"prompt_eval_count":12,"eval_count":2}"""),
                Is.EqualTo(new TokenUsage(12, 2)));
        });
    }

    //No usage is not zero usage: there is nothing to build, and the call is estimated instead.
    [Test]
    public void MissingUsageIsEstimated() {
        UsageReader reader = new UsageReader("xai");
        using (JsonDocument doc = JsonDocument.Parse("""{"choices":[{"delta":{"content":"Hi"}}],"usage":null}""")) reader.Read(doc.RootElement);

        string request = "{\"messages\":[{\"role\":\"user\",\"content\":\"" + String.Concat(Enumerable.Repeat("hello world ", 40)) + "\"}],\"images\":[\"" + new string('Q', 50_000) + "\"]}";
        TokenUsage estimate = Ares.EstimateUsage(request, new string('b', 40), new string('c', 20), [("ping", "{\"target\":\"1.1.1.1\"}")]);

        Assert.Multiple(() => {
            Assert.That(reader.Reported, Is.False);
            Assert.That(reader.Build(), Is.Null);
            Assert.That(estimate.Estimated, Is.True);
            Assert.That(estimate.Input, Is.InRange(120, 150), "the image's base64 is left out");
            Assert.That(estimate.Reasoning, Is.EqualTo(5));
            Assert.That(estimate.Output, Is.EqualTo(16 + 5), "text, the tool call and the reasoning");
        });
    }

    //A provider that reports parts larger than their totals is kept within them.
    [Test]
    public void IncompleteUsageStaysConsistent() {
        Assert.Multiple(() => {
            Assert.That(Read("openai", """{"usage":{"input_tokens":100,"input_tokens_details":{"cached_tokens":500},"output_tokens_details":{"reasoning_tokens":9}}}"""),
                Is.EqualTo(new TokenUsage(100, 0, CachedInput: 100)), "no output_tokens: no reasoning beyond it");
            Assert.That(Read("anthropic", """{"type":"message_start","message":{"usage":{"input_tokens":10}}}"""),
                Is.EqualTo(new TokenUsage(10, 0)), "a stream cut off after it started");
        });
    }

    [Test]
    public void UsageAddsUp() {
        TokenUsage sum = new TokenUsage(100, 10, 50, 0, 5) + new TokenUsage(200, 20, 0, 30, 0, Estimated: true) + null;
        Assert.Multiple(() => {
            Assert.That(sum, Is.EqualTo(new TokenUsage(300, 30, 50, 30, 5, true, 2)));
            Assert.That(sum.Total, Is.EqualTo(330), "cached and reasoning are parts, not added again");
            Assert.That(JsonSerializer.Serialize(sum, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }), Does.Contain("\"total\":330"));
        });
    }

    //Streamed with each provider, the usage comes from its events, once per call, and Chat Completions asks for it.
    [TestCase("openai")]
    [TestCase("xai")]
    [TestCase("google")]
    [TestCase("anthropic")]
    [TestCase("ollama")]
    public async Task StreamsReportTheirUsage(string provider) {
        string body = provider switch {
            "xai" or "google" => "data: {\"choices\":[{\"delta\":{\"content\":\"Hi\"}}],\"usage\":null}\n\n" +
                "data: {\"choices\":[],\"usage\":{\"prompt_tokens\":20,\"completion_tokens\":4,\"total_tokens\":24}}\n\ndata: [DONE]\n\n",
            "openai" => "data: {\"type\":\"response.output_text.delta\",\"delta\":\"Hi\"}\n\n" +
                "data: {\"type\":\"response.completed\",\"response\":{\"status\":\"completed\",\"usage\":{\"input_tokens\":20,\"output_tokens\":4}}}\n\n",
            "anthropic" => "data: {\"type\":\"message_start\",\"message\":{\"usage\":{\"input_tokens\":20,\"output_tokens\":1}}}\n\n" +
                "data: {\"type\":\"content_block_start\",\"index\":0,\"content_block\":{\"type\":\"text\",\"text\":\"Hi\"}}\n\n" +
                "data: {\"type\":\"message_delta\",\"usage\":{\"output_tokens\":4}}\n\ndata: {\"type\":\"message_stop\"}\n\n",
            _ => "{\"message\":{\"content\":\"Hi\"},\"done\":false}\n{\"message\":{\"content\":\"\"},\"done\":true,\"prompt_eval_count\":20,\"eval_count\":4}\n"
        };

        JsonElement? streamOptions = null;
        using HttpClient client = new HttpClient(new Handler(request => {
            using JsonDocument payload = JsonDocument.Parse(request);
            if (payload.RootElement.TryGetProperty("stream_options", out JsonElement options)) streamOptions = options.Clone();
            return body;
        }));

        List<TokenUsage> usages = [];
        await Ares.FetchReplyAsync(provider, "test-key", "test-model", [new("user", "Hello")], client,
            onText: _ => Task.CompletedTask, onUsage: usage => { usages.Add(usage); return Task.CompletedTask; });

        Assert.Multiple(() => {
            Assert.That(usages, Is.EqualTo(new[] { new TokenUsage(20, 4) }));
            Assert.That(streamOptions?.GetProperty("include_usage").GetBoolean(), provider is "xai" or "google" ? Is.True : Is.Null);
        });
    }

    //Without streaming, from the response.
    [TestCase("openai", "{\"output\":[{\"type\":\"message\",\"content\":[{\"type\":\"output_text\",\"text\":\"Hi\"}]}],\"usage\":{\"input_tokens\":20,\"output_tokens\":4}}")]
    [TestCase("xai", "{\"choices\":[{\"message\":{\"content\":\"Hi\"}}],\"usage\":{\"prompt_tokens\":20,\"completion_tokens\":4,\"total_tokens\":24}}")]
    [TestCase("anthropic", "{\"content\":[{\"type\":\"text\",\"text\":\"Hi\"}],\"usage\":{\"input_tokens\":20,\"output_tokens\":4}}")]
    [TestCase("ollama", "{\"message\":{\"content\":\"Hi\"},\"done\":true,\"prompt_eval_count\":20,\"eval_count\":4}")]
    public async Task ResponsesReportTheirUsage(string provider, string body) {
        using HttpClient client = new HttpClient(new Handler(_ => body));
        List<TokenUsage> usages = [];
        await Ares.FetchReplyAsync(provider, "test-key", "test-model", [new("user", "Hello")], client, onUsage: usage => { usages.Add(usage); return Task.CompletedTask; });
        Assert.That(usages, Is.EqualTo(new[] { new TokenUsage(20, 4) }));
    }

    //A conversation's requests ask to be cached: Anthropic caches only when asked, OpenAI and xAI on their own, kept together by the conversation.
    //Google and Ollama cache on their own. A request without the key, such as a title's, asks nothing.
    [TestCase("openai")]
    [TestCase("xai")]
    [TestCase("google")]
    [TestCase("anthropic")]
    [TestCase("ollama")]
    public async Task ConversationsAskToBeCached(string provider) {
        string body = provider switch {
            "openai"          => "{\"output\":[{\"type\":\"message\",\"content\":[{\"type\":\"output_text\",\"text\":\"Hi\"}]}]}",
            "xai" or "google" => "{\"choices\":[{\"message\":{\"content\":\"Hi\"}}]}",
            "anthropic"       => "{\"content\":[{\"type\":\"text\",\"text\":\"Hi\"}]}",
            _                 => "{\"message\":{\"content\":\"Hi\"},\"done\":true}"
        };

        List<(JsonElement payload, string? conversation)> requests = [];
        string? conversation = null;
        using HttpClient client = new HttpClient(new Handler(request => {
            using JsonDocument payload = JsonDocument.Parse(request);
            requests.Add((payload.RootElement.Clone(), conversation));
            return body;
        }, inspect: request => conversation = request.Headers.TryGetValues("x-grok-conv-id", out IEnumerable<string>? values) ? values.Single() : null));

        const string KEY = "6f1c2a8e-3d4b-4c5a-9e7f-0a1b2c3d4e5f";
        await Ares.FetchReplyAsync(provider, "test-key", "test-model", [new("user", "Hello")], client, endpoint: "http://127.0.0.1:11434", cacheKey: KEY);
        await Ares.FetchReplyAsync(provider, "test-key", "test-model", [new("user", "Hello")], client, endpoint: "http://127.0.0.1:11434");

        static string? Property(JsonElement payload, string name) => payload.TryGetProperty(name, out JsonElement value) ? value.GetRawText() : null;

        Assert.Multiple(() => {
            Assert.That(Property(requests[0].payload, "cache_control"), provider == "anthropic" ? Is.EqualTo("{\"type\":\"ephemeral\"}") : Is.Null);
            Assert.That(Property(requests[0].payload, "prompt_cache_key"), provider == "openai" ? Is.EqualTo($"\"{KEY}\"") : Is.Null);
            Assert.That(requests[0].conversation, provider == "xai" ? Is.EqualTo(KEY) : Is.Null);

            Assert.That(Property(requests[1].payload, "cache_control"), Is.Null);
            Assert.That(Property(requests[1].payload, "prompt_cache_key"), Is.Null);
            Assert.That(requests[1].conversation, Is.Null);
        });
    }

    //A stream that breaks off still counts what it reported, and a provider's error, which is not billed, counts nothing.
    [Test]
    public async Task FailedCallsCountWhatTheyReported() {
        List<TokenUsage> usages = [];
        Task Count(TokenUsage usage) { usages.Add(usage); return Task.CompletedTask; }

        using HttpClient broken = new HttpClient(new Handler(_ => "data: {\"type\":\"message_start\",\"message\":{\"usage\":{\"input_tokens\":20,\"output_tokens\":1}}}\n\n" +
            "data: {\"type\":\"content_block_delta\",\"delta\":{\"type\":\"text_delta\",\"text\":\"Par\"}}\n\n"));
        Assert.CatchAsync(() => Ares.FetchReplyAsync("anthropic", "test-key", "test-model", [new("user", "Hello")], broken, onText: _ => Task.CompletedTask, onUsage: Count));

        using HttpClient refused = new HttpClient(new Handler(_ => "{\"error\":{\"message\":\"overloaded\"}}", HttpStatusCode.ServiceUnavailable));
        Assert.CatchAsync(() => Ares.FetchReplyAsync("anthropic", "test-key", "test-model", [new("user", "Hello")], refused, onUsage: Count));

        Assert.That(usages, Is.EqualTo(new[] { new TokenUsage(20, 1) }));
    }

    //Each user's tokens, a day at a time, the calls before the period left out.
    [Test]
    public void UsageIsSummarizedByUser() {
        DateTime today = new DateTime(2026, 12, 2);
        long At(DateTime time) => new DateTimeOffset(time).ToUnixTimeMilliseconds();
        List<Ares.UsageRecord> records = [
            new(At(today.AddHours(9)), "alice", "Work", "openai", "gpt-5", 1_000_000, 100_000, 0, 0, 0, false),
            new(At(today.AddDays(-1).AddHours(9)), "alice", "Work", "openai", "gpt-5", 500, 50, 0, 0, 0, true),
            new(At(today.AddHours(10)), "bob", "Local", "ollama", "llama3", 200, 20, 0, 0, 0, false),
            new(At(today.AddDays(-5)), "bob", "Local", "ollama", "llama3", 1, 1, 0, 0, 0, false) //before the period
        ];

        using JsonDocument summary = JsonDocument.Parse(JsonSerializer.Serialize(Ares.SummarizeUsage(records, today, 2)));
        JsonElement root = summary.RootElement;
        JsonElement alice = root.GetProperty("users")[0], bob = root.GetProperty("users")[1];

        Assert.Multiple(() => {
            Assert.That(root.GetProperty("users").GetArrayLength(), Is.EqualTo(2));
            Assert.That(alice.GetProperty("user").GetString(), Is.EqualTo("alice"), "most tokens first");
            Assert.That(alice.GetProperty("total").GetInt64(), Is.EqualTo(1_100_550));
            Assert.That(alice.GetProperty("calls").GetInt32(), Is.EqualTo(2));
            Assert.That(alice.GetProperty("estimated").GetBoolean(), Is.True, "one of her calls was estimated");
            Assert.That(bob.GetProperty("total").GetInt64(), Is.EqualTo(220), "the call before the period is left out");
            Assert.That(bob.GetProperty("estimated").GetBoolean(), Is.False);
        });
    }

    private sealed class Handler(Func<string, string> respond, HttpStatusCode status = HttpStatusCode.OK, Action<HttpRequestMessage>? inspect = null) : HttpMessageHandler {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) {
            inspect?.Invoke(request);
            string body = await request.Content!.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(status) { Content = new StringContent(respond(body), Encoding.UTF8) };
        }
    }
}
