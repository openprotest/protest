using System.IO;

namespace Protest.Tools;

internal static partial class Terminal {

    //the user's shell, or the first of the usual ones that exists
    private static string PosixShell() {
        string app = Environment.GetEnvironmentVariable("SHELL");
        if (!String.IsNullOrWhiteSpace(app) && File.Exists(app)) return app;

        if (OperatingSystem.IsMacOS() && File.Exists("/bin/zsh")) return "/bin/zsh";
        if (File.Exists("/bin/bash")) return "/bin/bash";
        if (File.Exists("/bin/zsh")) return "/bin/zsh";
        return "/bin/sh";
    }

}
