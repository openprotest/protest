using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using Protest.Http;
using Protest.Protocols;
using Protest.Tools;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace Protest.Ares;

//Remote access: the local Terminal, SSH, the remote shell, telnet and the serial console. Each runs one command at a time, or keeps a session open
//for troubleshooting that the user can take over in its window. The sessions the user opened in their own windows are among the open ones, to use
//alike, but only the user closes them. Credentials stay on the server: the model names a device or a vault credential, never a password.
internal static partial class Core {
    private const int DEFAULT_COMMAND_TIMEOUT = 60;
    private const int DEFAULT_SESSION_WAIT = 10;
    private const int DEFAULT_REPLY_WAIT = 10;

    //A property, not a field: the tools list in another part of the class may be built first.
    private static string SHELL => Path.GetFileName(Terminal.LocalShell());

    private static int ReadNumber(Dictionary<string, string> parameters, string name, int fallback, int min, int max) =>
        Math.Clamp(Int32.TryParse(parameters.GetValueOrDefault(name), out int value) ? value : fallback, min, max);

    private static byte[] ToolError(string error) => JsonSerializer.SerializeToUtf8Bytes(new { error });

    private static byte[] CommandResultJson(RemoteSession.CommandResult result) => JsonSerializer.SerializeToUtf8Bytes(new {
        exitCode = result.ExitCode,
        timedOut = result.TimedOut,
        output   = RemoteSession.Shorten(RemoteSession.PlainText(result.Output), 4_000, 12_000)
    });

    //What a connection can fail with: the target, the login, the port, or the time it takes. The model reads the reason.
    private static bool IsConnectionFailure(Exception ex) =>
        ex is SocketException or SshException or IOException or UnauthorizedAccessException or System.TimeoutException or OperationCanceledException
            or ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception;

    private static byte[] Connect(Func<byte[]> run) {
        try {
            return run();
        }
        catch (Exception ex) when (IsConnectionFailure(ex)) {
            return ToolError(ex.Message);
        }
    }

    //A call to a session that is not the user's, of another kind, or no longer open, is refused before it is put to the user,
    //and so is closing one the user opened in their window.
    private static string SessionCheck(HttpListenerContext ctx, string kind, Dictionary<string, string> parameters) {
        string id = parameters.GetValueOrDefault("session")?.Trim();
        if (String.IsNullOrEmpty(id)) return null;

        RemoteSession.Session session = RemoteSession.Find(id, Auth.GetPrincipal(ctx));
        if (session?.Kind != kind) session = null;
        return SessionRefusal(session) ?? (session.Window && Closes(parameters) ? WINDOW_CLOSE : null);
    }

    private static bool Closes(Dictionary<string, string> parameters) => parameters.GetValueOrDefault("close") == "true";

    private const string WINDOW_CLOSE = "The user opened this session in their window, and only they close it. Leave it open.";

    //How the list of open sessions names who has a session in a window.
    private static string WindowNote(RemoteSession.Session session) =>
        session.Window ? ", the user's own, open in their window"
        : session.CurrentState == RemoteSession.State.TakenOver ? ", the user has it open in a window too"
        : String.Empty;

    //What the list says of a session: one that only A.R.E.S. types in has nothing to read while it waits at its prompt. In a window the user can type at any time.
    private static string OpenNote(RemoteSession.Session session) =>
        WindowNote(session) is { Length: > 0 } window ? window
        : RemoteSession.AtRest(session) ? ", at its prompt with nothing new to read"
        : String.Empty;

    //Told only with the sessions it is for: in the guidance of every session, models read A.R.E.S.'s own ones too before they typed.
    private const string READ_WINDOW_FIRST = "Before you type in a session that the user has in a window, read its output, with no input: they may have typed in it, and they see what you type.";

    //The windows each A.R.E.S. response works in, by its chat request: they show "Controlled by A.R.E.S." from its first call to each
    //until the response ends, however it ends. A window that two responses work in shows it until both end.
    private sealed class Controlled {
        internal readonly Dictionary<object, Action> Releases = new Dictionary<object, Action>();
        internal bool Ended;
    }

    private static readonly ConditionalWeakTable<HttpListenerContext, Controlled> controlled = new ConditionalWeakTable<HttpListenerContext, Controlled>();

    private static void TakeControl(HttpListenerContext ctx, object window, Action take, Action release) {
        if (ctx is null) return;

        Controlled response = controlled.GetOrCreateValue(ctx);
        lock (response) {
            if (response.Ended || !response.Releases.TryAdd(window, release)) return;
        }
        take();
    }

    //The response ended: its windows are released, and a call that still runs takes none.
    internal static void ReleaseControl(HttpListenerContext ctx) {
        if (ctx is null || !controlled.TryGetValue(ctx, out Controlled response)) return;

        Action[] releases;
        lock (response) {
            response.Ended = true;
            releases = response.Releases.Values.ToArray();
            response.Releases.Clear();
        }

        foreach (Action release in releases) release();
    }

    private static void TakeControl(HttpListenerContext ctx, RemoteSession.Session session) =>
        TakeControl(ctx, session, () => RemoteSession.Control(session, true), () => RemoteSession.Control(session, false));

    private static void TakeControl(HttpListenerContext ctx, RemoteDesktop.Session session) =>
        TakeControl(ctx, session, () => session.Control(true), () => session.Control(false));

    //What the user has open now, for the model to reuse by id: the sessions of their tools, in their windows or A.R.E.S.'s, and their desktops,
    //each by the tool that uses it. Earlier requests reach the model as text, without their tool results. It goes at the end of the request's
    //last message, not in the tools: providers cache the start of a request, its tools first, and the open sessions change between requests.
    private static Message WithOpenNow(Message message, HttpListenerContext ctx, Tool[] authorized) {
        if (authorized.Length == 0) return message;

        string owner = Auth.GetPrincipal(ctx);
        (Tool tool, RemoteSession.Session session)[] sessions = authorized.Where(tool => tool.Session is not null)
            .SelectMany(tool => RemoteSession.List(owner, tool.Session).Select(session => (tool, session))).ToArray();
        IEnumerable<string> desktops = authorized.FirstOrDefault(tool => tool.Screen is not null) is Tool screen
            ? Desktops(ctx).Select(session => $"{screen.Name} {DesktopList([session])}")
            : [];

        string open = String.Join("; ", sessions.Select(item => $"{item.tool.Name} {item.session.Id} ({item.session.Target}{OpenNote(item.session)})").Concat(desktops));
        if (open.Length == 0) return message;

        string note = sessions.Any(item => WindowNote(item.session).Length > 0)
            ? $"[Open now, to reuse by session id: {open}. {READ_WINDOW_FIRST}]"
            : $"[Open now, to reuse by session id: {open}]";
        return message with { Content = message.Content.Length == 0 ? note : $"{message.Content}\n\n{note}" };
    }

    //The user can attach their connected windows to a message, for A.R.E.S. to use: each by the tool that works in it, a desktop's protocol,
    //and what the window says it is connected to. The model reads them after the message's text, and the conversation keeps them with it.
    internal const int MAX_ATTACHED_CONNECTIONS = 4;
    private const int MAX_ATTACHED_TARGET = 256;
    private static readonly string[] ATTACHABLE_TOOLS = ["terminal_session", "ssh_session", "winrm_session", "telnet_session", "serial_session", "remote_desktop"];

    //Null when the message attaches none or only valid ones, each kept once. Empty when one is not valid.
    private static string ReadConnections(JsonElement root, out AttachedConnection[] connections) {
        connections = [];
        if (!root.TryGetProperty("connections", out JsonElement values) || values.ValueKind == JsonValueKind.Null) return null;
        if (values.ValueKind != JsonValueKind.Array || values.GetArrayLength() > MAX_ATTACHED_CONNECTIONS) return String.Empty;

        List<AttachedConnection> list = new List<AttachedConnection>();
        foreach (JsonElement value in values.EnumerateArray()) {
            if (value.ValueKind != JsonValueKind.Object || !ReadText(value, "tool", out string tool) || !ReadText(value, "kind", out string kind) || !ReadText(value, "target", out string target)) return String.Empty;
            if (!ATTACHABLE_TOOLS.Contains(tool) || (kind is not null && (tool != "remote_desktop" || !DESKTOP_KINDS.Contains(kind)))) return String.Empty;
            if (target?.Length > MAX_ATTACHED_TARGET || target?.Any(Char.IsControl) == true) return String.Empty;

            AttachedConnection connection = new AttachedConnection(tool, kind, target);
            if (!list.Contains(connection)) list.Add(connection);
        }

        connections = list.ToArray();
        return null;

        //a string, trimmed, where an empty one is none
        static bool ReadText(JsonElement value, string name, out string text) {
            text = null;
            if (!value.TryGetProperty(name, out JsonElement property) || property.ValueKind == JsonValueKind.Null) return true;
            if (property.ValueKind != JsonValueKind.String) return false;

            text = property.GetString().Trim();
            if (text.Length == 0) text = null;
            return true;
        }
    }

    //A message's text as the model reads it, with the connections attached to it.
    private static string WithConnections(string text, AttachedConnection[] connections) {
        if (connections is not { Length: > 0 }) return text;

        string list = String.Join("; ", connections.Select(connection =>
            connection.Tool + (connection.Kind is null ? "" : $" ({DesktopLabel(connection.Kind)})") + (connection.Target is null ? "" : $" to {connection.Target}")));
        string note = $"[The user attached their open {(connections.Length == 1 ? "window" : "windows")} for you to use: {list}]";
        return text.Length == 0 ? note : $"{text}\n\n{note}";
    }

    //A shell can also ping or resolve, and models reach for a shell they already use, even on an unrelated request.
    private static readonly string[] CHECK_TOOLS = ["ping", "dns_lookup", "traceroute", "port_scan"];

    //The remote tools point to the user's network tools, as a call to a tool they lack fails the response, and to their open sessions, which
    //the request's last message lists, see WithOpenNow. A one-off tool points to them too: models pick it for a single command, even when the
    //user asks for the open session. How sessions work is told once, by the first session tool of the request, and the others point to it:
    //each request sends their descriptions again. offered are the request's loaded tools, as a description can point only to what is there, and
    //authorized all the user has: one that is not loaded yet loads when it is called.
    private static Tool DescribeRemote(Tool tool, Tool[] offered, Tool[] authorized, bool thousandths = false) {
        if (tool.Screen is not null) return DescribeDesktop(tool, thousandths);

        Tool sessionTool = tool.Session is not null ? tool : tools.FirstOrDefault(other => other.Session is not null && other.Path == tool.Path);
        if (sessionTool is null) return tool;

        List<string> notes = new List<string>();

        if (tool.Session is not null) {
            string guide = offered.First(other => other.Session is not null).Name;
            notes.Add(tool.Name == guide ? SESSION_GUIDANCE : $"Its sessions work as the description of {guide} says: follow it to open, reuse, read and close them.");
        }

        if (TellsManufacturerFirst(tool.Group, authorized)) notes.Add(MANUFACTURER_FIRST);

        string checks = String.Join(", ", CHECK_TOOLS.Where(name => offered.Any(other => other.Name == name)));
        if (checks.Length > 0) {
            notes.Add(sessionTool.Session == "terminal"
                ? $"For a check Pro-test has a tool for ({checks}), call that tool, not this shell, unless the user asks for the shell."
                : $"For a check Pro-test has a tool for ({checks}), call that tool, unless the user asks to check from the remote host itself.");
        }

        if (tool.Session is null) notes.Add(Reuse(sessionTool.Name));

        return tool with { Description = String.Join(" ", [tool.Description, .. notes]) };
    }

    //A session the user took over stays A.R.E.S.'s too.
    private static string SessionRefusal(RemoteSession.Session session) => session?.CurrentState switch {
        RemoteSession.State.Open or RemoteSession.State.TakenOver => null,
        _ => "No open session of this kind has this id. Open a new one if you need it."
    };

    //A call only reads the output, or closes the session, when it sends nothing: nothing to approve.
    private static bool SessionSends(Dictionary<string, string> parameters) =>
        String.IsNullOrWhiteSpace(parameters.GetValueOrDefault("session")) ||
        !String.IsNullOrEmpty(parameters.GetValueOrDefault("input")) ||
        parameters.GetValueOrDefault("interrupt") == "true";

    //Types into a session and returns the new output. Without a session id, a call that gives a target opens a session to it.
    //Models often leave the id out when they mean an open session: a call with neither uses the only open session of the kind,
    //unless it asks to open another. targets are the parameters that name what to open, none for the terminal.
    private static byte[] UseSession(HttpListenerContext ctx, Dictionary<string, string> parameters, string kind, string[] targets, Func<string, RemoteSession.Session> open) {
        string owner = Auth.GetPrincipal(ctx);
        string id = parameters.GetValueOrDefault("session")?.Trim();
        string input = parameters.GetValueOrDefault("input");
        bool interrupt = parameters.GetValueOrDefault("interrupt") == "true";
        int wait = ReadNumber(parameters, "wait", DEFAULT_SESSION_WAIT, 1, 120);

        if (String.IsNullOrEmpty(id) && parameters.GetValueOrDefault("open") != "true" && !targets.Any(target => !String.IsNullOrWhiteSpace(parameters.GetValueOrDefault(target)))) {
            RemoteSession.Session[] sessions = RemoteSession.List(owner, kind);
            if (sessions.Length == 1) {
                id = sessions[0].Id;
            }
            else if (sessions.Length > 1) {
                return ToolError($"More than one session of this kind is open. Give the session id of the one to use: {String.Join("; ", sessions.Select(session => $"{session.Id} ({session.Target})"))}.");
            }
            else if (targets.Length > 0) {
                return ToolError($"No session of this kind is open. Give the {String.Join(" or ", targets)} to open one.");
            }
        }

        return Connect(() => {
            RemoteSession.Session session;
            if (String.IsNullOrEmpty(id)) {
                session = open(owner);
            }
            else {
                //checked again, the session may have changed while the user was asked
                session = RemoteSession.Find(id, owner);
                if (session?.Kind != kind) session = null;
                if (SessionRefusal(session) is string refusal) return ToolError(refusal);
            }

            if (Closes(parameters)) {
                if (session.Window) return ToolError(WINDOW_CLOSE);
                RemoteSession.End(session);
                return JsonSerializer.SerializeToUtf8Bytes(new { session = session.Id, output = String.Empty, running = false, closed = true });
            }

            TakeControl(ctx, session);

            //The first input of a new session waits for its command prompt: typed before, a host can drop it, or take it as the answer to a
            //question, such as a login. A serial console prints nothing until it is typed to.
            string greeting = String.Empty;
            if (String.IsNullOrEmpty(id) && !String.IsNullOrEmpty(input) && kind != "serial") {
                (greeting, bool starting, bool ended) = RemoteSession.ReadAsync(session, TimeSpan.FromSeconds(Math.Max(wait, DEFAULT_SESSION_WAIT)), token: Stopping(ctx)).GetAwaiter().GetResult();
                if (ended) return SessionResult(session, greeting, false, true);
                if (starting || RemoteSession.AsksQuestion(greeting)) return SessionResult(session, greeting, true, false, INPUT_NOT_TYPED);
            }

            //what the input printed, after what was not read yet: unread output alone is not its answer
            long since = 0;
            if (interrupt || !String.IsNullOrEmpty(input)) {
                since = Environment.TickCount64;
                RemoteSession.SendAsync(session, input ?? String.Empty, interrupt).GetAwaiter().GetResult();
            }

            //a call that only reads a session at its prompt, with nothing new, waits only as long as it says
            if (since == 0 && !parameters.ContainsKey("wait") && RemoteSession.AtRest(session)) {
                wait = 0;
            }

            (string output, bool running, bool closed) = RemoteSession.ReadAsync(session, TimeSpan.FromSeconds(wait), since, Stopping(ctx)).GetAwaiter().GetResult();
            return SessionResult(session, greeting + output, running, closed, since == 0 && output.Length == 0 && !running && !closed ? NOTHING_NEW : null);
        });
    }

    private const string INPUT_NOT_TYPED = "The input was not typed: the session does not show a command prompt yet. Read the output, then send the input with the session id.";
    private const string NOTHING_NEW = "Nothing new: the session waits at its prompt.";

    //takenOver: the user has the session open in a window too, its card can not take it over again,
    //and window: the user opened it there, its card has nothing to take over
    private static byte[] SessionResult(RemoteSession.Session session, string output, bool running, bool closed, string note = null) => JsonSerializer.SerializeToUtf8Bytes(new {
        session   = session.Id,
        output    = RemoteSession.Shorten(RemoteSession.PlainText(output, session.Cols, session.Rows), 4_000, 12_000),
        running,
        closed,
        takenOver = !closed && session.CurrentState == RemoteSession.State.TakenOver,
        window    = session.Window ? true : (bool?)null,
        note
    }, monitoringJson);

    //One command in a short session, for connections without a command channel: what it printed until the output stopped, without what came before.
    private static byte[] RunInSession(RemoteSession.Session session, string command, int wait, CancellationToken token) {
        try {
            RemoteSession.ReadAsync(session, TimeSpan.FromSeconds(3), token: token).GetAwaiter().GetResult(); //the banner and the prompt
            long since = Environment.TickCount64;
            RemoteSession.SendAsync(session, command, false).GetAwaiter().GetResult();
            (string output, bool running, _) = RemoteSession.ReadAsync(session, TimeSpan.FromSeconds(wait), since, token).GetAwaiter().GetResult();
            return CommandResultJson(new RemoteSession.CommandResult(null, running, output));
        }
        finally {
            RemoteSession.End(session);
        }
    }

    //The timeout of a command in milliseconds, and the wait of a command without a time limit in seconds.
    private static int TimeLimit(Dictionary<string, string> parameters) => ReadNumber(parameters, "timeout", DEFAULT_COMMAND_TIMEOUT, 1, 900) * 1000;
    private static int ReplyWait(Dictionary<string, string> parameters) => ReadNumber(parameters, "timeout", DEFAULT_REPLY_WAIT, 1, 120);

    private static string RequireCommand(Dictionary<string, string> parameters) {
        string command = parameters.GetValueOrDefault("command");
        if (String.IsNullOrWhiteSpace(command)) throw new InvalidOperationException("Give the command to run.");
        return command;
    }

    //Where to connect and how to log in. A device names its address and its saved credentials, a host needs a vault credential for one.
    //Saved credentials and vault credentials need the vault permission, like in the windows, and finding a device by name needs the devices one.
    //The server logs in with them: the username and the password reach neither the model nor the user's browser.
    private sealed record Login(string Host, int Port, string Device, string Username, string Password, AuthenticationMethod[] Methods);

    //The device attributes that name a protocol's vault credentials, the first one set is used, like on the device's page.
    private static string[] LoginCredentials(string protocol) => protocol switch {
        "ssh" => ["ssh key", "ssh credentials", "credentials"],
        _     => [$"{protocol} credentials", "credentials"]
    };

    //The vault credential a device names for a protocol: the value of the first of the attributes that is set, one or more ids
    //separated by semicolons. With more than one, the user picks, like on the device's page: the model asks them, unless their request
    //names one, and the call names it. Null when there is none.
    private static string DeviceCredential(ConcurrentDictionary<string, Database.Attribute> attributes, string deviceName, string[] names, string label) {
        string[] guids = names.Select(name => attributes.GetValueOrDefault(name)?.value)
            .FirstOrDefault(value => !String.IsNullOrWhiteSpace(value))?.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? [];

        if (guids.Length > 1) {
            throw new InvalidOperationException($"The device {deviceName} has more than one saved credential for {label}: {String.Join(", ", guids.Select(CredentialName))}. " +
                "Do not pick one yourself: unless the user's request names one of them, ask the user which to use, then call again with it as the credential.");
        }
        return guids.FirstOrDefault();
    }

    //A vault credential's or SSH key's name, by its id, or the id when it has none. Names are what the model reads and gives back.
    private static string CredentialName(string guid) =>
        !Guid.TryParse(guid, out Guid id) ? guid
        : Vault.FromGuid(id, out Vault.CredentialEntry credential) && !String.IsNullOrEmpty(credential.name) ? credential.name
        : VaultSshKeys.FromGuid(id, out VaultSshKeys.SshKeyEntry key) && !String.IsNullOrEmpty(key.name) ? key.name
        : guid;

    //The id of the vault credential a call names, by its name or its id, and with sshKeys, of an SSH key too. Null when the vault has none.
    private static string NamedCredential(string credential, bool sshKeys) {
        if (Guid.TryParse(credential, out Guid id) && (Vault.FromGuid(id, out _) || (sshKeys && VaultSshKeys.FromGuid(id, out _)))) return id.ToString();

        return (Vault.Load().FirstOrDefault(entry => String.Equals(entry.name, credential, StringComparison.OrdinalIgnoreCase))?.guid
            ?? (sshKeys ? VaultSshKeys.Load().FirstOrDefault(entry => String.Equals(entry.name, credential, StringComparison.OrdinalIgnoreCase))?.guid : null))?.ToString();
    }

    private static Login ResolveLogin(HttpListenerContext ctx, Dictionary<string, string> parameters, string protocol, int defaultPort, bool sshKeys) {
        string deviceName = parameters.GetValueOrDefault("device")?.Trim();
        string host = parameters.GetValueOrDefault("host")?.Trim();
        string credentialName = parameters.GetValueOrDefault("credential")?.Trim();
        string username = String.Empty, password = String.Empty, file = null, credential = null;
        string label = protocol == "ssh" ? "SSH" : "Telnet";
        AuthenticationMethod[] methods = null;
        int port = defaultPort;

        if (!String.IsNullOrEmpty(deviceName)) {
            (file, Database.Entry entry) = RequireDevice(ctx, deviceName);
            (host, port) = Ssh.DeviceTarget(entry.attributes, protocol, defaultPort);
            if (String.IsNullOrEmpty(host)) throw new InvalidOperationException($"The device {deviceName} has no address.");

            //its vault credential, else its saved username and password
            if (String.IsNullOrEmpty(credentialName)) {
                if (!Vault.CanRead(ctx)) throw new InvalidOperationException("You are not authorized to use the devices' saved logins.");
                credential = DeviceCredential(entry.attributes, deviceName, LoginCredentials(protocol), label);
                if (credential is null) (username, password) = Ssh.DeviceLogin(entry.attributes, protocol);
            }
        }
        else if (!String.IsNullOrEmpty(host)) {
            (host, port) = Ssh.ParseTarget(host, defaultPort);
        }
        else {
            throw new InvalidOperationException("Give a device, or a host.");
        }

        if (!String.IsNullOrEmpty(credentialName)) {
            if (!Vault.CanRead(ctx)) throw new InvalidOperationException("You are not authorized to use the vault's credentials.");
            credential = NamedCredential(credentialName, sshKeys) ?? throw new InvalidOperationException($"No credential in the vault is named {credentialName}.");
        }

        if (credential is not null) {
            if (sshKeys) {
                methods = CredentialResolver.Resolve(ctx, credential, ref username, ref password, out _);
            }
            else if (Guid.TryParse(credential, out Guid guid) && Vault.FromGuid(guid, out Vault.CredentialEntry entry)) {
                (username, password) = (entry.username, entry.password);
            }

            //a device's attribute may name a credential that was removed from the vault since
            if (methods is null && String.IsNullOrEmpty(username) && String.IsNullOrEmpty(password)) {
                throw new InvalidOperationException($"The saved credential {credential} is not {(sshKeys ? "in the vault" : "a username and password in the vault")}.");
            }
        }

        return new Login(host, port, file, username, password, methods);
    }

    //A call that opens a connection is refused before it is put to the user when its login can not be resolved, such as when the device
    //has more than one saved credential and the call names none: the model asks the user which, and the user approves the call that names it.
    //So is one that names a vault credential the user can not use, or the vault does not have. A call to an open session, or with neither
    //a device nor a host, opens nothing to check.
    private static Func<HttpListenerContext, Dictionary<string, string>, string> LoginCheck(string protocol, int defaultPort, bool sshKeys) => (ctx, parameters) => {
        if (!String.IsNullOrWhiteSpace(parameters.GetValueOrDefault("session"))) return null;
        if (String.IsNullOrWhiteSpace(parameters.GetValueOrDefault("device")) && String.IsNullOrWhiteSpace(parameters.GetValueOrDefault("host"))) return null;

        try {
            ResolveLogin(ctx, parameters, protocol, defaultPort, sshKeys);
            return null;
        }
        catch (Exception ex) when (IsConnectionFailure(ex)) {
            return ex.Message;
        }
    };

    //A vault credential logs in to a device at the address the devices database has for it. Given with a host instead, it goes to whatever
    //answers there, which could collect it: a host named in a log or on a screen the model read, for example. Such a call shows the user
    //the credential and waits for them even when the conversation runs tools without asking. A call to an open session opens nothing.
    private static string SendsCredentialToHost(Dictionary<string, string> parameters) {
        string credential = parameters.GetValueOrDefault("credential")?.Trim();
        string host = parameters.GetValueOrDefault("host")?.Trim();
        return String.IsNullOrEmpty(credential) || String.IsNullOrEmpty(host)
            || !String.IsNullOrWhiteSpace(parameters.GetValueOrDefault("device")) || !String.IsNullOrWhiteSpace(parameters.GetValueOrDefault("session"))
            ? null
            : $"Sends the vault credential {credential} to {host}, which is not in the devices database.";
    }

    private static AuthenticationMethod[] SshMethods(Login login) {
        if (login.Methods is not null) return login.Methods;
        if (String.IsNullOrEmpty(login.Username) || String.IsNullOrEmpty(login.Password)) {
            throw new InvalidOperationException("SSH needs a saved login: a device with one, or a credential from the vault.");
        }
        return CredentialResolver.FromPassword(login.Username, login.Password);
    }

    private static string LoginUsername(Login login) =>
        String.IsNullOrEmpty(login.Username) ? login.Methods?.FirstOrDefault()?.Username ?? String.Empty : login.Username;

    //Wake-on-LAN, with the route of the device window's button, which reads the device's MAC address, address and mask from its file.
    //The device is named as elsewhere, and its file goes to the route. Without a MAC or an IP address there is nothing to send, nothing to ask.
    private static string PrepareWake(HttpListenerContext ctx, Dictionary<string, string> parameters) {
        string device = parameters.GetValueOrDefault("device")?.Trim();
        if (String.IsNullOrEmpty(device)) return "Give the device.";

        string file;
        Database.Entry entry;
        try {
            (file, entry) = RequireDevice(ctx, device);
        }
        catch (InvalidOperationException ex) {
            return ex.Message;
        }

        if (String.IsNullOrWhiteSpace(entry.attributes.GetValueOrDefault("mac address")?.value)) return $"The device {device} has no MAC address, which Wake-on-LAN needs.";
        if (String.IsNullOrWhiteSpace(entry.attributes.GetValueOrDefault("ip")?.value)) return $"The device {device} has no IP address: Wake-on-LAN sends to its subnet's broadcast address.";

        parameters["file"] = file;
        return null;
    }

    private static byte[] WakeDevice(HttpListenerContext ctx, Dictionary<string, string> parameters) {
        byte[] result = Wol.Wakeup(parameters);
        Logger.Action(RemoteSession.AresOrigin(Auth.GetPrincipal(ctx)), "Remote-access", $"Wake {DeviceName(parameters["file"])} with Wake-on-LAN");
        return result;
    }

    //Terminal
    private static byte[] RunTerminalCommand(HttpListenerContext ctx, Dictionary<string, string> parameters) => Connect(() =>
        CommandResultJson(Terminal.RunCommand(RequireCommand(parameters), TimeLimit(parameters), Auth.GetPrincipal(ctx), Stopping(ctx))));

    private static byte[] UseTerminalSession(HttpListenerContext ctx, Dictionary<string, string> parameters) =>
        UseSession(ctx, parameters, "terminal", [], owner => Terminal.OpenSessionAsync(owner).GetAwaiter().GetResult());

    //SSH
    private static byte[] RunSshCommand(HttpListenerContext ctx, Dictionary<string, string> parameters) => Connect(() => {
        string command = RequireCommand(parameters);
        Login login = ResolveLogin(ctx, parameters, "ssh", 22, true);
        return CommandResultJson(Ssh.Run(login.Host, login.Port, LoginUsername(login), SshMethods(login), command, TimeLimit(parameters), Auth.GetPrincipal(ctx), login.Device, Stopping(ctx)));
    });

    private static byte[] UseSshSession(HttpListenerContext ctx, Dictionary<string, string> parameters) =>
        UseSession(ctx, parameters, "ssh", ["device", "host"], owner => {
            Login login = ResolveLogin(ctx, parameters, "ssh", 22, true);
            return Ssh.Open(login.Host, login.Port, LoginUsername(login), SshMethods(login), owner, login.Device);
        });

    //Remote shell. WinRM is a Windows API, other servers do not offer these tools.
    //The remote shell logs in as the account Pro-test runs as: a device only names the address.
    private static string WinRmHost(HttpListenerContext ctx, Dictionary<string, string> parameters) {
        string device = parameters.GetValueOrDefault("device")?.Trim();
        string host = String.IsNullOrEmpty(device)
            ? parameters.GetValueOrDefault("host")?.Trim()
            : WinRmDeviceHost(RequireDevice(ctx, device).entry.attributes);
        if (!WinRM.IsValidHost(host)) throw new InvalidOperationException("Give a valid hostname or IP address, or a device.");
        return host;
    }

    //A device's hostname, as WINRM_HOSTNAME says, or its address as the other remote tools take it when it has no valid one.
    internal static string WinRmDeviceHost(ConcurrentDictionary<string, Database.Attribute> attributes) {
        string hostname = attributes.TryGetValue("hostname", out Database.Attribute attribute) ? attribute?.value?.Split(';', 2)[0].Trim() : null;
        return WinRM.IsValidHost(hostname) ? hostname : Ssh.DeviceTarget(attributes, "winrm", 0).host;
    }

    //WMI and the remote shell log in with the Windows account Pro-test runs as. To a host that is not a device's address, such as one named
    //in a log or on a screen the model read, that login goes to whatever answers there, which could relay it to log in elsewhere as Pro-test:
    //such a call waits for the user even when the conversation runs tools without asking.
    private static string SendsServerLoginToHost(string host) {
        host = host?.Trim();
        return String.IsNullOrEmpty(host) || IsDeviceAddress(host) ? null
            : $"Logs in to {host} with the Windows account Pro-test runs as, and {host} is not a device's address in the devices database.";
    }

    //A device names its own address, and a call to an open session opens nothing.
    private static string WinRmSendsServerLogin(Dictionary<string, string> parameters) =>
        String.IsNullOrWhiteSpace(parameters.GetValueOrDefault("device")) && String.IsNullOrWhiteSpace(parameters.GetValueOrDefault("session"))
            ? SendsServerLoginToHost(parameters.GetValueOrDefault("host"))
            : null;

    private const string WINDOWS_ONLY = "The remote shell is available on Windows servers only.";

    private const string WINRM_HOSTNAME = "WinRM needs a hostname and often drops a connection to an IP address: give a host by its hostname, from a device's entry or a reverse DNS lookup, and by its IP address only when no hostname is found.";

    private const string READABLE_POWERSHELL = "The user reads your PowerShell, and may have to approve it: write it so that an administrator understands it at a glance. Never send a huge one-liner or a dense script: put each statement on its own line, without ;, and break a long pipeline after each |. " +
        "Use full cmdlet and parameter names, not aliases such as ? or %, and clear variable names. Prefer a cmdlet and its own parameters to .NET calls, nested expressions and custom formatting.";

    private const string POWERSHELL_CONSOLE = "Do longer work in small steps, over more than one call: variables stay set. A statement runs as soon as a line completes it, so keep } else { on one line. Indent with spaces, not tabs, which the console takes as completion.";

    private static byte[] RunWinRmCommand(HttpListenerContext ctx, Dictionary<string, string> parameters) => Connect(() => OperatingSystem.IsWindows()
        ? CommandResultJson(WinRM.Run(WinRmHost(ctx, parameters), RequireCommand(parameters), TimeLimit(parameters), Auth.GetPrincipal(ctx), Stopping(ctx)))
        : ToolError(WINDOWS_ONLY));

    private static byte[] UseWinRmSession(HttpListenerContext ctx, Dictionary<string, string> parameters) => UseSession(ctx, parameters, "winrm", ["device", "host"], owner => OperatingSystem.IsWindows()
        ? WinRM.OpenAsync(WinRmHost(ctx, parameters), owner).GetAwaiter().GetResult()
        : throw new InvalidOperationException(WINDOWS_ONLY));

    //Telnet
    private static RemoteSession.Session OpenTelnet(HttpListenerContext ctx, Dictionary<string, string> parameters, string owner) {
        Login login = ResolveLogin(ctx, parameters, "telnet", 23, false);
        return Telnet.OpenAsync(login.Host, login.Port, owner, login.Device, login.Username, login.Password).GetAwaiter().GetResult();
    }

    private static byte[] RunTelnetCommand(HttpListenerContext ctx, Dictionary<string, string> parameters) => Connect(() => {
        string command = RequireCommand(parameters);
        return RunInSession(OpenTelnet(ctx, parameters, Auth.GetPrincipal(ctx)), command, ReplyWait(parameters), Stopping(ctx));
    });

    private static byte[] UseTelnetSession(HttpListenerContext ctx, Dictionary<string, string> parameters) =>
        UseSession(ctx, parameters, "telnet", ["device", "host"], owner => OpenTelnet(ctx, parameters, owner));

    //Serial console, with the settings of the RS-232 console window: a port of the Pro-test server, or of a console server on the network
    private static RemoteSession.Session OpenSerial(Dictionary<string, string> parameters, string owner) {
        string port = parameters.GetValueOrDefault("port")?.Trim();
        string host = parameters.GetValueOrDefault("host")?.Trim();
        if (String.IsNullOrEmpty(port) && String.IsNullOrEmpty(host)) throw new InvalidOperationException("Give the serial port, such as COM3 or /dev/ttyUSB0, or a console server's host with its port, such as 10.0.0.5:4001.");

        int baudRate  = ReadNumber(parameters, "baudRate", 9600, 50, 4_000_000);
        int dataBits  = ReadNumber(parameters, "dataBits", 8, 5, 8);
        string parity = parameters.GetValueOrDefault("parity");
        int stopBits  = ReadNumber(parameters, "stopBits", 1, 1, 2);
        string flow   = parameters.GetValueOrDefault("flowControl");

        if (!String.IsNullOrEmpty(host)) {
            (string address, int tcpPort) = Ssh.ParseTarget(host, 0);
            if (tcpPort == 0) throw new InvalidOperationException("Give the console server's port with its host, such as 10.0.0.5:4001.");

            SerialCom.LineSettings settings = new SerialCom.LineSettings(baudRate, dataBits, SerialCom.ParseParity(parity), SerialCom.ParseStopBits(stopBits), SerialCom.ParseFlowControl(flow));
            return SerialCom.OpenTcpAsync(address, tcpPort, SerialCom.ParseTcpMode(parameters.GetValueOrDefault("mode")), settings, owner).GetAwaiter().GetResult();
        }

        return SerialCom.Open(port, baudRate, dataBits, parity, stopBits, flow, owner);
    }

    private static byte[] RunSerialCommand(HttpListenerContext ctx, Dictionary<string, string> parameters) => Connect(() => {
        string command = RequireCommand(parameters);
        return RunInSession(OpenSerial(parameters, Auth.GetPrincipal(ctx)), command, ReplyWait(parameters), Stopping(ctx));
    });

    private static byte[] UseSerialSession(HttpListenerContext ctx, Dictionary<string, string> parameters) =>
        UseSession(ctx, parameters, "serial", ["port", "host"], owner => OpenSerial(parameters, owner));

    //The parameters of the tools. Every session tool takes the same ones to use an open session.
    private static object SessionProperties => new {
        session   = new { type = "string", description = "Id of the open session to use, from an earlier result or the list of open sessions." },
        open      = new { type = "boolean", description = "True to open a new session, even when one of this kind is open." },
        input     = new { type = "string", description = "Text to type, such as a command; Enter is pressed after it. Leave it out to only read new output." },
        interrupt = new { type = "boolean", description = "True to press Ctrl+C and stop the running command." },
        close     = new { type = "boolean", description = "True to close the session." },
        wait      = new { type = "integer", description = $"Longest wait for output in seconds, at most 120. Defaults to {DEFAULT_SESSION_WAIT}." }
    };

    private static Dictionary<string, object> RemoteParameters(object target, object specific, string[] required = null) {
        Dictionary<string, object> properties = new Dictionary<string, object>();
        foreach (object part in new[] { target, specific }) {
            if (part is null) continue;
            foreach (System.Reflection.PropertyInfo property in part.GetType().GetProperties()) {
                properties[property.Name] = property.GetValue(part);
            }
        }

        Dictionary<string, object> schema = new Dictionary<string, object> { ["type"] = "object", ["properties"] = properties };
        if (required is { Length: > 0 }) schema["required"] = required;
        return schema;
    }

    private static object LoginTarget(string protocol) => new {
        device     = new { type = "string", description = $"A device in Pro-test's devices database, by name, hostname or IP address. Its address and saved credentials for {protocol} are used." },
        host       = new { type = "string", description = "Only for a target not in the devices database: a hostname or IP address, with :port unless it is the usual one." },
        credential = new { type = "string", description = CREDENTIAL_CHOICE + " It replaces the device's saved credentials." }
    };

    private static object CommandProperty(string timeout) => new {
        command = new { type = "string", description = "The command, as typed in the shell." },
        timeout = new { type = "integer", description = timeout }
    };

    private static object WinRmTarget => new {
        device = new { type = "string", description = "A Windows device in Pro-test's devices database, by name, hostname or IP address. Its hostname is used, or its IP address when it has none." },
        host   = new { type = "string", description = "Only for a target not in the devices database: a Windows hostname, or an IP address only when no hostname is found." }
    };

    private static object SerialProperties => new {
        port        = new { type = "string", description = "The Pro-test server's serial port, such as COM3 or /dev/ttyUSB0. Needed to open it, unless host is given." },
        host        = new { type = "string", description = "Only for a serial port of a console server or serial device server on the network, in place of port: its hostname or IP address with the TCP port of the serial port, such as 10.0.0.5:4001." },
        mode        = new { type = "string", @enum = new[] { "raw", "rfc2217" }, description = "Only with host, how the server serves the port: raw passes the bytes as they are, and the port's settings are the server's; rfc2217 is telnet that sets them from here. Defaults to raw. Set it only when the user gives it." },
        baudRate    = new { type = "integer", description = "Speed. Defaults to 9600." },
        dataBits    = new { type = "integer", description = "5 to 8. Defaults to 8." },
        parity      = new { type = "string", @enum = new[] { "none", "odd", "even", "mark", "space" }, description = "Defaults to none." },
        stopBits    = new { type = "integer", description = "1 or 2. Defaults to 1." },
        flowControl = new { type = "string", @enum = new[] { "none", "hardware" }, description = "Defaults to none." }
    };

    //How every session tool works. The first input goes with the call that opens the session, and none is spent on closing it: each call
    //sends the whole conversation again.
    private static string SESSION_GUIDANCE => "Send the first command in the call that opens the session, as its input. Put commands that only read, and do not depend on each other's output, in one input, one per line, such as one that turns a pager off and the next one. Send a command that changes something on its own. " +
        "To keep working in a session, pass its session id. A call with no session id and no target uses the only open session of this kind; set open to true to open another. Each call returns the new output once it stops for a moment. If running is true, the output did not end at a prompt yet: the command may still run or wait for input, so call again with the session id and no input to read more. " +
        "When a session to the same target is open, reuse it instead of opening a new one: the ones open now are listed at the end of the user's latest message, by id. They include the ones the user opened in their own windows: when the user asks you to work in one, or on its target, use it like your own. The user can also take a session over in its window: you can still use it, and the output includes what they type. " +
        "If the output asks for a password, never type one: ask the user to take over and type it, then read the output. " +
        $"Sessions stay open after you reply. One left at its prompt closes after {RemoteSession.IDLE_MINUTES} minutes without use, and ends what still runs in it, so do not spend a call on closing it. Set close to true only when the user asks, when no more can be open, or when you are done with one that is not at its prompt, but never for one the user opened in their window: only they close it.";

    //When a call names a vault credential: the user chooses it, the model never picks one of a device's credentials itself.
    private const string CREDENTIAL_CHOICE = "A credential in Pro-test's vault, by name. Only one the user names: when the device has more than one, ask the user which to use, never pick one yourself.";

    //How the SSH and telnet tools log in: the server uses the saved credentials, the model never sees them.
    private const string LOGS_IN = "Give a device: the server logs in with the device's vault credential or saved username and password, which you never see. Only for a host that is not in the devices database, give a vault credential with it. Never ask the user for a username or password, and never type one.";

    //Models that did not know a switch's manufacturer spent calls on another one's commands. Told by the tools, and by their loader, so the search loads with them.
    private const string MANUFACTURER_FIRST = "A network device's commands depend on its manufacturer: before the first one, find it and the model with search_devices, unless you know them.";

    private static bool TellsManufacturerFirst(string group, IEnumerable<Tool> authorized) => group is "ssh" or "telnet" && authorized.Any(tool => tool.Name == "search_devices");

    //One-off tools point to a session that is already open.
    private static string Reuse(string sessionTool) =>
        $"If a session to the same target is open, from this request or listed at the end of the user's latest message, call {sessionTool} with its id instead.";

    //A one-off command has no one to answer it, and nothing stops it but its time limit.
    private const string RUNS_TO_END = "The command must finish on its own and can not answer prompts: one that runs until stopped, such as tail -f, is stopped at the time limit.";

    //The time limit of a command, and how long a command without one waits for its output.
    private static string TIME_LIMIT => $"Time limit in seconds, at most 900. Defaults to {DEFAULT_COMMAND_TIMEOUT}. Set it only when the user asks.";
    private static string REPLY_WAIT => $"Longest wait for the output in seconds, at most 120. Defaults to {DEFAULT_REPLY_WAIT}. Set it only when the user asks.";
}
