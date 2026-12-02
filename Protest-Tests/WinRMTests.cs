using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Protest.Tools;

namespace Protest.Tests;

//The remote shell runs a command on another host, never on the Pro-test server: not through the quoting of the script that carries it,
//nor by connecting to the server itself.
public class WinRMTests {
    //Quotes PowerShell reads besides the ASCII one: as an escaped string literal, each could end it and run the rest on the server.
    private static readonly string[] QUOTES = ["'", "‘", "’", "‚", "‛"];

    //The command reaches the script base64-encoded, unchanged, and none of its text is in the script.
    [Test]
    public void CommandsReachTheScriptEncoded() {
        foreach (string quote in QUOTES) {
            string command = $"{quote} + $(Get-Process) + {quote}";
            string script = WinRM.RunScript("host-1", command);
            string encoded = Regex.Match(script, @"FromBase64String\('([A-Za-z0-9+/=]*)'\)").Groups[1].Value;

            Assert.Multiple(() => {
                Assert.That(Encoding.Unicode.GetString(Convert.FromBase64String(encoded)), Is.EqualTo(command));
                Assert.That(script, Does.Not.Contain(quote == "'" ? "Get-Process" : quote));
            });
        }
    }

    [TestCase("host-1'; Get-Process; '")]
    [TestCase("host 1")]
    [TestCase("")]
    public void ScriptsNeedAValidHost(string host) =>
        Assert.Throws<ArgumentException>(() => WinRM.RunScript(host, "hostname"));

    //The script as Run starts it, to a host that does not exist, with a command that would print a marker if it ran on this machine.
    //The marker is built by the command, so no error that repeats the command shows it.
    [Test]
    [Platform(Include = "Win")]
    public void CurlyQuotesDoNotRunOnTheServer() {
        foreach (string quote in QUOTES[1..]) {
            string command = $"{quote} + $(Write-Output ('LOCAL' + '-EXECUTION')) + {quote}";
            string script = WinRM.RunScript("invalid-host.invalid", command);

            ProcessStartInfo info = new ProcessStartInfo(Path.Join(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe")) {
                Arguments              = $"-NoLogo -NoProfile -NonInteractive -EncodedCommand {Convert.ToBase64String(Encoding.Unicode.GetBytes(script))}",
                RedirectStandardOutput = true,
                RedirectStandardError  = true,
                UseShellExecute        = false,
                CreateNoWindow         = true
            };

            using Process process = Process.Start(info)!;
            Task<string> output = process.StandardOutput.ReadToEndAsync();
            Task<string> error = process.StandardError.ReadToEndAsync();
            Assert.That(process.WaitForExit(60_000), Is.True);

            Assert.Multiple(() => {
                Assert.That(output.Result + error.Result, Does.Not.Contain("LOCAL-EXECUTION"));
                Assert.That(process.ExitCode, Is.EqualTo(1), "Invoke-Command failed, to a host that does not exist");
            });
        }
    }

    [TestCase("localhost")]
    [TestCase("LOCALHOST")]
    [TestCase("pro-test.localhost")]
    [TestCase("127.0.0.1")]
    [TestCase("127.1")]
    [TestCase("2130706433")]
    [TestCase("0.0.0.0")]
    public void LoopbackHostsAreTheServer(string host) => Assert.That(WinRM.IsServerItself(host), Is.True);

    [Test]
    [Platform(Include = "Win")]
    public void TheServersOwnNameIsTheServer() => Assert.That(WinRM.IsServerItself(Environment.MachineName), Is.True);

    [TestCase("192.0.2.10")]
    [TestCase("invalid-host.invalid")]
    [TestCase("")]
    public void OtherHostsAreNot(string host) => Assert.That(WinRM.IsServerItself(host), Is.False);
}
