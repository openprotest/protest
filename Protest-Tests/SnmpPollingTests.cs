using System.Net;
using System.Net.Sockets;
using Lextm.SharpSnmpLib;
using Lextm.SharpSnmpLib.Messaging;
using Lextm.SharpSnmpLib.Security;
using Protest.Protocols.Snmp;
using Protest.Tools;

namespace Protest.Tests;

//SNMPv3 polling, against an agent that runs in the test and can refuse, fail or restart on purpose.
public class SnmpPollingTests {
    private const int    TIMEOUT = 2_000;
    private const string TABLE   = "1.3.6.1.4.1.9999.1";
    private const string SIBLING = "1.3.6.1.4.1.9999.10";
    private const string LAST    = "1.3.6.1.4.1.9999.20";

    private const string NOT_IN_TIME_WINDOW = "1.3.6.1.6.3.15.1.1.2.0";
    private const string WRONG_DIGEST       = "1.3.6.1.6.3.15.1.1.5.0";

    private static readonly SnmpProfiles.Profile profile = new SnmpProfiles.Profile {
        guid             = Guid.NewGuid(),
        name             = "test",
        version          = 3,
        username         = "tester",
        authAlgorithm    = SnmpProfiles.AuthenticationAlgorithm.SHA256,
        authPassword     = "authentication",
        privacyAlgorithm = SnmpProfiles.PrivacyAlgorithm.AES128,
        privacyPassword  = "privacy-password"
    };

    private Agent agent = null!;

    [SetUp]
    public void Setup() {
        agent = new Agent(profile);
        for (int i = 1; i <= 5; i++) {
            agent.Add($"{TABLE}.{i}", i);
        }
        agent.Add($"{SIBLING}.1", 101);
        agent.Add($"{LAST}.1", 201);
        agent.Add($"{LAST}.2", 202);
    }

    [TearDown]
    public void TearDown() => agent.Dispose();

    [Test]
    public void AGetReturnsTheValues()
        => Assert.That(Values(Request(Polling.SnmpOperation.Get, $"{TABLE}.2", $"{LAST}.1")), Is.EqualTo(new[] { "2", "201" }));

    //The agent answers with a report, which looks like a value: one of its error counters.
    [TestCase("1.3.6.1.6.3.12.1.5.0",   "Unknown SNMPv3 context")]
    [TestCase("1.3.6.1.6.3.15.1.1.1.0", "Unsupported SNMPv3 security level")]
    [TestCase(NOT_IN_TIME_WINDOW,       "SNMPv3 request outside the time window")]
    [TestCase("1.3.6.1.6.3.15.1.1.3.0", "Unknown SNMPv3 username")]
    [TestCase(WRONG_DIGEST,             "Wrong SNMPv3 authentication password or algorithm")]
    [TestCase("1.3.6.1.6.3.15.1.1.6.0", "Wrong SNMPv3 privacy password or algorithm")]
    [TestCase("1.3.6.1.6.3.11.2.1.3.0", "SNMPv3 request refused: 1.3.6.1.6.3.11.2.1.3.0")]
    public void ARefusedRequestIsAnError(string counter, string message) {
        agent.Refuse = _ => counter;

        Assert.Multiple(() => {
            foreach (Polling.SnmpOperation operation in Enum.GetValues<Polling.SnmpOperation>()) {
                Assert.That(() => Request(operation, TABLE), Throws.TypeOf<SnmpException>().With.Message.EqualTo(message), operation.ToString());
            }
        });
    }

    //The answer to a refused set has the value that was asked for, as if it was saved.
    [Test]
    public void ASetTheAgentRefusesIsAnError() {
        agent.ReadOnly.Add($"{TABLE}.1");

        Assert.Multiple(() => {
            Assert.That(() => Request(Polling.SnmpOperation.Set, $"{TABLE}.1"), Throws.TypeOf<SnmpException>().With.Message.EqualTo("SNMPv3 set refused: NotWritable"));
            Assert.That(Values(Request(Polling.SnmpOperation.Set, $"{TABLE}.2")), Is.EqualTo(new[] { "new" }));
            Assert.That(Values(Request(Polling.SnmpOperation.Get, $"{TABLE}.1", $"{TABLE}.2")), Is.EqualTo(new[] { "1", "new" }));
        });
    }

    //1.10 starts with 1.1, and is not a part of it.
    [TestCase(TABLE)]
    [TestCase($".{TABLE}")]
    public void AWalkStaysInItsSubtree(string oid)
        => Assert.That(Values(Request(Polling.SnmpOperation.Walk, oid)), Is.EqualTo(new[] { "1", "2", "3", "4", "5" }));

    [Test]
    public void AWalkEndsWithTheMib()
        => Assert.That(Values(Request(Polling.SnmpOperation.Walk, LAST, SIBLING)), Is.EqualTo(new[] { "201", "202", "101" }), "and goes on with the next oid");

    [Test]
    public void AWalkEndsWhereTheAgentFails() {
        agent.Failing.Add($"{TABLE}.3");
        Assert.That(Values(Request(Polling.SnmpOperation.Walk, TABLE, SIBLING)), Is.EqualTo(new[] { "1", "2", "3", "101" }));
    }

    //An agent refuses a time that is more than 150 seconds old, and one from before it restarted.
    [TestCase(200, 0)]
    [TestCase(0,   1)]
    public void ALongWalkGetsEveryRow(int seconds, int restarts) {
        agent.Refuse = request => {
            if (request is 3 or 7) {
                agent.Time  += seconds;
                agent.Boots += restarts;
            }
            return null;
        };
        Assert.That(Values(Request(Polling.SnmpOperation.Walk, TABLE)), Is.EqualTo(new[] { "1", "2", "3", "4", "5" }));
    }

    [TestCase(NOT_IN_TIME_WINDOW, 4)] //sent once more, with the time of the report
    [TestCase(WRONG_DIGEST,       3)]
    public void AWalkThatIsCutOffKeepsItsRows(string counter, int requests) {
        agent.Refuse = request => request > 2 ? counter : null;

        Assert.Multiple(() => {
            Assert.That(Values(Request(Polling.SnmpOperation.Walk, TABLE)), Is.EqualTo(new[] { "1", "2" }));
            Assert.That(agent.Requests, Is.EqualTo(requests));
        });
    }

    //A fetch takes a device that has a bridge address for a switch: "no such object" is not one.
    [Test]
    public void AMissingValueIsNotAValue() {
        IList<Variable> result = Request(Polling.SnmpOperation.Get, $"{TABLE}.99", $"{TABLE}.1");

        Assert.Multiple(() => {
            Assert.That(result, Has.Count.EqualTo(2));
            Assert.That(Polling.ParseResponse(result), Is.EqualTo(new Dictionary<string, string> { [$"{TABLE}.1"] = "1" }));
        });
    }

    //An endless walk fails its test, instead of holding up the rest.
    private IList<Variable> Request(Polling.SnmpOperation operation, params string[] oids) {
        OctetString? data = operation == Polling.SnmpOperation.Set ? new OctetString("new") : null;
        Task<IList<Variable>> request = Task.Run(() => Polling.SnmpRequestV3(agent.Endpoint, TIMEOUT, profile, oids, operation, data));

        Task.WaitAny([request], 10_000);
        Assert.That(request.IsCompleted, "it does not end");
        return request.GetAwaiter().GetResult();
    }

    private static string[] Values(IList<Variable> variables)
        => variables.Select(o => o.Data.ToString()!).ToArray();

    private sealed class Agent : IDisposable {
        private readonly UdpClient udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        private readonly OctetString engineId = new OctetString(Convert.FromHexString("80000000050102030405060708"));
        private readonly SortedList<ObjectIdentifier, ISnmpData> mib = new SortedList<ObjectIdentifier, ISnmpData>();
        private readonly UserRegistry users = new UserRegistry();
        private readonly IPrivacyProvider privacy;

        public readonly HashSet<string> ReadOnly = new HashSet<string>();
        public readonly HashSet<string> Failing = new HashSet<string>(); //the oids it can not go on from
        public Func<int, string?> Refuse = _ => null; //takes the number of the request, and returns the counter to report

        public int Requests, Boots = 1, Time = 1_000;

        public IPEndPoint Endpoint => (IPEndPoint)udp.Client.LocalEndPoint!;

        public Agent(SnmpProfiles.Profile profile) {
            privacy = new AESPrivacyProvider(new OctetString(profile.privacyPassword), new SHA256AuthenticationProvider(new OctetString(profile.authPassword)));
            users.Add(new OctetString(profile.username), privacy);
            _ = Task.Run(Serve);
        }

        public void Add(string oid, int value) => mib[new ObjectIdentifier(oid)] = new Integer32(value);

        public void Dispose() => udp.Dispose();

        private async Task Serve() {
            try {
                while (true) {
                    UdpReceiveResult received = await udp.ReceiveAsync();
                    byte[] answer = Answer(MessageFactory.ParseMessages(received.Buffer, 0, received.Buffer.Length, users)[0]).ToBytes();
                    await udp.SendAsync(answer, received.RemoteEndPoint);
                }
            }
            catch (Exception ex) when (ex is ObjectDisposedException or SocketException) { }
        }

        private ISnmpMessage Answer(ISnmpMessage request) {
            if (request.Parameters.EngineId.GetRaw().Length == 0) return Report(request, "1.3.6.1.6.3.15.1.1.4.0"); //discovery

            if (Refuse(++Requests) is string counter) return Report(request, counter);

            if (request.Parameters.EngineBoots.ToInt32() != Boots || Math.Abs(Time - request.Parameters.EngineTime.ToInt32()) > 150) {
                return Report(request, NOT_IN_TIME_WINDOW);
            }

            IList<Variable> asked = request.Pdu().Variables;

            switch (request.TypeCode()) {
            case SnmpType.SetRequestPdu:
                if (asked.Any(o => ReadOnly.Contains(o.Id.ToString()))) return Response(request, asked, ErrorCode.NotWritable);
                foreach (Variable variable in asked) {
                    mib[variable.Id] = variable.Data;
                }
                return Response(request, asked);

            case SnmpType.GetNextRequestPdu:
                if (Failing.Contains(asked[0].Id.ToString())) return Response(request, asked, ErrorCode.GenError);
                return Response(request, asked.Select(o => Next(o.Id)).ToList());

            default:
                return Response(request, asked.Select(o => new Variable(o.Id, mib.TryGetValue(o.Id, out ISnmpData? value) ? value : new NoSuchObject())).ToList());
            }
        }

        private Variable Next(ObjectIdentifier oid) {
            foreach (KeyValuePair<ObjectIdentifier, ISnmpData> row in mib) {
                if (row.Key.CompareTo(oid) > 0) return new Variable(row.Key, row.Value);
            }
            return new Variable(oid, new EndOfMibView());
        }

        private ReportMessage Report(ISnmpMessage request, string counter) => new ReportMessage(
            VersionCode.V3,
            new Header(new Integer32(request.MessageId()), new Integer32(Messenger.MaxMessageSize), (Levels)0),
            new SecurityParameters(engineId, new Integer32(Boots), new Integer32(Time), OctetString.Empty, OctetString.Empty, OctetString.Empty),
            new Scope(engineId, OctetString.Empty, new ReportPdu(request.RequestId(), ErrorCode.NoError, 0, [new Variable(new ObjectIdentifier(counter), new Counter32(1))])),
            DefaultPrivacyProvider.DefaultPair,
            null);

        private ResponseMessage Response(ISnmpMessage request, IList<Variable> variables, ErrorCode error = ErrorCode.NoError) => new ResponseMessage(
            VersionCode.V3,
            new Header(new Integer32(request.MessageId()), new Integer32(Messenger.MaxMessageSize), Levels.Authentication | Levels.Privacy),
            new SecurityParameters(engineId, new Integer32(Boots), new Integer32(Time), request.Parameters.UserName, privacy.AuthenticationProvider.CleanDigest, privacy.Salt),
            new Scope(request.Scope!.ContextEngineId, request.Scope.ContextName, new ResponsePdu(request.RequestId(), error, error == ErrorCode.NoError ? 0 : 1, variables)),
            privacy,
            true,
            null);
    }
}
