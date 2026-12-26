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
    internal sealed record HistoryMessage(string Id, string Role, string Content, long Time, string Status, string RequestId, string Agent = null, string AgentName = null, string Provider = null, string Model = null, string Reasoning = null, string Error = null, string ReasoningText = null, ToolResult[] Tools = null, int? Screenshots = null, TokenUsage Usage = null, AttachedConnection[] Connections = null, long? Context = null, string Author = null);
    //Autonomous: the conversation runs tools without asking, otherwise it asks before each one.
    //Shared: everyone who can use A.R.E.S. reads the conversation and writes in it. It is always supervised, and each call runs as who sent the message.
    //A message's Author is who sent it, the owner when it does not say.
    internal sealed record Conversation(int SchemaVersion, string Id, string Owner, string Title, long CreatedAt, long UpdatedAt, int Revision, HistoryMessage[] Messages, bool? Autonomous = null, bool? Shared = null);
    internal sealed record HistoryTurn(Conversation Conversation, string RequestId, string Text, long Time, string Agent = null, string AgentName = null, string Model = null, string Reasoning = null, int Screenshots = 0, AttachedConnection[] Connections = null) {
        internal string User { get; init; } //who sent the message: its calls run as them, and only they answer the ones that wait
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
        internal bool Shared { get; set; } //which can change while it answers too
        internal bool AllowRest { get; set; } //the user allowed the rest of this response: its calls run without asking, but for the ones that send a credential
        internal TokenUsage Usage { get; set; } //of the API calls of this response so far
        internal long? Context { get; set; } //the tokens of its last API call, its input and output: as much of the model's context window
        internal string Title { get; set; } //the title given to the conversation while it answers, the user's or the summarized one, which it is saved with
    }
    internal sealed record PendingResponse(string RequestId, string Text, long Time, string Agent, string AgentName, string Model, string Reasoning, string Response, string ReasoningText, ToolResult[] Tools, ToolApproval[] Approvals, int? Screenshots = null, TokenUsage Usage = null, AttachedConnection[] Connections = null, long? Context = null, string Author = null);
    internal sealed record HistoryState(Conversation Conversation, PendingResponse Pending);
    internal sealed record HistoryMatch(Conversation Conversation, string Snippet);

    //A user's name and color, as the team chat shows them.
    internal sealed record Person(string Alias, string Color);

    //Manage says the user can rename a shared conversation, delete it and stop sharing it. Left out of one that is not shared.
    private sealed record HistoryEntry(string Id, string Title, long CreatedAt, long UpdatedAt, int Revision, bool Pending, bool Waiting,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string Snippet = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Shared = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Manage = null);

    private static HistoryEntry ListEntry(string user, Conversation value, string snippet = null) {
        HistoryEntry entry = new HistoryEntry(value.Id, value.Title, value.CreatedAt, value.UpdatedAt, value.Revision, history.IsActive(user, value.Id), history.IsWaiting(user, value.Id), snippet);
        return value.Shared == true ? entry with { Shared = true, Manage = history.Manages(user, value.Owner) } : entry;
    }

    //Someone whose account was deleted keeps their username.
    private static Person GetPerson(string username) {
        Chat.TryGetSender(username, out _, out string alias, out string color);
        return new Person(String.IsNullOrEmpty(alias) ? username : alias, String.IsNullOrEmpty(color) ? Chat.DEFAULT_COLOR : color);
    }

    internal static bool HasAccount(string username) => username == "loopback"
        ? Configuration.backdoor
        : Auth.rbac.ContainsKey(username) || File.Exists(Path.Join(Data.DIR_RBAC, username));

    //A message as the model reads it in a conversation that several people write in.
    private static string WithAuthor(string text, string author) => $"[Message from {ConversationTitle(GetPerson(author).Alias)}]\n\n{text}";

    //Tells every open window of A.R.E.S. that a shared conversation changed, by its id alone: the windows ask for what changed, as their users.
    private static void AnnounceShared(string id) =>
        KeepAlive.Broadcast(JsonSerializer.SerializeToUtf8Bytes(new { action = "ares-shared", id = Guid.Parse(id) }), "/ares/history/list");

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

    internal static readonly HistoryStore history = new HistoryStore(Data.DIR_ARES_HISTORY, HasAccount);

    internal sealed class HistoryStore(string directory, Func<string, bool> hasAccount = null) {
        private readonly Lock gate = new Lock();
        private readonly Dictionary<string, HistoryTurn> active = new Dictionary<string, HistoryTurn>();
        private static string OwnerKey(string owner) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(owner)));
        private string OwnerPath(string owner) => Path.Join(directory, OwnerKey(owner));
        private string FilePath(string owner, string id) => Path.Join(OwnerPath(owner), $"{Guid.Parse(id):D}.json");
        private static string Key(string owner, string id) => $"{OwnerKey(owner)}/{id}";

        //The owners of the shared conversations, by conversation: read from the files once, then kept with them. Callers hold the gate.
        private Dictionary<string, string> shared;
        private Dictionary<string, string> Shared => shared ??= ReadShared();

        private Dictionary<string, string> ReadShared() {
            Dictionary<string, string> result = new Dictionary<string, string>();
            if (!Directory.Exists(directory)) return result;

            foreach (string file in Directory.EnumerateFiles(directory, "*.json", new EnumerationOptions { RecurseSubdirectories = true })) {
                if (!Guid.TryParse(Path.GetFileNameWithoutExtension(file), out Guid id)) continue;

                try {
                    if (new FileInfo(file).Length > 8 * 1024 * 1024) continue;
                    byte[] bytes = File.ReadAllBytes(file);
                    if (bytes.AsSpan().IndexOf("\"shared\":true"u8) < 0) continue; //most are not, and need no parsing

                    Conversation value = JsonSerializer.Deserialize<Conversation>(bytes, jsonOptions);
                    if (value?.Shared != true || value.Id != id.ToString() || String.IsNullOrEmpty(value.Owner) || OwnerKey(value.Owner) != Path.GetFileName(Path.GetDirectoryName(file))) continue;
                    result.TryAdd(value.Id, value.Owner);
                }
                catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) {
                    Logger.Error("Unable to read an A.R.E.S. history file");
                }
            }

            return result;
        }

        //The owner of a conversation the user can open: the user, or who shares it. Null when they can not. Callers hold the gate.
        private string OwnerOf(string user, string id) =>
            active.ContainsKey(Key(user, id)) || File.Exists(FilePath(user, id)) ? user : Shared.GetValueOrDefault(id);

        //Only its owner renames, deletes or stops sharing a shared conversation, or anyone once the owner's account is deleted.
        internal bool Manages(string user, string owner) => user == owner || hasAccount?.Invoke(owner) == false;

        private string ManagedOwnerOf(string user, string id) =>
            OwnerOf(user, id) is string owner && Manages(user, owner) ? owner : null;

        internal bool IsShared(string id) {
            if (!Guid.TryParse(id, out Guid guid)) return false;
            lock (gate) {
                return Shared.ContainsKey(guid.ToString());
            }
        }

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

        internal HistoryState GetState(string user, string id) {
            if (String.IsNullOrEmpty(user) || !Guid.TryParse(id, out Guid guid)) return null;
            lock (gate) {
                string owner = OwnerOf(user, guid.ToString());
                if (owner is null) return null;

                if (TryGetLive(owner, guid.ToString(), out HistoryTurn turn)) {
                    return new HistoryState(turn.Conversation with { Title = turn.Title ?? turn.Conversation.Title, Autonomous = turn.Autonomous ? true : null, Shared = turn.Shared ? true : null }, new PendingResponse(turn.RequestId, turn.Text, turn.Time, turn.Agent, turn.AgentName, turn.Model, turn.Reasoning, turn.Response.ToString(), turn.ReasoningText.ToString(), turn.Tools.ToArray(), turn.Approvals.ToArray(), ScreenshotCount(turn), turn.Usage, turn.Connections, turn.Context, turn.User));
                }
                Conversation value = Read(owner, guid.ToString());
                return value is null ? null : new HistoryState(value, null);
            }
        }

        internal bool IsActive(string user, string id) {
            if (String.IsNullOrEmpty(user) || !Guid.TryParse(id, out Guid guid)) return false;
            lock (gate) {
                return OwnerOf(user, guid.ToString()) is string owner && TryGetLive(owner, guid.ToString(), out _);
            }
        }

        //Whether the conversation's answer waits for the user to allow or deny a tool call. One to someone else's message waits for them.
        internal bool IsWaiting(string user, string id) {
            if (String.IsNullOrEmpty(user) || !Guid.TryParse(id, out Guid guid)) return false;
            lock (gate) {
                return OwnerOf(user, guid.ToString()) is string owner && TryGetLive(owner, guid.ToString(), out HistoryTurn turn) && turn.User == user && turn.Approvals.Any(approval => approval.Allowed is null);
            }
        }

        //Everyone who can open a conversation can stop its response.
        internal bool Stop(string user, string id, string requestId) {
            if (String.IsNullOrEmpty(user) || !Guid.TryParse(id, out Guid conversation) || !Guid.TryParse(requestId, out Guid request)) return false;

            lock (gate) {
                string owner = OwnerOf(user, conversation.ToString());
                if (owner is null || !TryGetLive(owner, conversation.ToString(), out HistoryTurn turn) || turn.RequestId != request.ToString() || turn.Saved) return false;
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

        //Only who sent the message can answer, as the call runs with their permissions, and each approval only once.
        //rest allows the call and the rest of the response: the calls that wait and the ones to come, in either mode. Not whether to keep going
        //after many rounds of tools, nor a call that sends a credential to a host outside the devices database, which the user sees one by one.
        internal bool Approve(string user, string id, string requestId, string approvalId, bool allow, bool rest = false) {
            if (String.IsNullOrEmpty(user) || !Guid.TryParse(id, out Guid conversation) || !Guid.TryParse(requestId, out Guid request) || String.IsNullOrEmpty(approvalId)) return false;

            lock (gate) {
                string owner = OwnerOf(user, conversation.ToString());
                if (owner is null || !TryGetLive(owner, conversation.ToString(), out HistoryTurn turn) || turn.User != user || turn.RequestId != request.ToString() || turn.Saved) return false;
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
        //A shared one has no mode to set: it is supervised, as what someone wrote in it could steer the calls that run as someone else.
        //Nor does the response to someone else's message, which still ends once the conversation is not shared.
        internal bool SetMode(string owner, string id, bool autonomous) {
            if (String.IsNullOrEmpty(owner) || !Guid.TryParse(id, out Guid guid)) return false;
            string conversationId = guid.ToString();
            bool found = false;

            lock (gate) {
                if (Shared.GetValueOrDefault(conversationId) == owner) return false;

                if (TryGetLive(owner, conversationId, out HistoryTurn turn) && !turn.Saved && turn.User == owner) {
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

        //Shares a conversation with everyone who can use A.R.E.S., or stops sharing it, also while it answers. A shared one is supervised.
        //Once it is not shared, the response to someone else's message stops. Not a new revision, nor an update.
        //Returns the conversation's title, or null when the user has no such conversation, or does not manage it.
        internal string SetShared(string user, string id, bool share) {
            if (String.IsNullOrEmpty(user) || !Guid.TryParse(id, out Guid guid)) return null;
            string conversationId = guid.ToString();

            lock (gate) {
                string owner = ManagedOwnerOf(user, conversationId);
                if (owner is null) return null;

                //windows choose the ids of their conversations, and a shared one is found by its id alone
                if (share && Shared.GetValueOrDefault(conversationId, owner) != owner) {
                    throw new InvalidOperationException("Another shared conversation has the same id. Branch this one, and share the branch.");
                }

                Conversation saved = Read(owner, conversationId);
                bool answering = TryGetLive(owner, conversationId, out HistoryTurn turn);
                if (saved is null && !answering) return null;

                if (saved is not null && (saved.Shared == true) != share) {
                    Write(saved with { Shared = share ? true : null, Autonomous = share ? null : saved.Autonomous });
                }

                if (share) {
                    Shared[conversationId] = owner;
                }
                else if (Shared.GetValueOrDefault(conversationId) == owner) {
                    Shared.Remove(conversationId);
                }

                if (answering) {
                    turn.Shared = share;
                    if (share) {
                        turn.Autonomous = false;
                    }
                    else if (turn.User != owner) {
                        turn.Generation.Cancel();
                    }
                }

                return (answering ? turn.Title ?? turn.Conversation.Title : null) ?? saved.Title;
            }
        }

        //The user's title for a conversation, also while it answers: the response is saved with it, and a conversation that is not saved
        //yet takes it with its first message. Not a new revision, nor an update: its messages and its place in the list stay.
        //Returns the title as kept, or null when the owner has no such conversation.
        internal string Rename(string user, string id, string title) {
            if (String.IsNullOrEmpty(user) || !Guid.TryParse(id, out Guid guid)) return null;
            title = ConversationTitle(title);
            if (title.Length == 0) throw new ArgumentException("Give the conversation a title.");

            string conversationId = guid.ToString();
            bool found = false;

            lock (gate) {
                string owner = ManagedOwnerOf(user, conversationId);
                if (owner is null) return null;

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

        //The user's conversations, and the ones others share.
        internal Conversation[] List(string user) {
            lock (gate) {
                string path = OwnerPath(user);
                Dictionary<string, Conversation> result = new Dictionary<string, Conversation>();

                void Add(string owner, string id) {
                    try {
                        Conversation value = Read(owner, id);
                        if (value is not null) {
                            result[value.Id] = value;
                        }
                    }
                    catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) {
                        Logger.Error("Unable to read an A.R.E.S. history file");
                    }
                }

                foreach (string file in Directory.Exists(path) ? Directory.EnumerateFiles(path, "*.json") : []) {
                    if (Guid.TryParse(Path.GetFileNameWithoutExtension(file), out Guid id)) {
                        Add(user, id.ToString());
                    }
                }

                foreach ((string id, string owner) in Shared) {
                    if (OwnerOf(user, id) != user) {
                        Add(owner, id);
                    }
                }

                foreach (HistoryTurn turn in active.Values) {
                    if (!turn.Deleted && turn.Conversation.Owner == OwnerOf(user, turn.Conversation.Id)) {
                        result[turn.Conversation.Id] = turn.Conversation with { Title = turn.Title ?? turn.Conversation.Title, UpdatedAt = turn.Time, Shared = turn.Shared ? true : null };
                    }
                }

                return result.Values.OrderByDescending(value => value.UpdatedAt).ThenBy(value => value.Id).ToArray();
            }
        }

        internal HistoryMatch[] Search(string user, string query) {
            string[] words = query.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
            List<HistoryMatch> matches = new List<HistoryMatch>();

            foreach (Conversation conversation in List(user)) {
                string[] texts = conversation.Messages.Select(SearchText).ToArray();
                if (words.All(word => SearchIndex(conversation.Title ?? String.Empty, word) >= 0 || texts.Any(text => SearchIndex(text, word) >= 0))) {
                    matches.Add(new HistoryMatch(conversation, Snippet(texts, words)));
                }
            }

            return matches.ToArray();
        }

        //screenshots is how many images came with the text: they are not saved, the conversation only says they were there.
        internal HistoryTurn Begin(string user, string id, int revision, string requestId, string text, string agent = null, string agentName = null, string model = null, string reasoning = null, int screenshots = 0, bool autonomous = false, AttachedConnection[] connections = null) {
            if (String.IsNullOrEmpty(user) || !Guid.TryParse(requestId, out Guid request)) {
                throw new ArgumentException("Invalid history request");
            }

            lock (gate) {
                string owner = Guid.TryParse(id, out Guid guid) ? OwnerOf(user, guid.ToString()) ?? user : user;
                Conversation conversation = id is null ? null : Read(owner, id);
                if (conversation is null) {
                    if (revision != 0 || owner != user || (id is not null && !Guid.TryParse(id, out _))) throw new InvalidOperationException("Conversation not found");
                    long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    string title = ConversationTitle(WithoutFiles(text));
                    if (title.Length == 0 && screenshots > 0) title = ImageCount(screenshots);
                    if (title.Length == 0) title = ConversationTitle(String.Join(", ", FileNames(text)));
                    conversation = new Conversation(1, id is null ? Guid.NewGuid().ToString() : Guid.Parse(id).ToString(), owner, title, now, now, 0, []);
                }
                else if (conversation.Revision != revision) {
                    throw new InvalidOperationException(conversation.Shared == true
                        ? "Another message came first. Read it, then send yours."
                        : "This conversation changed. Reopen it from History before sending another message.");
                }

                if (conversation.Messages.Any(message => message.RequestId == request.ToString())) {
                    throw new InvalidOperationException("This message is already saved. Reopen the conversation from History.");
                }

                string key = Key(owner, conversation.Id);
                if (active.TryGetValue(key, out HistoryTurn ending)) {
                    throw new InvalidOperationException(ending.Deleted ? "This conversation was deleted. Start a new conversation."
                        : ending.Shared ? "Another message came first. Send yours once its response ends."
                        : "A response is already being generated for this conversation.");
                }

                HistoryTurn turn = new HistoryTurn(conversation, request.ToString(), text, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), agent, agentName, model, reasoning, screenshots, connections is { Length: > 0 } ? connections : null) {
                    User       = user,
                    Shared     = conversation.Shared == true,
                    Autonomous = autonomous && conversation.Shared != true
                };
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
                HistoryMessage user = new HistoryMessage(Guid.NewGuid().ToString(), "user", turn.Text, turn.Time, status, turn.RequestId, Screenshots: ScreenshotCount(turn), Connections: turn.Connections, Author: turn.User);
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

                Conversation saved = previous with { Title = turn.Title ?? previous.Title, UpdatedAt = now, Revision = previous.Revision + 1, Messages = messages, Autonomous = turn.Autonomous ? true : null, Shared = turn.Shared ? true : null };
                Write(saved);
                turn.Saved = true;
                return saved;
            }
        }

        //The user's own copy, not shared, of a conversation up to one of its responses.
        internal Conversation Branch(string user, string id, string requestId) {
            if (String.IsNullOrEmpty(user) || !Guid.TryParse(id, out Guid guid) || !Guid.TryParse(requestId, out Guid request)) return null;
            string turnId = request.ToString();

            lock (gate) {
                string owner = OwnerOf(user, guid.ToString());
                Conversation source = Read(owner, id);
                if (source is null) return null;

                int index = Array.FindIndex(source.Messages, message =>
                    message.RequestId == turnId && message.Role == "assistant" && message.Status == "completed");
                if (index < 0) return null;

                //a message that does not say who sent it is of the source's owner, not of the branch's
                HistoryMessage[] messages = source.Messages[..(index + 1)];
                if (owner != user) {
                    messages = messages.Select(message => message.Role == "user" && message.Author is null ? message with { Author = owner } : message).ToArray();
                }

                long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                Conversation branch = new Conversation(1, Guid.NewGuid().ToString(), user, ConversationTitle($"Branch: {source.Title}"),
                    now, now, 1, messages, source.Autonomous);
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

        internal bool Delete(string user, string id) => Delete(user, id, out _);

        //A conversation that answers is deleted all the same: its response stops, and so does what runs beside it, such as its title, and
        //nothing of it is saved. ended completes once the response ended: its calls end where they wait, others as they finish.
        //It is not listed meanwhile, and its conversation can not take another message.
        internal bool Delete(string user, string id, out Task ended) {
            ended = Task.CompletedTask;
            if (String.IsNullOrEmpty(user) || !Guid.TryParse(id, out Guid guid)) return false;
            string conversationId = guid.ToString();

            lock (gate) {
                string owner = ManagedOwnerOf(user, conversationId);
                if (owner is null) return false;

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
                if (Shared.GetValueOrDefault(conversationId) == owner) Shared.Remove(conversationId);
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
                            if (Shared.GetValueOrDefault(value.Id) == value.Owner) {
                                Shared.Remove(value.Id);
                            }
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
        string user = Auth.GetPrincipal(ctx);
        if (user is null) return Data.CODE_NOT_FOUND.Array;

        try {
            return JsonSerializer.SerializeToUtf8Bytes(history.List(user).Select(value => ListEntry(user, value)), jsonOptions);
        }
        catch (Exception ex) {
            Logger.Error(ex);
            return Error("Unable to load conversation history");
        }
    }

    public static byte[] SearchHistory(HttpListenerContext ctx) {
        string user = Auth.GetPrincipal(ctx);
        if (user is null) return Data.CODE_NOT_FOUND.Array;

        using JsonDocument body = ReadJsonBody(ctx, 4096);
        string query = body?.RootElement.ValueKind == JsonValueKind.Object ? GetString(body.RootElement, "query")?.Trim() : null;
        if (String.IsNullOrEmpty(query) || query.Length > MAX_SEARCH_LENGTH) return Data.CODE_INVALID_ARGUMENT.Array;

        try {
            return JsonSerializer.SerializeToUtf8Bytes(history.Search(user, query).Select(match => ListEntry(user, match.Conversation, match.Snippet)), jsonOptions);
        }
        catch (Exception ex) {
            Logger.Error(ex);
            return Error("Unable to search conversation history");
        }
    }

    public static byte[] GetHistory(HttpListenerContext ctx) {
        string user = Auth.GetPrincipal(ctx);
        if (user is null) return Data.CODE_NOT_FOUND.Array;
        try {
            HistoryState state = history.GetState(user, ctx.Request.QueryString["id"]);
            if (state is null) return Data.CODE_NOT_FOUND.Array;

            Conversation value = state.Conversation;
            Dictionary<string, Person> authors = value.Messages.Where(message => message.Role == "user").Select(message => message.Author ?? value.Owner)
                .Append(state.Pending?.Author ?? value.Owner).Distinct().ToDictionary(username => username, GetPerson);

            return JsonSerializer.SerializeToUtf8Bytes(new { value.SchemaVersion, value.Id, value.Owner, value.Title, value.CreatedAt, value.UpdatedAt, value.Revision, value.Messages, state.Pending, autonomous = value.Autonomous == true, shared = value.Shared == true, authors }, jsonOptions);
        }
        catch (Exception ex) {
            Logger.Error(ex);
            return Error("Unable to load this conversation");
        }
    }

    public static byte[] StopHistory(HttpListenerContext ctx) {
        string user = Auth.GetPrincipal(ctx);
        if (user is null) return Data.CODE_NOT_FOUND.Array;

        return JsonSerializer.SerializeToUtf8Bytes(new { stopping = history.Stop(user, ctx.Request.QueryString["id"], ctx.Request.QueryString["requestId"]) });
    }

    public static byte[] ApproveTool(HttpListenerContext ctx) {
        string user = Auth.GetPrincipal(ctx);
        if (user is null) return Data.CODE_NOT_FOUND.Array;

        string allow = ctx.Request.QueryString["allow"];
        if (allow is not ("true" or "false")) return Data.CODE_INVALID_ARGUMENT.Array;

        string rest = ctx.Request.QueryString["rest"];
        if (rest is not (null or "true" or "false") || (rest == "true" && allow != "true")) return Data.CODE_INVALID_ARGUMENT.Array;

        return JsonSerializer.SerializeToUtf8Bytes(new { answered = history.Approve(user, ctx.Request.QueryString["id"], ctx.Request.QueryString["requestId"], ctx.Request.QueryString["call"], allow == "true", rest == "true") });
    }

    public static byte[] SetHistoryMode(HttpListenerContext ctx) {
        string user = Auth.GetPrincipal(ctx);
        if (user is null) return Data.CODE_NOT_FOUND.Array;

        string autonomous = ctx.Request.QueryString["autonomous"];
        if (autonomous is not ("true" or "false")) return Data.CODE_INVALID_ARGUMENT.Array;

        try {
            return JsonSerializer.SerializeToUtf8Bytes(new { saved = history.SetMode(user, ctx.Request.QueryString["id"], autonomous == "true") });
        }
        catch (Exception ex) {
            Logger.Error(ex);
            return Error("Unable to save the conversation's mode");
        }
    }

    public static byte[] ShareHistory(HttpListenerContext ctx) {
        string user = Auth.GetPrincipal(ctx);
        if (user is null) return Data.CODE_NOT_FOUND.Array;

        string shared = ctx.Request.QueryString["shared"];
        if (shared is not ("true" or "false")) return Data.CODE_INVALID_ARGUMENT.Array;

        string id = ctx.Request.QueryString["id"];
        try {
            string title = history.SetShared(user, id, shared == "true");
            if (title is null) return Data.CODE_NOT_FOUND.Array;

            Logger.Action(user, "A.R.E.S.", $"{(shared == "true" ? "Share" : "Stop sharing")} conversation: {title}");
            AnnounceShared(id);
            return JsonSerializer.SerializeToUtf8Bytes(new { shared = shared == "true" });
        }
        catch (InvalidOperationException ex) {
            return Error(ex.Message);
        }
        catch (Exception ex) {
            Logger.Error(ex);
            return Error("Unable to share this conversation");
        }
    }

    public static byte[] BranchHistory(HttpListenerContext ctx) {
        string user = Auth.GetPrincipal(ctx);
        if (user is null) return Data.CODE_NOT_FOUND.Array;

        try {
            Conversation branch = history.Branch(user, ctx.Request.QueryString["id"], ctx.Request.QueryString["requestId"]);
            return branch is null ? Data.CODE_NOT_FOUND.Array : JsonSerializer.SerializeToUtf8Bytes(new { id = branch.Id });
        }
        catch (Exception ex) {
            Logger.Error(ex);
            return Error("Unable to branch this conversation");
        }
    }

    //The title comes in the body, {"title":"..."}, rather than in the address.
    public static byte[] RenameHistory(HttpListenerContext ctx) {
        string user = Auth.GetPrincipal(ctx);
        if (user is null) return Data.CODE_NOT_FOUND.Array;

        using JsonDocument body = ReadJsonBody(ctx, 4096);
        string title = body?.RootElement.ValueKind == JsonValueKind.Object ? GetString(body.RootElement, "title") : null;
        if (title is null) return Data.CODE_INVALID_ARGUMENT.Array;

        try {
            string id = ctx.Request.QueryString["id"];
            string renamed = history.Rename(user, id, title);
            if (renamed is not null && history.IsShared(id)) AnnounceShared(id);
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
        string user = Auth.GetPrincipal(ctx);
        if (user is null) return Data.CODE_NOT_FOUND.Array;

        Task ended;
        try {
            string id = ctx.Request.QueryString["id"];
            bool shared = history.IsShared(id);
            if (!history.Delete(user, id, out ended)) return Data.CODE_NOT_FOUND.Array;
            if (shared) AnnounceShared(id);
        }
        catch (Exception ex) {
            Logger.Error(ex);
            return Error("Unable to delete this conversation");
        }

        try {
            await ended.WaitAsync(DELETE_WAIT);
        }
        catch (System.TimeoutException) { }

        return Data.CODE_OK.Array;
    }
}
