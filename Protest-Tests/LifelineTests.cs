using Protest.Tasks;

namespace Protest.Tests;

//Lifeline records a Windows device's GPU usage the way Task Manager tells it: the processes using an engine add up,
//and the busiest engine of any adapter is the usage. The query leaves out idle engines.
public class LifelineTests {
    private const string ADAPTER    = "luid_0x00000000_0x0000D1B5_phys_0";
    private const string INTEGRATED = "luid_0x00000000_0x00010A2C_phys_0";

    [Test]
    public void NoBusyEngineIsAnIdleGpu() {
        Assert.That(Lifeline.GpuUsage([]), Is.EqualTo(0));
    }

    [Test]
    public void ProcessesOnTheSameEngineAddUp() {
        byte usage = Lifeline.GpuUsage([
            ($"pid_1200_{ADAPTER}_eng_0_engtype_3D", 30),
            ($"pid_4410_{ADAPTER}_eng_0_engtype_3D", 25),
            ($"pid_4410_{ADAPTER}_eng_3_engtype_VideoDecode", 40)
        ]);

        Assert.That(usage, Is.EqualTo(55));
    }

    [Test]
    public void TheBusiestEngineOfAnyAdapterIsTheUsage() {
        byte usage = Lifeline.GpuUsage([
            ($"pid_1200_{ADAPTER}_eng_0_engtype_3D", 20),
            ($"pid_1200_{ADAPTER}_eng_1_engtype_Copy", 5),
            ($"pid_8800_{INTEGRATED}_eng_0_engtype_3D", 70),
            ($"pid_9100_{INTEGRATED}_eng_0_engtype_3D", 2)
        ]);

        Assert.That(usage, Is.EqualTo(72));
    }

    [Test]
    public void UsageIsCappedAtAHundred() {
        byte usage = Lifeline.GpuUsage([
            ($"pid_1200_{ADAPTER}_eng_0_engtype_3D", 80),
            ($"pid_4410_{ADAPTER}_eng_0_engtype_3D", 60)
        ]);

        Assert.That(usage, Is.EqualTo(100));
    }

    [Test]
    public void InstancesWithoutAName() {
        byte usage = Lifeline.GpuUsage([
            (null, 90),
            ("", 90),
            ($"pid_1200_{ADAPTER}_eng_0_engtype_3D", 15)
        ]);

        Assert.That(usage, Is.EqualTo(15));
    }

    //The issues scan warns of a GPU that averaged 80% or more over the last 3 days, given enough samples.
    [TestCase((byte)85, 12, true)]
    [TestCase((byte)70, 12, false)]
    [TestCase((byte)95, 6, false)]
    public void IssuesScanWarnsOfABusyGpu(byte percent, int samples, bool warns) {
        string file = $"unit-test-{Guid.NewGuid():N}";
        string dir = Path.Join(Data.DIR_LIFELINE, "gpu", file);
        Database.Entry device = new Database.Entry {
            filename   = file,
            attributes = new System.Collections.Concurrent.ConcurrentDictionary<string, Database.Attribute>()
        };
        device.attributes["name"] = new Database.Attribute { value = "workstation-1" };

        try {
            Directory.CreateDirectory(dir);
            DateTimeOffset now = DateTimeOffset.UtcNow;

            //a sample every 5 hours, the oldest some 2.5 days ago, each in its month's file
            for (int i = samples - 1; i >= 0; i--) {
                DateTimeOffset time = now.AddHours(-5 * i - 1);
                using FileStream stream = new FileStream(Path.Join(dir, time.UtcDateTime.ToString("yyyyMM")), FileMode.Append);
                using BinaryWriter writer = new BinaryWriter(stream);
                writer.Write(time.ToUnixTimeMilliseconds());
                writer.Write(percent);
            }

            bool found = Issues.CheckGpuLifeline(device, "10.0.0.1", out Issues.Issue? issue);

            Assert.That(found, Is.EqualTo(warns));
            if (warns) {
                Assert.Multiple(() => {
                    Assert.That(issue!.Value.severity, Is.EqualTo(Issues.SeverityLevel.warning));
                    Assert.That(issue.Value.category, Is.EqualTo("GPU utilization"));
                    Assert.That(issue.Value.name, Is.EqualTo("workstation-1"));
                    Assert.That(issue.Value.identifier, Is.EqualTo("10.0.0.1"));
                    Assert.That(issue.Value.message, Does.StartWith("GPU utilization averaged"));
                });
            }
            else {
                Assert.That(issue, Is.Null);
            }
        }
        finally {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }
}
