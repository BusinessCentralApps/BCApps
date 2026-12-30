using System.Management.Automation;
using System.Management.Automation.Runspaces;
using BcDevEnv.Cli.Infra;

namespace BcDevEnv.Cli.V2;

/// <summary>Native management entry point used inside the BC container's .NET 10 CLI process.</summary>
public static class AppManagementHost
{
    public static async Task<ProcessResult> RunAsync(string operation, string serverInstance, string? appPath,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(serverInstance))
            throw new UsageException("The BC server instance is required.");
        var script = Preamble(serverInstance);
        if (operation == "list")
            script += "$apps=@(Get-NAVAppInfo -ServerInstance " + Quote(serverInstance) +
                " -Tenant default -TenantSpecificProperties | ForEach-Object {[pscustomobject]@{" +
                "id=$_.AppId.ToString();name=$_.Name;publisher=$_.Publisher;version=$_.Version.ToString();" +
                "scope=$_.Scope.ToString();installed=[bool]$_.IsInstalled}});" +
                "ConvertTo-Json -InputObject $apps -Depth 8 -Compress";
        else if (operation == "publish" && appPath is not null && File.Exists(appPath) &&
                 Path.GetExtension(appPath).Equals(".app", StringComparison.OrdinalIgnoreCase))
            script += "Publish-NAVApp -ServerInstance " + Quote(serverInstance) +
                " -Path " + Quote(Path.GetFullPath(appPath)) + " -Scope Global -SkipVerification | Out-Null";
        else
            throw new UsageException("Internal app management accepts list <instance> or publish <instance> <existing.app>.");
        EnsureBundledModulesOnPath();
        var state = InitialSessionState.CreateDefault2();
        if (OperatingSystem.IsWindows())
            state.ExecutionPolicy = Microsoft.PowerShell.ExecutionPolicy.Bypass;
        using var runspace = RunspaceFactory.CreateRunspace(state);
        runspace.Open();
        cancellationToken.ThrowIfCancellationRequested();
        using var shell = PowerShell.Create();
        shell.Runspace = runspace;
        shell.AddScript(script);
        using var registration = cancellationToken.Register(shell.Stop);
        try
        {
            var output = await Task.Run(() => shell.Invoke(), cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (shell.HadErrors)
                throw Failure(shell, null);
            return new(0, string.Join(Environment.NewLine, output.Select(o => o.ToString())), "");
        }
        catch (PipelineStoppedException) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }
        catch (RuntimeException exception)
        {
            throw Failure(shell, exception);
        }
    }

    private static BcDevEnvException Failure(PowerShell shell, RuntimeException? exception)
    {
        var errors = shell.Streams.Error.Take(3).Select(error =>
            $"{error.FullyQualifiedErrorId}: {error.Exception?.Message ?? error.ToString()}").ToList();
        if (exception is not null)
            errors.Add($"{exception.ErrorRecord?.FullyQualifiedErrorId}: {exception.Message}");
        var details = string.Join(Environment.NewLine, errors.Distinct(StringComparer.Ordinal));
        foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            var name = entry.Key.ToString()!;
            if (name.Contains("PASSWORD", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("SECRET", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("TOKEN", StringComparison.OrdinalIgnoreCase))
                details = SensitiveOutput.Redact(details, entry.Value?.ToString());
        }
        return new BcDevEnvException("BC app management failed. " + SensitiveOutput.Tail(details, null, 2048) +
            " Check the BC management modules, server instance, and permissions.");
    }

    private static void EnsureBundledModulesOnPath()
    {
        // The embedded PS7 host needs SDK modules rather than inherited Windows PowerShell 5 modules.
        var candidates = new List<string> { Path.Combine(AppContext.BaseDirectory, "Modules") };
        var runtimeRoot = Path.Combine(AppContext.BaseDirectory, "runtimes", "win", "lib");
        if (Directory.Exists(runtimeRoot))
            candidates.AddRange(Directory.EnumerateDirectories(runtimeRoot).Select(path => Path.Combine(path, "Modules")));
        var current = (Environment.GetEnvironmentVariable("PSModulePath") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        var paths = candidates.Where(Directory.Exists).Concat(current).Distinct(StringComparer.OrdinalIgnoreCase);
        Environment.SetEnvironmentVariable("PSModulePath", string.Join(Path.PathSeparator, paths));
    }

    internal static string Preamble(string instance) =>
        "$ErrorActionPreference='Stop';$ProgressPreference='SilentlyContinue';$root=$env:BCDEVENV_MGMT_DIR;" +
        "if(-not $root){$service=Get-ItemProperty -LiteralPath " +
        Quote(@"HKLM:\SYSTEM\CurrentControlSet\Services\MicrosoftDynamicsNavServer$" + instance) +
        " -ErrorAction SilentlyContinue;" +
        "if($service.ImagePath -match '^\"([^\"]+)\"'){$root=Join-Path (Split-Path $matches[1] -Parent) 'Admin'}};" +
        "if(-not $root -or -not (Test-Path -LiteralPath $root)){" +
        "$root=Get-ChildItem 'C:\\Program Files\\Microsoft Dynamics 365 Business Central\\*\\Service\\Admin'" +
        " -Directory -ErrorAction SilentlyContinue | Sort-Object FullName -Descending | Select-Object -First 1 -ExpandProperty FullName};" +
        "if($root){Import-Module (Join-Path $root 'Microsoft.BusinessCentral.Management.psd1') -ErrorAction Stop;" +
        "Import-Module (Join-Path $root 'Microsoft.BusinessCentral.Apps.Management.psd1') -ErrorAction Stop}else{" +
        "$module=Get-ChildItem 'C:\\Program Files\\Microsoft Dynamics 365 Business Central\\*\\Service\\NavAdminTool.ps1'" +
        " -ErrorAction SilentlyContinue | Sort-Object FullName -Descending | Select-Object -First 1;" +
        "if(-not $module){throw 'BC management tools not installed'};. $module.FullName};";

    private static string Quote(string value) => "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";
}
