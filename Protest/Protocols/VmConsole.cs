using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;

namespace Protest.Protocols;

//The VM consoles that Proxmox VE, VMware ESXi and XCP-ng (or XenServer) hand out through their APIs: a VNC server, which
//the VNC gateway logs in to. The gateway logs in to the API with the user's account, which never reaches the browser.
internal static partial class VmConsole {
    private const int TIMEOUT = 20_000;

    //A hypervisor whose API opens its VMs' consoles: its name, its API's port, and a session of it.
    internal sealed record Platform(string Name, int Port, Func<string, int, string, Session> Create);

    private static readonly Dictionary<string, Platform> platforms = new Dictionary<string, Platform> {
        ["proxmox"] = new Platform("Proxmox", 8006, (host, port, thumbprint) => new Proxmox(host, port, thumbprint)),
        ["esxi"]    = new Platform("ESXi",    443,  (host, port, thumbprint) => new Esxi(host, port, thumbprint)),
        ["xen"]     = new Platform("XCP-ng",  443,  (host, port, thumbprint) => new Xen(host, port, thumbprint))
    };

    //null for a name that isn't one
    internal static Platform FindPlatform(string name) => name is not null && platforms.TryGetValue(name, out Platform platform) ? platform : null;

    internal sealed record Machine(string id, string name, string state);

    //What the user is told: the host's own answer, or what went wrong on the way to it.
    internal class ConsoleException(string message) : Exception(message);

    //A certificate that this machine doesn't trust and the user hasn't approved: its fingerprint is the user's to check,
    //in the console's dialog.
    internal sealed class UntrustedCertificateException(string fingerprint, SslPolicyErrors errors)
        : ConsoleException("The host's certificate is not the one approved: connect from the dialog to check it") {
        internal readonly string Fingerprint = fingerprint;
        internal readonly SslPolicyErrors Errors = errors;
    }

    private static string Authority(string host, int port) => host.Contains(':') ? $"[{host}]:{port}" : $"{host}:{port}";

    //Trusts the certificates that this machine trusts, and those approved by their SHA-256 thumbprint: by the user, or by
    //the API for the other hosts of its pool. The last one refused is the user's to approve.
    internal sealed class CertificateTrust {
        private readonly HashSet<string> approved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        internal string RefusedThumbprint { get; private set; }
        internal SslPolicyErrors RefusedErrors { get; private set; }

        internal CertificateTrust(string thumbprint) => Approve(thumbprint);

        internal void Approve(string thumbprint) {
            if (thumbprint is { Length: 64 } && thumbprint.All(Uri.IsHexDigit)) {
                lock (approved) approved.Add(thumbprint);
            }
        }

        internal bool Validate(object sender, X509Certificate certificate, X509Chain chain, SslPolicyErrors errors) {
            if (certificate is null) return false;
            if (errors == SslPolicyErrors.None) return true;

            string thumbprint = certificate.GetCertHashString(HashAlgorithmName.SHA256);
            lock (approved) {
                if (approved.Contains(thumbprint)) return true;
            }

            RefusedThumbprint = thumbprint;
            RefusedErrors = errors;
            return false;
        }
    }

    //An API session, for a listing or for a console, which lasts as long as the console.
    internal abstract class Session : IAsyncDisposable {
        protected readonly string host;
        protected readonly int port;
        protected readonly CertificateTrust trust;
        protected readonly HttpClient client;

        protected Session(string host, int port, string thumbprint) {
            this.host = host;
            this.port = port;
            trust = new CertificateTrust(thumbprint);

            SocketsHttpHandler handler = new SocketsHttpHandler {
                AllowAutoRedirect = false, //the account only goes to the host
                UseCookies = false,
                ConnectTimeout = TimeSpan.FromSeconds(10),
                SslOptions = new SslClientAuthenticationOptions { RemoteCertificateValidationCallback = trust.Validate }
            };

            client = new HttpClient(handler) { BaseAddress = new Uri($"https://{Authority(host, port)}/"), Timeout = TimeSpan.FromMilliseconds(TIMEOUT) };
            client.DefaultRequestHeaders.Add("User-Agent", "Pro-test");
            client.DefaultRequestHeaders.Add("Accept", "application/json");
        }

        protected abstract Task LoginCore(string username, string password, CancellationToken token);
        protected abstract Task<List<Machine>> ListMachinesCore(CancellationToken token);
        protected abstract Task<(Stream stream, string password)> OpenConsoleCore(string vm, CancellationToken token);

        internal Task Login(string username, string password, CancellationToken token) =>
            Guard(async () => { await LoginCore(username, password, token); return true; });

        //The host's VMs, by name.
        internal Task<List<Machine>> ListMachines(CancellationToken token) => Guard(() => ListMachinesCore(token));

        //The VM's VNC server, and the password it asks for, if any.
        internal Task<(Stream stream, string password)> OpenConsole(string vm, CancellationToken token) => Guard(() => OpenConsoleCore(vm, token));

        //A console behind a websocket of the API's own host.
        protected async Task<Stream> OpenWebSocket(string path, (string name, string value)? header, CancellationToken token) {
            ClientWebSocket socket = new ClientWebSocket();
            try {
                socket.Options.AddSubProtocol("binary");
                socket.Options.RemoteCertificateValidationCallback = trust.Validate;
                if (header is not null) socket.Options.SetRequestHeader(header.Value.name, header.Value.value);

                await socket.ConnectAsync(new Uri($"wss://{Authority(host, port)}/{path}"), token);
                return WebSocketStream.Create(socket, WebSocketMessageType.Binary, ownsWebSocket: true);
            }
            catch {
                socket.Dispose();
                throw;
            }
        }

        public virtual ValueTask DisposeAsync() {
            client.Dispose();
            return ValueTask.CompletedTask;
        }

        //Only ConsoleExceptions leave a session: a refused certificate is the user's to approve, the rest is told as it is.
        private async Task<T> Guard<T>(Func<Task<T>> call) {
            try {
                return await call();
            }
            catch (ConsoleException) {
                throw;
            }
            catch (Exception) when (trust.RefusedThumbprint is not null) {
                throw new UntrustedCertificateException(trust.RefusedThumbprint, trust.RefusedErrors);
            }
            catch (OperationCanceledException) {
                throw new ConsoleException("The host did not respond in time");
            }
            catch (HttpRequestException ex) {
                throw new ConsoleException($"The host could not be reached: {(ex.InnerException ?? ex).Message}");
            }
            catch (Exception ex) when (ex is WebSocketException or IOException or SocketException or AuthenticationException) {
                throw new ConsoleException($"The console could not be opened: {ex.Message}");
            }
            catch (Exception ex) when (ex is JsonException or XmlException or InvalidOperationException or KeyNotFoundException or FormatException) {
                throw new ConsoleException("The host's answer was not understood");
            }
        }
    }

    internal static async Task<Session> Login(Platform platform, string host, int port, string username, string password, string thumbprint, CancellationToken token) {
        Session session = platform.Create(host, port, thumbprint);
        try {
            await session.Login(username ?? String.Empty, password ?? String.Empty, token);
            return session;
        }
        catch {
            await session.DisposeAsync();
            throw;
        }
    }

    //The console dialog's request: the account, or a vault credential, and the certificate the user approved, if any.
    private sealed record ListRequest(string platform, string host, string username, string password, string credential, string thumbprint);

    //The VMs of a host, for the console dialog: {machines}, {certificate} for the user to approve, or {error}.
    internal static async Task<byte[]> ListMachinesHandler(HttpListenerContext ctx) {
        ListRequest request;
        try {
            request = await JsonSerializer.DeserializeAsync<ListRequest>(ctx.Request.InputStream);
        }
        catch (JsonException) {
            request = null;
        }

        Platform platform = FindPlatform(request?.platform);
        if (platform is null || String.IsNullOrWhiteSpace(request.host)) return Error("The request is not valid");

        string username = request.username, password = request.password;
        if (!String.IsNullOrEmpty(request.credential)) {
            if (!Vault.CanRead(ctx)) return Error("Access denied for this credential");
            if (!Guid.TryParse(request.credential, out Guid guid) || !Vault.FromGuid(guid, out Vault.CredentialEntry entry)) return Error("Credentials don't exist");
            username = entry.username;
            password = entry.password;
        }

        (string host, int port) = Ssh.ParseTarget(request.host, platform.Port);
        using CancellationTokenSource cts = new CancellationTokenSource(TIMEOUT);

        try {
            await using Session session = await Login(platform, host, port, username, password, request.thumbprint, cts.Token);
            return JsonSerializer.SerializeToUtf8Bytes(new { machines = await session.ListMachines(cts.Token) });
        }
        catch (UntrustedCertificateException ex) {
            return JsonSerializer.SerializeToUtf8Bytes(new {
                certificate = new {
                    fingerprint  = ex.Fingerprint,
                    nameMismatch = ex.Errors.HasFlag(SslPolicyErrors.RemoteCertificateNameMismatch),
                    chainError   = ex.Errors.HasFlag(SslPolicyErrors.RemoteCertificateChainErrors)
                }
            });
        }
        catch (ConsoleException ex) {
            return Error(ex.Message);
        }

        static byte[] Error(string message) => JsonSerializer.SerializeToUtf8Bytes(new { error = message });
    }

    //A JSON value that the APIs give as a boolean, a number or a string.
    private static bool IsTrue(JsonElement element, string name) =>
        element.TryGetProperty(name, out JsonElement value) && value.ValueKind switch {
            JsonValueKind.True   => true,
            JsonValueKind.Number => value.GetDouble() != 0,
            JsonValueKind.String => value.GetString() is "1" or "true",
            _ => false
        };

    private static string Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out JsonElement value) ? value.ValueKind switch {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null
        } : null;
}
