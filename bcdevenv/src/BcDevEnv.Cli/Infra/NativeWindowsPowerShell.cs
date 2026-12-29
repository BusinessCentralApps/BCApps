using System.Diagnostics;

namespace BcDevEnv.Cli.Infra;

internal static class NativeWindowsPowerShell
{
    public static void Configure(ProcessStartInfo start)
    {
        if (!OperatingSystem.IsWindows()) return;
        var name = Path.GetFileName(start.FileName);
        if (!name.Equals("powershell", StringComparison.OrdinalIgnoreCase) &&
            !name.Equals("powershell.exe", StringComparison.OrdinalIgnoreCase)) return;

        var directory = Path.GetDirectoryName(start.FileName);
        if (string.IsNullOrEmpty(directory))
        {
            directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0");
            start.FileName = Path.Combine(directory, "powershell.exe");
        }
        else
        {
            directory = Path.GetDirectoryName(Path.GetFullPath(start.FileName,
                string.IsNullOrEmpty(start.WorkingDirectory) ? Environment.CurrentDirectory : start.WorkingDirectory))!;
        }
        // Isolate only this native child; the embedded PS7 host must retain its SDK modules.
        start.Environment["PSModulePath"] = Path.Combine(directory, "Modules");
    }
}
