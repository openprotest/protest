using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Protest.Ares;

internal static partial class Core {

    //Presentation order for provider-advertised levels. Unfamiliar values are kept.
    private static readonly string[] reasoningLevelOrder = ["none", "minimal", "low", "medium", "high", "xhigh", "max"];

    //The reasoning levels of models whose APIs do not list them, where they changed in a family: a newer version takes the levels
    //of the newest line of its family before it, so a release needs a line only when its levels differ from that one's.
    //https://developers.openai.com/api/docs/models
    private static readonly (string Model, string[] Levels)[] openAiReasoning = [
        ("o1",            ["low", "medium", "high"]),
        ("o3-mini",       ["low", "medium", "high"]),
        ("gpt-5",         ["minimal", "low", "medium", "high"]),
        ("gpt-5-mini",    ["minimal", "low", "medium", "high"]),
        ("gpt-5-nano",    ["minimal", "low", "medium", "high"]),
        ("gpt-5.1",       ["none", "low", "medium", "high"]),
        ("gpt-5.2",       ["none", "low", "medium", "high", "xhigh"]),
        ("gpt-6-luna",    ["none", "low", "medium", "high", "xhigh"]),
        ("gpt-6-astra",   ["low", "medium", "high", "xhigh", "max"]),
        ("gpt-6.2-astra", ["low", "medium", "high", "xhigh"]),
        ("gpt-6.3-astra", ["low", "medium", "high", "xhigh", "max"]),
        ("gpt-6-sol",     ["none", "low", "medium", "high", "xhigh", "max"]),
        ("gpt-6.1-sol",   ["low", "medium", "high", "xhigh", "max"]),
        ("gpt-6.2-sol",   ["low", "medium", "high", "xhigh"]),
    ];

    //https://ai.google.dev/gemini-api/docs/models
    private static readonly (string Model, string[] Levels)[] googleReasoning = [
        ("gemini-2.5-flash",       ["none", "low", "medium", "high"]),
        ("gemini-3-flash-preview", ["minimal", "low", "medium", "high"]),
        ("gemini-3.8-flash",       ["low", "medium", "high"]),
        ("gemini-2.5-flash-lite",  ["none", "low", "medium", "high"]),
        ("gemini-3.1-flash-lite",  ["minimal", "low", "medium", "high"]),
        ("gemini-2.5-pro",         ["low", "medium", "high"]),
        ("gemini-3-pro-preview",   ["low", "high"]),
        ("gemini-3.1-pro-preview", ["low", "medium", "high"]),
        ("gemini-4-neon",          ["low", "medium", "high", "xhigh"]),
        ("gemini-4-hydrogen",      ["low", "medium", "high", "xhigh"]),
        ("gemini-4-carbon",        ["low", "medium", "high"]),
        ("gemini-4-argon",         ["low", "medium", "high"]),
    ];

    private static readonly (string Model, string[] Levels)[] xaiReasoning = [
        ("grok-4.5", ["low", "medium", "high"]),
        ("grok-4.6", ["low", "medium", "high", "xhigh"]),
    ];

    private static string[] FallbackReasoningOptions(string type, string model) => type switch {
        "openai" => Inherit(model, openAiReasoning, []),
        "google" => Inherit(model, googleReasoning, []),
        "xai"    => Inherit(model, xaiReasoning, []),
        _        => []
    };

    internal static async Task<string[]> FetchReasoningOptionsAsync(string type, string key, string model, HttpClient client, CancellationToken token = default, string endpoint = null) {
        //These model APIs do not expose the accepted reasoning levels.
        //https://developers.openai.com/api/reference/resources/models/methods/retrieve
        //https://aistudio.google.com/api-reference/models
        if (type is "openai" or "google") return FallbackReasoningOptions(type, model);

        string address = type switch {
            "anthropic" => $"https://api.anthropic.com/v1/models/{Uri.EscapeDataString(model)}",
            "xai" => $"https://api.x.ai/v1/language-models/{Uri.EscapeDataString(model)}",
            "ollama" => OllamaAddress(endpoint, "/api/show"),
            _ => throw new ArgumentException("Unsupported agent provider", nameof(type))
        };

        using HttpRequestMessage request = ProviderRequest(type == "ollama" ? HttpMethod.Post : HttpMethod.Get, address, type, key);
        if (type == "ollama") {
            request.Content = new StringContent(JsonSerializer.Serialize(new { model }), Encoding.UTF8, "application/json");
        }

        using HttpResponseMessage response = await client.SendAsync(request, token);
        response.EnsureSuccessStatusCode();

        using JsonDocument doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
        if (doc.RootElement.ValueKind != JsonValueKind.Object) throw new JsonException("Invalid model capability response");
        return ReadReasoningOptions(type, doc.RootElement) ?? FallbackReasoningOptions(type, model);
    }

    internal static string[] ReadReasoningOptions(string type, JsonElement root) {
        if (root.ValueKind != JsonValueKind.Object) return [];

        if (type == "anthropic") {
            if (!root.TryGetProperty("capabilities", out JsonElement capabilities) || capabilities.ValueKind != JsonValueKind.Object ||
                !capabilities.TryGetProperty("effort", out JsonElement reasoningCapabilities) || reasoningCapabilities.ValueKind != JsonValueKind.Object ||
                !reasoningCapabilities.TryGetProperty("supported", out JsonElement supported) || supported.ValueKind != JsonValueKind.True) return [];

            return reasoningCapabilities.EnumerateObject().Where(property => IsValidReasoningLevel(property.Name) && property.Value.ValueKind == JsonValueKind.Object &&
                    property.Value.TryGetProperty("supported", out JsonElement enabled) && enabled.ValueKind == JsonValueKind.True)
                .Select(property => property.Name).Distinct().OrderBy(level => {
                    int index = Array.IndexOf(reasoningLevelOrder, level);
                    return index < 0 ? reasoningLevelOrder.Length : index;
                }).ToArray();
        }

        //https://docs.x.ai/developers/rest-api-reference/inference/models
        if (type == "xai") {
            if (!root.TryGetProperty("capabilities", out JsonElement xaiCapabilities) || xaiCapabilities.ValueKind == JsonValueKind.Null) return null;
            if (xaiCapabilities.ValueKind != JsonValueKind.Object) return [];
            if (!xaiCapabilities.TryGetProperty("reasoning_effort", out JsonElement reasoningLevels) || reasoningLevels.ValueKind == JsonValueKind.Null) return null;
            if (reasoningLevels.ValueKind != JsonValueKind.Array) return [];

            return reasoningLevels.EnumerateArray().Where(value => value.ValueKind == JsonValueKind.String).Select(value => value.GetString())
                .Where(IsValidReasoningLevel).Distinct().ToArray();
        }

        if (type == "ollama" && root.TryGetProperty("thinking", out JsonElement thinking) && thinking.ValueKind == JsonValueKind.Object &&
            thinking.TryGetProperty("values", out JsonElement values) && values.ValueKind == JsonValueKind.Array) {

            string[] options = values.EnumerateArray().Select(value => value.ValueKind switch {
                JsonValueKind.True => "true", JsonValueKind.False => "false", JsonValueKind.String => value.GetString(), _ => null
            }).Where(IsValidReasoningLevel).Distinct().ToArray();

            return options.Length == 1 && options[0] == "false" ? [] : options;
        }

        //https://docs.ollama.com/capabilities/thinking
        if (type == "ollama" && HasCapability(root, "thinking") == true) {
            return ["false", "true"];
        }

        return [];
    }

    private static bool IsValidReasoningLevel(string value) => !String.IsNullOrWhiteSpace(value) && value.Length <= 64 && !value.Any(Char.IsControl);
}
