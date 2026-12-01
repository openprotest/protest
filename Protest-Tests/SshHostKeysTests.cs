using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Protest.Http;
using Protest.Protocols;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace Protest.Tests;

//Pro-test trusts the first key an SSH server presents for its host and port, and refuses another one before it logs in,
//until a user who can use SSH accepts the exact key they were shown.
[NonParallelizable]
public class SshHostKeysTests {
    private byte[]? saved;

    [SetUp]
    public void Setup() {
        saved = File.Exists(Data.FILE_SSH_HOST_KEYS) ? File.ReadAllBytes(Data.FILE_SSH_HOST_KEYS) : null;
        File.Delete(Data.FILE_SSH_HOST_KEYS);
        SshHostKeys.Unload();
    }

    [TearDown]
    public void TearDown() {
        if (saved is null) File.Delete(Data.FILE_SSH_HOST_KEYS);
        else File.WriteAllBytes(Data.FILE_SSH_HOST_KEYS, saved);

        foreach (string invalid in Directory.GetFiles(Path.GetDirectoryName(Data.FILE_SSH_HOST_KEYS)!, $"{Path.GetFileName(Data.FILE_SSH_HOST_KEYS)}.*.invalid")) {
            File.Delete(invalid);
        }
        SshHostKeys.Unload();
    }

    [Test]
    public void TheFirstKeyIsTrustedAndKept() {
        Assert.That(SshHostKeys.Check("Switch-1", 22, "ssh-ed25519", "first", "alice"), Is.Null);
        SshHostKeys.Unload();

        SshHostKeys.HostKey? trusted = SshHostKeys.Trusted("switch-1", 22);
        Assert.Multiple(() => {
            Assert.That(trusted?.Type, Is.EqualTo("ssh-ed25519"));
            Assert.That(trusted?.Fingerprint, Is.EqualTo("first"));
            Assert.That(trusted?.AddedBy, Is.EqualTo("alice"));
            Assert.That(SshHostKeys.Check("SWITCH-1", 22, "ssh-ed25519", "first", "bob"), Is.Null, "the host's name in any case");
            Assert.That(SshHostKeys.Trusted("switch-1", 2222), Is.Null, "another port is another server");
        });
    }

    //Another key, or the same fingerprint as another type, is a change: a server presents the same type each time.
    [TestCase("ssh-ed25519", "second")]
    [TestCase("ssh-rsa", "first")]
    public void AnotherKeyIsAChange(string type, string fingerprint) {
        SshHostKeys.Check("switch-1", 22, "ssh-ed25519", "first", "alice");
        HostKeyChangedException? changed = SshHostKeys.Check("switch-1", 22, type, fingerprint, "alice");

        Assert.Multiple(() => {
            Assert.That(changed, Is.Not.Null);
            Assert.That(changed!.Message, Does.Contain("ssh-ed25519 SHA256:first").And.Contain($"{type} SHA256:{fingerprint}").And.Contain("did not log in"));
            Assert.That(SshHostKeys.Trusted("switch-1", 22)?.Fingerprint, Is.EqualTo("first"), "the trusted key stays");
        });
    }

    //Only the key a refused connection presented can be accepted, once.
    [Test]
    public void OnlyThePresentedKeyIsAccepted() {
        SshHostKeys.Check("switch-1", 22, "ssh-ed25519", "first", "alice");
        string? unseen = SshHostKeys.Accept("switch-1", 22, "ssh-ed25519", "second", "alice");

        SshHostKeys.Check("switch-1", 22, "ssh-ed25519", "second", "alice");
        string? other = SshHostKeys.Accept("switch-1", 22, "ssh-ed25519", "third", "alice");
        string? accepted = SshHostKeys.Accept("switch-1", 22, "ssh-ed25519", "second", "bob");
        string? again = SshHostKeys.Accept("switch-1", 22, "ssh-ed25519", "second", "bob");

        Assert.Multiple(() => {
            Assert.That(unseen, Does.Contain("No connection to switch-1:22 presented this key"));
            Assert.That(other, Does.Contain("No connection to switch-1:22 presented this key"));
            Assert.That(accepted, Is.Null);
            Assert.That(again, Is.Not.Null, "accepted once");
            Assert.That(SshHostKeys.Check("switch-1", 22, "ssh-ed25519", "second", "alice"), Is.Null);
            Assert.That(SshHostKeys.Check("switch-1", 22, "ssh-ed25519", "first", "alice"), Is.Not.Null, "the old key is a change now");
            Assert.That(SshHostKeys.Trusted("switch-1", 22)?.AddedBy, Is.EqualTo("bob"));
        });
    }

    //A file that does not parse is kept aside, not written over.
    [Test]
    public void AnInvalidFileIsKeptAside() {
        File.WriteAllText(Data.FILE_SSH_HOST_KEYS, "not json");

        Assert.Multiple(() => {
            Assert.That(SshHostKeys.Check("switch-1", 22, "ssh-ed25519", "first", "alice"), Is.Null);
            Assert.That(Directory.GetFiles(Path.GetDirectoryName(Data.FILE_SSH_HOST_KEYS)!, $"{Path.GetFileName(Data.FILE_SSH_HOST_KEYS)}.*.invalid"), Has.Length.EqualTo(1));
        });
    }

    [Test]
    public void AcceptingNeedsSshAccess() {
        Assert.Multiple(() => {
            Assert.That(Auth.PopulateAccessPath(["secure shell:write"]), Does.Contain("/ssh/hostkey/accept"));
            Assert.That(Auth.PopulateAccessPath(["telnet:write", "devices:read", "ares:write"]), Does.Not.Contain("/ssh/hostkey/accept"));
        });
    }

    //Through SSH.NET with a real server: the first connection trusts its key and logs in, here with a user that does not exist.
    //The same server with another key is refused before any login is attempted, and accepting that key lets it log in again.
    [Test]
    [Platform(Exclude = "Win")]
    public void AChangedKeyIsRefusedBeforeTheLogin() {
        if (!File.Exists("/usr/sbin/sshd") || !File.Exists("/usr/bin/ssh-keygen")) Assert.Ignore("sshd and ssh-keygen are needed");

        DirectoryInfo directory = Directory.CreateTempSubdirectory("ssh-host-keys-");
        try {
            string first = Keygen(directory, "first"), second = Keygen(directory, "second");
            int port = FreePort();

            void Login() {
                using SshClient client = new SshClient(new ConnectionInfo("127.0.0.1", port, "ares-test-nobody", new PasswordAuthenticationMethod("ares-test-nobody", "wrong")) { Timeout = TimeSpan.FromSeconds(10) });
                SshHostKeys.Connect(client, "127.0.0.1", port, "alice");
            }

            string firstLog;
            using (Sshd sshd = new Sshd(directory, port, first)) {
                Assert.Throws<SshAuthenticationException>(Login, "the key is trusted, the login is tried");
                firstLog = sshd.Log();
            }

            HostKeyChangedException? changed;
            string secondLog;
            using (Sshd sshd = new Sshd(directory, port, second)) {
                changed = Assert.Throws<HostKeyChangedException>(Login);
                secondLog = sshd.Log();
            }

            string? accepted = SshHostKeys.Accept("127.0.0.1", port, changed!.Type, changed.Fingerprint, "alice");
            using (Sshd sshd = new Sshd(directory, port, second)) {
                Assert.Throws<SshAuthenticationException>(Login, "the accepted key is trusted");
            }

            Assert.Multiple(() => {
                Assert.That(changed.Trusted.Fingerprint, Is.EqualTo(Fingerprint(first)));
                Assert.That(changed.Fingerprint, Is.EqualTo(Fingerprint(second)));
                Assert.That(firstLog, Does.Contain("ares-test-nobody"), "the first server saw the login");
                Assert.That(secondLog, Does.Not.Contain("ares-test-nobody"), "the second server saw no login");
                Assert.That(accepted, Is.Null);
                Assert.That(SshHostKeys.Trusted("127.0.0.1", port)?.Fingerprint, Is.EqualTo(Fingerprint(second)));
            });
        }
        finally {
            directory.Delete(true);
        }
    }

    private static string Keygen(DirectoryInfo directory, string name) {
        string path = Path.Join(directory.FullName, name);
        using Process process = Process.Start(new ProcessStartInfo("/usr/bin/ssh-keygen", ["-q", "-t", "ed25519", "-N", "", "-f", path]) { RedirectStandardOutput = true })!;
        process.WaitForExit();
        return path;
    }

    //The fingerprint as ssh-keygen shows it, without its SHA256: prefix.
    private static string Fingerprint(string key) {
        using Process process = Process.Start(new ProcessStartInfo("/usr/bin/ssh-keygen", ["-l", "-E", "sha256", "-f", $"{key}.pub"]) { RedirectStandardOutput = true })!;
        string output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return output.Split(' ')[1]["SHA256:".Length..];
    }

    private static int FreePort() {
        using TcpListener probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        return ((IPEndPoint)probe.LocalEndpoint).Port;
    }

    //An sshd that runs as the test's user, on a loopback port, with one host key, and logs to its standard error.
    private sealed class Sshd : IDisposable {
        private readonly Process process;
        private readonly StringBuilder log = new StringBuilder();
        private readonly TaskCompletionSource listening = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        public Sshd(DirectoryInfo directory, int port, string hostKey) {
            string config = Path.Join(directory.FullName, "sshd_config");
            File.WriteAllText(config, $"""
                Port {port}
                ListenAddress 127.0.0.1
                HostKey {hostKey}
                PidFile none
                UsePAM no
                StrictModes no
                PasswordAuthentication yes
                KbdInteractiveAuthentication no
                LogLevel VERBOSE
                """);

            process = new Process { StartInfo = new ProcessStartInfo("/usr/sbin/sshd", ["-D", "-e", "-f", config]) { RedirectStandardError = true } };
            process.ErrorDataReceived += (_, e) => {
                if (e.Data is null) return;
                lock (log) log.AppendLine(e.Data);
                if (e.Data.Contains("Server listening")) listening.TrySetResult();
            };
            process.Start();
            process.BeginErrorReadLine();

            if (!listening.Task.Wait(TimeSpan.FromSeconds(10))) {
                Dispose();
                Assert.Ignore($"sshd did not start: {Log()}");
            }
        }

        //what it logged, once the connection it served has closed
        public string Log() {
            Thread.Sleep(500);
            lock (log) return log.ToString();
        }

        public void Dispose() {
            try { process.Kill(true); } catch (InvalidOperationException) { }
            process.WaitForExit(5000);
            process.Dispose();
        }
    }
}
