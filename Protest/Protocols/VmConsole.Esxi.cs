using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;

namespace Protest.Protocols;

internal static partial class VmConsole {

    //VMware ESXi's API, vSphere's SOAP, on the host itself: a session, in a cookie. A running VM's console is a websocket
    //with a ticket of its own, WebMKS, which is a VNC server without a password.
    internal sealed class Esxi(string host, int port, string thumbprint) : Session(host, port, thumbprint) {
        private const string SESSION_COOKIE = "vmware_soap_session";

        private static readonly XNamespace SOAP = "http://schemas.xmlsoap.org/soap/envelope/";
        private static readonly XNamespace XSI = "http://www.w3.org/2001/XMLSchema-instance";
        private static readonly XNamespace VIM = "urn:vim25";

        private string version; //the API's, the host answers as an older one without it
        private string cookie;
        private XElement service; //the host's managed objects
        private bool loggedIn;

        protected override async Task LoginCore(string username, string password, CancellationToken token) {
            version = await GetVersion(token);
            service = await Call("RetrieveServiceContent", new XElement(VIM + "_this", new XAttribute("type", "ServiceInstance"), "ServiceInstance"), token);

            //a vCenter's consoles are on its hosts, each with a certificate of its own
            if (service.Element(VIM + "about")?.Element(VIM + "apiType")?.Value == "VirtualCenter") {
                throw new ConsoleException("This is a vCenter: connect to the ESXi host that runs the VM");
            }

            await Call("Login", Reference("_this", "sessionManager"), token,
                new XElement(VIM + "userName", username),
                new XElement(VIM + "password", password));

            loggedIn = true;
        }

        protected override async Task<List<Machine>> ListMachinesCore(CancellationToken token) {
            XElement view = await Call("CreateContainerView", Reference("_this", "viewManager"), token,
                Reference("container", "rootFolder"),
                new XElement(VIM + "type", "VirtualMachine"),
                new XElement(VIM + "recursive", true));

            XElement page = await Call("RetrievePropertiesEx", Reference("_this", "propertyCollector"), token,
                new XElement(VIM + "specSet",
                    new XElement(VIM + "propSet",
                        new XElement(VIM + "type", "VirtualMachine"),
                        new XElement(VIM + "pathSet", "name"),
                        new XElement(VIM + "pathSet", "runtime.powerState"),
                        new XElement(VIM + "pathSet", "config.template")),
                    new XElement(VIM + "objectSet",
                        new XElement(VIM + "obj", new XAttribute("type", "ContainerView"), view.Value),
                        new XElement(VIM + "skip", true),
                        new XElement(VIM + "selectSet", new XAttribute(XSI + "type", "TraversalSpec"),
                            new XElement(VIM + "type", "ContainerView"),
                            new XElement(VIM + "path", "view"),
                            new XElement(VIM + "skip", false)))),
                new XElement(VIM + "options"));

            //the host gives a long list in pages, and nothing for an empty one
            List<XElement> records = new List<XElement>();
            while (page is not null) {
                records.AddRange(page.Elements(VIM + "objects"));

                string next = page.Element(VIM + "token")?.Value;
                if (String.IsNullOrEmpty(next)) break;
                page = await Call("ContinueRetrievePropertiesEx", Reference("_this", "propertyCollector"), token, new XElement(VIM + "token", next));
            }

            return ParseMachines(records);
        }

        protected override async Task<(Stream stream, string password)> OpenConsoleCore(string vm, CancellationToken token) {
            if (String.IsNullOrWhiteSpace(vm)) throw new ConsoleException("The VM's id is not valid");

            XElement answer = await Call("AcquireTicket", new XElement(VIM + "_this", new XAttribute("type", "VirtualMachine"), vm), token,
                new XElement(VIM + "ticketType", "webmks"));

            string ticket = answer?.Element(VIM + "ticket")?.Value;
            if (String.IsNullOrEmpty(ticket)) throw new ConsoleException("The host did not open the console");

            return (await OpenWebSocket($"ticket/{Uri.EscapeDataString(ticket)}", null, token), null);
        }

        private async Task<string> GetVersion(CancellationToken token) {
            using HttpResponseMessage response = await client.GetAsync("sdk/vimServiceVersions.xml", token);
            if (response.StatusCode == HttpStatusCode.NotFound) throw new ConsoleException("The host does not answer vSphere's API");
            if (!response.IsSuccessStatusCode) throw new ConsoleException($"The host answered {(int)response.StatusCode} {response.ReasonPhrase}".TrimEnd());

            XElement versions = await ReadXml(response, token);
            return versions.Elements("namespace").FirstOrDefault(element => element.Element("name")?.Value == VIM.NamespaceName)?.Element("version")?.Value
                ?? throw new ConsoleException("The host does not answer vSphere's API");
        }

        //One of the managed objects of the service, as a parameter.
        private XElement Reference(string parameter, string name) {
            XElement reference = service?.Element(VIM + name) ?? throw new ConsoleException("The host's answer was not understood");
            return new XElement(VIM + parameter, new XAttribute("type", reference.Attribute("type")?.Value ?? String.Empty), reference.Value);
        }

        //Calls a method of a managed object. Returns its value, or null for a method without one.
        private async Task<XElement> Call(string method, XElement self, CancellationToken token, params XElement[] parameters) {
            XElement envelope = new XElement(SOAP + "Envelope",
                new XAttribute(XNamespace.Xmlns + "soapenv", SOAP),
                new XAttribute(XNamespace.Xmlns + "xsi", XSI),
                new XElement(SOAP + "Body", new XElement(VIM + method, self, parameters)));

            using HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Post, "sdk") {
                Content = new StringContent(envelope.ToString(SaveOptions.DisableFormatting), Encoding.UTF8, "text/xml")
            };
            request.Headers.TryAddWithoutValidation("SOAPAction", $"\"{VIM}/{version}\"");
            if (cookie is not null) request.Headers.TryAddWithoutValidation("Cookie", cookie);

            using HttpResponseMessage response = await client.SendAsync(request, token);

            if (response.Headers.TryGetValues("Set-Cookie", out IEnumerable<string> cookies)) {
                cookie = cookies.FirstOrDefault(value => value.StartsWith($"{SESSION_COOKIE}="))?.Split(';')[0] ?? cookie;
            }

            //a fault is an answer too, with a 500
            if (!response.IsSuccessStatusCode && response.Content.Headers.ContentType?.MediaType != "text/xml") {
                throw new ConsoleException($"The host answered {(int)response.StatusCode} {response.ReasonPhrase}".TrimEnd());
            }

            XElement body = (await ReadXml(response, token)).Element(SOAP + "Body");
            if (body?.Element(SOAP + "Fault") is XElement fault) throw new ConsoleException(FaultMessage(fault));

            XElement answer = body?.Element(VIM + $"{method}Response") ?? throw new ConsoleException("The host's answer was not understood");
            return answer.Element(VIM + "returnval");
        }

        private static async Task<XElement> ReadXml(HttpResponseMessage response, CancellationToken token) {
            using XmlReader reader = XmlReader.Create(await response.Content.ReadAsStreamAsync(token), new XmlReaderSettings { Async = true }); //without a DTD
            return (await XDocument.LoadAsync(reader, LoadOptions.None, token)).Root;
        }

        public override async ValueTask DisposeAsync() {
            if (loggedIn) {
                try {
                    using CancellationTokenSource cts = new CancellationTokenSource(5_000);
                    await Call("Logout", Reference("_this", "sessionManager"), cts.Token);
                }
                catch (Exception ex) {
                    Logger.Debug(ex);
                }
            }

            await base.DisposeAsync();
        }

        //A fault is named by its detail, and most have the host's own words.
        internal static string FaultMessage(XElement fault) {
            string name = fault.Element("detail")?.Elements().FirstOrDefault()?.Name.LocalName;
            string text = fault.Element("faultstring")?.Value.Trim();

            return name switch {
                "InvalidLoginFault"          => "Invalid username or password",
                "InvalidPowerStateFault"     => "The VM has no console: it has one while it runs",
                "ManagedObjectNotFoundFault" => "There is no such VM on this host",
                _ => !String.IsNullOrEmpty(text) ? text : name ?? "The host refused the request"
            };
        }

        //The host's VMs, without templates, by name. One that the host can't read has no name.
        internal static List<Machine> ParseMachines(IEnumerable<XElement> records) =>
            records
                .Select(record => (
                    id        : record.Element(VIM + "obj")?.Value,
                    properties: record.Elements(VIM + "propSet").ToDictionary(property => property.Element(VIM + "name")?.Value ?? String.Empty, property => property.Element(VIM + "val")?.Value)))
                .Where(vm => !String.IsNullOrEmpty(vm.id) && vm.properties.GetValueOrDefault("config.template") != "true")
                .Select(vm => new Machine(vm.id, MachineName(vm.properties.GetValueOrDefault("name"), vm.id), PowerState(vm.properties.GetValueOrDefault("runtime.powerState"))))
                .OrderBy(machine => machine.name, StringComparer.OrdinalIgnoreCase)
                .ToList();

        //vSphere escapes the slashes and the percent signs of a name
        private static string MachineName(string name, string id) => String.IsNullOrEmpty(name) ? id : Uri.UnescapeDataString(name);

        private static string PowerState(string state) => state switch {
            "poweredOn"  => "running",
            "poweredOff" => "off",
            _            => state //suspended
        };
    }
}
