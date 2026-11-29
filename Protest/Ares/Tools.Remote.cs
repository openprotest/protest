using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Protest.Http;
using Protest.Protocols;
using Protest.Tools;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace Protest.Ares;

//Remote access: the local Terminal, SSH, the remote shell, telnet and the serial console. Each runs one command at a time, or keeps a session open
//for troubleshooting that the user can take over in its window. Credentials stay on the server: the model names a device or a vault credential, never a password.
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
        ex is SocketException or SshException or IOException or UnauthorizedAccessException or TimeoutException or OperationCanceledException
            or ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception;

    private static byte[] Connect(Func<byte[]> run) {
        try {
            return run();
        }
        catch (Exception ex) when (IsConnectionFailure(ex)) {
            return ToolError(ex.Message);
        }
    }

    //A call to a session that is not the user's, of another kind, or no longer open, is refused before it is put to the user.
    private static string SessionCheck(HttpListenerContext ctx, string kind, Dictionary<string, string> parameters) {
        string id = parameters.GetValueOrDefault("session")?.Trim();
        if (String.IsNullOrEmpty(id)) return null;

        RemoteSession.Session session = RemoteSession.Find(id, Auth.GetPrincipal(ctx));
        return SessionRefusal(session?.Kind == kind ? session : null);
    }

    //Earlier requests reach the model as text, without their tool results: the description names the user's open sessions,
    //so a later request can find and reuse one.
    private static Tool DescribeSessions(Tool tool, HttpListenerContext ctx) {
        if (tool.Session is null) return tool;

        string[] open = RemoteSession.List(Auth.GetPrincipal(ctx), tool.Session)
            .Select(session => $"{session.Id} ({session.Target}{(session.CurrentState == RemoteSession.State.TakenOver ? ", the user has it open in a window too" : String.Empty)})")
            .ToArray();

        return tool with {
            Description = $"{tool.Description} {(open.Length == 0 ? "No session of this kind is open now." : $"Open sessions you can reuse, by id: {String.Join("; ", open)}.")}"
        };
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

            if (parameters.GetValueOrDefault("close") == "true") {
                RemoteSession.End(session);
                return JsonSerializer.SerializeToUtf8Bytes(new { session = session.Id, output = String.Empty, running = false, closed = true });
            }

            if (interrupt || !String.IsNullOrEmpty(input)) {
                RemoteSession.SendAsync(session, input ?? String.Empty, interrupt).GetAwaiter().GetResult();
            }

            (string output, bool running, bool closed) = RemoteSession.ReadAsync(session, TimeSpan.FromSeconds(wait)).GetAwaiter().GetResult();
            //takenOver: the user has the session open in a window too, its card can not take it over again
            return JsonSerializer.SerializeToUtf8Bytes(new {
                session   = session.Id,
                output    = RemoteSession.Shorten(RemoteSession.PlainText(output), 4_000, 12_000),
                running,
                closed,
                takenOver = !closed && session.CurrentState == RemoteSession.State.TakenOver
            });
        });
    }

    //One command in a short session, for connections without a command channel: what it printed until the output stopped, without what came before.
    private static byte[] RunInSession(RemoteSession.Session session, string command, int wait) {
        try {
            RemoteSession.ReadAsync(session, TimeSpan.FromSeconds(3)).GetAwaiter().GetResult(); //the banner and the prompt
            RemoteSession.SendAsync(session, command, false).GetAwaiter().GetResult();
            (string output, bool running, _) = RemoteSession.ReadAsync(session, TimeSpan.FromSeconds(wait)).GetAwaiter().GetResult();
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

    //Where to connect and how to log in. A device names its address and its saved login, a host needs a vault credential for one.
    //Saved logins and vault credentials need the vault permission, like in the windows, and finding a device by name needs the devices one.
    private sealed record Login(string Host, int Port, string Device, string Username, string Password, AuthenticationMethod[] Methods);

    private static Login ResolveLogin(HttpListenerContext ctx, Dictionary<string, string> parameters, string protocol, int defaultPort, bool sshKeys) {
        string deviceName = parameters.GetValueOrDefault("device")?.Trim();
        string host = parameters.GetValueOrDefault("host")?.Trim();
        string credential = parameters.GetValueOrDefault("credential")?.Trim();
        string username = String.Empty, password = String.Empty, file = null;
        AuthenticationMethod[] methods = null;
        int port = defaultPort;

        if (!String.IsNullOrEmpty(deviceName)) {
            (file, Database.Entry entry) = RequireDevice(ctx, deviceName);
            (host, port) = Ssh.DeviceTarget(entry.attributes, protocol, defaultPort);
            if (String.IsNullOrEmpty(host)) throw new InvalidOperationException($"The device {deviceName} has no address.");

            if (String.IsNullOrEmpty(credential)) {
                if (!Vault.CanRead(ctx)) throw new InvalidOperationException("You are not authorized to use the devices' saved logins.");
                (username, password) = Ssh.DeviceLogin(entry.attributes, protocol);
            }
        }
        else if (!String.IsNullOrEmpty(host)) {
            (host, port) = Ssh.ParseTarget(host, defaultPort);
        }
        else {
            throw new InvalidOperationException("Give a device, or a host.");
        }

        if (!String.IsNullOrEmpty(credential)) {
            if (!Vault.CanRead(ctx)) throw new InvalidOperationException("You are not authorized to use the vault's credentials.");

            Guid? guid = Vault.Load().FirstOrDefault(entry => String.Equals(entry.name, credential, StringComparison.OrdinalIgnoreCase))?.guid
                ?? (sshKeys ? VaultSshKeys.Load().FirstOrDefault(entry => String.Equals(entry.name, credential, StringComparison.OrdinalIgnoreCase))?.guid : null);
            if (guid is null) throw new InvalidOperationException($"No credential in the vault is named {credential}.");

            if (sshKeys) {
                methods = CredentialResolver.Resolve(ctx, guid.ToString(), ref username, ref password, out _);
            }
            else if (Vault.FromGuid(guid.Value, out Vault.CredentialEntry entry)) {
                (username, password) = (entry.username, entry.password);
            }
        }

        return new Login(host, port, file, username, password, methods);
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

    //Terminal
    private static byte[] RunTerminalCommand(HttpListenerContext ctx, Dictionary<string, string> parameters) => Connect(() =>
        CommandResultJson(Terminal.RunCommand(RequireCommand(parameters), TimeLimit(parameters), Auth.GetPrincipal(ctx))));

    private static byte[] UseTerminalSession(HttpListenerContext ctx, Dictionary<string, string> parameters) =>
        UseSession(ctx, parameters, "terminal", [], owner => Terminal.OpenSessionAsync(owner).GetAwaiter().GetResult());

    //SSH
    private static byte[] RunSshCommand(HttpListenerContext ctx, Dictionary<string, string> parameters) => Connect(() => {
        string command = RequireCommand(parameters);
        Login login = ResolveLogin(ctx, parameters, "ssh", 22, true);
        return CommandResultJson(Ssh.Run(login.Host, login.Port, LoginUsername(login), SshMethods(login), command, TimeLimit(parameters), Auth.GetPrincipal(ctx), login.Device));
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
            : Ssh.DeviceTarget(RequireDevice(ctx, device).entry.attributes, "winrm", 0).host;
        if (!WinRM.IsValidHost(host)) throw new InvalidOperationException("Give a valid hostname or IP address, or a device.");
        return host;
    }

    private const string WINDOWS_ONLY = "The remote shell is available on Windows servers only.";

    private static byte[] RunWinRmCommand(HttpListenerContext ctx, Dictionary<string, string> parameters) => Connect(() => OperatingSystem.IsWindows()
        ? CommandResultJson(WinRM.Run(WinRmHost(ctx, parameters), RequireCommand(parameters), TimeLimit(parameters), Auth.GetPrincipal(ctx)))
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
        return RunInSession(OpenTelnet(ctx, parameters, Auth.GetPrincipal(ctx)), command, ReplyWait(parameters));
    });

    private static byte[] UseTelnetSession(HttpListenerContext ctx, Dictionary<string, string> parameters) =>
        UseSession(ctx, parameters, "telnet", ["device", "host"], owner => OpenTelnet(ctx, parameters, owner));

    //Serial console, with the settings of the RS-232 console window
    private static RemoteSession.Session OpenSerial(Dictionary<string, string> parameters, string owner) {
        string port = parameters.GetValueOrDefault("port")?.Trim();
        if (String.IsNullOrEmpty(port)) throw new InvalidOperationException("Give the serial port, such as COM3 or /dev/ttyUSB0.");

        return SerialCom.Open(port,
            ReadNumber(parameters, "baudRate", 9600, 50, 4_000_000),
            ReadNumber(parameters, "dataBits", 8, 5, 8),
            parameters.GetValueOrDefault("parity"),
            ReadNumber(parameters, "stopBits", 1, 1, 2),
            parameters.GetValueOrDefault("flowControl"),
            owner);
    }

    private static byte[] RunSerialCommand(HttpListenerContext ctx, Dictionary<string, string> parameters) => Connect(() => {
        string command = RequireCommand(parameters);
        return RunInSession(OpenSerial(parameters, Auth.GetPrincipal(ctx)), command, ReplyWait(parameters));
    });

    private static byte[] UseSerialSession(HttpListenerContext ctx, Dictionary<string, string> parameters) =>
        UseSession(ctx, parameters, "serial", ["port"], owner => OpenSerial(parameters, owner));

    //The parameters of the tools. Every session tool takes the same ones to use an open session.
    private static object SessionProperties => new {
        session   = new { type = "string", description = "Id of an open session." },
        open      = new { type = "boolean", description = "Open a new session, even when one of this kind is open." },
        input     = new { type = "string", description = "Text to type, such as a command; Enter is pressed after it. Leave it out to only read new output." },
        interrupt = new { type = "boolean", description = "Press Ctrl+C to stop the running command." },
        close     = new { type = "boolean", description = "Close the session." },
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
        device     = new { type = "string", description = $"A device in Pro-test's devices database, by name, hostname or IP address. Its address and saved {protocol} login are used." },
        host       = new { type = "string", description = "A hostname or IP address, with :port for a port other than the usual one, when there is no device." },
        credential = new { type = "string", description = "A credential saved in Pro-test's vault, only when the user names one. It replaces the device's saved login." }
    };

    private static object CommandProperty(string timeout) => new {
        command = new { type = "string", description = "The command, as typed in the shell." },
        timeout = new { type = "integer", description = timeout }
    };

    private static object WinRmTarget => new {
        device = new { type = "string", description = "A Windows device in Pro-test's devices database, by name, hostname or IP address." },
        host   = new { type = "string", description = "A Windows hostname or IP address, when there is no device." }
    };

    private static object SerialProperties => new {
        port        = new { type = "string", description = "The Pro-test server's serial port, such as COM3 or /dev/ttyUSB0. Needed to open it." },
        baudRate    = new { type = "integer", description = "Speed. Defaults to 9600." },
        dataBits    = new { type = "integer", description = "5 to 8. Defaults to 8." },
        parity      = new { type = "string", @enum = new[] { "none", "odd", "even", "mark", "space" }, description = "Defaults to none." },
        stopBits    = new { type = "integer", description = "1 or 2. Defaults to 1." },
        flowControl = new { type = "string", @enum = new[] { "none", "hardware" }, description = "Defaults to none." }
    };

    private const string SESSION_GUIDANCE = "Open a session by giving its target, if it has one, then pass the session id from the result in later calls. A call with neither uses the only open session of this kind; set open to start another one. Each call types the input, presses Enter, and returns the new output once it pauses. Output can pause before a command ends: when running is true or the command is not done, call again without input to read more. A session stays open after you reply, until you or the user close it: on later requests, reuse an open session to the same target instead of opening one, and read its output first if you have not seen it lately. The user can take a session over in its window and type in it too: you keep your access, and the output includes what they typed. If a command asks for a password, do not answer it: ask the user to take over and type it, then read the output to continue. Close sessions you no longer need.";

    //One-off tools point to a session that is already open.
    private const string REUSE_GUIDANCE = "If a session to the same target is already open, from this request or an earlier one, use it instead.";

    //The time limit of a command, and how long a command without one waits for its output.
    private static string TIME_LIMIT => $"Time limit in seconds, at most 900, after which the command is stopped. Defaults to {DEFAULT_COMMAND_TIMEOUT}.";
    private static string REPLY_WAIT => $"Longest wait for the output in seconds, at most 120. Defaults to {DEFAULT_REPLY_WAIT}.";
}
