using System.IO;

namespace Protest.Tools;

internal static partial class Terminal {

    private static string WindowsShell() => Environment.GetEnvironmentVariable("ComSpec") ?? Path.Join(Environment.SystemDirectory, "cmd.exe");

}
