using System.Text.Json.Nodes;
using BcDevEnv.Cli.Infra;
using BcDevEnv.Cli.V2;

namespace BcDevEnv.Cli.Nav;

public sealed class WebClientService : IDisposable
{
    private readonly string root;
    private readonly IProcessRunner runner;
    public WebClientService(string root = @"C:\bc\WebClient", IProcessRunner? runner = null)
    {
        this.root = root;
        this.runner = runner ?? new BcDevEnv.Cli.V2.ProcessRunner();
    }

    public void Start(string instance, string authentication)
    {
        var assembly = new[] { "Prod.Client.WebCoreApp.exe", "Prod.Client.WebCoreApp.dll", "Microsoft.Dynamics.Nav.Client.Web.dll" }
            .SelectMany(name => Directory.EnumerateFiles(root, name, SearchOption.AllDirectories)).FirstOrDefault()
            ?? throw new BcDevEnvException("The artifact has no Business Central web client executable.");
        var directory = Path.GetDirectoryName(assembly)!;
        var settingsPath = Path.Combine(directory, "navsettings.json");
        var originalSettings = File.Exists(settingsPath) ? File.ReadAllText(settingsPath) : null;
        var settings = originalSettings is not null ? JsonNode.Parse(originalSettings)!.AsObject() : new JsonObject();
        var web = settings["NAVWebSettings"] as JsonObject ?? new JsonObject();
        web["Server"] = "localhost";
        web["ServerInstance"] = instance;
        web["ClientServicesPort"] = 7046;
        web["ClientServicesCredentialType"] = AuthenticationNames.ServerCredentialType(authentication);
        web["DnsIdentity"] = "BC";
        web.Remove("ClientServicesCertificateValidationEnabled");
        web["AuthenticateServer"] = true;
        web["RequireSsl"] = false;
        settings["NAVWebSettings"] = web;
        var updatedSettings = settings.ToJsonString();
        if (!string.Equals(originalSettings, updatedSettings, StringComparison.Ordinal))
            File.WriteAllText(settingsPath, updatedSettings);
        // The embedded PS7 host prepends SDK modules; Windows PowerShell must not inherit that search path.
        var windowsPowerShell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0");
        var environment = new Dictionary<string, string?>
        {
            ["PSModulePath"] = Path.Combine(windowsPowerShell, "Modules"),
        };
        var result = runner.RunAsync(Path.Combine(windowsPowerShell, "powershell.exe"), ["-NoProfile", "-ExecutionPolicy", "Bypass", "-File",
            @"C:\bcdevenv\Start-WebClient.ps1", "-Root", root, "-Instance", instance,
            "-Authentication", AuthenticationNames.ServerCredentialType(authentication)], CancellationToken.None,
            environment: environment).GetAwaiter().GetResult();
        if (result.ExitCode != 0) throw new BcDevEnvException($"IIS web client startup failed: {result.StandardError}");
    }

    public void Dispose()
    {
        // IIS lifetime belongs to the container, not to the short startup process.
    }
}
