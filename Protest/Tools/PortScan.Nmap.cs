using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Protest.Tools;

internal static partial class PortScan {

    //With -v, nmap prints this line as soon as it finds an open port.
    [GeneratedRegex(@"^Discovered open port (\d+)/tcp\b")]
    private static partial Regex NmapOpenPort();

    //The nmap of the server, or null. It may not be in the PATH of a service, so its default folders are checked too.
    internal static string FindNmap() {
        string file;
        string[] folders;

        if (OperatingSystem.IsWindows()) {
            file = "nmap.exe";
            folders = [
                Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Nmap"),
                Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Nmap")
            ];
        }
        else {
            file = "nmap";
            folders = ["/usr/bin", "/usr/local/bin", "/opt/homebrew/bin"];
        }

        return (Environment.GetEnvironmentVariable("PATH") ?? String.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(folder => Path.IsPathFullyQualified(folder))
            .Concat(folders)
            .Select(folder => Path.Join(folder, file))
            .FirstOrDefault(File.Exists);
    }

    private static async Task<bool> NmapScanAsync(string nmap, string host, int portFrom, int portTo, int timeout, SortedSet<int> open, Func<int[], Task> onOpen, CancellationToken token) {
        IPAddress address = await ResolveAsync(host, token);
        if (address is null) {
            return true;
        }

        using Process process = new Process();
        process.StartInfo = new ProcessStartInfo(nmap, NmapArguments(address, portFrom, portTo, timeout)) {
            RedirectStandardOutput = true,
            RedirectStandardError  = true,
            UseShellExecute        = false,
            CreateNoWindow         = true
        };

        try {
            process.Start();
        }
        catch (Exception ex) {
            Logger.Error(ex);
            return false;
        }

        //A hung nmap would hold its place in scanLimiter. It gets four times what the built-in scan takes at most, and a minute.
        int limit = 60_000 + 4 * timeout * ((portTo - portFrom) / 256 + 1);
        using CancellationTokenSource limitSource = CancellationTokenSource.CreateLinkedTokenSource(token);
        limitSource.CancelAfter(limit);

        try {
            Task<string> errors = process.StandardError.ReadToEndAsync(limitSource.Token);

            while (await process.StandardOutput.ReadLineAsync(limitSource.Token) is string line) {
                //Without Npcap, nmap on Windows can only connect to the ports, as the built-in scan does, and it takes ten times as long.
                if (OperatingSystem.IsWindows() && line.StartsWith("Initiating Connect Scan")) {
                    return false;
                }

                Match match = NmapOpenPort().Match(line);
                if (!match.Success) {
                    continue;
                }

                int port = int.Parse(match.Groups[1].ValueSpan);
                if (open.Add(port) && onOpen is not null) {
                    await onOpen([port]);
                }
            }

            await process.WaitForExitAsync(limitSource.Token);
            if (process.ExitCode == 0) {
                return true;
            }

            Logger.Error($"nmap failed to scan {host}, exit code {process.ExitCode}: {(await errors).Trim()}");
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) {
            Logger.Error($"nmap took too long to scan {host}");
        }
        finally {
            if (!process.HasExited) {
                RemoteSession.EndProcess(process);
            }
        }

        return false;
    }

    //nmap gets the address, never the host as it was typed: it would read "--script=..." as an option, and "10.0.0.0/8" as a range of hosts.
    private static async Task<IPAddress> ResolveAsync(string host, CancellationToken token) {
        try {
            IPAddress[] addresses = await Dns.GetHostAddressesAsync(host, token);
            return addresses.FirstOrDefault(o => o.AddressFamily == AddressFamily.InterNetwork) ?? addresses.FirstOrDefault();
        }
        catch (Exception ex) when (ex is SocketException or ArgumentException) {
            return null;
        }
    }

    //Scans like the built-in scan: hosts that do not answer a ping too (-Pn), 256 ports at a time, in order (-r).
    //The scan type is left to nmap: a SYN scan where it has the privileges, otherwise a connect scan.
    internal static string NmapArguments(IPAddress address, int portFrom, int portTo, int timeout) {
        string family = address.AddressFamily == AddressFamily.InterNetworkV6 ? "-6 " : String.Empty;
        return $"{family}-n -Pn -r -v -T4 --min-parallelism 256 --max-parallelism 256 --initial-rtt-timeout {timeout}ms --max-rtt-timeout {timeout}ms -p {portFrom}-{portTo} {address}";
    }
}
