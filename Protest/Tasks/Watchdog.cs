using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Protest.Tools;
using Protest.Http;

namespace Protest.Tasks;

internal static class Watchdog {
    private const long WEEK_IN_TICKS        = TimeSpan.TicksPerDay * 7;
    private const long FIVE_MINUTE_IN_TICKS = TimeSpan.TicksPerMinute * 5;
    private const int FIVE_MINUTE_IN_MILLI  = 300_000;

    public enum WatcherType : byte {
        icmp,
        tcp,
        dns,
        http,
        httpKeyword,
        tls
    }

    public enum NotifyWhen : byte {
        rise = 0,
        fall = 1,
        both = 2
    }

    public record Watcher {
        public string file;
        public bool enable;
        public WatcherType type;
        public string name;
        public string target;
        public int port;
        public int timeout;
        public string method;
        public string keyword;
        public string query;
        public bool[] httpstatus;
        public Protocols.Dns.RecordType rrtype;

        public int interval;
        public int retries;
        public bool ackerror;

        public long lastCheck;
        public short lastStatus = short.MinValue;
        public short baseline = short.MinValue;
        public int checking;

        public Lock mutex;
    }

    public record Notification {
        public string name;
        public SmtpProfiles.Profile smtpProfile;
        public NotifyWhen notify;
        public string[] recipients;
        public string[] watchers;
    }

    public static TaskWrapper task;
    public static bool HasWatchers => !watchers.IsEmpty;
    private static readonly ConcurrentDictionary<string, Watcher> watchers = new ConcurrentDictionary<string, Watcher>();
    private static ConcurrentBag<Notification> notifications = new ConcurrentBag<Notification>();

    private static readonly Lock notificationMutex = new Lock();

    private static readonly JsonSerializerOptions watcherSerializerOptions = new();
    private static readonly JsonSerializerOptions notificationSerializerOptions = new();

    private static readonly HttpClient sharedHttpClient = new HttpClient{ Timeout = TimeSpan.FromSeconds(15) };

    public static bool loaded = false;

    public static void LoadFromDisk() {
        if (loaded) return;
        loaded = true;

        watcherSerializerOptions.Converters.Add(new WatcherJsonConverter());
        notificationSerializerOptions.Converters.Add(new NotificationJsonConverter());

        DirectoryInfo dirWatchers = new DirectoryInfo(Data.DIR_WATCHDOG);
        if (dirWatchers.Exists) {
            FileInfo[] files = dirWatchers.GetFiles();
            for (int i = 0; i < files.Length; i++) {
                try {
                    string plain = File.ReadAllText(files[i].FullName);
                    Watcher watcher = JsonSerializer.Deserialize<Watcher>(plain, watcherSerializerOptions);
                    watcher.baseline = LoadBaseline(watcher);
                    watchers.TryAdd(files[i].Name, watcher);
                }
                catch (Exception ex) {
                    Logger.Debug(ex);
                }
            }
        }

        FileInfo fileNotifications = new FileInfo(Data.FILE_NOTIFICATIONS);
        if (fileNotifications.Exists) {
            try {
                string plain = File.ReadAllText(fileNotifications.FullName);
                notifications = JsonSerializer.Deserialize<ConcurrentBag<Notification>>(plain, notificationSerializerOptions);
            }
            catch (Exception ex) {
                Logger.Error(ex);
            }
        }
    }

    public static bool StartTask(string origin) {
        if (task is not null) return false;

        Thread thread = new Thread(() => WatchLoop());

        task = new TaskWrapper("Watchdog") {
            thread = thread,
            author = origin,
            TotalSteps = 0,
            CompletedSteps = 0
        };

        task.thread.Priority = ThreadPriority.Normal;
        task.thread.Start();

        return true;
    }

    public static bool StopTask(string origin) {
        if (task is null) return false;
        task.RequestCancel(origin);
        return true;
    }

    private static void WatchLoop() {
        //align time to the next 5-min interval
        long gap = (FIVE_MINUTE_IN_TICKS - DateTime.UtcNow.Ticks % FIVE_MINUTE_IN_TICKS) / 10_000;
        task?.status = TaskWrapper.TaskStatus.Idle;
        Thread.Sleep((int)gap);

        while (true) {
            task?.status = TaskWrapper.TaskStatus.Running;

            long loopStartTimeStamp = DateTime.UtcNow.Ticks;
            int nextSleep = FIVE_MINUTE_IN_MILLI;

            SmtpProfiles.Profile[] smtpProfiles = SmtpProfiles.Load();

            foreach (Watcher watcher in watchers.Values) {
                if (!watcher.enable) continue;

                long ticksElapsed = DateTime.UtcNow.Ticks - watcher.lastCheck;
                if (watcher.interval * TimeSpan.TicksPerMinute - ticksElapsed < 10_000_000) { // < 1s
                    //a check that is still queued or running must not be dispatched again
                    if (Interlocked.CompareExchange(ref watcher.checking, 1, 0) != 0) {
                        continue;
                    }

                    watcher.lastCheck = DateTime.UtcNow.Ticks;
                    _ = Task.Run(async () => {
                        try {
                            await Watch(watcher, smtpProfiles);
                        }
                        catch (Exception ex) {
                            Logger.Error(ex);
                        }
                        finally {
                            Interlocked.Exchange(ref watcher.checking, 0);
                        }
                    });
                }
                else {
                    int millisRemain = (int)((watcher.interval * TimeSpan.TicksPerMinute - ticksElapsed) / 10_000);
                    if (nextSleep > millisRemain) {
                        nextSleep = millisRemain;
                    }
                }
            }

            if (task is not null) {
                task.status = TaskWrapper.TaskStatus.Idle;
                task.Sleep(Math.Max(nextSleep - (int)((DateTime.UtcNow.Ticks - loopStartTimeStamp) / 10_000), 0));

                if (task.cancellationToken.IsCancellationRequested) {
                    task.status = TaskWrapper.TaskStatus.Canceling;
                    task.Dispose();
                    task = null;
                    return;
                }
            }
        }
    }

    private static async Task Watch(Watcher watcher, SmtpProfiles.Profile[] smtpProfiles) {
        short status = watcher.type switch {
            WatcherType.icmp        => CheckIcmp(watcher),
            WatcherType.tcp         => await CheckTcp(watcher),
            WatcherType.dns         => CheckDns(watcher),
            WatcherType.http        => await CheckHttp(watcher),
            WatcherType.httpKeyword => await CheckHttpKeyword(watcher),
            WatcherType.tls         => await CheckTls(watcher),
            _ => -9
        };

        short previous;
        lock (watcher.mutex) {
            //an edit replaces the watcher and a delete removes it, while it is being checked
            if (!watchers.TryGetValue(watcher.file, out Watcher current)) {
                return;
            }

            watcher = current;
            WriteResult(watcher, status);
            watcher.lastStatus = status;

            //an unreachable host tells nothing about its certificate
            if (watcher.type == WatcherType.tls && status == -1) {
                return;
            }

            previous = watcher.baseline;
            watcher.baseline = status;
        }

        if (previous == status || previous == short.MinValue) {
            return;
        }

        bool rise = previous < 0 && status >= 0;
        //for a certificate, a move from one problem to another, like from expiring to expired, is a fall too
        bool fall = status < 0 && (previous >= 0 || watcher.type == WatcherType.tls);

        if (!rise && !fall) {
            return;
        }

        //one email per recipient, even when more than one notification covers this watcher
        HashSet<string> notified = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (Notification notification in notifications) {
            if (notification.watchers?.Contains(watcher.file) != true) continue;

            bool wanted = rise
                ? notification.notify == NotifyWhen.rise || notification.notify == NotifyWhen.both
                : notification.notify == NotifyWhen.fall || notification.notify == NotifyWhen.both;

            if (!wanted) continue;

            SmtpProfiles.Profile profile = smtpProfiles?.FirstOrDefault(o => o?.guid == notification.smtpProfile?.guid);
            if (profile is null) continue;

            string[] recipients = notification.recipients?
                .Select(o => o?.Trim())
                .Where(o => !String.IsNullOrEmpty(o) && notified.Add(o))
                .ToArray() ?? [];

            if (recipients.Length == 0) continue;

            SendSmtpNotification(watcher, recipients, profile, status);
        }
    }

    private static short CheckIcmp(Watcher watcher) {
        using Ping ping = new Ping();
        short result = -1;

        for (int i = 0; i < watcher.retries; i++) {
            try {
                PingReply reply = ping.Send(watcher.target, watcher.timeout);
                if (reply.Status != IPStatus.Success) continue;
                result = (short)reply.RoundtripTime;
                break;
            }
            catch (Exception ex) {
                Logger.Debug(ex);
            }
        }

        return result;
    }

    private static async Task<short> CheckTcp(Watcher watcher) {
        short result = -1;
        for (int i = 0; i < watcher.retries; i++) {
            try {
                using TcpClient client = new TcpClient();
                using CancellationTokenSource cts = new CancellationTokenSource(watcher.timeout);

                long before = DateTime.UtcNow.Ticks;
                await client.ConnectAsync(watcher.target, watcher.port, cts.Token);
                long after = DateTime.UtcNow.Ticks;

                if (!client.Connected) {
                    client.Close();
                    continue;
                }

                client.Close();
                result = (short)((after - before) / 10_000);
                break;
            }
            catch (Exception ex) {
                Logger.Debug(ex);
            }
        }

        return result;
    }

    private static short CheckDns(Watcher watcher) {
        short result = -1;
        for (int i = 0; i < watcher.retries; i++) {
            Protocols.Dns.Resolve(
                new string[] { watcher.query },
                watcher.target,
                watcher.timeout,
                out ushort answerCount,
                out ushort authorityCount,
                out ushort additionalCount,
                Protocols.Dns.TransportMethod.auto,
                watcher.rrtype);

            if (answerCount + authorityCount + additionalCount == 0)
                continue;

            result = 0;
            break;
        }

        return result;
    }

    private static async Task<short> CheckHttp(Watcher watcher) {
        short result = -1;
        for (int i = 0; i < watcher.retries; i++) {
            try {
                //sharedHttpClient.DefaultRequestHeaders.Add("User-Agent", "Pro-test");

                HttpResponseMessage response = watcher.method switch {
                    "GET"    => await sharedHttpClient.GetAsync(watcher.target),
                    "POST"   => await sharedHttpClient.PostAsync(watcher.target, null),
                    "PUT"    => await sharedHttpClient.PutAsync(watcher.target, null),
                    "PATCH"  => await sharedHttpClient.PatchAsync(watcher.target, null),
                    "DELETE" => await sharedHttpClient.DeleteAsync(watcher.target),
                    _        => await sharedHttpClient.GetAsync(watcher.target),
                };

                int statusCode = (int)response.StatusCode;
                int category = statusCode / 100 - 1;

                if (watcher.httpstatus.Length <= category) continue;

                if (watcher.httpstatus[category]) {
                    result = 0;
                    break;
                }
                else {
                    result = (short)-statusCode;
                    break;
                }
            }
            catch (Exception ex) {
                Logger.Debug(ex);
            }
        }

        return result;
    }

    private static async Task<short> CheckHttpKeyword(Watcher watcher) {
        short result = -1;

        for (int i = 0; i < watcher.retries; i++) {
            try {
                //sharedHttpClient.DefaultRequestHeaders.Add("User-Agent", "Pro-test");

                HttpResponseMessage response = watcher.method switch {
                    "GET"    => await sharedHttpClient.GetAsync(watcher.target),
                    "POST"   => await sharedHttpClient.PostAsync(watcher.target, null),
                    "PUT"    => await sharedHttpClient.PutAsync(watcher.target, null),
                    "PATCH"  => await sharedHttpClient.PatchAsync(watcher.target, null),
                    "DELETE" => await sharedHttpClient.DeleteAsync(watcher.target),
                    _        => await sharedHttpClient.GetAsync(watcher.target),
                };

                int statusCode = (int)response.StatusCode;
                int category = statusCode / 100 - 1;

                if (category < 0 || watcher.httpstatus.Length <= category) continue;
                //if (!watcher.httpstatus[category]) continue;

                if (watcher.httpstatus[category]) {
                    byte[] buffer = await response.Content.ReadAsByteArrayAsync();
                    string content = Encoding.UTF8.GetString(buffer);
                    if (content.IndexOf(watcher.keyword, System.StringComparison.OrdinalIgnoreCase) < 0) continue;
                    result = 0;
                    break;
                }
                else {
                    result = (short)-statusCode;
                    break;
                }
            }
            catch (Exception ex) {
                Logger.Debug(ex);
            }
        }

        return result;
    }

    //  0  = valid
    // -1  = unreachable / failed
    // -2  = expired
    // -3  = expires within 7 days
    // -4  = not yet valid
    // -5  = not trusted, when errors are acknowledged
    public static async Task<short> CheckTls(Watcher watcher) {
        if (String.IsNullOrWhiteSpace(watcher.target)) return -1;

        string target = watcher.target.Trim();
        string host;
        int port;

        if (!target.Contains("://", StringComparison.Ordinal)) {
            target = "https://" + target;
        }

        if (!Uri.TryCreate(target, UriKind.Absolute, out Uri uri)) return -1;

        string scheme = uri.Scheme.ToLowerInvariant();

        if (scheme != "https" && scheme != "ftps") return -1;

        host = uri.Host;
        if (String.IsNullOrEmpty(host)) return -1;

        port = uri.IsDefaultPort
            ? scheme switch {
                "ftps" => 990,
                _ => 443
            }
            : uri.Port;

        if (port < 1 || port > 65535) return -1;

        return await CheckTls(host, port, watcher.timeout, watcher.retries, watcher.ackerror);
    }

    private static async Task<short> CheckTls(string host, int port, int timeout, int attempts, bool acknowledgeError) {
        timeout = Math.Max(timeout, 2000);

        for (int i = 0; i < Math.Max(attempts, 1); i++) {
            SslPolicyErrors policyErrors = SslPolicyErrors.None;
            X509Certificate2 cert2 = null;

            try {
                using TcpClient tcp = new TcpClient();
                using CancellationTokenSource cts = new CancellationTokenSource(timeout);
                await tcp.ConnectAsync(host, port, cts.Token);

                using NetworkStream networkStream = tcp.GetStream();
                using SslStream ssl = new SslStream(networkStream, false,
                    userCertificateValidationCallback: (_, certificate, chain, errors) => {
                        policyErrors = errors;
                        if (certificate != null) {
                            cert2 = certificate as X509Certificate2 ?? new X509Certificate2(certificate);
                        }

                        return true;
                    }
                );

                SslClientAuthenticationOptions sslOptions = new SslClientAuthenticationOptions {
                    TargetHost = host
                };
                cts.CancelAfter(timeout); //the handshake gets its own time once the host is reached
                await ssl.AuthenticateAsClientAsync(sslOptions, cts.Token);

                if (cert2 is null) continue;

                //NotBefore and NotAfter are local times
                long now = DateTime.UtcNow.Ticks;
                long notAfter = cert2.NotAfter.ToUniversalTime().Ticks;

                if (cert2.NotBefore.ToUniversalTime().Ticks > now) {
                    cert2.Dispose();
                    return -4;
                }

                if (notAfter < now) {
                    cert2.Dispose();
                    return -2;
                }

                if (notAfter < now + WEEK_IN_TICKS) {
                    cert2.Dispose();
                    return -3;
                }

                if (acknowledgeError && policyErrors != SslPolicyErrors.None) {
                    cert2.Dispose();
                    return -5;
                }

                return 0;
            }
            catch (Exception ex) {
                Logger.Debug(ex);
            }
        }

        return -1;
    }

    private static bool WriteResult(Watcher watcher, short result) {
        DateTime now = DateTime.UtcNow;
        string dir = Path.Join(Data.DIR_WATCHDOG, $"{watcher.file}_");
        string path = Path.Join(dir, now.ToString(Data.DATE_FORMAT_FILE));
        try {
            if (!Directory.Exists(dir)) { Directory.CreateDirectory(dir); }
            using FileStream stream = new FileStream(path, FileMode.Append);
            using BinaryWriter writer = new BinaryWriter(stream, Encoding.UTF8, false);
            writer.Write(((DateTimeOffset)now).ToUnixTimeMilliseconds()); //8 bytes
            writer.Write(result); //2 bytes
            stream.Close();
            return true;
        }
        catch (Exception ex) {
            Logger.Error(ex);
            return false;
        }
    }

    private static short LoadBaseline(Watcher watcher) {
        if (!Data.IsValidFilename(watcher.file)) return short.MinValue;

        DateTime today = DateTime.UtcNow.Date;
        for (int day = 0; day < 7; day++) {
            string path = Path.Join(Data.DIR_WATCHDOG, $"{watcher.file}_", today.AddDays(-day).ToString(Data.DATE_FORMAT_FILE));
            if (!File.Exists(path)) continue;

            byte[] bytes;
            try {
                bytes = File.ReadAllBytes(path);
            }
            catch (Exception ex) {
                Logger.Debug(ex);
                continue;
            }

            for (int i = bytes.Length / 10 * 10 - 10; i >= 0; i -= 10) {
                short status = BitConverter.ToInt16(bytes, i + 8);
                if (watcher.type == WatcherType.tls && status == -1) continue;
                return status;
            }
        }

        return short.MinValue;
    }

    internal static Watcher[] Snapshot() => watchers.Values.ToArray();

    //A watcher's results from a time on, [time in Unix milliseconds, 8 bytes][status, 2 bytes] each: the days they span, oldest first.
    internal static byte[] LoadSince(string file, DateTime from) {
        if (!Data.IsValidFilename(file)) return [];

        using MemoryStream results = new MemoryStream();
        for (DateTime day = from.Date; day <= DateTime.UtcNow.Date; day = day.AddDays(1)) {
            try {
                byte[] bytes = File.ReadAllBytes(Path.Join(Data.DIR_WATCHDOG, $"{file}_", day.ToString(Data.DATE_FORMAT_FILE)));
                results.Write(bytes);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return results.ToArray();
    }

    public static byte[] List() {
        StringBuilder builder = new StringBuilder();
        builder.Append('[');

        bool first = true;
        foreach (Watcher watcher in watchers.Values) {
            if (!first) builder.Append(',');
            builder.Append(JsonSerializer.Serialize(watcher, watcherSerializerOptions));
            first = false;
        }

        builder.Append(']');

        return Encoding.UTF8.GetBytes(builder.ToString());
    }

    public static byte[] View(HttpListenerContext ctx) {
        Dictionary<string, string> parameters = Listener.ParseQuery(ctx);

        if (parameters is null) {
            return null;
        }

        if (!parameters.TryGetValue("file", out string file)) {
            return null;
        }

        if (!parameters.TryGetValue("date", out string date)) {
            return null;
        }

        //both end up in the path
        if (!Data.IsValidFilename(file) || !Data.IsDigits(date, Data.DATE_FORMAT_FILE.Length)) {
            return null;
        }

        try {
            string path = Path.Join(Data.DIR_WATCHDOG, $"{file}_", date);
            byte[] bytes = File.ReadAllBytes(path);
            return bytes;
        }
        catch {
            return null;
        }
    }

    public static byte[] Create(HttpListenerContext ctx, string origin) {
        using StreamReader reader = new StreamReader(ctx.Request.InputStream, ctx.Request.ContentEncoding);
        string watcherString = reader.ReadToEnd();

        Dictionary<string, string> parameters = Listener.ParseQuery(ctx);

        if (parameters is null || !parameters.TryGetValue("file", out string file) || file is null) {
            file = Database.GenerateFilename();
        }
        else if (!Data.IsValidFilename(file)) {
            return Data.CODE_INVALID_ARGUMENT.Array;
        }

        try {
            string path = Path.Join(Data.DIR_WATCHDOG, file);
            bool exists = File.Exists(path);
            Watcher watcher = JsonSerializer.Deserialize<Watcher>(watcherString, watcherSerializerOptions);
            watcher.file = file;

            byte[] content = JsonSerializer.SerializeToUtf8Bytes(watcher, watcherSerializerOptions);

            if (!Directory.Exists(Data.DIR_WATCHDOG)) {
                Directory.CreateDirectory(Data.DIR_WATCHDOG);
            }

            File.WriteAllBytes(path, content);

            DirectoryInfo dirInfo = new DirectoryInfo($"{path}_");
            if (!dirInfo.Exists) {
                dirInfo.Create();
            }

            if (watchers.TryGetValue(file, out Watcher existing)) {
                //an edit keeps the last status, so a change across it is still notified, and only once
                lock (existing.mutex) {
                    watcher.mutex = existing.mutex;
                    watcher.baseline = existing.baseline;
                    watchers[file] = watcher;
                }
            }
            else {
                watchers[file] = watcher;
            }

            if (exists) {
                Logger.Action(origin, "Watchdog", $"Modify a watcher: {watcher.name}");
            }
            else {
                Logger.Action(origin, "Watchdog", $"Create a new watcher: {watcher.name}");
            }

            return content;
        }
        catch (Exception ex) {
            Logger.Error(ex);
            return Data.CODE_FAILED.Array;
        }
    }

    public static byte[] Delete(HttpListenerContext ctx, string origin) {
        Dictionary<string, string> parameters = Listener.ParseQuery(ctx);

        if (parameters is null) {
            return Data.CODE_INVALID_ARGUMENT.Array;
        }

        parameters.TryGetValue("file", out string file);
        if (!Data.IsValidFilename(file)) {
            return Data.CODE_INVALID_ARGUMENT.Array;
        }

        try {
            if (!watchers.Remove(file, out Watcher watcher)) {
                return Data.CODE_FILE_NOT_FOUND.Array;
            }

            lock (watcher.mutex) {
                string path = Path.Join(Data.DIR_WATCHDOG, file);
                Directory.Delete($"{path}_", true);
                File.Delete(path);
            }

            Logger.Action(origin, "Watchdog", $"Delete watcher: {watcher.name}");
        }
        catch (Exception ex) {
            Logger.Error(ex);
            return Data.CODE_FAILED.Array;
        }

        return Data.CODE_OK.Array;
    }

    internal static int DeleteOlderThan(int days) {
        days = Math.Max(days, DataRetention.MIN_DAYS);
        int deletedCount = 0;

        try {
            DirectoryInfo root = new DirectoryInfo(Data.DIR_WATCHDOG);
            if (!root.Exists) return 0;

            DateTime cutoff = DateTime.UtcNow.AddDays(-days).Date;

            foreach (DirectoryInfo resultDir in root.GetDirectories("*_")) {
                foreach (FileInfo file in resultDir.GetFiles()) {
                    if (!DateTime.TryParseExact(file.Name, Data.DATE_FORMAT_FILE, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out DateTime fileDate)) {
                        continue;
                    }

                    if (fileDate >= cutoff) continue;

                    try {
                        file.Delete();
                        deletedCount++;
                    }
                    catch (Exception ex) {
                        Logger.Error(ex);
                    }
                }
            }
        }
        catch (Exception ex) {
            Logger.Error(ex);
        }

        return deletedCount;
    }


    public static byte[] ListNotifications() {
        try {
            byte[] json = JsonSerializer.SerializeToUtf8Bytes(notifications, notificationSerializerOptions);
            return json;
        }
        catch {
            return Data.CODE_FAILED.Array;
        }
    }

    public static byte[] SaveNotifications(HttpListenerContext ctx, string origin) {
        using StreamReader reader = new StreamReader(ctx.Request.InputStream, ctx.Request.ContentEncoding);
        string payload = reader.ReadToEnd();

        if (String.IsNullOrEmpty(payload)) {
            return Data.CODE_INVALID_ARGUMENT.Array;
        }

        try {
            notifications = JsonSerializer.Deserialize<ConcurrentBag<Notification>>(payload, notificationSerializerOptions);

            lock (notificationMutex) {
                File.WriteAllText(Data.FILE_NOTIFICATIONS, payload);
            }

            Logger.Action(origin, "Watchdog", $"Modified watchdog notifications");

            return Data.CODE_OK.Array;

        }
        catch (Exception ex) {
            Logger.Error(ex);
            return Data.CODE_FAILED.Array;
        }
    }

    public static void SendSmtpNotification(Watcher watcher, string[] recipients, SmtpProfiles.Profile profile, short status) {
        const string greenDot  = "&#128994;"; //🟢
        const string blueDot   = "&#128309;"; //🔵
        const string yellowDot = "&#128993;"; //🟡
        const string orangeDot = "&#128992;"; //🟠
        const string redDot    = "&#128308;"; //🔴
        const string purpleDot = "&#128995;"; //🟣

        /*string dotEmoji = status switch {
             0 => "🟢",
            -4 => "🔵",
            -3 => "🟡",
            -2 => "🟠",
            -1 => "🔴",
            _  => "🟢",
        };*/

        StringBuilder body = new StringBuilder();
        body.Append("<tr><td style=\"padding:10px\"></td></tr>");

        body.Append("<tr><td style=\"height:40px;font-size:20px\"><b>");

        switch (status) {
        case 0 : body.Append(greenDot);  break; //ok
        case -1: body.Append(redDot);    break; //unreachable
        case -2: body.Append(orangeDot); break; //expired
        case -3: body.Append(yellowDot); break; //expiration warning
        case -4: body.Append(blueDot);   break; //tls not yet valid
        case -5: body.Append(purpleDot); break; //tls not trusted
        default: body.Append(greenDot);  break;
        }

        string stringStatus = watcher.type switch {
            WatcherType.icmp        => status < 0 ? "Host is unreachable" : "Host is reachable",
            WatcherType.tcp         => status < 0 ? "Connection failed" : "Connection succeeded",
            WatcherType.dns         => status < 0 ? "Domain is not resolved" : "Domain is resolved",
            WatcherType.http        => status < 0 ? "Response not valid" : "Response is valid",
            WatcherType.httpKeyword => status < 0 ? "Keyword not found" : "Keyword is found",

            WatcherType.tls => status switch {
                 0 => "Certificate is valid",
                -2 => "Certificate expired",
                -3 => "Expiration warning",
                -4 => "Certificate is not yet valid",
                -5 => "Certificate is not trusted",
                _  => $"Unknown status: {status}",
            },

            _ => String.Empty
        };

        string target = watcher.type == WatcherType.tcp
            ? $"{watcher.target}:{watcher.port}"
            : watcher.target;

        body.Append($"&nbsp;{stringStatus}");
        body.Append("</b></td></tr>");


        body.Append("<tr><td style=\"height:28px;font-size:18px\">");
        switch (watcher.type) {
        case WatcherType.icmp:
            if (status < 0) {
                body.Append($"<b>{watcher.target}</b> stopped responding to ICMP requests.");
            }
            else {
                body.Append($"<b>{watcher.target}</b> is now responding to ICMP requests.");
            }
            break;

        case WatcherType.tcp:
            if (status < 0) {
                body.Append($"<b>{watcher.target}</b> stopped listening on TCP port {watcher.port}.");
            }
            else {
                body.Append($"<b>{watcher.target}</b> is now listening on TCP port {watcher.port}.");
            }
            break;

        case WatcherType.dns:
            if (status < 0) {
                body.Append($"<b>{watcher.query}</b>'s IP address could not be found on {watcher.target}.");
            }
            else {
                body.Append($"<b>{watcher.query}</b>'s IP address is now found on {watcher.target}.");
            }
            break;

        case WatcherType.http:
            if (status < 0) {
                if (status <= -100) {
                    body.Append($"HTTP response from <b>{watcher.target}</b> is not valid. Server responded with a HTTP status of \"{status * -1}\"");
                }
                else {
                    body.Append($"HTTP response from <b>{watcher.target}</b> is not valid.");
                }
            }
            else {
                body.Append($"HTTP response from <b>{watcher.target}</b> is now valid.");
            }
            break;

        case WatcherType.httpKeyword:
            if (status < 0) {
                if (status <= -100) {
                    body.Append($"Keyword <b>{watcher.keyword}</b> is not found on {watcher.target}. Server responded with a HTTP status of \"{status * -1}\"");
                }
                else {
                    body.Append($"Keyword <b>{watcher.keyword}</b> is not found on {watcher.target}.");
                }
            }
            else {
                body.Append($"Keyword <b>{watcher.keyword}</b> is now found on {watcher.target}.");
            }
            break;

        case WatcherType.tls:
            switch (status) {
            case  0: body.Append($"Certificate for <b>{watcher.target}</b> is now valid."); break;
            case -2: body.Append($"Certificate for <b>{watcher.target}</b> is expired."); break;
            case -3: body.Append($"Certificate for <b>{watcher.target}</b> is close to its expiration date."); break;
            case -4: body.Append($"Activation date of the certificate of <b>{watcher.target}</b> hasn't been reached."); break;
            case -5: body.Append($"Certificate for <b>{watcher.target}</b> is not trusted."); break;
            default: body.Append($"Unknown status code: {status} for {watcher.target}."); break;
            }
            break;
        }
        body.Append("</td></tr>");


        //body.Append("<tr><td style=\"padding:10px;font-size:16\">");
        //body.Append($"");
        //body.Append("</td></tr>");

        body.Append("<tr><td style=\"padding:10px\"></td></tr>");

#if !DEBUG
        try
#endif
        {
            string subject = $"Watchdog notification - {target} - {DateTime.Now.ToString(Data.DATETIME_FORMAT_TIMEZONE)}";
            SmtpProfiles.Send(profile, recipients, subject, EmailTemplate.Render("Watchdog", 640, "center", body.ToString()));
        }
#if !DEBUG
        catch (Exception ex) { Logger.Error(ex); }
#endif
    }
}

file sealed class WatcherJsonConverter : JsonConverter<Watchdog.Watcher> {
    public override Watchdog.Watcher Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) {
        Watchdog.Watcher watcher = new Watchdog.Watcher();

        while (reader.Read()) {
            if (reader.TokenType == JsonTokenType.EndObject) {
                break;
            }

            if (reader.TokenType == JsonTokenType.PropertyName) {
                string propertyName = reader.GetString();
                reader.Read();

                switch (propertyName) {
                case "file"   : watcher.file    = reader.GetString(); break;
                case "enable" : watcher.enable  = reader.GetBoolean(); break;
                case "name"   : watcher.name    = reader.GetString(); break;
                case "target" : watcher.target  = reader.GetString(); break;
                case "port"   : watcher.port    = reader.GetInt32(); break;
                case "timeout": watcher.timeout = Math.Max(reader.GetInt32(), 5); break;
                case "method" : watcher.method  = reader.GetString(); break;
                case "keyword": watcher.keyword = reader.GetString(); break;
                case "query"  : watcher.query   = reader.GetString(); break;

                case "type":
                    string typeString = reader.GetString().ToUpper();
                    watcher.type = typeString switch {
                        "ICMP"         => Watchdog.WatcherType.icmp,
                        "TCP"          => Watchdog.WatcherType.tcp,
                        "DNS"          => Watchdog.WatcherType.dns,
                        "HTTP"         => Watchdog.WatcherType.http,
                        "HTTP KEYWORD" => Watchdog.WatcherType.httpKeyword,
                        "TLS"          => Watchdog.WatcherType.tls,
                        _              => Watchdog.WatcherType.icmp,
                    };
                    break;

                case "rrtype":
                    string rrtypeString = reader.GetString().ToUpper();
                    watcher.rrtype = rrtypeString switch {
                        "A"     => Protocols.Dns.RecordType.A,
                        "NS"    => Protocols.Dns.RecordType.NS,
                        "CNAME" => Protocols.Dns.RecordType.CNAME,
                        "SOA"   => Protocols.Dns.RecordType.SOA,
                        "PTR"   => Protocols.Dns.RecordType.PTR,
                        "MX"    => Protocols.Dns.RecordType.MX,
                        "TXT"   => Protocols.Dns.RecordType.TXT,
                        "AAAA"  => Protocols.Dns.RecordType.AAAA,
                        "SRV"   => Protocols.Dns.RecordType.SRV,
                        _       => Protocols.Dns.RecordType.A,
                    };
                    break;

                case "httpstatus":
                    List<bool> httpStatusList = new List<bool>();
                    while (reader.Read() && reader.TokenType != JsonTokenType.EndArray) {
                        httpStatusList.Add(reader.GetBoolean());
                    }
                    watcher.httpstatus = httpStatusList.ToArray();
                    break;

                case "interval":
                    watcher.interval = reader.GetInt32();
                    break;

                case "retries":
                    watcher.retries = Math.Max(reader.GetInt32(), 1);
                    break;


                case "ackerror":
                    watcher.ackerror = reader.GetBoolean();
                    break;
                }
            }
        }

        watcher.mutex = new Lock();

        return watcher;
    }

    public override void Write(Utf8JsonWriter writer, Watchdog.Watcher value, JsonSerializerOptions options) {
        writer.WriteStartObject();

        writer.WriteString("file"u8, value.file);
        writer.WriteBoolean("enable"u8, value.enable);
        writer.WriteString("name"u8, value.name);
        writer.WriteString("target"u8, value.target);
        writer.WriteNumber("port"u8, value.port);
        writer.WriteNumber("timeout"u8, value.timeout);
        writer.WriteString("method"u8, value.method);
        writer.WriteString("keyword"u8, value.keyword);
        writer.WriteString("query"u8, value.query);

        writer.WriteString("type"u8, value.type switch {
            Watchdog.WatcherType.icmp        => "ICMP",
            Watchdog.WatcherType.tcp         => "TCP",
            Watchdog.WatcherType.dns         => "DNS",
            Watchdog.WatcherType.http        => "HTTP",
            Watchdog.WatcherType.httpKeyword => "HTTP keyword",
            Watchdog.WatcherType.tls         => "TLS",
            _                                => "ICMP"
        });

        writer.WriteString("rrtype"u8, value.rrtype switch {
            Protocols.Dns.RecordType.A     => "A",
            Protocols.Dns.RecordType.NS    => "NS",
            Protocols.Dns.RecordType.CNAME => "CNAME",
            Protocols.Dns.RecordType.SOA   => "SOA",
            Protocols.Dns.RecordType.PTR   => "PTR",
            Protocols.Dns.RecordType.MX    => "MX",
            Protocols.Dns.RecordType.TXT   => "TXT",
            Protocols.Dns.RecordType.AAAA  => "AAAA",
            Protocols.Dns.RecordType.SRV   => "SRV",
            _ => "A"
        });

        writer.WritePropertyName("httpstatus"u8);
        writer.WriteStartArray();
        if (value.httpstatus is not null) {
            for (int i = 0; i < value.httpstatus.Length; i++) {
                writer.WriteBooleanValue(value.httpstatus[i]);
            }
        }
        writer.WriteEndArray();

        writer.WriteNumber("interval"u8, value.interval);
        writer.WriteNumber("retries"u8, value.retries);
        writer.WriteBoolean("ackerror"u8, value.ackerror);

        writer.WriteEndObject();
    }
}

file sealed class NotificationJsonConverter : JsonConverter<ConcurrentBag<Watchdog.Notification>> {
    public override ConcurrentBag<Watchdog.Notification> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) {
        if (reader.TokenType != JsonTokenType.StartArray) {
            throw new JsonException();
        }

        ConcurrentBag<Watchdog.Notification> bag = new ConcurrentBag<Watchdog.Notification>();

        while (reader.Read()) {
            if (reader.TokenType == JsonTokenType.EndArray) {
                break;
            }

            if (reader.TokenType != JsonTokenType.StartObject) {
                throw new JsonException();
            }

            Watchdog.Notification notification = ReadNotification(ref reader, options);
            bag.Add(notification);
        }

        return bag;
    }

    private static Watchdog.Notification ReadNotification(ref Utf8JsonReader reader, JsonSerializerOptions options) {
        Watchdog.Notification notification = new Watchdog.Notification();
        SmtpProfiles.Profile[] profiles = SmtpProfiles.Load();

        while (reader.Read()) {
            if (reader.TokenType == JsonTokenType.EndObject) {
                break;
            }

            if (reader.TokenType != JsonTokenType.PropertyName) {
                throw new JsonException();
            }

            string propertyName = reader.GetString();

            reader.Read();

            switch (propertyName) {
            case "name":
                notification.name = reader.GetString();
                break;
            case "notify":
                notification.notify = (Watchdog.NotifyWhen)reader.GetInt32();
                break;
            case "recipients":
                try {
                    notification.recipients = JsonSerializer.Deserialize<string[]>(ref reader, options);
                }
                catch (JsonException ex){
                    Logger.Error(ex);
                }
                break;
            case "watchers":
                try {
                    notification.watchers = JsonSerializer.Deserialize<string[]>(ref reader, options);
                }
                catch (JsonException ex) {
                    Logger.Error(ex);
                }
                break;

            case "smtpprofile":
                if (reader.TokenType != JsonTokenType.String) {
                    break;
                }

                Guid guid = reader.GetGuid();
                SmtpProfiles.Profile profile = Array.Find(profiles, o => o.guid == guid);
                if (profile is not null) {
                    notification.smtpProfile = profile;
                }
                break;

            default:
                reader.Skip();
                break;
            }
        }

        return notification;
    }

    public override void Write(Utf8JsonWriter writer, ConcurrentBag<Watchdog.Notification> value, JsonSerializerOptions options) {
        writer.WriteStartArray();

        foreach (Watchdog.Notification notification in value) {
            writer.WriteStartObject();

            writer.WriteString("name"u8, notification.name);
            writer.WriteString("smtpprofile"u8, notification.smtpProfile?.guid ?? Guid.Empty);
            writer.WriteNumber("notify"u8, (int)notification.notify);

            writer.WritePropertyName("recipients"u8);
            writer.WriteStartArray();
            for (int j = 0; j < notification.recipients.Length; j++) {
                writer.WriteStringValue(notification.recipients[j]);
            }
            writer.WriteEndArray();

            writer.WritePropertyName("watchers"u8);
            writer.WriteStartArray();
            for (int j = 0; j < notification.watchers.Length; j++) {
                writer.WriteStringValue(notification.watchers[j]);
            }
            writer.WriteEndArray();

            writer.WriteEndObject();
        }

        writer.WriteEndArray();
    }
}