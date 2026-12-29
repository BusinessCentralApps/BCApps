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
        var assembly = Directory.EnumerateFiles(root, "Microsoft.Dynamics.Nav.Client.Web.dll", SearchOption.AllDirectories).FirstOrDefault()
            ?? throw new BcDevEnvException("The artifact has no Business Central web client executable.");
        var directory = Path.GetDirectoryName(assembly)!;
        var settingsPath = Path.Combine(directory, "navsettings.json");
        var settings = File.Exists(settingsPath) ? JsonNode.Parse(File.ReadAllText(settingsPath))!.AsObject() : new JsonObject();
        var web = settings["NAVWebSettings"] as JsonObject ?? new JsonObject();
        web["Server"] = "localhost";
        web["ServerInstance"] = instance;
        web["ClientServicesPort"] = 7046;
        web["ClientServicesCredentialType"] = AuthenticationNames.ServerCredentialType(authentication);
        web["DnsIdentity"] = "BC";
        web["ClientServicesCertificateValidationEnabled"] = false;
        web["RequireSsl"] = false;
        settings["NAVWebSettings"] = web;
        File.WriteAllText(settingsPath, settings.ToJsonString());
        var result = runner.RunAsync("powershell.exe", ["-NoProfile", "-ExecutionPolicy", "Bypass", "-File",
            @"C:\bcdevenv\Start-WebClient.ps1", "-Root", root, "-Instance", instance,
            "-Authentication", AuthenticationNames.ServerCredentialType(authentication)], CancellationToken.None).GetAwaiter().GetResult();
        if (result.ExitCode != 0) throw new BcDevEnvException($"IIS web client startup failed: {result.StandardError}");
    }

    public void Dispose()
    {
        // IIS lifetime belongs to the container, not to the short startup process.
    }
}
