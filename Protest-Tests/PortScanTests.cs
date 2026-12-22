using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Protest.Tasks;
using Protest.Tools;

namespace Protest.Tests;

//The port scan runs nmap when the server has it. Without it, or when it fails, it connects to the ports itself.
//A script stands in for nmap: it saves the arguments it was given, and prints lines as nmap prints them.
public class PortScanTests {
    private DirectoryInfo directory = null!;
    private List<int> reported = null!;

    [SetUp]
    public void Setup() {
        directory = Directory.CreateTempSubdirectory("protest-portscan-");
        reported = new List<int>();
    }

    [TearDown]
    public void TearDown() => directory.Delete(true);

    [Test]
    public async Task NmapReportsEachOpenPortOnce() {
        string nmap = FakeNmap(0,
            "Starting Nmap 7.99 ( https://nmap.org )",
            "Scanning 192.0.2.10 [1023 ports]",
            "Discovered open port 443/tcp on 192.0.2.10",
            "Discovered open port 22/tcp on 192.0.2.10",
            "Discovered open port 443/tcp on 192.0.2.10",
            "80/tcp filtered http");

        SortedSet<int> open = await PortScan.ScanRangeAsync(nmap, "192.0.2.10", 1, 1023, 500, Report, CancellationToken.None);

        Assert.Multiple(() => {
            Assert.That(open, Is.EqualTo(new[] { 22, 443 }));
            Assert.That(reported, Is.EqualTo(new[] { 443, 22 }), "as nmap found them");
            Assert.That(Arguments(), Does.EndWith("-p 1-1023 192.0.2.10"));
        });
    }

    //nmap would read these as an option, or as many hosts.
    [TestCase("--script=default")]
    [TestCase("-oN nmap.txt")]
    [TestCase("192.0.2.0/30")]
    [TestCase("192.0.2.1-4")]
    public async Task NmapGetsNoHostAsItWasTyped(string host) {
        string nmap = FakeNmap(0, "Discovered open port 80/tcp on 192.0.2.1");
        SortedSet<int> open = await PortScan.ScanRangeAsync(nmap, host, 1, 1, 100, Report, CancellationToken.None);

        Assert.Multiple(() => {
            Assert.That(open, Is.Empty);
            Assert.That(Arguments(), Is.Null, "nmap did not run");
        });
    }

    [Test]
    public async Task NmapGetsTheAddressOfAName() {
        string nmap = FakeNmap(0);
        await PortScan.ScanRangeAsync(nmap, "localhost", 1, 1, 100, Report, CancellationToken.None);
        Assert.That(Arguments(), Does.EndWith(" 127.0.0.1"));
    }

    [Test]
    public void NmapNeedsAnOptionForIPv6() => Assert.Multiple(() => {
        Assert.That(PortScan.NmapArguments(IPAddress.Parse("2001:db8::1"), 1, 1023, 2000), Does.StartWith("-6 ").And.EndsWith(" 2001:db8::1"));
        Assert.That(PortScan.NmapArguments(IPAddress.Parse("192.0.2.10"), 1, 1023, 2000), Does.Not.Contain("-6"));
    });

    //It may fail before it finds the port, or after it: the port is reported once either way.
    [TestCase(false)]
    [TestCase(true)]
    public async Task WhenNmapFailsTheBuiltInScanTakesOver(bool found) {
        using TcpListener listener = Listen(out int port);
        string nmap = FakeNmap(1, found ? $"Discovered open port {port}/tcp on 127.0.0.1" : "QUITTING!");
        await PortScan.ScanRangeAsync(nmap, "127.0.0.1", port, port, 1000, Report, CancellationToken.None);
        Assert.That(reported, Is.EqualTo(new[] { port }));
    }

    //There, nmap takes ten times as long as the built-in scan to connect to the ports.
    [Test]
    [Platform("Win")]
    public async Task OnWindowsTheBuiltInScanReplacesAConnectScan() {
        using TcpListener listener = Listen(out int port);
        string nmap = FakeNmap(0, "Initiating Connect Scan at 16:14", $"Discovered open port {port + 1}/tcp on 127.0.0.1");
        await PortScan.ScanRangeAsync(nmap, "127.0.0.1", port, port, 1000, Report, CancellationToken.None);
        Assert.That(reported, Is.EqualTo(new[] { port }));
    }

    [TestCase(null)]
    [TestCase("nmap-that-does-not-exist")]
    public async Task WithoutNmapTheBuiltInScanRuns(string? nmap) {
        using TcpListener listener = Listen(out int port);
        await PortScan.ScanRangeAsync(nmap, "127.0.0.1", port, port, 1000, Report, CancellationToken.None);
        Assert.That(reported, Is.EqualTo(new[] { port }));
    }

    //The window closes while nmap is running: the script would leave a file if it lived on.
    [Test]
    public async Task ClosingTheWindowStopsNmap() {
        string finished = Path.Join(directory.FullName, "finished.txt");
        string nmap = FakeNmap(0, ["Discovered open port 22/tcp on 192.0.2.10"], OperatingSystem.IsWindows()
            ? $"ping -n 3 127.0.0.1 >nul\r\necho 1 >\"{finished}\""
            : $"sleep 2\necho 1 >'{finished}'");

        using CancellationTokenSource window = new CancellationTokenSource();
        Assert.CatchAsync<OperationCanceledException>(() => PortScan.ScanRangeAsync(nmap, "192.0.2.10", 1, 1023, 500, ports => {
            window.Cancel();
            return Report(ports);
        }, window.Token));

        await Task.Delay(3000);
        Assert.Multiple(() => {
            Assert.That(reported, Is.EqualTo(new[] { 22 }), "the port was reported before nmap ended");
            Assert.That(File.Exists(finished), Is.False);
        });
    }

    [Test]
    [NonParallelizable]
    public void NmapIsFoundInThePath() {
        string file = Path.Join(directory.FullName, OperatingSystem.IsWindows() ? "nmap.exe" : "nmap");
        File.WriteAllText(file, String.Empty);

        string? path = Environment.GetEnvironmentVariable("PATH");
        try {
            Environment.SetEnvironmentVariable("PATH", $"{directory.FullName}{Path.PathSeparator}{path}");
            Assert.That(PortScan.FindNmap(), Is.EqualTo(file));
        }
        finally {
            Environment.SetEnvironmentVariable("PATH", path);
        }
    }

    private Task Report(int[] ports) {
        reported.AddRange(ports);
        return Task.CompletedTask;
    }

    //A fetch saves the ports once the scan is over: whatever it saves before is missing its ports, and the device its buttons.
    [TestCase(true)]
    [TestCase(false)]
    public async Task AFetchWaitsForItsPortScan(bool asynchronous) {
        List<TcpListener> listeners = new List<TcpListener>();
        try {
            foreach (short port in PortScan.BASIC_PORTS.Where(port => port > 1023)) {
                TcpListener listener = new TcpListener(IPAddress.Loopback, port);
                try {
                    listener.Start();
                    listeners.Add(listener);
                }
                catch (SocketException) { } //in use
            }

            string[] expected = listeners.Select(listener => ((IPEndPoint)listener.LocalEndpoint).Port.ToString()).ToArray();

            ConcurrentDictionary<string, string[]>[] fetches = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
                Fetch.SingleDevice("127.0.0.1", true, false, false, null, "basic", new Fetch.IntegrationSelectors(), asynchronous, CancellationToken.None))));

            Assert.Multiple(() => {
                Assert.That(expected, Is.Not.Empty);
                foreach (ConcurrentDictionary<string, string[]> data in fetches) {
                    Assert.That(data.TryGetValue("ports", out string[]? ports) ? ports[0].Split("; ") : [], Is.SupersetOf(expected));
                }
            });
        }
        finally {
            foreach (TcpListener listener in listeners) listener.Stop();
        }
    }

    private static TcpListener Listen(out int port) {
        TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        port = ((IPEndPoint)listener.LocalEndpoint).Port;
        return listener;
    }

    private string FakeNmap(int exitCode, params string[] lines) => FakeNmap(exitCode, lines, String.Empty);

    private string FakeNmap(int exitCode, string[] lines, string then) {
        if (OperatingSystem.IsWindows()) {
            string script = Path.Join(directory.FullName, "nmap.cmd");
            File.WriteAllLines(script, ["@echo off", ">\"%~dp0arguments.txt\" echo %*", .. lines.Select(line => $"echo {line}"), then, $"exit /b {exitCode}"]);
            return script;
        }
        else {
            string script = Path.Join(directory.FullName, "nmap");
            File.WriteAllText(script, String.Join('\n', ["#!/bin/sh", "echo \"$@\" >\"$(dirname \"$0\")/arguments.txt\"", .. lines.Select(line => $"echo '{line}'"), then, $"exit {exitCode}"]));
            File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            return script;
        }
    }

    //What the script was run with, or null when it was not.
    private string? Arguments() {
        string file = Path.Join(directory.FullName, "arguments.txt");
        return File.Exists(file) ? File.ReadAllText(file).Trim() : null;
    }
}
