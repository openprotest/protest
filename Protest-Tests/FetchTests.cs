using System.Collections.Concurrent;
using System.Reflection;
using System.Text;
using Protest.Tasks;

namespace Protest.Tests;

[NonParallelizable] //one fetch at a time
public class FetchTests {
    private Database previous = null!;
    private DirectoryInfo directory = null!;

    [SetUp]
    public void Setup() {
        previous = DatabaseInstances.devices;
        directory = Directory.CreateTempSubdirectory("protest-fetch-");
        DatabaseInstances.devices = new Database("device", directory.FullName);
    }

    [TearDown]
    public void TearDown() {
        Fetch.DiscardLastTask("test");
        DatabaseInstances.devices = previous;
        directory.Delete(true);
    }

    //An exception that leaves the fetch's thread ends the server.
    [Test]
    public void AFetchThatWaitsToRetryIsAborted() {
        Fetch.DevicesTask(["host.invalid"], false, false, false, [], null!, new Fetch.IntegrationSelectors(), 1, .5f, "test");
        Assert.That(() => Fetch.task?.status, Is.EqualTo(TaskWrapper.TaskStatus.Idle).After(15_000, 50));

        Fetch.CancelTask("test");
        Assert.That(() => Fetch.task, Is.Null.After(5_000, 50));
    }

    [TestCase(0)]
    [TestCase(300)]
    [TestCase(1050)]
    [TestCase(1100)]
    public void AnAbortedDeviceDoesNotThrow(int milliseconds) {
        using CancellationTokenSource source = new CancellationTokenSource(milliseconds);
        Assert.DoesNotThrowAsync(() => FetchDeviceAsync("127.0.0.1", "extended", source.Token));
    }

    [Test]
    public async Task PortsAreScannedOnlyWhenAsked() {
        ConcurrentDictionary<string, string[]> data = await FetchDeviceAsync("127.0.0.1", null, CancellationToken.None);
        Assert.That(data.Keys, Does.Contain("ip").And.Not.Contain("ports"));
    }

    [Test]
    public async Task ADeviceKeepsItsOtherAddresses() {
        ConcurrentDictionary<string, string[]> data = await FetchDeviceAsync("127.0.0.1; 192.0.2.7", null, CancellationToken.None);
        Assert.That(data["ip"][0], Is.EqualTo("127.0.0.1; 192.0.2.7"));
    }

    [Test]
    public void ARunningFetchIsNotDiscarded() {
        Fetch.DevicesTask(["host.invalid"], false, false, false, [], null!, new Fetch.IntegrationSelectors(), 1, .5f, "test");
        try {
            Assert.That(Encoding.UTF8.GetString(Fetch.DiscardLastTask("test")), Does.Contain("error"));
            Assert.That(Fetch.task, Is.Not.Null);
        }
        finally {
            Fetch.CancelTask("test");
            Assert.That(() => Fetch.task, Is.Null.After(15_000, 50));
        }
    }

    [TestCase("ignore",    new[] { "old" })]
    [TestCase("createnew", new[] { "old", "new" })]
    [TestCase("overwrite", new[] { "new" })]
    [TestCase("append",    new[] { "old" })]
    [TestCase("merge",     new[] { "new" })]
    public void AConflictIsSolvedAsChosen(string method, string[] locations) {
        Save(("ip", "10.0.0.5"), ("location", "old"));
        Fetched(("ip", "10.0.0.5"), ("location", "new"));

        Fetch.ApproveLastTask("ip", Enum.Parse<Database.SaveMethod>(method), "test");

        string[] saved = DatabaseInstances.devices.dictionary.Values.Select(entry => entry.attributes["location"].value).ToArray();
        string[] onDisk = new Database("device", directory.FullName).dictionary.Values.Select(entry => entry.attributes["location"].value).ToArray();
        Assert.Multiple(() => {
            Assert.That(saved, Is.EquivalentTo(locations));
            Assert.That(onDisk, Is.EquivalentTo(locations));
        });
    }

    [TestCase("PC01",        "PC01",        1)]
    [TestCase("pc01",        "PC01",        1)]
    [TestCase("other; PC01", "PC01",        1)]
    [TestCase("PC01; other", "PC01; other", 1)]
    [TestCase("other",       "PC01; other", 2)] //told by its first value alone
    [TestCase("PC02",        "PC01",        2)]
    public void AConflictIsFound(string saved, string fetched, int devices) {
        Save(("hostname", saved));
        Fetched(("hostname", fetched));

        Fetch.ApproveLastTask("hostname", Database.SaveMethod.merge, "test");

        Assert.That(DatabaseInstances.devices.dictionary, Has.Count.EqualTo(devices));
    }

    private static Task<ConcurrentDictionary<string, string[]>> FetchDeviceAsync(string target, string? portScan, CancellationToken token) =>
        Fetch.SingleDeviceAsync(target, true, false, false, null!, portScan!, new Fetch.IntegrationSelectors(), false, token);

    private static void Save(params (string name, string value)[] attributes) =>
        DatabaseInstances.devices.Save(
            null!,
            new ConcurrentDictionary<string, Database.Attribute>(attributes.Select(attribute => KeyValuePair.Create(attribute.name, new Database.Attribute { value = attribute.value }))),
            Database.SaveMethod.createnew,
            "test"
        );

    //A finished fetch of one device, that waits to be approved.
    private static void Fetched(params (string name, string value)[] attributes) {
        Type type = typeof(Fetch).GetNestedType("Result", BindingFlags.NonPublic)!;
        object result = Activator.CreateInstance(type)!;
        type.GetField("type")!.SetValue(result, Enum.Parse(type.GetField("type")!.FieldType, "devices"));
        type.GetField("dataset")!.SetValue(result, new ConcurrentDictionary<string, ConcurrentDictionary<string, string[]>> {
            ["host"] = new ConcurrentDictionary<string, string[]>(attributes.Select(attribute => KeyValuePair.Create(attribute.name, new[] { attribute.value, "test", String.Empty })))
        });
        typeof(Fetch).GetField("result", BindingFlags.NonPublic | BindingFlags.Static)!.SetValue(null, result);
    }
}
