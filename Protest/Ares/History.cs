using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Protest.Http;

namespace Protest.Ares;

internal static partial class Core {
    //A window the user attached to their message: the tool that works in it, a remote desktop's protocol, and what it is connected to.
    internal sealed record AttachedConnection(string Tool, string Kind = null, string Target = null);
    internal sealed record HistoryMessage(string Id, string Role, string Content, long Time, string Status, string RequestId, string Agent = null, string AgentName = null, string Provider = null, string Model = null, string Reasoning = null, string Error = null, string ReasoningText = null, ToolResult[] Tools = null, int? Screenshots = null, TokenUsage Usage = null, AttachedConnection[] Connections = null, long? Context = null);
    //Autonomous: the conversation runs tools without asking, otherwise it asks before each one.
    internal sealed record Conversation(int SchemaVersion, string Id, string Owner, string Title, long CreatedAt, long UpdatedAt, int Revision, HistoryMessage[] Messages, bool? Autonomous = null);
    internal sealed record HistoryTurn(Conversation Conversation, string RequestId, string Text, long Time, string Agent = null, string AgentName = null, string Model = null, string Reasoning = null, int Screenshots = 0, AttachedConnection[] Connections = null) {
        internal StringBuilder Response { get; } = new StringBuilder();
        internal StringBuilder ReasoningText { get; } = new StringBuilder();
        internal List<ToolResult> Tools { get; } = new List<ToolResult>();
        internal List<ToolApproval> Approvals { get; } = new List<ToolApproval>();
        internal Dictionary<string, TaskCompletionSource<bool>> Answers { get; } = new Dictionary<string, TaskCompletionSource<bool>>();
        internal CancellationTokenSource Generation { get; } = new CancellationTokenSource();
        internal CancellationTokenSource Deletion { get; } = new CancellationTokenSource(); //what runs beside the response, such as its title
        internal TaskCompletionSource Ended { get; } = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool Deleted { get; set; } //the user deleted the conversation while it answered: the response stops, and is not saved
        internal bool Saved { get; set; }
        internal bool Autonomous { get; set; } //the conversation's mode, which can change while it answers
        internal bool AllowRest { get; set; } //the user allowed the rest of this response: its calls run without asking, but for the ones that send a credential
        internal TokenUsage Usage { get; set; } //of the API calls of this response so far
        internal long? Context { get; set; } //the tokens of its last API call, its input and output: as much of the model's context window
        internal string Title { get; set; } //the title given to the conversation while it answers, the user's or the summarized one, which it is saved with
    }
    internal sealed record PendingResponse(string RequestId, string Text, long Time, string Agent, string AgentName, string Model, string Reasoning, string Response, string ReasoningText, ToolResult[] Tools, ToolApproval[] Approvals, int? Screenshots = null, TokenUsage Usage = null, AttachedConnection[] Connections = null, long? Context = null);
    internal sealed record HistoryState(Conversation Conversation, PendingResponse Pending);
    internal sealed record HistoryMatch(Conversation Conversation, string Snippet);

    private sealed record HistoryEntry(string Id, string Title, long CreatedAt, long UpdatedAt, int Revision, bool Pending, bool Waiting,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string Snippet = null);

    private static HistoryEntry ListEntry(string owner, Conversation value, string snippet = null) =>
        new HistoryEntry(value.Id, value.Title, value.CreatedAt, value.UpdatedAt, value.Revision, history.IsActive(owner, value.Id), history.IsWaiting(owner, value.Id), snippet);

    //A message without images leaves the count out.
    private static int? ScreenshotCount(HistoryTurn turn) => turn.Screenshots > 0 ? turn.Screenshots : null;

    internal const int MAX_TITLE_LENGTH = 80;

    //A conversation's title: one line, without control characters, of at most MAX_TITLE_LENGTH characters, not cut within a character.
    internal static string ConversationTitle(string text) {
        string title = Regex.Replace(text ?? String.Empty, @"[\s\p{Cc}]+", " ").Trim();
        if (title.Length <= MAX_TITLE_LENGTH) return title;

        return title[..(Char.IsHighSurrogate(title[MAX_TITLE_LENGTH - 1])
            ? MAX_TITLE_LENGTH - 1
            : MAX_TITLE_LENGTH)].TrimEnd();
    }

    internal const int MAX_SEARCH_LENGTH = 256;
    private const int SNIPPET_LEAD = 24;    //characters of a snippet before its match
    private const int SNIPPET_LENGTH = 120;

    private const CompareOptions SEARCH_OPTIONS = CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace;

    private static int SearchIndex(string text, string word) {
        for (int from = 0; from < text.Length;) {
            int index = CultureInfo.InvariantCulture.CompareInfo.IndexOf(text, word, from, SEARCH_OPTIONS);
            if (index < 0) return -1;
            if (index == 0 || !Char.IsLetterOrDigit(text[index - 1])) return index;
            from = index + 1;
        }

        return -1;
    }

    private static string SearchText(HistoryMessage message) =>
        Regex.Replace(message.Role == "user" ? WithFileNames(message.Content) : message.Content, @"\s+", " ").Trim();

    private static string Snippet(IEnumerable<string> texts, string[] words) {
        foreach (string text in texts) {
            int index = words.Select(word => SearchIndex(text, word)).Where(i => i >= 0).DefaultIfEmpty(-1).Min();
            if (index < 0) continue;

            //from the start of the text when the match is near it
            int start = index <= SNIPPET_LEAD * 2 ? 0 : index - SNIPPET_LEAD;
            if (start > 0) {
                int space = text.IndexOf(' ', start, index - start);
                if (space >= 0) start = space + 1;
            }

            int end = Math.Min(text.Length, start + SNIPPET_LENGTH);
            if (end < text.Length) {
                int space = text.LastIndexOf(' ', end, end - index);
                if (space > index) end = space;
            }

            //not within a character
            if (start > 0 && Char.IsLowSurrogate(text[start])) start++;
            if (end < text.Length && Char.IsLowSurrogate(text[end])) end--;

            return $"{(start > 0 ? "…" : String.Empty)}{text[start..end]}{(end < text.Length ? "…" : String.Empty)}";
        }

        return null;
    }

    internal static readonly HistoryStore history = new HistoryStore(Data.DIR_ARES_HISTORY);

    internal sealed class HistoryStore(string directory) {
        private readonly Lock gate = new Lock();
        private readonly Dictionary<string, HistoryTurn> active = new Dictionary<string, HistoryTurn>();
        private static string OwnerKey(string owner) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(owner)));
        private string OwnerPath(string owner) => Path.Join(directory, OwnerKey(owner));
        private string FilePath(string owner, string id) => Path.Join(OwnerPath(owner), $"{Guid.Parse(id):D}.json");
        private static string Key(string owner, string id) => $"{OwnerKey(owner)}/{id}";

        //The response a conversation is giving, but for one the user deleted, which is only ending. Callers hold the gate.
        private bool TryGetLive(string owner, string id, out HistoryTurn turn) =>
            active.TryGetValue(Key(owner, id), out turn) && !turn.Deleted;

        private Conversation Read(string owner, string id) {
            if (String.IsNullOrEmpty(owner) || !Guid.TryParse(id, out Guid guid)) return null;

            string path = FilePath(owner, guid.ToString());
            if (!File.Exists(path)) return null;

            if (new FileInfo(path).Length > 8 * 1024 * 1024) throw new IOException("Conversation exceeds the history size limit");

            Conversation conversation = JsonSerializer.Deserialize<Conversation>(File.ReadAllBytes(path), jsonOptions);
            if (conversation is null || conversation.SchemaVersion != 1 || conversation.Owner != owner || conversation.Id != guid.ToString() || conversation.Revision < 1 || conversation.Messages is null) {
                throw new JsonException("Invalid conversation file");
            }

            for (int i = 0; i < conversation.Messages.Length; i++) {
                if (conversation.Messages[i] is null || conversation.Messages[i].Role is not ("user" or "assistant") || conversation.Messages[i].Content is null || conversation.Messages[i].Status is not ("completed" or "interrupted")){
                    throw new JsonException("Invalid conversation messages");
                }

                if (conversation.Messages[i].Tools?.Any(tool => tool?.Name is null || tool.Arguments is null || tool.Result is null) == true) {
                    throw new JsonException("Invalid conversation tool results");
                }
            }

            return conversation;
        }

        internal Conversation Get(string owner, string id) {
            lock (gate) {
                return Read(owner, id);
            }
        }

        internal HistoryState GetState(string owner, string id) {
            if (String.IsNullOrEmpty(owner) || !Guid.TryParse(id, out Guid guid)) return null;
            lock (gate) {
                if (TryGetLive(owner, guid.ToString(), out HistoryTurn turn)) {
                    return new HistoryState(turn.Conversation with { Title = turn.Title ?? turn.Conversation.Title, Autonomous = turn.Autonomous ? true : null }, new PendingResponse(turn.RequestId, turn.Text, turn.Time, turn.Agent, turn.AgentName, turn.Model, turn.Reasoning, turn.Response.ToString(), turn.ReasoningText.ToString(), turn.Tools.ToArray(), turn.Approvals.ToArray(), ScreenshotCount(turn), turn.Usage, turn.Connections, turn.Context));
                }
                Conversation value = Read(owner, guid.ToString());
                return value is null ? null : new HistoryState(value, null);
            }
        }

        internal bool IsActive(string owner, string id) {
            if (String.IsNullOrEmpty(owner) || !Guid.TryParse(id, out Guid guid)) return false;
            lock (gate) {
                return TryGetLive(owner, guid.ToString(), out _);
            }
        }

        //Whether the conversation's answer waits for the user to allow or deny a tool call.
        internal bool IsWaiting(string owner, string id) {
            if (String.IsNullOrEmpty(owner) || !Guid.TryParse(id, out Guid guid)) return false;
            lock (gate) {
                return TryGetLive(owner, guid.ToString(), out HistoryTurn turn) && turn.Approvals.Any(approval => approval.Allowed is null);
            }
        }

        internal bool Stop(string owner, string id, string requestId) {
            if (String.IsNullOrEmpty(owner) || !Guid.TryParse(id, out Guid conversation) || !Guid.TryParse(requestId, out Guid request)) return false;

            lock (gate) {
                if (!TryGetLive(owner, conversation.ToString(), out HistoryTurn turn) || turn.RequestId != request.ToString() || turn.Saved) return false;
                turn.Generation.Cancel();
                return true;
            }
        }

        //Callers hold the gate. A turn is current from Begin until Release.
        private bool IsCurrent(HistoryTurn turn) =>
            active.TryGetValue(Key(turn.Conversation.Owner, turn.Conversation.Id), out HistoryTurn activeTurn) && ReferenceEquals(activeTurn, turn);

        private void RequireCurrent(HistoryTurn turn) {
            if (!IsCurrent(turn)) throw new InvalidOperationException("This conversation is not active");
        }

        internal void Append(HistoryTurn turn, string text) {
            lock (gate) {
                RequireCurrent(turn);
                turn.Response.Append(text);
            }
        }

        internal void AppendReasoning(HistoryTurn turn, string text) {
            lock (gate) {
                RequireCurrent(turn);
                turn.ReasoningText.Append(text);
            }
        }

        //A tool's result takes the place of its approval, at once, so a reload never shows both or neither.
        internal void AppendTool(HistoryTurn turn, ToolResult tool) {
            lock (gate) {
                RequireCurrent(turn);
                turn.Tools.Add(tool);
                if (tool.Id is not null) turn.Approvals.RemoveAll(approval => approval.Id == tool.Id);
            }
        }

        //Adds an API call's usage to the response's, keeps the call's tokens as the context it filled, and returns the response's usage so far.
        //It never throws: it runs when a call ends, failed or not.
        internal TokenUsage AddUsage(HistoryTurn turn, TokenUsage usage) {
            lock (gate) {
                if (usage is not null) turn.Context = usage.Total;
                return turn.Usage += usage;
            }
        }

        //The approval stays with the turn while the call waits for the user, so a reload shows it again.
        //Returns null for a call the user already allowed with the rest of the response: nothing to ask.
        internal Task<bool> RequestApproval(HistoryTurn turn, ToolApproval approval) {
            lock (gate) {
                RequireCurrent(turn);
                if (turn.AllowRest && AllowsRest(approval)) return null;
                TaskCompletionSource<bool> answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                turn.Approvals.Add(approval);
                turn.Answers[approval.Id] = answer;
                return answer.Task;
            }
        }

        //Only the owner of the conversation can answer, and each approval only once.
        //rest allows the call and the rest of the response: the calls that wait and the ones to come, in either mode. Not whether to keep going
        //after many rounds of tools, nor a call that sends a credential to a host outside the devices database, which the user sees one by one.
        internal bool Approve(string owner, string id, string requestId, string approvalId, bool allow, bool rest = false) {
            if (String.IsNullOrEmpty(owner) || !Guid.TryParse(id, out Guid conversation) || !Guid.TryParse(requestId, out Guid request) || String.IsNullOrEmpty(approvalId)) return false;

            lock (gate) {
                if (!TryGetLive(owner, conversation.ToString(), out HistoryTurn turn) || turn.RequestId != request.ToString() || turn.Saved) return false;
                if (!rest) return Answer(turn, approvalId, allow);

                ToolApproval answered = turn.Approvals.FirstOrDefault(approval => approval.Id == approvalId && approval.Allowed is null);
                if (!allow || answered is null || !AllowsRest(answered)) return false;

                turn.AllowRest = true;
                foreach (ToolApproval approval in turn.Approvals.Where(approval => approval.Allowed is null && AllowsRest(approval)).ToArray()) Answer(turn, approval.Id, true);
                return true;
            }
        }

        //The calls that allowing the rest of a response allows.
        internal static bool AllowsRest(ToolApproval approval) => approval.Name != KEEP_GOING && !approval.Credential;

        //A conversation's mode is saved with it, and applies to the response it is giving at once: autonomous answers the calls that wait,
        //but not whether to keep going after many rounds of tools, nor a call that waits for the user in either mode, such as one that sends
        //a vault credential to a host. A conversation that is not saved yet takes it with its first message.
        internal bool SetMode(string owner, string id, bool autonomous) {
            if (String.IsNullOrEmpty(owner) || !Guid.TryParse(id, out Guid guid)) return false;
            string conversationId = guid.ToString();
            bool found = false;

            lock (gate) {
                if (TryGetLive(owner, conversationId, out HistoryTurn turn) && !turn.Saved) {
                    turn.Autonomous = autonomous;
                    if (autonomous) {
                        foreach (ToolApproval approval in turn.Approvals.Where(approval => approval.Allowed is null && approval.Name != KEEP_GOING && !approval.Always).ToArray()) Answer(turn, approval.Id, true);
                    }
                    found = true;
                }

                Conversation saved = Read(owner, conversationId);
                if (saved is not null) {
                    if (saved.Autonomous != (autonomous ? true : null)) Write(saved with { Autonomous = autonomous ? true : null });
                    found = true;
                }
            }

            return found;
        }

        //The user's title for a conversation, also while it answers: the response is saved with it, and a conversation that is not saved
        //yet takes it with its first message. Not a new revision, nor an update: its messages and its place in the list stay.
        //Returns the title as kept, or null when the owner has no such conversation.
        internal string Rename(string owner, string id, string title) {
            if (String.IsNullOrEmpty(owner) || !Guid.TryParse(id, out Guid guid)) return null;
            title = ConversationTitle(title);
            if (title.Length == 0) throw new ArgumentException("Give the conversation a title.");

            string conversationId = guid.ToString();
            bool found = false;

            lock (gate) {
                if (TryGetLive(owner, conversationId, out HistoryTurn turn) && !turn.Saved) {
                    turn.Title = title;
                    found = true;
                }

                Conversation saved = Read(owner, conversationId);
                if (saved is not null) {
                    if (saved.Title != title) Write(saved with { Title = title });
                    found = true;
                }
            }

            return found ? title : null;
        }

        //A title summarized from a conversation's first message takes the place of the one cut from it, unless the user renamed the
        //conversation in the meantime: on the response that answers, which is saved with it, and on the saved conversation, which a later
        //response may answer already. Not a new revision, nor an update. first is the turn of the first message.
        internal bool Summarize(HistoryTurn first, string title) {
            title = ConversationTitle(title);
            if (title.Length == 0) return false;

            string owner = first.Conversation.Owner, id = first.Conversation.Id, cut = first.Conversation.Title;
            bool summarized = false;

            lock (gate) {
                if (TryGetLive(owner, id, out HistoryTurn turn) && !turn.Saved && turn.Title is null && turn.Conversation.Title == cut) {
                    turn.Title = title;
                    summarized = true;
                }

                Conversation saved = Read(owner, id);
                if (saved is not null && saved.Title == cut) {
                    Write(saved with { Title = title });
                    summarized = true;
                }
            }

            return summarized;
        }

        internal bool Answer(HistoryTurn turn, string approvalId, bool allow) {
            lock (gate) {
                int index = turn.Approvals.FindIndex(approval => approval.Id == approvalId && approval.Allowed is null);
                if (index < 0 || !turn.Answers.Remove(approvalId, out TaskCompletionSource<bool> answer)) return false;

                turn.Approvals[index] = turn.Approvals[index] with { Allowed = allow };
                answer.TrySetResult(allow);
                return true;
            }
        }

        internal Conversation[] List(string owner) {
            lock (gate) {
                string path = OwnerPath(owner);
                Dictionary<string, Conversation> result = new Dictionary<string, Conversation>();

                foreach (string file in Directory.Exists(path) ? Directory.EnumerateFiles(path, "*.json") : []) {
                    if (!Guid.TryParse(Path.GetFileNameWithoutExtension(file), out Guid id)) continue;

                    try {
                        Conversation value = Read(owner, id.ToString());
                        if (value is not null) {
                            result[value.Id] = value;
                        }
                    }
                    catch (Exception ex) when (ex is IOException or JsonException) {
                        Logger.Error("Unable to read an A.R.E.S. history file");
                    }
                }

                foreach (HistoryTurn turn in active.Values) {
                    if (turn.Conversation.Owner == owner && !turn.Deleted) {
                        result[turn.Conversation.Id] = turn.Conversation with { Title = turn.Title ?? turn.Conversation.Title, UpdatedAt = turn.Time };
                    }
                }

                return result.Values.OrderByDescending(value => value.UpdatedAt).ThenBy(value => value.Id).ToArray();
            }
        }

        internal HistoryMatch[] Search(string owner, string query) {
            string[] words = query.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
            List<HistoryMatch> matches = new List<HistoryMatch>();

            foreach (Conversation conversation in List(owner)) {
                string[] texts = conversation.Messages.Select(SearchText).ToArray();
                if (words.All(word => SearchIndex(conversation.Title ?? String.Empty, word) >= 0 || texts.Any(text => SearchIndex(text, word) >= 0))) {
                    matches.Add(new HistoryMatch(conversation, Snippet(texts, words)));
                }
            }

            return matches.ToArray();
        }

        //screenshots is how many images came with the text: they are not saved, the conversation only says they were there.
        internal HistoryTurn Begin(string owner, string id, int revision, string requestId, string text, string agent = null, string agentName = null, string model = null, string reasoning = null, int screenshots = 0, bool autonomous = false, AttachedConnection[] connections = null) {
            if (String.IsNullOrEmpty(owner) || !Guid.TryParse(requestId, out Guid request)) {
                throw new ArgumentException("Invalid history request");
            }

            lock (gate) {
                Conversation conversation = id is null ? null : Read(owner, id);
                if (conversation is null) {
                    if (revision != 0 || (id is not null && !Guid.TryParse(id, out _))) throw new InvalidOperationException("Conversation not found");
                    long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    string title = ConversationTitle(WithoutFiles(text));
                    if (title.Length == 0 && screenshots > 0) title = ImageCount(screenshots);
                    if (title.Length == 0) title = ConversationTitle(String.Join(", ", FileNames(text)));
                    conversation = new Conversation(1, id is null ? Guid.NewGuid().ToString() : Guid.Parse(id).ToString(), owner, title, now, now, 0, []);
                }
                else if (conversation.Revision != revision) {
                    throw new InvalidOperationException("This conversation changed. Reopen it from History before sending another message.");
                }

                if (conversation.Messages.Any(message => message.RequestId == request.ToString())) {
                    throw new InvalidOperationException("This message is already saved. Reopen the conversation from History.");
                }

                string key = Key(owner, conversation.Id);
                if (active.TryGetValue(key, out HistoryTurn ending)) {
                    throw new InvalidOperationException(ending.Deleted ? "This conversation was deleted. Start a new conversation." : "A response is already being generated for this conversation.");
                }

                HistoryTurn turn = new HistoryTurn(conversation, request.ToString(), text, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), agent, agentName, model, reasoning, screenshots, connections is { Length: > 0 } ? connections : null) { Autonomous = autonomous };
                active.Add(key, turn);

                return turn;
            }
        }

        //Null for a response whose conversation the user deleted: nothing is saved.
        internal Conversation Complete(HistoryTurn turn, string text, string status, string agent, string agentName, string provider, string model, string reasoning, string error = null) {
            lock (gate) {
                if (turn.Deleted) return null;
                Conversation previous = turn.Conversation;
                Conversation current = Read(previous.Owner, previous.Id);

                if ((current?.Revision ?? 0) != previous.Revision) throw new InvalidOperationException("Conversation changed while the response was generated");
                RequireCurrent(turn);
                if (status is not ("completed" or "interrupted")) throw new ArgumentException("Invalid conversation status");

                if (turn.Generation.IsCancellationRequested) {
                    status = "interrupted";
                    error = "Response stopped.";
                }

                long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                HistoryMessage user = new HistoryMessage(Guid.NewGuid().ToString(), "user", turn.Text, turn.Time, status, turn.RequestId, Screenshots: ScreenshotCount(turn), Connections: turn.Connections);
                HistoryMessage[] messages;

                if (status == "completed") {
                    HistoryMessage reply = new HistoryMessage(Guid.NewGuid().ToString(), "assistant", text, now, status, turn.RequestId, agent, agentName, provider, model, reasoning, ReasoningText: turn.ReasoningText.Length == 0 ? null : turn.ReasoningText.ToString(), Tools: turn.Tools.Count == 0 ? null : turn.Tools.ToArray(), Usage: turn.Usage, Context: turn.Context);
                    messages = [..previous.Messages, user, reply];
                }
                else {
                    //the tokens of a response that did not finish were spent all the same
                    user = user with { Agent = agent, AgentName = agentName, Provider = provider, Model = model, Reasoning = reasoning, Error = error ?? "The response was interrupted.", Usage = turn.Usage, Context = turn.Context };
                    messages = [..previous.Messages, user];
                }

                Conversation saved = previous with { Title = turn.Title ?? previous.Title, UpdatedAt = now, Revision = previous.Revision + 1, Messages = messages, Autonomous = turn.Autonomous ? true : null };
                Write(saved);
                turn.Saved = true;
                return saved;
            }
        }

        internal Conversation Branch(string owner, string id, string requestId) {
            if (!Guid.TryParse(requestId, out Guid request)) return null;
            string turnId = request.ToString();

            lock (gate) {
                Conversation source = Read(owner, id);
                if (source is null) return null;

                int index = Array.FindIndex(source.Messages, message =>
                    message.RequestId == turnId && message.Role == "assistant" && message.Status == "completed");
                if (index < 0) return null;

                long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                Conversation branch = new Conversation(1, Guid.NewGuid().ToString(), owner, ConversationTitle($"Branch: {source.Title}"),
                    now, now, 1, source.Messages[..(index + 1)], source.Autonomous);
                Write(branch);
                return branch;
            }
        }

        private void Write(Conversation conversation) {
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(conversation, jsonOptions);
            if (bytes.Length > 8 * 1024 * 1024) throw new IOException("Conversation exceeds the history size limit");

            Directory.CreateDirectory(OwnerPath(conversation.Owner));
            string path = FilePath(conversation.Owner, conversation.Id), temporary = path + $".{Guid.NewGuid():N}.tmp";

            try {
                using (FileStream stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None)) {
                    stream.Write(bytes);
                    stream.Flush(true);
                }

                File.Move(temporary, path, true);
            }
            finally {
                if (File.Exists(temporary)) File.Delete(temporary);
            }
        }

        internal void Release(HistoryTurn turn) {
            lock (gate) {
                if (IsCurrent(turn)) {
                    active.Remove(Key(turn.Conversation.Owner, turn.Conversation.Id));
                    turn.Generation.Dispose();
                }
            }
            turn.Ended.TrySetResult();
        }

        internal bool Delete(string owner, string id) => Delete(owner, id, out _);

        //A conversation that answers is deleted all the same: its response stops, and so does what runs beside it, such as its title, and
        //nothing of it is saved. ended completes once the response ended: its calls end where they wait, others as they finish.
        //It is not listed meanwhile, and its conversation can not take another message.
        internal bool Delete(string owner, string id, out Task ended) {
            ended = Task.CompletedTask;
            if (String.IsNullOrEmpty(owner) || !Guid.TryParse(id, out Guid guid)) return false;
            string conversationId = guid.ToString();

            lock (gate) {
                Conversation conversation = Read(owner, conversationId);
                bool answering = TryGetLive(owner, conversationId, out HistoryTurn turn);
                if (conversation is null && !answering) return false;

                if (answering) {
                    turn.Deleted = true;
                    turn.Deletion.Cancel();
                    turn.Generation.Cancel();
                    ended = turn.Ended.Task;
                }

                if (conversation is not null) File.Delete(FilePath(owner, conversationId));
                return true;
            }
        }

        internal int Purge(int days) {
            lock (gate) {
                if (!Directory.Exists(directory)) return 0;

                long cutoff = DateTimeOffset.UtcNow.AddDays(-Math.Max(DataRetention.MIN_DAYS, days)).ToUnixTimeMilliseconds();
                int deleted = 0;

                foreach (string folder in Directory.EnumerateDirectories(directory)) {
                    foreach (string file in Directory.EnumerateFiles(folder, "*.json")) {
                        if (!Guid.TryParse(Path.GetFileNameWithoutExtension(file), out Guid id)) continue;

                        try {
                            if (new FileInfo(file).Length > 8 * 1024 * 1024) continue;
                            Conversation value = JsonSerializer.Deserialize<Conversation>(File.ReadAllBytes(file), jsonOptions);

                            if (value is null || String.IsNullOrEmpty(value.Owner) || OwnerKey(value.Owner) != Path.GetFileName(folder)) continue;
                            value = Read(value.Owner, id.ToString());

                            if (value is null || value.UpdatedAt >= cutoff || active.ContainsKey(Key(value.Owner, value.Id))) continue;
                            File.Delete(file);
                            deleted++;
                        }
                        catch (Exception ex) when (ex is IOException or JsonException) {
                            Logger.Error("Unable to purge an A.R.E.S. history file");
                        }
                    }
                }
                return deleted;
            }
        }
    }

    public static byte[] ListHistory(HttpListenerContext ctx) {
        string owner = Auth.GetPrincipal(ctx);
        if (owner is null) return Data.CODE_NOT_FOUND.Array;

        try {
            return JsonSerializer.SerializeToUtf8Bytes(history.List(owner).Select(value => ListEntry(owner, value)), jsonOptions);
        }
        catch (Exception ex) {
            Logger.Error(ex);
            return Error("Unable to load conversation history");
        }
    }

    public static byte[] SearchHistory(HttpListenerContext ctx) {
        string owner = Auth.GetPrincipal(ctx);
        if (owner is null) return Data.CODE_NOT_FOUND.Array;

        using JsonDocument body = ReadJsonBody(ctx, 4096);
        string query = body?.RootElement.ValueKind == JsonValueKind.Object ? GetString(body.RootElement, "query")?.Trim() : null;
        if (String.IsNullOrEmpty(query) || query.Length > MAX_SEARCH_LENGTH) return Data.CODE_INVALID_ARGUMENT.Array;

        try {
            return JsonSerializer.SerializeToUtf8Bytes(history.Search(owner, query).Select(match => ListEntry(owner, match.Conversation, match.Snippet)), jsonOptions);
        }
        catch (Exception ex) {
            Logger.Error(ex);
            return Error("Unable to search conversation history");
        }
    }

    public static byte[] GetHistory(HttpListenerContext ctx) {
        string owner = Auth.GetPrincipal(ctx);
        if (owner is null) return Data.CODE_NOT_FOUND.Array;
        try {
            HistoryState state = history.GetState(owner, ctx.Request.QueryString["id"]);
            if (state is null) return Data.CODE_NOT_FOUND.Array;

            Conversation value = state.Conversation;
            return JsonSerializer.SerializeToUtf8Bytes(new { value.SchemaVersion, value.Id, value.Owner, value.Title, value.CreatedAt, value.UpdatedAt, value.Revision, value.Messages, state.Pending, autonomous = value.Autonomous == true }, jsonOptions);
        }
        catch (Exception ex) {
            Logger.Error(ex);
            return Error("Unable to load this conversation");
        }
    }

    public static byte[] StopHistory(HttpListenerContext ctx) {
        string owner = Auth.GetPrincipal(ctx);
        if (owner is null) return Data.CODE_NOT_FOUND.Array;

        return JsonSerializer.SerializeToUtf8Bytes(new { stopping = history.Stop(owner, ctx.Request.QueryString["id"], ctx.Request.QueryString["requestId"]) });
    }

    public static byte[] ApproveTool(HttpListenerContext ctx) {
        string owner = Auth.GetPrincipal(ctx);
        if (owner is null) return Data.CODE_NOT_FOUND.Array;

        string allow = ctx.Request.QueryString["allow"];
        if (allow is not ("true" or "false")) return Data.CODE_INVALID_ARGUMENT.Array;

        string rest = ctx.Request.QueryString["rest"];
        if (rest is not (null or "true" or "false") || (rest == "true" && allow != "true")) return Data.CODE_INVALID_ARGUMENT.Array;

        return JsonSerializer.SerializeToUtf8Bytes(new { answered = history.Approve(owner, ctx.Request.QueryString["id"], ctx.Request.QueryString["requestId"], ctx.Request.QueryString["call"], allow == "true", rest == "true") });
    }

    public static byte[] SetHistoryMode(HttpListenerContext ctx) {
        string owner = Auth.GetPrincipal(ctx);
        if (owner is null) return Data.CODE_NOT_FOUND.Array;

        string autonomous = ctx.Request.QueryString["autonomous"];
        if (autonomous is not ("true" or "false")) return Data.CODE_INVALID_ARGUMENT.Array;

        try {
            return JsonSerializer.SerializeToUtf8Bytes(new { saved = history.SetMode(owner, ctx.Request.QueryString["id"], autonomous == "true") });
        }
        catch (Exception ex) {
            Logger.Error(ex);
            return Error("Unable to save the conversation's mode");
        }
    }

    public static byte[] BranchHistory(HttpListenerContext ctx) {
        string owner = Auth.GetPrincipal(ctx);
        if (owner is null) return Data.CODE_NOT_FOUND.Array;

        try {
            Conversation branch = history.Branch(owner, ctx.Request.QueryString["id"], ctx.Request.QueryString["requestId"]);
            return branch is null ? Data.CODE_NOT_FOUND.Array : JsonSerializer.SerializeToUtf8Bytes(new { id = branch.Id });
        }
        catch (Exception ex) {
            Logger.Error(ex);
            return Error("Unable to branch this conversation");
        }
    }

    //The title comes in the body, {"title":"..."}, rather than in the address.
    public static byte[] RenameHistory(HttpListenerContext ctx) {
        string owner = Auth.GetPrincipal(ctx);
        if (owner is null) return Data.CODE_NOT_FOUND.Array;

        using JsonDocument body = ReadJsonBody(ctx, 4096);
        string title = body?.RootElement.ValueKind == JsonValueKind.Object ? GetString(body.RootElement, "title") : null;
        if (title is null) return Data.CODE_INVALID_ARGUMENT.Array;

        try {
            string renamed = history.Rename(owner, ctx.Request.QueryString["id"], title);
            return renamed is null ? Data.CODE_NOT_FOUND.Array : JsonSerializer.SerializeToUtf8Bytes(new { title = renamed });
        }
        catch (ArgumentException ex) {
            return Error(ex.Message);
        }
        catch (Exception ex) {
            Logger.Error(ex);
            return Error("Unable to rename this conversation");
        }
    }

    //How long deleting a conversation that answers waits for its response to end. Past it, the conversation is deleted all the same:
    //a call that does not wait on the stop, such as a scan, ends at its own time limit, and its response saves nothing.
    private static readonly TimeSpan DELETE_WAIT = TimeSpan.FromSeconds(15);

    public static async Task<byte[]> DeleteHistoryAsync(HttpListenerContext ctx) {
        string owner = Auth.GetPrincipal(ctx);
        if (owner is null) return Data.CODE_NOT_FOUND.Array;

        Task ended;
        try {
            if (!history.Delete(owner, ctx.Request.QueryString["id"], out ended)) return Data.CODE_NOT_FOUND.Array;
        }
        catch (Exception ex) {
            Logger.Error(ex);
            return Error("Unable to delete this conversation");
        }

        try {
            await ended.WaitAsync(DELETE_WAIT);
        }
        catch (TimeoutException) { }

        return Data.CODE_OK.Array;
    }
}
