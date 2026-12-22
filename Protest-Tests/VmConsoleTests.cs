using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Protest.Protocols;

namespace Protest.Tests;

//A hypervisor's API over HTTPS, with a certificate of its own: each request goes to the handler, which answers it, or
//takes the connection for a websocket or a tunnel and answers null.
internal sealed class FakeHttpsHost : IDisposable {
    internal sealed record Request(string Method, string Target, Dictionary<string, string> Headers, byte[] Body, SslStream Stream) {
        internal string Path => Target.Split('?')[0];
        internal string Text => Encoding.UTF8.GetString(Body);
        internal string Header(string name) => Headers.TryGetValue(name, out string? value) ? value : String.Empty;
    }

    internal sealed record Response(int Status, string Body, string Reason = "OK", string ContentType = "application/json") {
        internal string? Cookie { get; init; }
    }

    private readonly TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
    private readonly Func<Request, Task<Response?>> handler;

    internal readonly X509Certificate2 Certificate;
    internal readonly ConcurrentQueue<string> Requests = new ConcurrentQueue<string>();

    internal int Port => ((IPEndPoint)listener.LocalEndpoint).Port;
    internal string Thumbprint => Certificate.GetCertHashString(HashAlgorithmName.SHA256);

    internal FakeHttpsHost(string subject, Func<Request, Task<Response?>> handler) {
        this.handler = handler;
        Certificate = MockCamera.CreateCertificate(subject);
        listener.Start();
        _ = Accept();
    }

    private async Task Accept() {
        while (true) {
            TcpClient client;
            try {
                client = await listener.AcceptTcpClientAsync();
            }
            catch {
                return;
            }
            _ = Serve(client);
        }
    }

    private async Task Serve(TcpClient client) {
        using (client) {
            try {
                using SslStream ssl = new SslStream(client.GetStream(), false);
                await ssl.AuthenticateAsServerAsync(Certificate);

                while (await ReadRequest(ssl) is Request request) {
                    Requests.Enqueue($"{request.Method} {request.Target}");
                    Response? response = await handler(request);
                    if (response is null) return; //the handler had the connection

                    byte[] body = Encoding.UTF8.GetBytes(response.Body);
                    await ssl.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {response.Status} {response.Reason}\r\nContent-Type: {response.ContentType}\r\nContent-Length: {body.Length}\r\n{(response.Cookie is null ? "" : $"Set-Cookie: {response.Cookie}\r\n")}\r\n"));
                    await ssl.WriteAsync(body);
                    await ssl.FlushAsync();
                }
            }
            catch { } //the client refused the certificate, or went away
        }
    }

    private static async Task<Request?> ReadRequest(SslStream ssl) {
        List<byte> head = new List<byte>();
        byte[] next = new byte[1];
        while (head.Count < 4 || head[^4] != '\r' || head[^3] != '\n' || head[^2] != '\r' || head[^1] != '\n') {
            if (await ssl.ReadAsync(next) == 0) return null;
            head.Add(next[0]);
        }

        string[] lines = Encoding.ASCII.GetString(head.ToArray()).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        string[] requestLine = lines[0].Split(' ');
        Dictionary<string, string> headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string line in lines.Skip(1)) {
            int colon = line.IndexOf(':');
            if (colon > 0) headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
        }

        byte[] body = new byte[headers.TryGetValue("Content-Length", out string? length) ? int.Parse(length) : 0];
        await ssl.ReadExactlyAsync(body);
        return new Request(requestLine[0], requestLine[1], headers, body, ssl);
    }

    //Answers a websocket upgrade, as a binary websocket, as Proxmox's pveproxy does.
    internal static async Task<WebSocket> AcceptWebSocket(Request request) {
        string accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(request.Header("Sec-WebSocket-Key") + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
        await request.Stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {accept}\r\nSec-WebSocket-Protocol: binary\r\n\r\n"));
        await request.Stream.FlushAsync();
        return WebSocket.CreateFromStream(request.Stream, new WebSocketCreationOptions { IsServer = true, SubProtocol = "binary" });
    }

    public void Dispose() {
        listener.Stop();
        Certificate.Dispose();
    }
}

//The VM consoles of Proxmox VE, ESXi and XCP-ng: what their APIs list, and what the gateway trusts.
public class VmConsoleTests {

    //Proxmox lists the cluster's nodes and storage among its resources, and a VM's template: the VMs and containers stay,
    //by name, and the unnamed first.
    [Test]
    public void Proxmox_ListsVmsAndContainers_ByName() {
        using JsonDocument resources = JsonDocument.Parse("""
            [
                {"id":"qemu/100","vmid":100,"name":"web01","node":"pve1","type":"qemu","status":"running","template":0},
                {"id":"node/pve1","node":"pve1","type":"node","status":"online"},
                {"id":"lxc/99","vmid":99,"name":"dns","node":"pve2","type":"lxc","status":"stopped"},
                {"id":"qemu/9000","vmid":9000,"name":"debian-template","node":"pve1","type":"qemu","status":"stopped","template":1},
                {"id":"qemu/101","vmid":101,"node":"pve1","type":"qemu","status":"running"}
            ]
            """);

        Assert.That(VmConsole.Proxmox.ParseMachines(resources.RootElement), Is.EqualTo(new[] {
            new VmConsole.Machine("qemu/101", "101", "running"),
            new VmConsole.Machine("lxc/99", "dns (99)", "stopped"),
            new VmConsole.Machine("qemu/100", "web01 (100)", "running")
        }));
    }

    [TestCase("qemu/100", true)]
    [TestCase("lxc/7", true)]
    [TestCase("qemu/", false)]
    [TestCase("openvz/100", false)]
    [TestCase("qemu/100/../../access", false)]
    public void Proxmox_GuestIds_AreTypeAndNumber(string id, bool valid) {
        Assert.That(VmConsole.Proxmox.GuestId().IsMatch(id), Is.EqualTo(valid));
    }

    //vSphere escapes the slashes and the percent signs of a name, and gives none for a VM it can't read.
    [Test]
    public void Esxi_ListsTheHostsVms_ByName() {
        XElement records = XElement.Parse("""
            <returnval xmlns="urn:vim25">
                <objects><obj type="VirtualMachine">12</obj><propSet><name>config.template</name><val>false</val></propSet><propSet><name>name</name><val>web01</val></propSet><propSet><name>runtime.powerState</name><val>poweredOn</val></propSet></objects>
                <objects><obj type="VirtualMachine">3</obj><propSet><name>config.template</name><val>true</val></propSet><propSet><name>name</name><val>debian</val></propSet><propSet><name>runtime.powerState</name><val>poweredOff</val></propSet></objects>
                <objects><obj type="VirtualMachine">7</obj><propSet><name>config.template</name><val>false</val></propSet><propSet><name>name</name><val>Backup %2f 100%25</val></propSet><propSet><name>runtime.powerState</name><val>poweredOff</val></propSet></objects>
                <objects><obj type="VirtualMachine">9</obj><propSet><name>runtime.powerState</name><val>suspended</val></propSet></objects>
            </returnval>
            """);

        Assert.That(VmConsole.Esxi.ParseMachines(records.Elements()), Is.EqualTo(new[] {
            new VmConsole.Machine("9", "9", "suspended"),
            new VmConsole.Machine("7", "Backup / 100%", "off"),
            new VmConsole.Machine("12", "web01", "running")
        }));
    }

    [TestCase("<faultstring>Cannot complete login due to an incorrect user name or password.</faultstring><detail><InvalidLoginFault xmlns='urn:vim25'/></detail>", "Invalid username or password")]
    [TestCase("<faultstring>The attempted operation cannot be performed in the current state (Powered off).</faultstring><detail><InvalidPowerStateFault xmlns='urn:vim25'/></detail>", "The VM has no console: it has one while it runs")]
    [TestCase("<faultstring>Permission to perform this operation was denied.</faultstring><detail><NoPermissionFault xmlns='urn:vim25'/></detail>", "Permission to perform this operation was denied.")]
    [TestCase("<faultstring/><detail><HostConfigFaultFault xmlns='urn:vim25'/></detail>", "HostConfigFaultFault")]
    [TestCase("<faultcode>ServerFaultCode</faultcode>", "The host refused the request")]
    public void Esxi_Faults_AreTheHostsOwnWords(string fault, string message) {
        Assert.That(VmConsole.Esxi.FaultMessage(XElement.Parse($"<Fault>{fault}</Fault>")), Is.EqualTo(message));
    }

    //Templates, snapshots and each host's own domain are VM records too.
    [Test]
    public void Xen_ListsThePoolsVms_ByName() {
        using JsonDocument records = JsonDocument.Parse("""
            {
                "OpaqueRef:1": {"uuid":"6c3b2a1d-2f4e-4a5b-8c7d-9e0f1a2b3c4d","name_label":"web01","power_state":"Running","is_a_template":false,"is_control_domain":false,"is_a_snapshot":false},
                "OpaqueRef:2": {"uuid":"00000000-0000-0000-0000-000000000002","name_label":"Control domain on host: xcp1","power_state":"Running","is_a_template":false,"is_control_domain":true,"is_a_snapshot":false},
                "OpaqueRef:3": {"uuid":"00000000-0000-0000-0000-000000000003","name_label":"Debian 12","power_state":"Halted","is_a_template":true,"is_control_domain":false,"is_a_snapshot":false},
                "OpaqueRef:4": {"uuid":"00000000-0000-0000-0000-000000000004","name_label":"web01 before upgrade","power_state":"Halted","is_a_template":false,"is_control_domain":false,"is_a_snapshot":true},
                "OpaqueRef:5": {"uuid":"4f9d1c2e-0000-4000-8000-000000000001","name_label":"Backup","power_state":"Halted","is_a_template":false,"is_control_domain":false,"is_a_snapshot":false}
            }
            """);

        Assert.That(VmConsole.Xen.ParseMachines(records.RootElement), Is.EqualTo(new[] {
            new VmConsole.Machine("4f9d1c2e-0000-4000-8000-000000000001", "Backup", "halted"),
            new VmConsole.Machine("6c3b2a1d-2f4e-4a5b-8c7d-9e0f1a2b3c4d", "web01", "running")
        }));
    }

    [TestCase("""{"code":1,"message":"SESSION_AUTHENTICATION_FAILED","data":["root","Authentication failure"]}""", "Invalid username or password")]
    [TestCase("""{"code":1,"message":"HOST_IS_SLAVE","data":["10.0.0.1"]}""", "The host is a pool member: connect to the pool master, 10.0.0.1")]
    [TestCase("""["HOST_IS_SLAVE","10.0.0.1"]""", "The host is a pool member: connect to the pool master, 10.0.0.1")]
    [TestCase("""{"code":1,"message":"VM_BAD_POWER_STATE","data":["OpaqueRef:1","running","halted"]}""", "VM_BAD_POWER_STATE (OpaqueRef:1, running, halted)")]
    [TestCase("""{"code":1,"message":"INTERNAL_ERROR"}""", "INTERNAL_ERROR")]
    public void Xen_Errors_AreTheirCodeAndParameters(string error, string message) {
        using JsonDocument document = JsonDocument.Parse(error);
        Assert.That(VmConsole.Xen.ErrorMessage(document.RootElement), Is.EqualTo(message));
    }

    [TestCase("HTTP/1.1 200 OK", true)]
    [TestCase("HTTP/1.0 200 OK", true)]
    [TestCase("HTTP/1.1 404 Not Found", false)]
    [TestCase("HTTP/1.1 2000", false)]
    [TestCase("RFB 003.003", false)]
    public void Xen_TheTunnelIsOpen_On200(string statusLine, bool open) {
        Assert.That(VmConsole.Xen.IsTunnelOpen(statusLine), Is.EqualTo(open));
    }

    //What this machine trusts, or a thumbprint that was approved: not a thumbprint that isn't one.
    [Test]
    public void CertificateTrust_TakesTrustedAndApprovedCertificates() {
        using X509Certificate2 certificate = MockCamera.CreateCertificate("CN=pve01");
        string thumbprint = certificate.GetCertHashString(HashAlgorithmName.SHA256);

        VmConsole.CertificateTrust trust = new VmConsole.CertificateTrust("not a thumbprint");
        bool refused = trust.Validate(this, certificate, null!, SslPolicyErrors.RemoteCertificateChainErrors);
        string? refusedThumbprint = trust.RefusedThumbprint;

        trust.Approve(thumbprint.ToLowerInvariant());

        Assert.Multiple(() => {
            Assert.That(refused, Is.False);
            Assert.That(refusedThumbprint, Is.EqualTo(thumbprint));
            Assert.That(trust.Validate(this, certificate, null!, SslPolicyErrors.RemoteCertificateChainErrors | SslPolicyErrors.RemoteCertificateNameMismatch), Is.True, "approved");
            Assert.That(new VmConsole.CertificateTrust(null!).Validate(this, certificate, null!, SslPolicyErrors.None), Is.True, "trusted by this machine");
            Assert.That(new VmConsole.CertificateTrust(null!).Validate(this, null!, null!, SslPolicyErrors.RemoteCertificateNotAvailable), Is.False);
        });
    }
}
