using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Protest.Ares;

internal static partial class Core {
    //The context size an Ollama agent can set, the tokens its models take in one request.
    internal const int MIN_CONTEXT_SIZE = 2_048;
    internal const int MAX_CONTEXT_SIZE = 16_777_216;

    //A model's context window as its provider's model entry says it: xAI's list, Anthropic's list, and Google's own model API, for its input.
    //Null when it does not say.
    internal static long? ReadContextWindow(JsonElement entry) =>
        entry.ValueKind == JsonValueKind.Object ? Tokens(entry, "context_length") ?? Tokens(entry, "max_input_tokens") ?? Tokens(entry, "inputTokenLimit") : null;

    private static long? Tokens(JsonElement element, string name) =>
        element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long tokens) && tokens > 0 ? tokens : null;

    //OpenAI's model API does not say, its model pages do. Where it changed in a family: a newer version takes the window of the newest
    //line of its family before it, so a release needs a line only when its window differs from that one's.
    //https://developers.openai.com/api/docs/models
    private static readonly (string Model, long? Tokens)[] openAiContextWindows = [
        ("gpt-4o",       128_000),
        ("gpt-4o-mini",  128_000),
        ("gpt-4.1",      1_047_576),
        ("gpt-4.1-mini", 1_047_576),
        ("gpt-4.1-nano", 1_047_576),
        ("o1",           200_000),
        ("o3-mini",      200_000),
        ("gpt-5",        400_000),
        ("gpt-5-mini",   400_000),
        ("gpt-5-nano",   400_000),
        ("gpt-5.4",      1_050_000),
        ("gpt-6-luna",   1_050_000),
        ("gpt-6-astra",  1_050_000),
        ("gpt-6-sol",    1_050_000),
    ];

    internal static long? FallbackContextWindow(string type, string model) => type == "openai" ? Inherit(model, openAiContextWindows, null) : null;

    //The tokens a model takes in one request, as its provider says, or as OpenAI's pages say. An Ollama model's is the agent's context size,
    //within the model's own, or else the one it runs with, as Ollama lists its loaded models, or else the one its Modelfile sets: Ollama's
    //default depends on the server, so it is unknown until the model is loaded. Null when it is unknown.
    internal static async Task<long?> FetchContextWindowAsync(string type, string key, Model model, HttpClient client, CancellationToken token = default, string endpoint = null, int? size = null) {
        switch (type) {
        case "openai":
            return FallbackContextWindow(type, model.Id);

        case "google": { //its OpenAI-compatible API lists no limits, its own API does, with the key in a header of its own
            string id = model.Id.StartsWith("models/", StringComparison.Ordinal) ? model.Id["models/".Length..] : model.Id;
            using HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Get, $"https://generativelanguage.googleapis.com/v1beta/models/{Uri.EscapeDataString(id)}");
            request.Headers.Add("x-goog-api-key", key);
            using HttpResponseMessage response = await client.SendAsync(request, token);
            response.EnsureSuccessStatusCode();
            using JsonDocument doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
            return ReadContextWindow(doc.RootElement);
        }

        case "ollama": {
            using HttpRequestMessage show = ProviderRequest(HttpMethod.Post, OllamaAddress(endpoint, "/api/show"), type, key);
            show.Content = new StringContent(JsonSerializer.Serialize(new { model = model.Id }), Encoding.UTF8, "application/json");
            using HttpResponseMessage shown = await client.SendAsync(show, token);
            shown.EnsureSuccessStatusCode();
            using JsonDocument details = JsonDocument.Parse(await shown.Content.ReadAsStringAsync(token));
            long? trained = OllamaTrainedContext(details.RootElement);
            static long? Within(long? tokens, long? limit) => tokens is null || limit is null ? tokens : Math.Min(tokens.Value, limit.Value);

            if (size is not null) return Within(size, trained);

            using HttpRequestMessage running = ProviderRequest(HttpMethod.Get, OllamaAddress(endpoint, "/api/ps"), type, key);
            using HttpResponseMessage loaded = await client.SendAsync(running, token);
            if (loaded.IsSuccessStatusCode) {
                using JsonDocument models = JsonDocument.Parse(await loaded.Content.ReadAsStringAsync(token));
                if (models.RootElement.ValueKind == JsonValueKind.Object && models.RootElement.TryGetProperty("models", out JsonElement list) && list.ValueKind == JsonValueKind.Array) {
                    foreach (JsonElement entry in list.EnumerateArray()) {
                        if (entry.ValueKind == JsonValueKind.Object && (GetString(entry, "model") == model.Id || GetString(entry, "name") == model.Id) && ReadContextWindow(entry) is long tokens) return tokens;
                    }
                }
            }

            return Within(OllamaModelfileContext(details.RootElement), trained);
        }

        default: //xAI's and Anthropic's lists
            return model.Context;
        }
    }

    //The context an Ollama model was trained for, which Ollama keeps a request's within: its architecture's in model_info.
    private static long? OllamaTrainedContext(JsonElement show) =>
        show.ValueKind == JsonValueKind.Object && show.TryGetProperty("model_info", out JsonElement info) && info.ValueKind == JsonValueKind.Object
            && GetString(info, "general.architecture") is string architecture ? Tokens(info, $"{architecture}.context_length") : null;

    [GeneratedRegex(@"^num_ctx\s+(\d+)\s*$", RegexOptions.Multiline)]
    private static partial Regex ModelfileContext();

    //The context size a Modelfile sets, among the parameters Ollama shows.
    private static long? OllamaModelfileContext(JsonElement show) =>
        GetString(show, "parameters") is string parameters && ModelfileContext().Match(parameters) is { Success: true } match && Int64.TryParse(match.Groups[1].Value, out long tokens) && tokens > 0 ? tokens : null;
}
