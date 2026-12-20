using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Protest.Protocols;

internal static partial class VmConsole {

    //XAPI, of XCP-ng and XenServer, through its JSON-RPC: a session, from the pool master. A running VM's console is a
    //VNC server, which the host it runs on opens to an HTTP CONNECT with the session, as XenCenter's.
    internal sealed class Xen(string host, int port, string thumbprint) : Session(host, port, thumbprint) {
        private const int MAX_HEAD_LENGTH = 8192;

        private string session;
        private int requestId;

        protected override async Task LoginCore(string username, string password, CancellationToken token) {
            session = (await Call("session.login_with_password", token, username, password)).GetString();
        }

        protected override async Task<List<Machine>> ListMachinesCore(CancellationToken token) =>
            ParseMachines(await Call("VM.get_all_records", token, session));

        protected override async Task<(Stream stream, string password)> OpenConsoleCore(string vm, CancellationToken token) {
            if (!Guid.TryParse(vm, out _)) throw new ConsoleException("The VM's id is not valid");

            string vmRef = (await Call("VM.get_by_uuid", token, session, vm)).GetString();

            string location = null;
            foreach (JsonElement consoleRef in (await Call("VM.get_consoles", token, session, vmRef)).EnumerateArray()) {
                JsonElement record = await Call("console.get_record", token, session, consoleRef.GetString());
                if (Text(record, "protocol") != "rfb") continue; //the text console of a PV guest
                location = Text(record, "location");
                break;
            }

            if (String.IsNullOrEmpty(location)) throw new ConsoleException("The VM has no console: it has one while it runs");

            await ApproveResidentHost(vmRef, token);

            Uri uri = new Uri(location);
            string consoleHost = String.IsNullOrEmpty(uri.Host) ? host : uri.DnsSafeHost;
            return (await Tunnel(consoleHost, uri.Port, uri.PathAndQuery, token), null);
        }

        //Each host of a pool has its own certificate: the console's is trusted as the API, already trusted, gives it.
        private async Task ApproveResidentHost(string vmRef, CancellationToken token) {
            try {
                string hostRef = (await Call("VM.get_resident_on", token, session, vmRef)).GetString();
                string pem = (await Call("host.get_server_certificate", token, session, hostRef)).GetString();
                using X509Certificate2 certificate = X509Certificate2.CreateFromPem(pem);
                trust.Approve(certificate.GetCertHashString(HashAlgorithmName.SHA256));
            }
            catch (ConsoleException) { } //an older host, without the call: the console's host is trusted as the API's is
            catch (CryptographicException) { }
        }

        private async Task<Stream> Tunnel(string consoleHost, int consolePort, string path, CancellationToken token) {
            TcpClient tcp = new TcpClient();
            try {
                await tcp.ConnectAsync(consoleHost, consolePort, token);

                SslStream ssl = new SslStream(tcp.GetStream(), false);
                await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions {
                    TargetHost = consoleHost,
                    RemoteCertificateValidationCallback = trust.Validate
                }, token);

                await ssl.WriteAsync(Encoding.ASCII.GetBytes($"CONNECT {path} HTTP/1.0\r\nHost: {consoleHost}\r\nCookie: session_id={session}\r\n\r\n"), token);
                await ssl.FlushAsync(token);

                //byte by byte, the console follows the head
                List<byte> head = new List<byte>();
                byte[] next = new byte[1];
                while (head.Count < 4 || head[^4] != '\r' || head[^3] != '\n' || head[^2] != '\r' || head[^1] != '\n') {
                    if (head.Count >= MAX_HEAD_LENGTH) throw new ConsoleException("The host's answer was not understood");
                    await ssl.ReadExactlyAsync(next, token);
                    head.Add(next[0]);
                }

                string status = Encoding.ASCII.GetString(head.ToArray()).Split("\r\n", 2)[0];
                if (!IsTunnelOpen(status)) throw new ConsoleException($"The host did not open the console: {status}");

                return ssl;
            }
            catch {
                tcp.Dispose();
                throw;
            }
        }

        //HTTP/1.x 200, to the CONNECT
        internal static bool IsTunnelOpen(string statusLine) {
            string[] parts = statusLine.Split(' ', 3);
            return parts.Length >= 2 && parts[0].StartsWith("HTTP/1.") && parts[1] == "200";
        }

        private async Task<JsonElement> Call(string method, CancellationToken token, params string[] parameters) {
            byte[] request = JsonSerializer.SerializeToUtf8Bytes(new { jsonrpc = "2.0", method, @params = parameters, id = Interlocked.Increment(ref requestId) });
            using ByteArrayContent content = new ByteArrayContent(request);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/json");

            using HttpResponseMessage response = await client.PostAsync("jsonrpc", content, token);
            if (!response.IsSuccessStatusCode) throw new ConsoleException($"The host answered {(int)response.StatusCode} {response.ReasonPhrase}".TrimEnd());

            //the oldest hosts only speak XML-RPC
            if (response.Content.Headers.ContentType?.MediaType != "application/json") throw new ConsoleException("The host does not answer XAPI's JSON-RPC");

            using JsonDocument document = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(token), cancellationToken: token);
            JsonElement root = document.RootElement;
            if (root.TryGetProperty("error", out JsonElement error) && error.ValueKind != JsonValueKind.Null) throw new ConsoleException(ErrorMessage(error));
            return root.GetProperty("result").Clone();
        }

        public override async ValueTask DisposeAsync() {
            if (session is not null) {
                try {
                    using CancellationTokenSource cts = new CancellationTokenSource(5_000);
                    await Call("session.logout", cts.Token, session);
                }
                catch (Exception ex) {
                    Logger.Debug(ex);
                }
            }

            await base.DisposeAsync();
        }

        //An XAPI error is a code and its parameters: in an object for JSON-RPC 2.0, in an array for the older hosts.
        internal static string ErrorMessage(JsonElement error) {
            string[] items = error.ValueKind == JsonValueKind.Array
                ? error.EnumerateArray().Select(item => item.ToString()).ToArray()
                : [Text(error, "message"), .. error.TryGetProperty("data", out JsonElement data) && data.ValueKind == JsonValueKind.Array ? data.EnumerateArray().Select(item => item.ToString()) : []];

            string code = items.FirstOrDefault();
            string[] parameters = items.Skip(1).ToArray();

            return code switch {
                "SESSION_AUTHENTICATION_FAILED" => "Invalid username or password",
                "HOST_IS_SLAVE"                 => $"The host is a pool member: connect to the pool master{(parameters.Length > 0 ? $", {parameters[0]}" : String.Empty)}",
                "UUID_INVALID"                  => "There is no such VM in the pool",
                null or ""                      => "The host refused the request",
                _                               => parameters.Length > 0 ? $"{code} ({String.Join(", ", parameters)})" : code
            };
        }

        //The VMs of the pool, without templates, snapshots and the hosts' own domains.
        internal static List<Machine> ParseMachines(JsonElement records) =>
            records.EnumerateObject()
                .Select(record => record.Value)
                .Where(vm => !IsTrue(vm, "is_a_template") && !IsTrue(vm, "is_control_domain") && !IsTrue(vm, "is_a_snapshot") && Text(vm, "uuid") is not null)
                .Select(vm => new Machine(Text(vm, "uuid"), Text(vm, "name_label") ?? Text(vm, "uuid"), Text(vm, "power_state")?.ToLowerInvariant()))
                .OrderBy(machine => machine.name, StringComparer.OrdinalIgnoreCase)
                .ToList();
    }
}
