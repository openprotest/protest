using System.Text;
using System.Text.Json;

namespace Protest.Tests;

using Ares = global::Protest.Ares.Core;

public class AresContextTests {
    private static long? Read(string json) {
        using JsonDocument doc = JsonDocument.Parse(json);
        return Ares.ReadContextWindow(doc.RootElement);
    }

    //A model's context window as each provider's model entry says it, and as OpenAI's model pages say it.
    [Test]
    public void ModelEntriesSayTheirContextWindow() {
        Assert.Multiple(() => {
            Assert.That(Read("""{"id":"grok-4.7","context_length":500000}"""), Is.EqualTo(500_000), "xAI's list");
            Assert.That(Read("""{"id":"claude-opus-5-5","max_input_tokens":1000000,"max_tokens":128000}"""), Is.EqualTo(1_000_000), "Anthropic's list");
            Assert.That(Read("""{"name":"models/gemini-4-neon","inputTokenLimit":1048576,"outputTokenLimit":65536}"""), Is.EqualTo(1_048_576), "Google's own API");
            Assert.That(Read("""{"id":"gpt-5","object":"model"}"""), Is.Null);
            Assert.That(Read("""{"id":"grok-mini","context_length":null}"""), Is.Null);

            Assert.That(Ares.FallbackContextWindow("openai", "gpt-5"), Is.EqualTo(400_000));
            Assert.That(Ares.FallbackContextWindow("openai", "gpt-6.2-sol"), Is.EqualTo(1_050_000));
            Assert.That(Ares.FallbackContextWindow("openai", "an-unlisted-model"), Is.Null);
            Assert.That(Ares.FallbackContextWindow("openai", "gpt-4o"), Is.EqualTo(128_000), "matched whole");
            Assert.That(Ares.FallbackContextWindow("openai", "gpt-5-2025-08-07"), Is.EqualTo(400_000), "snapshot");
            Assert.That(Ares.FallbackContextWindow("openai", "gpt-6.3-astra"), Is.EqualTo(1_050_000), "newer version");
            Assert.That(Ares.FallbackContextWindow("openai", "gpt-5.4-mini"), Is.EqualTo(400_000), "newer version, its own family");
            Assert.That(Ares.FallbackContextWindow("openai", "o1-mini"), Is.Null, "older than its family's first");
        });
    }

    //The models of a list that says their window keep it, and the selected one's is read from it.
    [Test]
    public async Task ListsKeepTheirModelsContextWindow() {
        using HttpClient client = new HttpClient(new Handler((_, _) => """{"data":[{"id":"grok-mini"},{"id":"grok-4.7","context_length":500000}]}"""));
        Ares.Model[] models = await Ares.FetchModelsAsync("xai", "test-key", client);
        long? selected = await Ares.FetchContextWindowAsync("xai", "test-key", models.Single(model => model.Id == "grok-4.7"), client);

        Assert.Multiple(() => {
            Assert.That(models.Select(model => model.Context), Is.EqualTo(new long?[] { 500_000, null }));
            Assert.That(selected, Is.EqualTo(500_000));
        });
    }

    //Google's OpenAI-compatible API lists no limits: its own API does, with the key in its own header, not as a bearer token.
    [Test]
    public async Task GoogleAsksItsOwnApi() {
        string? address = null, apiKey = null, authorization = null;
        using HttpClient client = new HttpClient(new Handler((request, _) => {
            address = request.RequestUri!.AbsoluteUri;
            apiKey = request.Headers.TryGetValues("x-goog-api-key", out IEnumerable<string>? values) ? values.Single() : null;
            authorization = request.Headers.Authorization?.ToString();
            return """{"name":"models/gemini-4-neon","inputTokenLimit":1048576,"outputTokenLimit":65536}""";
        }));

        long? window = await Ares.FetchContextWindowAsync("google", "test-key", new Ares.Model("models/gemini-4-neon", "Gemini 4 Neon"), client);

        Assert.Multiple(() => {
            Assert.That(window, Is.EqualTo(1_048_576));
            Assert.That(address, Is.EqualTo("https://generativelanguage.googleapis.com/v1beta/models/gemini-4-neon"));
            Assert.That(apiKey, Is.EqualTo("test-key"));
            Assert.That(authorization, Is.Null);
        });
    }

    //An Ollama model's window: the agent's size, within the model's own, or else the one it is loaded with, or else its Modelfile's.
    //Ollama's default depends on its server, so it is unknown until the model is loaded.
    [TestCase(65536, true, true, 40960)]
    [TestCase(8192, true, true, 8192)]
    [TestCase(null, true, true, 16384)]
    [TestCase(null, false, true, 8192)]
    [TestCase(null, false, false, null)]
    public async Task OllamaModelsUseTheAgentsOrTheirLoadedContext(int? size, bool loaded, bool modelfile, int? expected) {
        using HttpClient client = new HttpClient(new Handler((request, _) => request.RequestUri!.AbsolutePath switch {
            "/api/show" => JsonSerializer.Serialize(new {
                model_info = new Dictionary<string, object> { ["general.architecture"] = "qwen3", ["qwen3.context_length"] = 40960 },
                parameters = modelfile ? "temperature                    0.6\nnum_ctx                        8192" : "temperature                    0.6"
            }),
            "/api/ps" => loaded ? """{"models":[{"name":"qwen3:8b","model":"qwen3:8b","context_length":16384}]}""" : """{"models":[]}""",
            _ => throw new InvalidOperationException(request.RequestUri.AbsolutePath)
        }));

        long? window = await Ares.FetchContextWindowAsync("ollama", "", new Ares.Model("qwen3:8b", "qwen3:8b"), client, endpoint: "http://127.0.0.1:11434", size: size);
        Assert.That(window, Is.EqualTo((long?)expected));
    }

    //Every request of an Ollama agent asks for its context size, and one without leaves the server's default.
    [Test]
    public async Task OllamaRunsWithTheAgentsContextSize() {
        List<string> bodies = [];
        using HttpClient client = new HttpClient(new Handler((_, body) => {
            bodies.Add(body);
            return """{"message":{"content":"Hi"},"done":true}""";
        }));

        await Ares.FetchReplyAsync("ollama", "", "qwen3:8b", [new("user", "Hello")], client, endpoint: "http://127.0.0.1:11434", contextSize: 8192);
        await Ares.FetchReplyAsync("ollama", "", "qwen3:8b", [new("user", "Hello")], client, endpoint: "http://127.0.0.1:11434");

        using JsonDocument sized = JsonDocument.Parse(bodies[0]);
        using JsonDocument unsized = JsonDocument.Parse(bodies[1]);
        Assert.Multiple(() => {
            Assert.That(sized.RootElement.GetProperty("options").GetProperty("num_ctx").GetInt32(), Is.EqualTo(8192));
            Assert.That(unsized.RootElement.TryGetProperty("options", out _), Is.False);
        });
    }

    private sealed class Handler(Func<HttpRequestMessage, string, string> respond) : HttpMessageHandler {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) {
            string body = request.Content is null ? String.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(respond(request, body), Encoding.UTF8) };
        }
    }
}
