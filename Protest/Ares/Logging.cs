#if DEBUG
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Protest.Ares;

internal static partial class Core {
    //Images, as base64, would fill the console.
    [GeneratedRegex(@"[A-Za-z0-9+/]{512,}={0,2}")]
    private static partial Regex LongBase64();

    //Outgoing in orange, incoming in green, and a conversation's title, both ways, in aqua.
    private static void LogProviderChatJson(string json, bool incoming, bool title = false) {
        json = LongBase64().Replace(json, match => $"[{match.Length} base64 characters]");
        string contentColor = title ? "\u001b[38;2;0;255;255m" : incoming ? "\u001b[38;2;122;212;43m" : "\u001b[38;2;255;128;0m";
        string mutedColor = title ? "\u001b[38;2;0;150;160m" : incoming ? "\u001b[38;2;85;140;55m" : "\u001b[38;2;166;100;33m";
        string direction = incoming ? "->" : "<-";
        Console.WriteLine($"{mutedColor}{direction} {ColorProviderChatJson(json, contentColor, mutedColor)}\u001b[0m");
    }

    private static string ColorProviderChatJson(string json, string contentColor, string mutedColor) {
        byte[] bytes = Encoding.UTF8.GetBytes(json);
        Utf8JsonReader reader = new Utf8JsonReader(bytes);
        StringBuilder output = new StringBuilder();
        string property = null;
        int copied = 0;

        try {
            while (reader.Read()) {
                if (reader.TokenType == JsonTokenType.PropertyName) {
                    property = reader.GetString();
                    continue;
                }

                //Provider text can be a content string or an Anthropic-style text/thinking block.
                if (reader.TokenType == JsonTokenType.String && property is "content" or "text" or "thinking" or "reasoning" or "reasoning_content" or "refusal" or "message") {
                    int start = (int)reader.TokenStartIndex + 1;
                    int end = (int)reader.BytesConsumed - 1;
                    output.Append(Encoding.UTF8.GetString(bytes, copied, start - copied));
                    output.Append(contentColor);
                    output.Append(Encoding.UTF8.GetString(bytes, start, end - start));
                    output.Append(mutedColor);
                    copied = end;
                }
                property = null;
            }
        }
        catch (JsonException) {
            return json; //Malformed responses and stream terminators remain visible without affecting parsing.
        }

        output.Append(Encoding.UTF8.GetString(bytes, copied, bytes.Length - copied));
        return output.ToString();
    }
}
#endif
