using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;

namespace Protest.Ares;

//The tokens of LLM API calls, the same for every provider. Input is every token sent: instructions, messages, the history, tool definitions
//and results, cached ones and cache writes among them. Output is every token generated: text, tool calls, and reasoning among them.
//CachedInput and CacheWrite are parts of Input, Reasoning a part of Output: never added to them, so nothing counts twice.
//Estimated: a call's provider reported no usage, so it was estimated. Calls: how many API calls the usage adds up.
internal sealed record TokenUsage(long Input, long Output, long CachedInput = 0, long CacheWrite = 0, long Reasoning = 0, bool Estimated = false, int Calls = 1) {
    public long Total => Input + Output;

    public static TokenUsage operator +(TokenUsage a, TokenUsage b) =>
        a is null ? b
        : b is null ? a
        : new TokenUsage(a.Input + b.Input, a.Output + b.Output, a.CachedInput + b.CachedInput, a.CacheWrite + b.CacheWrite, a.Reasoning + b.Reasoning, a.Estimated || b.Estimated, a.Calls + b.Calls);

    //The parts kept within their totals, whatever a provider reported.
    internal TokenUsage Bounded() {
        long input = Math.Max(0, Input), output = Math.Max(0, Output);
        long cached = Math.Clamp(CachedInput, 0, input);
        return this with {
            Input       = input,
            Output      = output,
            CachedInput = cached,
            CacheWrite  = Math.Clamp(CacheWrite, 0, input - cached),
            Reasoning   = Math.Clamp(Reasoning, 0, output)
        };
    }
}

//The usage one API call reports, as its provider puts it: in the whole response, or in streaming events. Events carry running totals,
//such as Anthropic's message_delta, or repeat the usage in every chunk, as Gemini's compatible API does: each report replaces the counts
//it carries instead of adding to them.
internal sealed class UsageReader(string type) {
    private readonly Dictionary<string, long> counts = new Dictionary<string, long>();

    internal bool Reported => counts.Count > 0;

    //A response, or one event of a stream.
    internal void Read(JsonElement root) {
        if (root.ValueKind == JsonValueKind.Object && Usage(root) is JsonElement usage) Collect(usage, null);
    }

    //Where each provider puts the usage.
    private JsonElement? Usage(JsonElement root) {
        switch (type) {
        case "openai": //the response's usage, or a stream's response.completed, response.incomplete or response.failed
            if (Child(root, "usage") is JsonElement response) return response;
            return Child(root, "response") is JsonElement streamed ? Child(streamed, "usage") : null;

        case "anthropic": //the response's and message_delta's usage, or message_start's message
            if (Child(root, "usage") is JsonElement message) return message;
            return Child(root, "message") is JsonElement started ? Child(started, "usage") : null;

        case "ollama": //the counts are on the last chunk, or the response, itself
            return root.TryGetProperty("prompt_eval_count", out _) || root.TryGetProperty("eval_count", out _) ? root : null;

        default: //Chat Completions: the response's usage, or the last chunk's when it was asked for
            return Child(root, "usage");
        }
    }

    private static JsonElement? Child(JsonElement element, string name) =>
        element.TryGetProperty(name, out JsonElement child) && child.ValueKind == JsonValueKind.Object ? child : null;

    private void Collect(JsonElement element, string prefix) {
        foreach (JsonProperty property in element.EnumerateObject()) {
            string name = prefix is null ? property.Name : $"{prefix}.{property.Name}";
            if (property.Value.ValueKind == JsonValueKind.Number && property.Value.TryGetInt64(out long count) && count >= 0) {
                counts[name] = count;
            }
            else if (property.Value.ValueKind == JsonValueKind.Object && prefix is null) {
                Collect(property.Value, name);
            }
        }
    }

    private long Count(string name) => counts.GetValueOrDefault(name);

    //The call's usage, or null when its provider reported none.
    internal TokenUsage Build() {
        if (!Reported) return null;

        TokenUsage usage;
        switch (type) {
        case "openai": //output_tokens has the reasoning in it
            usage = new TokenUsage(Count("input_tokens"), Count("output_tokens"), Count("input_tokens_details.cached_tokens"), Reasoning: Count("output_tokens_details.reasoning_tokens"));
            break;

        case "anthropic": { //input_tokens leaves out the tokens read from the cache and written to it, output_tokens has the thinking in it
            long read = Count("cache_read_input_tokens"), written = Count("cache_creation_input_tokens");
            usage = new TokenUsage(Count("input_tokens") + read + written, Count("output_tokens"), read, written);
            break;
        }

        case "ollama":
            usage = new TokenUsage(Count("prompt_eval_count"), Count("eval_count"));
            break;

        default: { //Some providers leave the reasoning out of completion_tokens and add it to total_tokens, others count it in both
            long prompt = Count("prompt_tokens"), completion = Count("completion_tokens"), reasoning = Count("completion_tokens_details.reasoning_tokens");
            bool apart = reasoning > 0 && counts.TryGetValue("total_tokens", out long total) && total == prompt + completion + reasoning;
            usage = new TokenUsage(prompt, apart ? completion + reasoning : completion, Count("prompt_tokens_details.cached_tokens"), Reasoning: reasoning);
            break;
        }
        }

        return usage.Bounded();
    }
}

internal static partial class Core {
    private const int CHARACTERS_PER_TOKEN = 4; //a rough average of English text and JSON, for estimates only

    //Base64 runs, images and encrypted reasoning, are left out of estimates: their tokens have nothing to do with their length.
    [GeneratedRegex("[A-Za-z0-9+/=_-]{200,}")]
    private static partial Regex EncodedRun();

    //A last resort, for a call that got a response but no usage from its provider: the request as sent, and the reply as a whole, never
    //its streamed chunks. Marked as estimated, so it is never taken for what the provider counted.
    internal static TokenUsage EstimateUsage(string requestBody, string replyText = null, string thinking = null, IEnumerable<(string name, string arguments)> calls = null) {
        static long Tokens(long characters) => (characters + CHARACTERS_PER_TOKEN - 1) / CHARACTERS_PER_TOKEN;

        long input = Tokens(EncodedRun().Replace(requestBody ?? String.Empty, String.Empty).Length);
        long reasoning = Tokens(thinking?.Length ?? 0);
        long output = Tokens((replyText?.Length ?? 0) + (calls?.Sum(call => (call.name?.Length ?? 0) + (call.arguments?.Length ?? 0)) ?? 0)) + reasoning;
        return new TokenUsage(input, output, Reasoning: reasoning, Estimated: true);
    }

    private static TokenUsage CallUsage(UsageReader reader, string requestBody, ProviderReply reply) =>
        reader.Build() ?? EstimateUsage(requestBody, reply?.Text, reply?.Thinking, reply?.Calls.Select(call => (call.Name, call.Arguments)));

    private const int DEFAULT_USAGE_DAYS = 30;
    private const int MAX_USAGE_DAYS = 366;

    internal sealed record UsageRecord(long Time, string User, string Agent, string Provider, string Model, long Input, long Output, long CachedInput, long CacheWrite, long Reasoning, bool Estimated) {
        internal TokenUsage Usage => new TokenUsage(Input, Output, CachedInput, CacheWrite, Reasoning, Estimated);
    }

    private static readonly Lock usageGate = new Lock();

    private static string UsagePath(DateTime month) => Path.Join(Data.DIR_ARES_USAGE, $"{month:yyyy-MM}.jsonl");

    //Each call is kept as it was made.
    internal static void RecordUsage(string user, string agent, string provider, string model, TokenUsage usage) {
        if (usage is null) return;
        DateTime when = DateTime.Now;
        UsageRecord record = new UsageRecord(new DateTimeOffset(when).ToUnixTimeMilliseconds(), user, agent, provider, model, usage.Input, usage.Output, usage.CachedInput, usage.CacheWrite, usage.Reasoning, usage.Estimated);

        try {
            lock (usageGate) {
                Directory.CreateDirectory(Data.DIR_ARES_USAGE);
                File.AppendAllText(UsagePath(when), JsonSerializer.Serialize(record, jsonOptions) + "\n", new UTF8Encoding(false)); //JSON lines, without a byte order mark
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            Logger.Error("Unable to record A.R.E.S. token usage");
        }
    }

    internal static List<UsageRecord> ReadUsage(DateTime from) {
        List<UsageRecord> records = new List<UsageRecord>();
        long start = new DateTimeOffset(from).ToUnixTimeMilliseconds();

        lock (usageGate) {
            for (DateTime month = new DateTime(from.Year, from.Month, 1); month <= DateTime.Now; month = month.AddMonths(1)) {
                string path = UsagePath(month);
                if (!File.Exists(path)) continue;

                try {
                    foreach (string line in File.ReadLines(path)) {
                        if (String.IsNullOrWhiteSpace(line)) continue;
                        try {
                            UsageRecord record = JsonSerializer.Deserialize<UsageRecord>(line, jsonOptions);
                            if (record?.User is not null && record.Time >= start) records.Add(record);
                        }
                        catch (JsonException) { }
                    }
                }
                catch (IOException) {
                    Logger.Error("Unable to read A.R.E.S. token usage");
                }
            }
        }

        return records;
    }

    //Each user's tokens of the last days, most first.
    public static byte[] GetUsage(HttpListenerContext ctx) {
        int days = Int32.TryParse(ctx.Request.QueryString["days"], NumberStyles.None, CultureInfo.InvariantCulture, out int value) ? Math.Clamp(value, 1, MAX_USAGE_DAYS) : DEFAULT_USAGE_DAYS;
        return JsonSerializer.SerializeToUtf8Bytes(SummarizeUsage(ReadUsage(DateTime.Today.AddDays(1 - days)), DateTime.Today, days), jsonOptions);
    }

    internal static object SummarizeUsage(List<UsageRecord> records, DateTime today, int days) {
        long start = new DateTimeOffset(today.AddDays(1 - days)).ToUnixTimeMilliseconds(), end = new DateTimeOffset(today.AddDays(1)).ToUnixTimeMilliseconds();

        object[] users = records.Where(record => record.Time >= start && record.Time < end).GroupBy(record => record.User).Select(group => {
            TokenUsage usage = group.Aggregate((TokenUsage)null, (sum, record) => sum + record.Usage);
            return new {
                user = group.Key,
                input = usage.Input, output = usage.Output, cachedInput = usage.CachedInput, cacheWrite = usage.CacheWrite, reasoning = usage.Reasoning,
                total = usage.Total, calls = usage.Calls, estimated = usage.Estimated
            };
        }).OrderByDescending(user => user.total).ToArray<object>();

        return new { users };
    }
}
