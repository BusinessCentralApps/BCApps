using BcDevEnv.Cli.V2;
using Xunit;

namespace BcDevEnv.Cli.Tests;

public sealed class ProcessRunnerTests
{
    [Theory]
    [InlineData("async")]
    [InlineData("capture")]
    [InlineData("capture-timeout")]
    public async Task NativePowerShellChildrenDoNotInheritIncompatibleSdkModules(string runner)
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = Path.Combine(Environment.CurrentDirectory, ".native-module-test-" + Guid.NewGuid().ToString("N"));
        var modules = Path.Combine(root, "Modules");
        var security = Path.Combine(modules, "Microsoft.PowerShell.Security");
        Directory.CreateDirectory(security);
        try
        {
            File.WriteAllText(Path.Combine(security, "Microsoft.PowerShell.Security.psd1"),
                "@{RootModule='Microsoft.PowerShell.Security.psm1';ModuleVersion='99.0';PowerShellVersion='99.0';FunctionsToExport=@('Get-Acl')}");
            File.WriteAllText(Path.Combine(security, "Microsoft.PowerShell.Security.psm1"),
                "function Get-Acl { throw 'Incompatible SDK module selected' }");
            using var embedded = new BcDevEnv.Cli.Nav.NavRunspace();
            var parentModules = Environment.GetEnvironmentVariable("PSModulePath");
            string[] arguments = ["-NoProfile", "-NonInteractive", "-Command",
                "$ErrorActionPreference='Stop';Import-Module Microsoft.PowerShell.Security,Microsoft.PowerShell.Diagnostics;" +
                "$env:PSModulePath;(Get-Command Get-Acl).ModuleName;(Get-Command Get-WinEvent).ModuleName"];
            ProcessResult result;
            if (runner == "async")
            {
                using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                result = await new ProcessRunner().RunAsync("powershell.exe", arguments, cancellation.Token,
                    environment: new Dictionary<string, string?> { ["PSModulePath"] = modules });
            }
            else if (runner == "capture")
            {
                var capture = BcDevEnv.Cli.Infra.ProcessRunner.Capture("powershell.exe", arguments);
                result = new(capture.Code, capture.StdOut, capture.StdErr);
            }
            else
            {
                var capture = BcDevEnv.Cli.Infra.ProcessRunner.Capture("powershell.exe", arguments, TimeSpan.FromSeconds(20),
                    new Dictionary<string, string> { ["PSModulePath"] = modules });
                result = new(capture.ExitCode, capture.StdOut, capture.StdErr);
            }
            Assert.True(result.ExitCode == 0, result.StandardError);
            var native = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "Modules");
            Assert.Contains(native, result.StandardOutput, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Microsoft.PowerShell.Security", result.StandardOutput);
            Assert.Contains("Microsoft.PowerShell.Diagnostics", result.StandardOutput);
            Assert.DoesNotContain(modules, result.StandardOutput, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(parentModules, Environment.GetEnvironmentVariable("PSModulePath"));
            Assert.Equal(Path.GetFileName(root), embedded.InvokeScalar(
                "(Get-Item -LiteralPath '" + root.Replace("'", "''") + "').Name")?.ToString());
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Theory]
    [InlineData("docker")]
    [InlineData("pwsh.exe")]
    public void NativeIsolationDoesNotChangeDockerOrPowerShell7Children(string executable)
    {
        var start = new System.Diagnostics.ProcessStartInfo(executable);
        start.Environment["PSModulePath"] = "embedded-sdk-modules";
        var helper = typeof(ProcessRunner).Assembly.GetType("BcDevEnv.Cli.Infra.NativeWindowsPowerShell", throwOnError: true)!;
        helper.GetMethod("Configure")!.Invoke(null, [start]);
        Assert.Equal(executable, start.FileName);
        Assert.Equal("embedded-sdk-modules", start.Environment["PSModulePath"]);
    }

    [Fact]
    public async Task StreamingReportsProgressBeforeExitAndRetainsCapturedOutput()
    {
        var firstLine = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var run = new ProcessRunner().RunStreamingAsync("powershell.exe",
            ["-NoProfile", "-NonInteractive", "-Command", "Write-Output first; Start-Sleep -Seconds 2; Write-Output last"],
            cancellation.Token, line => firstLine.TrySetResult(line));

        Assert.Equal("first", await firstLine.Task.WaitAsync(cancellation.Token));
        Assert.False(run.IsCompleted);
        var result = await run;
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("first", result.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("last", result.StandardOutput, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FailedProgressWriterTerminatesTheChildAndSurfacesTheError()
    {
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new ProcessRunner().RunStreamingAsync("powershell.exe",
                ["-NoProfile", "-NonInteractive", "-Command", "Write-Output first; Start-Sleep -Seconds 30"],
                cancellation.Token, _ => throw new InvalidOperationException("Progress writer failed.")));
        Assert.Equal("Progress writer failed.", error.Message);
    }
}
