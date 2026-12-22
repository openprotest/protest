using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Protest.Protocols;

internal static partial class VmConsole {

    //Proxmox VE's API: a ticket for an account, or an API token. The console is a VNC proxy that the API opens on the
    //VM's node, for a websocket with its own ticket, and a password for its VNC authentication.
    internal sealed partial class Proxmox(string host, int port, string thumbprint) : Session(host, port, thumbprint) {
        //qemu/100 for a VM, lxc/101 for a container, as the cluster's resources name them
        [GeneratedRegex(@"^(qemu|lxc)/\d+$")]
        internal static partial Regex GuestId();

        private (string name, string value) authorization; //an API token's header, or an account's ticket in its cookie

        protected override async Task LoginCore(string username, string password, CancellationToken token) {
            if (username.Contains('!')) { //an API token, user@realm!name, with its secret for a password: the first call checks it
                Authorize("Authorization", $"PVEAPIToken={username}={password}");
                return;
            }

            if (!username.Contains('@')) username += "@pam"; //the host's own accounts

            using FormUrlEncodedContent form = new FormUrlEncodedContent(new Dictionary<string, string> {
                ["username"] = username,
                ["password"] = password
            });
            using HttpResponseMessage response = await client.PostAsync("api2/json/access/ticket", form, token);
            JsonElement data = await Data(response, token);

            if (IsTrue(data, "NeedTFA")) throw new ConsoleException("The account signs in with a second factor: use an API token instead");

            string ticket = Text(data, "ticket") ?? throw new ConsoleException("Invalid username or password");
            Authorize("Cookie", $"PVEAuthCookie={ticket}");
            client.DefaultRequestHeaders.TryAddWithoutValidation("CSRFPreventionToken", Text(data, "CSRFPreventionToken"));
        }

        //for the API's calls, and the console's websocket
        private void Authorize(string name, string value) {
            authorization = (name, value);
            client.DefaultRequestHeaders.TryAddWithoutValidation(name, value);
        }

        protected override async Task<List<Machine>> ListMachinesCore(CancellationToken token) =>
            ParseMachines(await Get("api2/json/cluster/resources?type=vm", token));

        protected override async Task<(Stream stream, string password)> OpenConsoleCore(string vm, CancellationToken token) {
            if (vm is null || !GuestId().IsMatch(vm)) throw new ConsoleException("The VM's id is not valid");

            //a VM moves between the nodes of a cluster
            JsonElement resources = await Get("api2/json/cluster/resources?type=vm", token);
            string node = resources.EnumerateArray().Where(resource => Text(resource, "id") == vm).Select(resource => Text(resource, "node")).FirstOrDefault()
                ?? throw new ConsoleException($"There is no {vm} on this host");

            string path = $"api2/json/nodes/{Uri.EscapeDataString(node)}/{vm}";
            using FormUrlEncodedContent form = new FormUrlEncodedContent(new Dictionary<string, string> { ["websocket"] = "1" });
            using HttpResponseMessage response = await client.PostAsync($"{path}/vncproxy", form, token);
            JsonElement proxy = await Data(response, token);

            string vncPort = Text(proxy, "port") ?? throw new ConsoleException("The host did not open the console");
            string vncTicket = Text(proxy, "ticket") ?? throw new ConsoleException("The host did not open the console");

            ClientWebSocket socket = new ClientWebSocket();
            socket.Options.AddSubProtocol("binary");
            socket.Options.RemoteCertificateValidationCallback = trust.Validate;
            socket.Options.SetRequestHeader(authorization.name, authorization.value);

            try {
                await socket.ConnectAsync(new Uri($"wss://{Authority(host, port)}/{path}/vncwebsocket?port={Uri.EscapeDataString(vncPort)}&vncticket={Uri.EscapeDataString(vncTicket)}"), token);
            }
            catch {
                socket.Dispose();
                throw;
            }

            //older hosts have no password of its own, the ticket starts with it
            return (WebSocketStream.Create(socket, WebSocketMessageType.Binary, ownsWebSocket: true), Text(proxy, "password") ?? vncTicket);
        }

        private async Task<JsonElement> Get(string path, CancellationToken token) {
            using HttpResponseMessage response = await client.GetAsync(path, token);
            return await Data(response, token);
        }

        //The data of an answer, or the host's reason, which its status line carries.
        private static async Task<JsonElement> Data(HttpResponseMessage response, CancellationToken token) {
            if (response.StatusCode == HttpStatusCode.Unauthorized) throw new ConsoleException("Invalid username or password");
            if (!response.IsSuccessStatusCode) {
                throw new ConsoleException(String.IsNullOrWhiteSpace(response.ReasonPhrase) ? $"The host answered {(int)response.StatusCode}" : response.ReasonPhrase);
            }

            using JsonDocument document = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(token), cancellationToken: token);
            return document.RootElement.GetProperty("data").Clone();
        }

        //The VMs and containers of the cluster, without templates, by name, with the id after it. The unnamed come first, by id.
        internal static List<Machine> ParseMachines(JsonElement resources) {
            List<(string name, long vmid, Machine machine)> machines = new List<(string, long, Machine)>();
            foreach (JsonElement resource in resources.EnumerateArray()) {
                string id = Text(resource, "id");
                if (id is null || !GuestId().IsMatch(id) || IsTrue(resource, "template")) continue;

                long vmid = long.Parse(id[(id.IndexOf('/') + 1)..]);
                string name = Text(resource, "name") ?? String.Empty;
                machines.Add((name, vmid, new Machine(id, name.Length == 0 ? $"{vmid}" : $"{name} ({vmid})", Text(resource, "status"))));
            }

            return machines
                .OrderBy(entry => entry.name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(entry => entry.vmid)
                .Select(entry => entry.machine)
                .ToList();
        }
    }
}
