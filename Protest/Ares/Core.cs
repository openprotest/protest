using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Protest.Http;

namespace Protest.Ares;

internal static partial class Core {
    //TitleModel is a light model of the same provider that titles new conversations, DefaultModel the one a chat starts with, Exclude the
    //keywords, joined by commas, of the models a chat does not offer, and Context the tokens an Ollama agent's models take in one request,
    //its num_ctx: each left out of the file while there is none.
    private sealed record Agent(string Id, string Type, string Name, bool Enabled, string Secret, string Endpoint = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string TitleModel = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string DefaultModel = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string Exclude = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Context = null);
    //Context is the model's context window, where its provider's list says it.
    internal sealed record Model(string Id, string Name, [property: JsonIgnore] long? Context = null);
    internal sealed record Message(string Role, string Content);

    private const int MAX_PAYLOAD = 64 * 1024;
    private const int MAX_CHAT_PAYLOAD = 1024 * 1024;
    private const int MAX_CHAT_REQUEST = 8 * 1024 * 1024; //with images
    private const int MAX_TEXT_LENGTH = 8192;
    private const int MAX_EXCLUDED = 64;        //keywords of the models an agent's chat does not offer
    private const int MAX_EXCLUDED_LENGTH = 64; //characters of each

    private static readonly Lock mutex = new Lock();
    private static readonly Dictionary<string, string> errors = new Dictionary<string, string>();
    private static readonly string[] reasoningTextFields = ["thinking", "reasoning_content", "reasoning"];
    private static readonly JsonSerializerOptions jsonOptions = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private static readonly HttpClient httpClient = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = Timeout.InfiniteTimeSpan };

    private static string ProviderLabel(string type) => type switch {
        "openai"    => "OpenAI",
        "anthropic" => "Anthropic",
        "xai"       => "xAI",
        "google"    => "Google",
        "ollama"    => "Ollama",
        _ => null
    };

    public static byte[] GetTypes() => JsonSerializer.SerializeToUtf8Bytes(new[] {
        new { type = "openai",    label = "OpenAI/ChatGPT" },
        new { type = "anthropic", label = "Anthropic/Claude" },
        new { type = "xai",       label = "xAI/Grok" },
        new { type = "google",    label = "Google/Gemini" },
        new { type = "ollama",    label = "Ollama" }
    });

    public static byte[] List(bool enabledOnly = false) {
        lock (mutex) {
            return JsonSerializer.SerializeToUtf8Bytes(ReadAgents().Where(agent => !enabledOnly || agent.Enabled).Select(agent => new {
                id       = agent.Id,
                type     = agent.Type,
                label    = ProviderLabel(agent.Type),
                name     = agent.Name,
                enabled  = agent.Enabled,
                revision = Revision(agent),
                error    = errors.GetValueOrDefault(agent.Id)
            }).ToArray());
        }
    }

    public static byte[] Get(HttpListenerContext ctx) {
        lock (mutex) {
            Agent agent = ReadAgent(RequestId(ctx));
            if (agent is null) return Data.CODE_NOT_FOUND.Array;

            return JsonSerializer.SerializeToUtf8Bytes(new {
                id = agent.Id,
                type = agent.Type,
                name = agent.Name,
                enabled = agent.Enabled,
                endpoint = agent.Endpoint,
                titleModel = agent.TitleModel,
                defaultModel = agent.DefaultModel,
                exclude = agent.Exclude,
                context = agent.Context
            });
        }
    }

    public static byte[] Save(HttpListenerContext ctx, string origin) {
        using JsonDocument doc = ReadJsonBody(ctx);
        if (doc is null || doc.RootElement.ValueKind != JsonValueKind.Object) return Data.CODE_INVALID_ARGUMENT.Array;
        JsonElement root = doc.RootElement;

        bool invalidId = root.TryGetProperty("id", out JsonElement idValue) && idValue.ValueKind is not (JsonValueKind.Null or JsonValueKind.String);
        bool invalidKey = root.TryGetProperty("key", out JsonElement keyValue) && keyValue.ValueKind != JsonValueKind.String;
        bool invalidEnabled = root.TryGetProperty("enabled", out JsonElement enabledValue) && enabledValue.ValueKind is not (JsonValueKind.True or JsonValueKind.False);
        bool invalidEndpoint = root.TryGetProperty("endpoint", out JsonElement endpointValue) && endpointValue.ValueKind is not (JsonValueKind.Null or JsonValueKind.String);
        bool invalidTitleModel = root.TryGetProperty("titleModel", out JsonElement titleModelValue) && titleModelValue.ValueKind is not (JsonValueKind.Null or JsonValueKind.String);
        bool invalidDefaultModel = root.TryGetProperty("defaultModel", out JsonElement defaultModelValue) && defaultModelValue.ValueKind is not (JsonValueKind.Null or JsonValueKind.String);
        bool invalidExclude = root.TryGetProperty("exclude", out JsonElement excludeValue) && excludeValue.ValueKind is not (JsonValueKind.Null or JsonValueKind.String);
        bool invalidContext = root.TryGetProperty("context", out JsonElement contextValue) && contextValue.ValueKind is not (JsonValueKind.Null or JsonValueKind.Number);
        if (invalidId || invalidKey || invalidEnabled || invalidEndpoint || invalidTitleModel || invalidDefaultModel || invalidExclude || invalidContext) {
            return Data.CODE_INVALID_ARGUMENT.Array;
        }

        lock (mutex) {
            string id = GetString(root, "id");
            Agent existing = null;
            if (!String.IsNullOrEmpty(id)) {
                if (!Guid.TryParse(id, out Guid guid)) return Data.CODE_INVALID_ARGUMENT.Array;
                existing = ReadAgent(guid.ToString());
                if (existing is null) return Data.CODE_NOT_FOUND.Array;
            }

            string type = existing?.Type ?? GetString(root, "type");
            if (ProviderLabel(type) is null) return Data.CODE_INVALID_ARGUMENT.Array;

            string name = (GetString(root, "name") ?? String.Empty).Trim();
            string key = (GetString(root, "key") ?? String.Empty).Trim();
            string endpoint = null;

            if (type == "ollama") {
                endpoint = NormalizeEndpoint(GetString(root, "endpoint") ?? existing?.Endpoint ?? "http://localhost:11434");
                if (endpoint is null) {
                    return Error("Enter a valid HTTP or HTTPS Ollama server URL without credentials, a query, or a fragment");
                }
            }

            bool enabled = root.TryGetProperty("enabled", out JsonElement flag) ? flag.ValueKind == JsonValueKind.True : existing?.Enabled ?? true;

            //none leaves a conversation's title as its first message, and a request that leaves it out keeps the agent's
            string titleModel = titleModelValue.ValueKind == JsonValueKind.Undefined ? existing?.TitleModel : GetString(root, "titleModel")?.Trim();
            if (String.IsNullOrEmpty(titleModel)) titleModel = null;
            if (titleModel?.Length > 256 || titleModel?.Any(Char.IsControl) == true) return Error("Enter a title model of up to 256 characters without control characters");

            //none starts a chat with the model last used, or the first; and a request that leaves either out keeps the agent's
            string defaultModel = defaultModelValue.ValueKind == JsonValueKind.Undefined ? existing?.DefaultModel : GetString(root, "defaultModel")?.Trim();
            if (String.IsNullOrEmpty(defaultModel)) defaultModel = null;
            if (defaultModel?.Length > 256 || defaultModel?.Any(Char.IsControl) == true) return Error("Enter a default model of up to 256 characters without control characters");

            string[] excluded = ExcludedKeywords(excludeValue.ValueKind == JsonValueKind.Undefined ? existing?.Exclude : GetString(root, "exclude"));
            if (excluded.Length > MAX_EXCLUDED || excluded.Any(keyword => keyword.Length > MAX_EXCLUDED_LENGTH || keyword.Any(Char.IsControl))) {
                return Error($"Enter up to {MAX_EXCLUDED} keywords to exclude, of up to {MAX_EXCLUDED_LENGTH} characters each, separated by commas");
            }
            if (defaultModel is not null && IsExcluded(defaultModel, excluded)) return Error("The default model matches a keyword it excludes");
            string exclude = excluded.Length == 0 ? null : String.Join(", ", excluded);

            //none runs an Ollama model with its server's default, and a request that leaves it out keeps the agent's
            int? context = null;
            if (type == "ollama") {
                if (contextValue.ValueKind == JsonValueKind.Undefined) {
                    context = existing?.Context;
                }
                else if (contextValue.ValueKind == JsonValueKind.Number) {
                    if (!contextValue.TryGetInt32(out int size) || size < MIN_CONTEXT_SIZE || size > MAX_CONTEXT_SIZE) {
                        return Error(String.Create(CultureInfo.InvariantCulture, $"Enter a context size of {MIN_CONTEXT_SIZE:N0} to {MAX_CONTEXT_SIZE:N0} tokens, or none for Ollama's default"));
                    }
                    context = size;
                }
            }

            if (name.Length == 0 || name.Length > 64 || name.Any(Char.IsControl)) return Error("Enter a name of up to 64 characters without control characters");
            if (key.Length == 0 && existing is null && type != "ollama") return Error("An API key is required");
            if (key.Length > 512 || key.Any(character => character < '!' || character > '~')) return Error("The API key is not valid");
            if (ReadAgents().Any(agent => agent.Id != existing?.Id && String.Equals(agent.Name, name, StringComparison.OrdinalIgnoreCase))) {
                return Error("An agent with this name already exists");
            }

            try {
                string secret = key.Length == 0 ? existing?.Secret ?? String.Empty : Convert.ToBase64String(Cryptography.Encrypt(Encoding.UTF8.GetBytes(key), Configuration.DB_KEY, Configuration.DB_KEY_IV));
                Agent agent = new Agent(existing?.Id ?? Guid.NewGuid().ToString(), type, name, enabled, secret, endpoint, titleModel, defaultModel, exclude, context);
                Directory.CreateDirectory(Data.DIR_ARES_AGENTS);

                string path = PathOf(agent.Id);
                string temporary = $"{path}.tmp";
                File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(agent, jsonOptions));
                File.Move(temporary, path, true);
                errors.Remove(agent.Id);

                Logger.Action(origin, "A.R.E.S.", $"{(existing is null ? "Add" : "Modify")} {ProviderLabel(type)} agent: {name}");
                return JsonSerializer.SerializeToUtf8Bytes(new { status = "ok", id = agent.Id });
            }
            catch (Exception ex) {
                Logger.Error(ex);
                return Data.CODE_FAILED.Array;
            }
        }
    }

    public static byte[] Delete(HttpListenerContext ctx, string origin) {
        lock (mutex) {
            Agent agent = ReadAgent(RequestId(ctx));
            if (agent is null) return Data.CODE_NOT_FOUND.Array;

            try {
                File.Delete(PathOf(agent.Id));
                errors.Remove(agent.Id);
                Logger.Action(origin, "A.R.E.S.", $"Delete {ProviderLabel(agent.Type)} agent: {agent.Name}");
                return Data.CODE_OK.Array;
            }
            catch (Exception ex) {
                Logger.Error(ex);
                return Data.CODE_FAILED.Array;
            }
        }
    }

    public static Task<byte[]> TestAsync(HttpListenerContext ctx, string origin) => GetModelsAsync(ctx, origin, true);

    //The models of an agent in its settings, with the ones its chat does not offer, for an agent that is disabled too.
    public static Task<byte[]> GetAllModelsAsync(HttpListenerContext ctx, string origin) => GetModelsAsync(ctx, origin, all: true);

    //The models a chat offers: the ones the provider lists, but for the ones the agent excludes, with its default when it is one of them.
    public static async Task<byte[]> GetModelsAsync(HttpListenerContext ctx, string origin, bool test = false, bool all = false) {
        Agent agent;
        lock (mutex) {
            agent = ReadAgent(RequestId(ctx));
        }

        if (agent is null) return Data.CODE_NOT_FOUND.Array;
        bool offering = !test && !all; //to a chat
        if (offering && !agent.Enabled) return Error("The selected agent is disabled. Select an enabled agent.");

        string error = null;
        Model[] models = [];
        string[] reasoning = [];
        bool reasoningLoaded = false;
        long? context = null;
        try {
            using CancellationTokenSource timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            string key = ReadKey(agent);
            models = await FetchModelsAsync(agent.Type, key, httpClient, timeout.Token, agent.Endpoint);

            if (models.Length == 0) error = "The provider returned no available models";
            if (offering) {
                string[] excluded = ExcludedKeywords(agent.Exclude);
                models = models.Where(model => !IsExcluded(model.Id, excluded)).ToArray();
                if (models.Length == 0) error ??= "Every model of this agent is excluded. Remove keywords from its exclusions in Infrastructure → A.R.E.S.";
            }
            string selectedModel = ctx.Request.QueryString["model"];

            if (offering && models.FirstOrDefault(model => model.Id == selectedModel) is Model selected) {
                Task<string[]> reasoningOptions = FetchReasoningOptionsAsync(agent.Type, key, selectedModel, httpClient, timeout.Token, agent.Endpoint);
                Task<long?> contextWindow = FetchContextWindowAsync(agent.Type, key, selected, httpClient, timeout.Token, agent.Endpoint, agent.Context);

                try {
                    reasoning = await reasoningOptions;
                    reasoningLoaded = true;
                }
                catch (Exception ex) when (ex is HttpRequestException or JsonException or OperationCanceledException) {
                    //Optional metadata is unavailable. Allow Default and retry on the next load.
                }

                try {
                    context = await contextWindow;
                }
                catch (Exception ex) when (ex is HttpRequestException or JsonException or OperationCanceledException) {
                    //Unknown, the chat shows no context pie.
                }
            }
        }
        catch (HttpRequestException ex) {
            error = ex.StatusCode is null
                ? $"Cannot connect to {ProviderLabel(agent.Type)}"
                : agent.Type == "ollama" ? $"Ollama rejected the models request (HTTP {(int)ex.StatusCode}). Check the server URL and access settings."
                : $"{ProviderLabel(agent.Type)} rejected the models request (HTTP {(int)ex.StatusCode}). Check the API key, permissions, and rate limits.";
        }
        catch (OperationCanceledException) {
            error = $"The request to {ProviderLabel(agent.Type)} timed out";
        }
        catch (Exception ex) {
            Logger.Error(ex);
            error = "Unable to load models from this agent";
        }

        lock (mutex) {
            //Ignore results from requests that started before the agent was edited or removed.
            if (ReadAgent(agent.Id) != agent) return Error("The agent configuration changed. Refresh the agent list.");

            if (error is null) {
                errors.Remove(agent.Id);
            }
            else {
                errors[agent.Id] = error;
            }
        }

        if (test) Logger.Action(origin, "A.R.E.S.", $"Test {ProviderLabel(agent.Type)} agent: {agent.Name} ({(error is null ? "succeeded" : "failed")})");
        if (error is not null) return Error(error);
        if (test) return Data.CODE_OK.Array;

        return JsonSerializer.SerializeToUtf8Bytes(new {
            agent = new { id = agent.Id, type = agent.Type, name = agent.Name, label = ProviderLabel(agent.Type) },
            revision = Revision(agent),
            reasoning,
            reasoningLoaded,
            context,
            defaultModel = models.Any(model => model.Id == agent.DefaultModel) ? agent.DefaultModel : null,
            models = models.Select(model => new { id = model.Id, name = model.Name }).ToArray()
        });
    }

    //Keywords, separated by commas or lines, each once, apart from case, in the order given.
    internal static string[] ExcludedKeywords(string value) => String.IsNullOrWhiteSpace(value) ? [] :
        value.Split([',', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    //A keyword excludes the models whose id has a word that begins with it, apart from case: mini excludes gpt-5-mini, but not gemini-2.5-pro.
    //One that begins with a symbol, like -mini or :latest, is found anywhere in the id.
    internal static bool IsExcluded(string model, string[] keywords) => keywords.Any(keyword => {
        bool word = Char.IsLetterOrDigit(keyword[0]);
        for (int index = model.IndexOf(keyword, StringComparison.OrdinalIgnoreCase); index >= 0; index = model.IndexOf(keyword, index + 1, StringComparison.OrdinalIgnoreCase)) {
            if (!word || index == 0 || !Char.IsLetterOrDigit(model[index - 1])) return true;
        }
        return false;
    });

    public static async Task<byte[]> ChatAsync(HttpListenerContext ctx) {
        using JsonDocument doc = ReadJsonBody(ctx, MAX_CHAT_REQUEST);
        if (doc is null || doc.RootElement.ValueKind != JsonValueKind.Object) return Data.CODE_INVALID_ARGUMENT.Array;

        JsonElement root = doc.RootElement;
        string model = GetString(root, "model");
        string text = GetString(root, "text");

        if (ReadFrames(root, out Frame[] frames) is string frameError) {
            return frameError.Length == 0 ? Data.CODE_INVALID_ARGUMENT.Array : Error(frameError);
        }

        if (ReadFiles(root, out AttachedFile[] files) is string fileError) {
            return fileError.Length == 0 ? Data.CODE_INVALID_ARGUMENT.Array : Error(fileError);
        }

        if (ReadConnections(root, out AttachedConnection[] connections) is not null) return Data.CODE_INVALID_ARGUMENT.Array;

        //Older clients may start a new conversation with one user message, never supply saved history.
        if (text is null && ReadMessages(root) is Message[] legacy && legacy.Length == 1) text = legacy[0].Content;

        //a message can be its images or its files alone, without text
        if ((frames.Length > 0 || files.Length > 0) && String.IsNullOrWhiteSpace(text)) text = String.Empty;
        if (String.IsNullOrWhiteSpace(model) || model.Length > 256 || model.Any(Char.IsControl) || (String.IsNullOrWhiteSpace(text) && frames.Length == 0 && files.Length == 0) || text.Length > MAX_TEXT_LENGTH) {
            return Error("Enter a text message of up to 8192 characters.");
        }

        //the files go in the message, which keeps them for the rest of the conversation
        text = WithFiles(text, files);

        string user = Auth.GetPrincipal(ctx);
        if (user is null) return Data.CODE_NOT_FOUND.Array;

        string conversationId = GetString(root, "conversationId");
        string requestId = GetString(root, "requestId") ?? Guid.NewGuid().ToString();
        int conversationRevision = 0;

        if ((root.TryGetProperty("conversationId", out JsonElement conversationValue) && conversationValue.ValueKind is not (JsonValueKind.String or JsonValueKind.Null)) ||
            (conversationId is not null && !Guid.TryParse(conversationId, out _)) || !Guid.TryParse(requestId, out _) ||
            (root.TryGetProperty("requestId", out JsonElement requestValue) && requestValue.ValueKind != JsonValueKind.String) ||
            (root.TryGetProperty("conversationRevision", out JsonElement revisionValue) && (revisionValue.ValueKind != JsonValueKind.Number || !revisionValue.TryGetInt32(out conversationRevision)))) return Data.CODE_INVALID_ARGUMENT.Array;

        Agent agent;
        lock (mutex) {
            agent = ReadAgent(RequestId(ctx));
        }

        if (agent is null) return Data.CODE_NOT_FOUND.Array;

        if (!agent.Enabled) {
            return Error("The selected agent is disabled. Reopen A.R.E.S. and select an enabled agent.");
        }

        if (GetString(root, "revision") != Revision(agent)) {
            return Error("The agent settings changed. Reopen A.R.E.S. and confirm your selection.");
        }

        if (IsExcluded(model, ExcludedKeywords(agent.Exclude))) {
            return Error("This agent excludes the selected model. Choose another model.");
        }

        if (root.TryGetProperty("autonomous", out JsonElement autonomousValue) && autonomousValue.ValueKind is not (JsonValueKind.True or JsonValueKind.False or JsonValueKind.Null)) return Data.CODE_INVALID_ARGUMENT.Array;
        bool autonomous = autonomousValue.ValueKind == JsonValueKind.True;

        string reasoning = GetString(root, "reasoning");
        if (root.TryGetProperty("reasoning", out JsonElement reasoningValue) && reasoningValue.ValueKind is not (JsonValueKind.String or JsonValueKind.Null)) return Data.CODE_INVALID_ARGUMENT.Array;
        if (reasoning?.Length > 64 || reasoning?.Any(Char.IsControl) == true) return Data.CODE_INVALID_ARGUMENT.Array;

        HistoryTurn turn;
        Message[] messages;
        try {
            turn = history.Begin(user, conversationId, conversationRevision, requestId, text, agent.Id, agent.Name, model, reasoning, frames.Length, autonomous, connections);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException) {
            return Error(ex.Message);
        }
        catch (Exception ex) {
            Logger.Error(ex);
            return Error("Unable to open conversation history");
        }

        //the model reads who sent each message, once someone else than the user did
        bool several = turn.Shared || turn.Conversation.Messages.Any(message => message.Role == "user" && (message.Author ?? turn.Conversation.Owner) != user);
        string Written(string content, string author) => several ? WithAuthor(content, author ?? turn.Conversation.Owner) : content;

        List<Message> context = new List<Message>();
        for (int i = 0; i + 1 < turn.Conversation.Messages.Length; i++) {
            if (turn.Conversation.Messages[i].Role != "user" || turn.Conversation.Messages[i].Status != "completed" || turn.Conversation.Messages[i + 1].Role != "assistant" || turn.Conversation.Messages[i + 1].Status != "completed") continue;
            context.Add(new Message("user", Written(ContextText(turn.Conversation.Messages[i]), turn.Conversation.Messages[i].Author)));
            context.Add(new Message("assistant", turn.Conversation.Messages[++i].Content));
        }

        context.Add(new Message("user", Written(WithConnections(text, connections), user)));
        messages = context.ToArray();

        if (JsonSerializer.SerializeToUtf8Bytes(messages, jsonOptions).Length > MAX_CHAT_PAYLOAD) {
            history.Release(turn);
            return Error(files.Length > 0
                ? "The attached files are too long for this conversation. Attach shorter files, or start a new conversation."
                : "This conversation is too long. Start a new conversation.");
        }

        if (turn.Shared) AnnounceShared(turn.Conversation.Id);

        ctx.Response.ContentType = "application/x-ndjson; charset=utf-8";
        ctx.Response.SendChunked = true;
        ctx.Response.AddHeader("X-Accel-Buffering", "no");

        CancellationToken generation = turn.Generation.Token;

        StringBuilder reply = turn.Response;
        string error = null;
        bool complete = false;
        bool connected = true;
        bool refreshOptions = false;

        //One event at a time: a conversation's title comes from its own task, while the response goes on.
        SemaphoreSlim sending = new SemaphoreSlim(1, 1);
        async Task SendEvent(object value, CancellationToken token = default) {
            await sending.WaitAsync(token);

            try {
                if (!connected) return;
                await WriteChatEventAsync(ctx, value, token);
            }
            catch (HttpListenerException) {
                connected = false;
            }
            catch (IOException) {
                connected = false;
            }
            catch (ObjectDisposedException) {
                connected = false;
            }
            finally {
                sending.Release();
            }
        }

        Task titling = Task.CompletedTask;
        async Task TitleAsync() {
            try {
                string title = await SummarizeTitleAsync(agent, user, TitleText(text), turn.Deletion.Token);
                if (title is not null && history.Summarize(turn, title)) {
                    if (turn.Shared) AnnounceShared(turn.Conversation.Id);
                    await SendEvent(new { type = "title", conversationId = turn.Conversation.Id, title });
                }
            }
            catch (Exception ex) {
                Logger.Error(ex);
            }
        }

        //The conversation's mode can change while it answers: autonomous runs the calls without asking, but for the ones that wait for the user in either mode.
        //Once the user allowed the rest of the response, its calls run without asking, but for the ones that send a credential.
        async Task<bool?[]> AskUserAsync(ToolApproval[] approvals) {
            Task<bool>[] answers = new Task<bool>[approvals.Length];
            for (int i = 0; i < approvals.Length; i++) {
                if (turn.Autonomous && !approvals[i].Always) continue;
                answers[i] = history.RequestApproval(turn, approvals[i]);
                if (answers[i] is null) continue;
                await SendEvent(new { type = "approval", id = approvals[i].Id, name = approvals[i].Name, arguments = approvals[i].Arguments, kind = approvals[i].Kind, always = approvals[i].Always, reason = approvals[i].Reason, credential = approvals[i].Credential }, generation);
            }

            return await Task.WhenAll(approvals.Select(async (approval, i) => {
                if (answers[i] is null) return (bool?)true;
                try {
                    return (bool?)await answers[i].WaitAsync(APPROVAL_TIMEOUT, generation);
                }
                catch (System.TimeoutException) {
                    return history.Answer(turn, approval.Id, false) ? null : await answers[i]; //answered in the meantime
                }
            }));
        }

        //After every MAX_TOOL_ROUNDS rounds of tools, and every MAX_TOOL_CALLS_PER_ROUND calls a model asks for at once, the response waits
        //for the user's go-ahead, in either mode: a model can call tools without end. progress says how far it got, as the card's arguments.
        //The answer takes the question's place as a card, kept in the history, which never goes to the model.
        async Task<bool> KeepGoingAsync(object progress) {
            ToolApproval question = new ToolApproval(Guid.NewGuid().ToString(), KEEP_GOING, JsonSerializer.Serialize(progress));
            Task<bool> answer = history.RequestApproval(turn, question);
            await SendEvent(new { type = "approval", id = question.Id, name = question.Name, arguments = question.Arguments }, generation);

            bool continued;
            try {
                continued = await answer.WaitAsync(APPROVAL_TIMEOUT, generation);
            }
            catch (System.TimeoutException) {
                continued = !history.Answer(turn, question.Id, false) && await answer; //answered in the meantime
            }

            ToolResult card = new ToolResult(KEEP_GOING, question.Arguments, JsonSerializer.Serialize(new { continued }), question.Id);
            history.AppendTool(turn, card);
            await SendEvent(new { type = "tool", id = card.Id, name = card.Name, arguments = card.Arguments, result = card.Result }, generation);
            return continued;
        }

        try {
            await SendEvent(new { type = "accepted", conversationId = turn.Conversation.Id, conversationRevision = turn.Conversation.Revision, requestId = turn.RequestId }, generation);
            if (!String.IsNullOrEmpty(reasoning)) {
                try {
                    using CancellationTokenSource validation = CancellationTokenSource.CreateLinkedTokenSource(generation);
                    validation.CancelAfter(TimeSpan.FromSeconds(30));

                    string[] options = await FetchReasoningOptionsAsync(agent.Type, ReadKey(agent), model, httpClient, validation.Token, agent.Endpoint);
                    if (!options.Contains(reasoning)) {
                        refreshOptions = true;
                        error = "The selected reasoning level is unavailable for this model. Reopen the model menu to refresh the options.";
                    }
                }
                catch (Exception ex) when (ex is HttpRequestException or JsonException or OperationCanceledException) {
                    error = "Unable to verify this model's reasoning settings. Select Default or try again.";
                }
            }

            //a model that does not see is refused the user's images, and is not offered the remote desktops
            string blind = error is null && (frames.Length > 0 || tools.Any(tool => tool.Screen is not null && IsToolAuthorized(ctx, tool))) ? await CheckVisionAsync(agent, model, generation) : null;
            if (frames.Length > 0) error ??= blind;
            if (error is not null) {
                throw new InvalidOperationException(error);
            }

            bool current;
            lock (mutex) {
                current = ReadAgent(agent.Id) == agent;
            }

            if (!current || !Auth.IsAuthorized(ctx, "/ares/chat")) {
                throw new InvalidOperationException("The agent settings or your access changed. Reopen A.R.E.S.");
            }

            if (turn.Conversation.Revision == 0 && agent.TitleModel is not null && !String.IsNullOrWhiteSpace(text)) {
                titling = Task.Run(TitleAsync);
            }

            await FetchReplyAsync(agent.Type, ReadKey(agent), model, messages, httpClient, generation, agent.Endpoint, async delta => {
                history.Append(turn, delta);
                await SendEvent(new { type = "delta", text = delta }, generation);
            }, reasoning, onReasoning: async delta => {
                history.AppendReasoning(turn, delta);
                await SendEvent(new { type = "reasoning", text = delta }, generation);
            }, ctx, onTool: async tool => {
                history.AppendTool(turn, tool);
                string image = tool.Screenshot is null ? null : $"data:{tool.Screenshot.MediaType};base64,{Convert.ToBase64String(tool.Screenshot.Data)}";
                await SendEvent(new { type = "tool", id = tool.Id, name = tool.Name, arguments = tool.Arguments, result = tool.Result, image, kind = tool.Kind, report = tool.Report }, generation);
            }, usedTools: turn.Conversation.Messages.Where(message => message.Tools is not null).SelectMany(message => message.Tools).Select(tool => tool.Name).ToArray(), approve: AskUserAsync,
            persona: frames.Length > 0 ? GUIDANCE_PERSONA : null, frames: frames, vision: blind is null, notify: value => SendEvent(value, generation), keepGoing: KeepGoingAsync,
            thousandths: PointsInThousandths(agent.Type, model), onUsage: async usage => {
                RecordUsage(user, agent.Name, agent.Type, model, usage);
                await SendEvent(new { type = "usage", usage = history.AddUsage(turn, usage), context = usage.Total }); //a stopped response's too, it runs as its call ends
            }, cacheKey: turn.Conversation.Id, contextSize: agent.Context);

            lock (mutex) {
                current = ReadAgent(agent.Id) == agent;
            }

            if (!current) {
                throw new InvalidOperationException("The agent settings changed. Reopen A.R.E.S. and confirm your selection.");
            }

            complete = true;
        }
        catch (InvalidOperationException ex) {
            error = ex.Message;
        }
        catch (HttpRequestException ex) {
            refreshOptions = ex.StatusCode == HttpStatusCode.NotFound;
            error = ex.StatusCode is null ? $"Cannot connect to {ProviderLabel(agent.Type)}" : ex.Message;
        }
        catch (OperationCanceledException) {
            error = $"The request to {ProviderLabel(agent.Type)} timed out";
        }
        catch (JsonException) {
            error = $"{ProviderLabel(agent.Type)} returned an invalid, interrupted, or empty text response for the selected model";
        }
        catch (HttpListenerException) {
            error = "The response was interrupted because the browser disconnected.";
        }
        catch (IOException ex) {
            //the provider's stream broke off: logged whole, as it says where
            Logger.Error($"A.R.E.S. response from {ProviderLabel(agent.Type)} interrupted: {ex}");
            error = $"The response from {ProviderLabel(agent.Type)} was interrupted. Try again.";
        }
        catch (Exception ex) {
            Logger.Error(ex);
            error = "Unable to get a response from this agent";
        }

        //the windows it worked in are no longer controlled by it
        ReleaseControl(ctx);

        //A title on its way is saved with the response, and comes before its end. One that takes longer is saved when it comes, for the
        //history to show. A stopped response does not wait for it.
        if (!titling.IsCompleted && !generation.IsCancellationRequested) {
            try {
                await titling.WaitAsync(TITLE_WAIT);
            }
            catch (System.TimeoutException) { }
        }

        Conversation saved = null;
        try {
            saved = history.Complete(turn, reply.ToString(), complete ? "completed" : "interrupted", agent.Id, agent.Name, agent.Type, model, reasoning, error);
            complete = saved?.Messages[^1].Status == "completed";
            if (!complete) error = saved is null ? "This conversation was deleted." : saved.Messages[^1].Error;
        }
        catch (Exception ex) {
            Logger.Error(ex);
            error = "Unable to save conversation history. Reopen History or start a new conversation.";
            complete = false;
        }
        finally {
            history.Release(turn);
        }

        if (turn.Shared) AnnounceShared(turn.Conversation.Id);

        if (complete) {
            await SendEvent(new { type = "done", conversationId = saved.Id, conversationRevision = saved.Revision });
        }
        else {
            await SendEvent(new { type = "error", error, conversationId = saved?.Id ?? turn.Conversation.Id, conversationRevision = saved?.Revision ?? turn.Conversation.Revision, historySaved = saved is not null, refreshOptions });
        }

        //nothing comes after the end, such as a title that came late
        await sending.WaitAsync();
        connected = false;
        sending.Release();

        return null;
    }

    //An earlier message as the model reads it again, with the connections attached to it. Its images are not kept: one that was
    //only images says it had them, as providers refuse an empty message.
    private static string ContextText(HistoryMessage message) =>
        WithConnections(message.Content.Length > 0 || message.Screenshots is not > 0 ? message.Content : $"[{ImageCount(message.Screenshots.Value)}]", message.Connections);

    private static string ImageCount(int count) => count == 1 ? "1 image" : $"{count} images";

    private static async Task WriteChatEventAsync(HttpListenerContext ctx, object value, CancellationToken token = default) {
        byte[] bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value, jsonOptions) + "\n");
        await ctx.Response.OutputStream.WriteAsync(bytes, token);
        await ctx.Response.OutputStream.FlushAsync(token);
    }

    internal static Message[] ReadMessages(JsonElement root) {
        if (!root.TryGetProperty("messages", out JsonElement entries) || entries.ValueKind != JsonValueKind.Array || entries.GetArrayLength() == 0 || entries.GetArrayLength() % 2 == 0) return null;

        List<Message> messages = new List<Message>();
        foreach (JsonElement entry in entries.EnumerateArray()) {
            if (entry.ValueKind != JsonValueKind.Object) return null;
            string role = GetString(entry, "role");
            string text = GetString(entry, "content");

            if (role != (messages.Count % 2 == 0 ? "user" : "assistant") || String.IsNullOrWhiteSpace(text) || (role == "user" && text.Length > MAX_TEXT_LENGTH)) {
                return null;
            }

            messages.Add(new Message(role, text));
        }

        return messages.ToArray();
    }

    //Providers that take OpenAI's Chat Completions format. OpenAI itself is sent through its Responses API:
    //Chat Completions refuses function tools with a reasoning level for its newer models.
    private static bool IsOpenAiCompatible(string type) => type is "xai" or "google";

    //title is a request for a conversation's title, which the debug log shows apart. cacheKey is the conversation's: providers cache
    //the start of a request, which the conversation's next requests repeat, and read it again for less. Without it, none is asked to.
    //contextSize is the tokens an Ollama agent's models take in one request.
    internal static async Task<string> FetchReplyAsync(string type, string key, string model, Message[] messages, HttpClient client, CancellationToken token = default, string endpoint = null, Func<string, Task> onText = null, string reasoning = null, Func<string, Task> onReasoning = null, HttpListenerContext ctx = null, Func<ToolResult, Task> onTool = null, string[] usedTools = null, Func<ToolApproval[], Task<bool?[]>> approve = null, string persona = null, Frame[] frames = null, bool vision = true, Func<object, Task> notify = null, Func<object, Task<bool>> keepGoing = null, bool thousandths = false, Func<TokenUsage, Task> onUsage = null, bool title = false, string cacheKey = null, int? contextSize = null) {
        string address = type switch {
            "openai"    => "https://api.openai.com/v1/responses",
            "xai"       => "https://api.x.ai/v1/chat/completions",
            "google"    => "https://generativelanguage.googleapis.com/v1beta/openai/chat/completions",
            "anthropic" => "https://api.anthropic.com/v1/messages",
            "ollama"    => OllamaAddress(endpoint, "/api/chat"),
            _ => throw new ArgumentException("Unsupported agent provider", nameof(type))
        };

        if (ctx is not null) stops.AddOrUpdate(ctx, new StrongBox<CancellationToken>(token));

        Tool[] authorizedTools = AuthorizedTools(ctx).Where(tool => vision || tool.Screen is null).ToArray();

        //Tool rounds append to requestMessages, the payload holds a reference to the same list.
        List<object> requestMessages = new List<object>();
        if (type != "anthropic") {
            requestMessages.Add(new Message(PersonaRole(type, model), persona ?? PERSONA));
        }
        requestMessages.AddRange(messages);

        //The last message goes with what the user has open now, and with its images.
        Message last = WithOpenNow(messages[^1], ctx, authorizedTools);
        requestMessages[^1] = frames is { Length: > 0 } ? WithFrames(type, last, frames) : last;

        Dictionary<string, object> payload = new Dictionary<string, object> {
            ["model"] = model, [type == "openai" ? "input" : "messages"] = requestMessages, ["stream"] = onText is not null
        };

        //A group is offered as its loader until it is needed, then as its tools. The groups used earlier in the conversation start loaded.
        HashSet<string> groups = authorizedTools.Select(tool => tool.Group).ToHashSet();
        HashSet<string> loaded = new HashSet<string>();

        //A group loads with the ones it names in With, those the user has.
        void Load(IEnumerable<string> names) {
            foreach (string name in names) {
                if (groups.Contains(name) && loaded.Add(name)) Load(toolGroups.First(group => group.Name == name).With ?? []);
            }
        }

        Load(authorizedTools.Where(tool => usedTools?.Contains(tool.Name) == true).Select(tool => tool.Group));

        void OfferTools() {
            if (authorizedTools.Length == 0) return;

            Tool[] ready = authorizedTools.Where(tool => loaded.Contains(tool.Group)).ToArray();
            List<Tool> offered = new List<Tool>();
            foreach (IGrouping<string, ToolGroup> shared in toolGroups.Where(group => groups.Contains(group.Name)).GroupBy(group => group.Gateway)) {
                offered.AddRange(ready.Where(tool => shared.Any(group => group.Name == tool.Group)).Select(tool => DescribeRemote(tool, ready, authorizedTools, thousandths)));

                ToolGroup[] waiting = shared.Where(group => !loaded.Contains(group.Name)).ToArray();
                if (waiting.Length > 0) {
                    offered.Add(ToolGateway(waiting, authorizedTools));
                }
            }

            payload["tools"] = ProviderTools(type, offered);
            if (type == "openai" || IsOpenAiCompatible(type)) {
                payload["tool_choice"] = "auto";
            }
        }

        OfferTools();

        //The last answer of a stopped response: providers that read earlier tool calls only with the tools they called keep them, unused.
        void WithoutTools() {
            if (type == "ollama") {
                payload.Remove("tools");
            }
            else if (payload.ContainsKey("tools")) {
                payload["tool_choice"] = type == "anthropic" ? new { type = "none" } : "none";
            }
        }

        if (type == "openai") {
            payload["store"] = false;
            payload["max_output_tokens"] = 4096;

            if (cacheKey is not null) { //it caches on its own, the key keeps a conversation's requests on the same cache
                payload["prompt_cache_key"] = cacheKey;
            }

            if (!String.IsNullOrEmpty(reasoning)) {
                payload["reasoning"] = new Dictionary<string, string> { ["effort"] = reasoning };
            }

            //Unstored, a reasoning model's reasoning comes back encrypted, to go with its tool calls to the next round.
            //Models that do not reason refuse to include it.
            if (FallbackReasoningOptions(type, model).Length > 0) {
                payload["include"] = new[] { "reasoning.encrypted_content" };
            }
        }
        else if (type is "xai" or "google") {
            payload["max_tokens"] = 4096;
            if (onText is not null) payload["stream_options"] = new { include_usage = true }; //streamed, the usage comes only when asked for
            if (!String.IsNullOrEmpty(reasoning)) {
                payload["reasoning_effort"] = reasoning;
            }
        }
        else if (type == "anthropic") {
            payload["system"] = persona ?? PERSONA;
            payload["max_tokens"] = 4096;
            if (cacheKey is not null) payload["cache_control"] = new { type = "ephemeral" }; //it caches only when asked: up to the last block, as the conversation grows
            if (!String.IsNullOrEmpty(reasoning)) {
                payload["output_config"] = new Dictionary<string, string> { ["effort"] = reasoning };
            }
        }
        else if (!String.IsNullOrEmpty(reasoning)) {
            payload["think"] = reasoning switch { "true" => (object)true, "false" => false, _ => reasoning };
        }

        //Ollama runs a model with the agent's context size, or else with its server's default, and drops the oldest messages of a longer request.
        //Every request of the agent asks for the same, a model asked for another is loaded again.
        if (type == "ollama" && contextSize is not null) {
            payload["options"] = new { num_ctx = contextSize };
        }

        //The messages with the screenshots of earlier rounds, and the same messages without them.
        List<(int index, object plain)> screenshots = new List<(int, object)>();

        //Rounds that ran tools, and how many the user allowed. Past them, and past MAX_TOOL_CALLS_PER_ROUND calls of one round, the response
        //asks to keep going, without keepGoing it stops. Stopped, the calls that did not run get a result that says so, and the model answers
        //once more, without tools.
        int toolRounds = 0, allowedRounds = MAX_TOOL_ROUNDS;
        bool stopped = false;

        //What brought outside content into this response, which anyone could have written to steer the model: the images the user attached,
        //the files of the conversation, then the tools of earlier rounds that read some. The calls of a round are chosen before any of them ran, so only the rounds before
        //it count. Earlier responses reach the model only as the text it wrote, which the user read.
        List<string> exposure = frames is { Length: > 0 } ? ["the attached images"] : [];
        if (messages.Any(message => message.Role == "user" && HasFiles(message.Content))) exposure.Add("the attached files");

        //Separate the text of consecutive tool rounds, so it does not run together.
        bool separate = false;
        Func<string, Task> emit = onText is null ? null : delta => {
            if (separate) {
                separate = false;
                delta = "\n\n" + delta;
            }
            return onText(delta);
        };

        while (true) {
            using HttpRequestMessage request = ProviderRequest(HttpMethod.Post, address, type, key);
            if (type == "xai" && cacheKey is not null) request.Headers.Add("x-grok-conv-id", cacheKey); //it caches on its own, per server: the conversation's requests go to the same one

            string requestBody = JsonSerializer.Serialize(payload, jsonOptions);
            request.Content = new StringContent(requestBody, Encoding.UTF8, "application/json");
#if DEBUG
            LogProviderChatJson(requestBody, false, title);
#endif

            using HttpResponseMessage response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            if (!response.IsSuccessStatusCode) {
                string body = await response.Content.ReadAsStringAsync(token);
                throw new HttpRequestException(ReadProviderError(type, response.StatusCode, body, key), null, response.StatusCode);
            }

            //Every call that got a response counts, the rounds of tools and the ones asked again among them, and one cut short too:
            //what its provider reported before it broke off, or an estimate.
            UsageReader usage = new UsageReader(type);
            ProviderReply reply = null;
            try {
                if (onText is not null) {
                    using Stream stream = await response.Content.ReadAsStreamAsync(token);
                    using StreamReader reader = new StreamReader(stream, Encoding.UTF8);
                    reply = await ReadReplyStreamAsync(type, reader, emit, token, key, onReasoning, usage);
                }
                else {
                    string responseBody = await response.Content.ReadAsStringAsync(token);
                    using JsonDocument doc = JsonDocument.Parse(responseBody);
                    JsonElement root = doc.RootElement;
                    if (root.ValueKind != JsonValueKind.Object) throw new JsonException("Invalid provider response");
                    if (IsProviderError(root)) throw new InvalidOperationException(ReadProviderError(type, null, root, key));
#if DEBUG
                    LogProviderChatJson(responseBody, true, title);
#endif
                    usage.Read(root);
                    reply = ParseProviderReply(type, root);
                    if (onReasoning is not null && !String.IsNullOrEmpty(reply.Thinking)) {
                        await onReasoning(reply.Thinking);
                    }
                }
            }
            finally {
                if (onUsage is not null) await onUsage(CallUsage(usage, requestBody, reply));
            }

            //A model that calls tools after it was stopped is not run again.
            if (stopped) {
                if (!String.IsNullOrWhiteSpace(reply.Text)) return reply.Text;

                string note = $"I stopped after {toolRounds} {(toolRounds == 1 ? "round" : "rounds")} of tools, as you asked.";
                if (emit is not null) await emit(note);
                return note;
            }

            //Before a group is loaded, a model that wants one of its tools may call the group's loader, call a tool it only knows by name, or stop with nothing:
            //providers drop calls to tools they were not given. Load the groups it asked for, or all of them when that is unclear, and ask again without keeping that attempt.
            //One that called loaded tools next to the loaders, and nothing else, is not asked again, as it would only repeat these calls: they run in this round.
            HashSet<string> wanted = reply.Calls.Count == 0
                ? (String.IsNullOrWhiteSpace(reply.Text) ? [..groups] : [])
                : reply.Calls.Where(call => !authorizedTools.Any(tool => tool.Name == call.Name))
                    .SelectMany(call => AskedGroups(call, groups, loaded)).ToHashSet();

            wanted.ExceptWith(loaded);

            bool Ready(ToolCall call) => authorizedTools.Any(tool => tool.Name == call.Name && loaded.Contains(tool.Group));

            int loadedBefore = loaded.Count;
            if (wanted.Count > 0) {
                bool runs = reply.Calls.Any(Ready) && reply.Calls.All(call => Ready(call) || IsLoader(call, groups));
                Load(wanted);

                if (!runs) {
                    Load(authorizedTools.Where(tool => reply.Calls.Any(call => call.Name == tool.Name)).Select(tool => tool.Group));
                    OfferTools();
                    if (!String.IsNullOrWhiteSpace(reply.Text)) {
                        separate = true;
                    }
                    continue;
                }
            }

            if (reply.Calls.Count == 0) {
                if (String.IsNullOrWhiteSpace(reply.Text)) throw new JsonException("The provider returned no text response");
                return reply.Text;
            }

            if (authorizedTools.Length == 0) throw new InvalidOperationException("The model requested a tool that is not available.");

            if (toolRounds == allowedRounds) {
                if (keepGoing is not null && await keepGoing(new { rounds = toolRounds })) {
                    allowedRounds += MAX_TOOL_ROUNDS;
                }
                else {
                    stopped = true;
                }
            }

            //The calls run MAX_TOOL_CALLS_PER_ROUND at a time: the user sees their results on their cards before being asked to keep going.
            //A call to a tool of a group that is not loaded yet runs directly, with the same authorization and approval.
            //The loaders' calls have nothing to run, and no card.
            ToolCall[] calls = reply.Calls.Where(call => !IsLoader(call, groups)).ToArray();
            List<ToolResult> results = new List<ToolResult>();
            List<string> read = new List<string>();
            while (!stopped && results.Count < calls.Length) {
                if (results.Count > 0 && (keepGoing is null || !await keepGoing(new { ran = results.Count, calls = calls.Length }))) {
                    stopped = true;
                    break;
                }

                ToolResult[] batch = await RunToolsAsync(ctx, calls.Skip(results.Count).Take(MAX_TOOL_CALLS_PER_ROUND), approve, new ToolContext(notify, thousandths), exposure, read);
                results.AddRange(batch);

                if (onTool is not null) {
                    foreach (ToolResult result in batch) {
                        await onTool(result);
                    }
                }
            }

            //a round that only called loaders of what is loaded counts too, or it could go on without end
            if (results.Count > 0 || !stopped) {
                toolRounds++;
            }

            foreach (string source in read) {
                if (!exposure.Contains(source)) {
                    exposure.Add(source);
                }
            }

            //Stopped, the calls that did not run say so: providers want a result for every call of the round, in their order
            ToolResult[] unrun = calls.Skip(results.Count).Select(call => new ToolResult(call.Name, call.Arguments, STOPPED_RESULT, Guid.NewGuid().ToString())).ToArray();
            Queue<ToolResult> answers = new Queue<ToolResult>([.. results, .. unrun]);
            AppendToolMessages(type, requestMessages, reply, reply.Calls.Select(call => IsLoader(call, groups)
                ? new ToolResult(call.Name, call.Arguments, stopped ? STOPPED_RESULT : LOADED_RESULT)
                : answers.Dequeue()).ToArray(), screenshots);

            if (stopped) {
                WithoutTools();
            }
            else {
                //The groups of the tools that ran are loaded for the next round.
                Load(results.Select(result => authorizedTools.First(tool => tool.Name == result.Name).Group));
                if (loaded.Count != loadedBefore) {
                    OfferTools();
                }
            }

            if (!String.IsNullOrWhiteSpace(reply.Text)) {
                separate = true;
            }

            if (onTool is not null) {
                foreach (ToolResult result in unrun) await onTool(result);
            }
        }
    }

    private static ProviderReply ParseProviderReply(string type, JsonElement root) {
        string text = null;
        string reasoningText = null;
        object assistantContent = null;
        List<ToolCall> calls = new List<ToolCall>();

        if (IsOpenAiCompatible(type) && root.TryGetProperty("choices", out JsonElement choices) && choices.ValueKind == JsonValueKind.Array && choices.GetArrayLength() > 0) {
            JsonElement message = choices[0].GetProperty("message");
            text = GetString(message, "content") ?? GetString(message, "refusal");
            reasoningText = ReadReasoningText(message);
            calls.AddRange(ReadToolCalls(message));
        }
        else if (type == "openai" && root.TryGetProperty("output", out JsonElement output) && output.ValueKind == JsonValueKind.Array) {
            JsonElement[] items = output.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.Object).ToArray();
            assistantContent = ResponseInputItems(items);
            text = String.Join("\n", items
                .Where(item => GetString(item, "type") == "message" && item.TryGetProperty("content", out JsonElement parts) && parts.ValueKind == JsonValueKind.Array)
                .SelectMany(item => item.GetProperty("content").EnumerateArray())
                .Select(part => GetString(part, "text") ?? GetString(part, "refusal"))
                .Where(part => part is not null));
            calls.AddRange(ReadResponseCalls(items));
        }
        else if (type == "anthropic" && root.TryGetProperty("content", out JsonElement content) && content.ValueKind == JsonValueKind.Array) {
            assistantContent = content.Clone();
            text = String.Join("\n", content.EnumerateArray().Where(block => GetString(block, "type") == "text").Select(block => GetString(block, "text")));
            reasoningText = String.Join("\n\n", content.EnumerateArray().Where(block => GetString(block, "type") == "thinking").Select(block => GetString(block, "thinking")));
            calls.AddRange(content.EnumerateArray().Where(block => GetString(block, "type") == "tool_use").Select(block => new ToolCall(GetToolCallId(block), GetString(block, "name"), block.GetProperty("input").GetRawText())));
        }
        else if (type == "ollama" && root.TryGetProperty("message", out JsonElement ollamaMessage)) {
            text = GetString(ollamaMessage, "content");
            reasoningText = ReadReasoningText(ollamaMessage);
            calls.AddRange(ReadToolCalls(ollamaMessage));
        }

        return new ProviderReply(text, calls, assistantContent, reasoningText);
    }

    //Screenshots go with the results, in the provider's format, and only the newest round's: the screen has changed since the others,
    //and each takes the room of a lot of text. shown holds the messages with the earlier ones, and the same messages without them.
    private static void AppendToolMessages(string type, List<object> messages, ProviderReply reply, ToolResult[] results, List<(int index, object plain)> shown) {
        Frame[] screenshots = results.Where(result => result.Screenshot is not null).Select(result => result.Screenshot).ToArray();
        if (screenshots.Length > 0) {
            foreach ((int index, object plain) in shown) {
                messages[index] = plain;
            }
            shown.Clear();
        }

        //Other providers but OpenAI take images only in a user message, after the results.
        void AddScreenshots() {
            if (screenshots.Length == 0) return;
            shown.Add((messages.Count, new Message("user", screenshots.Length == 1 ? "[An earlier screenshot, left out]" : "[Earlier screenshots, left out]")));
            messages.Add(WithFrames(type, new Message("user", screenshots.Length == 1 ? "The screenshot from the tool call." : "The screenshots from the tool calls, in their order."), screenshots));
        }

        if (type == "anthropic") {
            //Return the assistant blocks unchanged, thinking blocks must keep their signatures.
            messages.Add(new { role = "assistant", content = reply.AssistantContent });

            object Results(bool images) => new {
                role = "user",
                content = reply.Calls.Select((call, i) => new {
                    type = "tool_result",
                    tool_use_id = call.Id,
                    content = images && results[i].Screenshot is Frame frame ? new object[] { new { type = "text", text = results[i].Result }, AnthropicImage(frame) } : (object)results[i].Result
                }).ToArray()
            };

            if (screenshots.Length > 0) {
                shown.Add((messages.Count, Results(false)));
            }
            messages.Add(Results(true));
        }
        else if (type == "openai") {
            //Return the output items, the reasoning that led to the calls goes with them.
            messages.AddRange((object[])reply.AssistantContent);

            object Output(int i, bool images) => new {
                type    = "function_call_output",
                call_id = reply.Calls[i].Id,
                output  = images && results[i].Screenshot is Frame frame ? new object[] { new { type = "input_text", text = results[i].Result }, OpenAiImage(frame) } : (object)results[i].Result
            };

            for (int i = 0; i < reply.Calls.Count; i++) {
                if (results[i].Screenshot is not null) {
                    shown.Add((messages.Count, Output(i, false)));
                }
                messages.Add(Output(i, true));
            }
        }
        else if (IsOpenAiCompatible(type)) {
            messages.Add(new {
                role = "assistant",
                content = reply.Text,
                tool_calls = reply.Calls.Select(call => new { id = call.Id, type = "function", function = new { name = call.Name, arguments = call.Arguments } }).ToArray()
            });
            messages.AddRange(reply.Calls.Select((call, i) => new { role = "tool", tool_call_id = call.Id, name = call.Name, content = results[i].Result }));
            AddScreenshots();
        }
        else {
            Dictionary<string, object> assistant = new Dictionary<string, object> {
                ["role"] = "assistant",
                ["tool_calls"] = reply.Calls.Select((call, index) => new { type = "function", function = new { index, name = call.Name, arguments = JsonElement.Parse(call.Arguments) } }).ToArray()
            };

            if (!String.IsNullOrEmpty(reply.Text)) {
                assistant["content"] = reply.Text;
            }

            if (!String.IsNullOrEmpty(reply.Thinking)) {
                assistant["thinking"] = reply.Thinking;
            }

            messages.Add(assistant);
            messages.AddRange(reply.Calls.Select((call, i) => new { role = "tool", tool_name = call.Name, content = results[i].Result }));
            AddScreenshots();
        }
    }

    private static string ReadReasoningText(JsonElement message) {
        foreach (string field in reasoningTextFields) {
            string value = GetString(message, field);
            if (!String.IsNullOrEmpty(value)) return value;
        }

        return null;
    }

    private static async Task<ProviderReply> ReadReplyStreamAsync(string type, StreamReader reader, Func<string, Task> onText, CancellationToken token, string key, Func<string, Task> onReasoning, UsageReader usage = null) {
        StringBuilder text = new StringBuilder();
        StringBuilder thinking = new StringBuilder();
        StringBuilder eventData = new StringBuilder();
        Dictionary<int, ToolCallBuilder> openAiCalls = new Dictionary<int, ToolCallBuilder>();
        Dictionary<int, AnthropicBlock> anthropicBlocks = new Dictionary<int, AnthropicBlock>();
        Dictionary<int, JsonElement> responseItems = new Dictionary<int, JsonElement>(); //OpenAI's output items, by their index
        List<ToolCall> calls = new List<ToolCall>();

        bool completed = false;
        bool hasTextBlock = false;
        bool hasThinkingBlock = false;

        while (!completed) {
            string line = await reader.ReadLineAsync(token);
            if (line is null) break;

            string data;
            if (type == "ollama") {
                if (String.IsNullOrWhiteSpace(line)) continue;
                data = line;
            }
            else {
                //SSE events may span multiple data lines; comments and other fields carry no text.
                if (line.StartsWith("data:", StringComparison.Ordinal)) {
                    if (eventData.Length > 0) {
                        eventData.Append('\n');
                    }

                    string value = line[5..];
                    eventData.Append(value.StartsWith(' ') ? value[1..] : value);
                }

                if (line.Length != 0 || eventData.Length == 0) continue;
                data = eventData.ToString();
                eventData.Clear();
            }

            if (IsOpenAiCompatible(type) && data == "[DONE]") {
#if DEBUG
                LogProviderChatJson(data, true);
#endif
                completed = true;
                continue;
            }

            using JsonDocument doc = JsonDocument.Parse(data);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) {
                throw new JsonException("Invalid stream event");
            }

            if (IsProviderError(root)) {
                throw new InvalidOperationException(ReadProviderError(type, null, root, key));
            }
#if DEBUG
            LogProviderChatJson(data, true);
#endif
            usage?.Read(root);

            string delta = null;
            string reasoningDelta = null;
            if (IsOpenAiCompatible(type) && root.TryGetProperty("choices", out JsonElement choices) && choices.ValueKind == JsonValueKind.Array && choices.GetArrayLength() > 0 &&
                choices[0].TryGetProperty("delta", out JsonElement change) && change.ValueKind == JsonValueKind.Object) {
                delta = GetString(change, "content") ?? GetString(change, "refusal");
                reasoningDelta = ReadReasoningText(change);

                if (change.TryGetProperty("tool_calls", out JsonElement toolCalls) && toolCalls.ValueKind == JsonValueKind.Array) {
                    foreach (JsonElement toolCall in toolCalls.EnumerateArray()) {
                        string id = GetString(toolCall, "id");
                        bool hasFunction = toolCall.TryGetProperty("function", out JsonElement function) && function.ValueKind == JsonValueKind.Object;
                        string name = hasFunction ? GetString(function, "name") : null;

                        int index = toolCall.TryGetProperty("index", out JsonElement indexValue) && indexValue.TryGetInt32(out int parsedIndex)
                            ? parsedIndex
                            : FindToolCallIndex(openAiCalls, id, name);

                        if (!openAiCalls.TryGetValue(index, out ToolCallBuilder builder)) {
                            openAiCalls[index] = builder = new ToolCallBuilder();
                        }

                        if (!String.IsNullOrWhiteSpace(id)) builder.Id = id;
                        if (!String.IsNullOrEmpty(name)) builder.Name = name;
                        if (hasFunction) builder.Arguments.Append(GetString(function, "arguments"));
                    }
                }
            }
            else if (type == "anthropic") {
                string eventType = GetString(root, "type");
                int index = root.TryGetProperty("index", out JsonElement indexValue) && indexValue.TryGetInt32(out int parsedIndex)
                    ? parsedIndex
                    : anthropicBlocks.Count == 0 ? 0 : anthropicBlocks.Keys.Max() + (eventType == "content_block_start" ? 1 : 0);
                anthropicBlocks.TryGetValue(index, out AnthropicBlock contentBlock);

                if (eventType == "content_block_start" && root.TryGetProperty("content_block", out JsonElement block) && block.ValueKind == JsonValueKind.Object) {
                    anthropicBlocks[index] = new AnthropicBlock(block);

                    switch (GetString(block, "type")) {
                        case "text":
                            delta = (hasTextBlock ? "\n" : String.Empty) + GetString(block, "text");
                            hasTextBlock = true;
                            break;

                        case "thinking":
                            reasoningDelta = (hasThinkingBlock ? "\n\n" : String.Empty) + GetString(block, "thinking");
                            hasThinkingBlock = true;
                            break;
                    }
                }
                else if (eventType == "content_block_delta" && root.TryGetProperty("delta", out JsonElement blockDelta) && blockDelta.ValueKind == JsonValueKind.Object) {
                    switch (GetString(blockDelta, "type")) {
                        case "text_delta":
                            delta = GetString(blockDelta, "text");
                            contentBlock?.Content.Append(delta);
                            break;

                        case "thinking_delta":
                            reasoningDelta = GetString(blockDelta, "thinking");
                            contentBlock?.Content.Append(reasoningDelta);
                            break;

                        case "input_json_delta":
                            contentBlock?.Content.Append(GetString(blockDelta, "partial_json"));
                            break;

                        case "signature_delta":
                            contentBlock?.Properties["signature"] = GetString(blockDelta, "signature");
                            break;
                    }
                }
                else if (eventType == "content_block_stop" && contentBlock?.Type == "tool_use") {
                    calls.Add(new ToolCall(contentBlock.Id ?? Guid.NewGuid().ToString(), contentBlock.Name, contentBlock.Arguments));
                }

                completed = eventType == "message_stop";
            }
            else if (type == "openai") {
                switch (GetString(root, "type")) {
                    case "response.content_part.added":
                        //Separate the text of the reply's parts, as the text blocks of Anthropic's.
                        if (root.TryGetProperty("part", out JsonElement part) && part.ValueKind == JsonValueKind.Object && GetString(part, "type") is "output_text" or "refusal") {
                            if (hasTextBlock) delta = "\n";
                            hasTextBlock = true;
                        }
                        break;

                    case "response.output_text.delta":
                    case "response.refusal.delta":
                        delta = GetString(root, "delta");
                        break;

                    case "response.output_item.done":
                        if (root.TryGetProperty("item", out JsonElement item) && item.ValueKind == JsonValueKind.Object) {
                            int index = root.TryGetProperty("output_index", out JsonElement indexValue) && indexValue.TryGetInt32(out int parsedIndex)
                                ? parsedIndex
                                : responseItems.Count == 0 ? 0 : responseItems.Keys.Max() + 1;
                            responseItems[index] = item.Clone();
                        }
                        break;

                    case "response.completed":
                    case "response.incomplete": //stopped at the token limit, what it wrote is the reply
                        completed = true;
                        break;

                    case "response.failed":
                        throw new InvalidOperationException(ReadProviderError(type, null, root.TryGetProperty("response", out JsonElement failed) ? failed : root, key));
                }
            }
            else if (type == "ollama") {
                if (root.TryGetProperty("message", out JsonElement message) && message.ValueKind == JsonValueKind.Object) {
                    delta = GetString(message, "content");
                    reasoningDelta = ReadReasoningText(message);
                    calls.AddRange(ReadToolCalls(message));
                }

                completed = root.TryGetProperty("done", out JsonElement done) && done.ValueKind == JsonValueKind.True;
            }

            if (!String.IsNullOrEmpty(reasoningDelta)) {
                thinking.Append(reasoningDelta);
                if (onReasoning is not null) await onReasoning(reasoningDelta);
            }

            if (!String.IsNullOrEmpty(delta)) {
                text.Append(delta);
                await onText(delta);
            }
        }

        foreach (ToolCallBuilder builder in openAiCalls.OrderBy(entry => entry.Key).Select(entry => entry.Value)) {
            calls.Add(new ToolCall(builder.Id, builder.Name, builder.Arguments.Length == 0 ? "{}" : builder.Arguments.ToString()));
        }

        //An empty but complete reply is left to the caller, it may mean the model wanted a tool it was not given yet.
        if (!completed) {
            throw new JsonException("The provider returned an incomplete text response");
        }

        JsonElement[] items = responseItems.OrderBy(entry => entry.Key).Select(entry => entry.Value).ToArray();
        calls.AddRange(ReadResponseCalls(items));

        object assistantContent = type switch {
            "anthropic" => anthropicBlocks.OrderBy(entry => entry.Key).Select(entry => entry.Value.Build()).ToArray(),
            "openai"    => ResponseInputItems(items),
            _ => null
        };

        return new ProviderReply(text.ToString(), calls, assistantContent, thinking.ToString());
    }

    internal static async Task<Model[]> FetchModelsAsync(string type, string key, HttpClient client, CancellationToken token = default, string endpoint = null) {
        string address = type switch {
            "openai"    => "https://api.openai.com/v1/models",
            "xai"       => "https://api.x.ai/v1/models",
            "google"    => "https://generativelanguage.googleapis.com/v1beta/openai/models",
            "anthropic" => "https://api.anthropic.com/v1/models?limit=1000",
            "ollama"    => OllamaAddress(endpoint, "/api/tags"),
            _ => throw new ArgumentException("Unsupported agent provider", nameof(type))
        };

        Dictionary<string, Model> models = new Dictionary<string, Model>();
        HashSet<string> cursors = new HashSet<string>();
        string cursor = null;

        do {
            string url = cursor is null ? address : $"{address}&after_id={Uri.EscapeDataString(cursor)}";
            using HttpRequestMessage request = ProviderRequest(HttpMethod.Get, url, type, key);

            using HttpResponseMessage response = await client.SendAsync(request, token);
            response.EnsureSuccessStatusCode();

            using JsonDocument doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
            JsonElement root = doc.RootElement;

            foreach (JsonElement entry in root.GetProperty(type == "ollama" ? "models" : "data").EnumerateArray()) {
                string id = type == "ollama" ? GetString(entry, "model") ?? GetString(entry, "name") : GetString(entry, "id");
                if (String.IsNullOrWhiteSpace(id)) continue;
                models[id] = new Model(id, GetString(entry, "display_name") ?? id, ReadContextWindow(entry));
            }

            cursor = null;

            if (type == "anthropic" && root.TryGetProperty("has_more", out JsonElement more) && more.ValueKind == JsonValueKind.True) {
                cursor = GetString(root, "last_id");
                if (String.IsNullOrEmpty(cursor) || !cursors.Add(cursor)) {
                    throw new JsonException("Invalid model pagination cursor");
                }
            }
        } while (cursor is not null);

        return models.Values.OrderBy(model => model.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static string PathOf(string id) => Path.Join(Data.DIR_ARES_AGENTS, $"{id}.json");

    private static string Revision(Agent agent) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(agent, jsonOptions)));

    private static string ReadKey(Agent agent) => String.IsNullOrEmpty(agent.Secret) ? String.Empty : Encoding.UTF8.GetString(Cryptography.Decrypt(Convert.FromBase64String(agent.Secret), Configuration.DB_KEY, Configuration.DB_KEY_IV));

    private static string OllamaAddress(string endpoint, string path) =>
        $"{NormalizeEndpoint(endpoint ?? "http://localhost:11434") ?? throw new ArgumentException("Invalid Ollama server URL")}{path}";

    private static HttpRequestMessage ProviderRequest(HttpMethod method, string address, string type, string key) {
        HttpRequestMessage request = new HttpRequestMessage(method, address);
        if (!String.IsNullOrEmpty(key)) {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        }

        if (type == "anthropic") {
            request.Headers.Add("anthropic-version", "2026-10-21");
        }

        return request;
    }

    internal static string NormalizeEndpoint(string endpoint) =>
        endpoint is not null && endpoint.Length <= 2048 && Uri.TryCreate(endpoint.Trim(), UriKind.Absolute, out Uri uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) && !String.IsNullOrEmpty(uri.Host)
            && uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0 ? uri.AbsoluteUri.TrimEnd('/') : null;

    private static Agent ReadAgent(string id) {
        if (id is null) return null;

        try {
            string path = PathOf(id);
            if (!File.Exists(path)) return null;

            Agent agent = JsonSerializer.Deserialize<Agent>(File.ReadAllBytes(path), jsonOptions);
            return agent?.Id == id && ProviderLabel(agent.Type) is not null && !String.IsNullOrWhiteSpace(agent.Name) && (agent.Type == "ollama" ? NormalizeEndpoint(agent.Endpoint) is not null : !String.IsNullOrEmpty(agent.Secret)) ? agent : null;
        }
        catch (Exception ex) {
            Logger.Error(ex);
            return null;
        }
    }

    private static Agent[] ReadAgents() {
        if (!Directory.Exists(Data.DIR_ARES_AGENTS)) return [];

        return Directory.EnumerateFiles(Data.DIR_ARES_AGENTS, "*.json")
            .Select(path => Guid.TryParse(Path.GetFileNameWithoutExtension(path), out Guid guid) ? ReadAgent(guid.ToString()) : null)
            .Where(agent => agent is not null)
            .OrderBy(agent => agent.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static string RequestId(HttpListenerContext ctx) {
        Dictionary<string, string> parameters = Listener.ParseQuery(ctx);
        return parameters is not null && parameters.TryGetValue("id", out string id) && Guid.TryParse(id, out Guid guid) ? guid.ToString() : null;
    }

    private static string GetString(JsonElement root, string name) =>
        root.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static byte[] Error(string message) => JsonSerializer.SerializeToUtf8Bytes(new { error = message });

    private static JsonDocument ReadJsonBody(HttpListenerContext ctx, int limit = MAX_PAYLOAD) {
        if (ctx.Request.ContentLength64 > limit) return null;

        using StreamReader reader = new StreamReader(ctx.Request.InputStream, ctx.Request.ContentEncoding);
        char[] buffer = new char[limit + 1];
        int count = reader.ReadBlock(buffer, 0, buffer.Length);

        if (count == 0 || count > limit) return null;

        try {
            return JsonDocument.Parse(new string(buffer, 0, count));
        }
        catch (JsonException) {
            return null;
        }
    }
}
