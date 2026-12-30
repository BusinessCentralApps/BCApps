using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using BcDevEnv.Cli.Infra;
using BcDevEnv.Cli.Nav;
using BcDevEnv.Cli.V2;

namespace BcDevEnv.Cli.Testing;

public sealed class TestPreparation(IAlToolService tool, IAppPublisher apps, ITestFileSystem files,
    IProcessRunner processes, HttpMessageHandler? http = null,
    Func<TargetConnection, CommandRequest, Task<string>>? tokenProvider = null,
    ITestFrameworkPrerequisite? frameworkPrerequisite = null,
    Action<string>? warning = null) : ITestPreparation
{
    public const string RunnerId = "b7f1d6c2-6a1e-4d3a-9d7c-9a2b5e4f0c11";
    private readonly NavTestService _nav = new(http);
    private string? _accessToken;

    public async Task<bool> EnsureAsync(TargetConnection target, CommandRequest request)
    {
        var cancellationToken = request.CancellationToken;
        var metadataRequest = new CommandRequest { CancellationToken = cancellationToken };
        foreach (var pair in request.Values.Where(p => p.Key != "company")) metadataRequest.Values.Add(pair.Key, pair.Value);
        metadataRequest.Flags.UnionWith(request.Flags);
        var installed = await apps.ListAsync(target, metadataRequest);
        installed = await (frameworkPrerequisite ?? new TestFrameworkPrerequisite(tool, apps, files, http: http, tokenProvider: tokenProvider))
            .EnsureAsync(target, metadataRequest, installed);
        var mock = installed.Any(a => a.Name.Equals("Permissions Mock", StringComparison.OrdinalIgnoreCase));
        var source = Path.Combine(AppContext.BaseDirectory, "testrunner");
        if (!files.DirectoryExists(source)) source = Path.Combine(Environment.CurrentDirectory, "bcdevenv", "testrunner");
        if (!files.DirectoryExists(source)) throw new BcDevEnvException("The companion test runner sources are missing from the CLI installation.");
        var package = await tool.AcquireAsync(request);
        var project = Path.Combine(Environment.CurrentDirectory, ".bcdevenv", "runner-" + Guid.NewGuid().ToString("N"));
        files.CreateDirectory(project);
        try
        {
            await CopySourcesAsync(source, project, cancellationToken);
            var manifestPath = Path.Combine(project, "app.json");
            var manifest = JsonNode.Parse(await files.ReadAsync(manifestPath, cancellationToken))!.AsObject();
            var dependencies = manifest["dependencies"]!.AsArray();
            foreach (var dependency in dependencies)
            {
                var installedApp = installed.FirstOrDefault(a => a.Id.Equals(dependency!["id"]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase))
                    ?? throw new BcDevEnvException($"Install the Microsoft '{dependency!["name"]}' test prerequisite with 'app publish' first.");
                dependency!["version"] = installedApp.Version;
            }
            var system = installed.First(a => a.Id.Equals("63ca2fa4-4f03-4f2b-a480-172fef340d3f", StringComparison.OrdinalIgnoreCase));
            manifest["platform"] = $"{Version.Parse(system.Version).Major}.0.0.0";
            manifest["target"] = target.IsCloud ? "Cloud" : "OnPrem";
            var optionalRoot = Path.Combine(Path.GetDirectoryName(source)!, "testrunner-optional");
            foreach (var (part, name) in OptionalParts)
            {
                var app = installed.FirstOrDefault(a => a.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
                if (app == null) continue;
                await CopySourcesAsync(Path.Combine(optionalRoot, part), Path.Combine(project, "optional", part), cancellationToken);
                dependencies.Add(new JsonObject
                {
                    ["id"] = app.Id, ["name"] = app.Name, ["publisher"] = app.Publisher, ["version"] = app.Version,
                });
            }
            var fingerprint = new StringBuilder(manifest.ToJsonString());
            foreach (var file in files.EnumerateFiles(project, "*.al", true).Order(StringComparer.OrdinalIgnoreCase))
                fingerprint.Append(await files.ReadAsync(file, cancellationToken));
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(fingerprint.ToString()));
            manifest["version"] = $"{Version.Parse(system.Version).Major}.0.{BitConverter.ToUInt16(hash, 0)}.{BitConverter.ToUInt16(hash, 2)}";
            await files.WriteAsync(manifestPath, manifest.ToJsonString(), cancellationToken);
            var version = manifest["version"]!.GetValue<string>();
            if (!installed.Any(a => a.Id.Equals(RunnerId, StringComparison.OrdinalIgnoreCase) && a.Version == version))
            {
                var symbols = Path.Combine(project, ".alpackages");
                files.CreateDirectory(symbols);
                var downloaded = await tool.RunAsync("downloadsymbols", ["--project", project, "--packagecachepath", symbols], target, request);
                if (downloaded.ExitCode != 0) throw new BcDevEnvException("Downloading test runner symbols failed: " + downloaded.StandardError);
                var output = Path.Combine(project, "BcDevEnvTestRunner.app");
                var compiler = FindCompiler(package, files);
                var args = new List<string>();
                var executable = compiler;
                if (compiler.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                {
                    executable = AlToolTestRunner.DefaultDotnetPath();
                    args.Add(compiler);
                }
                args.AddRange([$"/project:{project}", $"/packagecachepath:{symbols}", $"/out:{output}"]);
                var compiled = await processes.RunAsync(executable, args, cancellationToken);
                if (compiled.ExitCode != 0 || !files.FileExists(output))
                    throw new BcDevEnvException("Compiling the test runner failed: " + compiled.StandardOutput + compiled.StandardError);
                await apps.PublishAsync(output, target, request);
            }
        }
        finally
        {
            files.DeleteDirectory(project);
        }
        if (target.IsCloud)
            _accessToken = tokenProvider is not null ? await tokenProvider(target, request)
                : tool is AlToolService native ? await native.GetAccessTokenAsync(target, request)
                : Environment.GetEnvironmentVariable("BC_ACCESS_TOKEN")
                    ?? throw new BcDevEnvException("The injected AL tool must supply BC_ACCESS_TOKEN for cloud OData preparation.");

        var options = Options(target, request, null, 0, "");
        var created = "false";
        if (request.Get("company") is { } company)
        {
            created = await _nav.InvokeAsync(options with { Company = null }, "CreateCompany",
                System.Text.Json.JsonSerializer.Serialize(new { companyName = company, evaluation = TestService.TestType(request) == 3 ? "true" : "false" }),
                cancellationToken);
        }
        var initialization = await _nav.InvokeAsync(options, "InitializeTestData",
            System.Text.Json.JsonSerializer.Serialize(new { testType = TestService.TestType(request).ToString(System.Globalization.CultureInfo.InvariantCulture), created }),
            cancellationToken);
        const string diagnosticPrefix = "initialized; ";
        if (initialization.StartsWith(diagnosticPrefix, StringComparison.Ordinal))
        {
            Action<string> logWarning = warning ?? Log.Warn;
            logWarning(initialization[diagnosticPrefix.Length..]);
        }
        return mock;
    }

    public Task<NavTestService.PreparedSuite> PrepareAsync(AppDescriptor app, TargetConnection target,
        CommandRequest request, int isolation, string disabledTestsJson) =>
        _nav.PrepareAsync(Options(target, request, app.Id, isolation, disabledTestsJson), request.CancellationToken);

    public async Task EndAsync(TargetConnection target, CommandRequest request) =>
        _ = await _nav.InvokeAsync(Options(target, request, null, 0, ""), NavTestService.EndTestRunAction, "{}", request.CancellationToken);

    public NavTestService.RunOptions Options(TargetConnection target, CommandRequest request, string? appId, int isolation, string disabled) => new()
    {
        ODataBaseUrl = BuildODataUrl(target),
        Company = request.Get("company"),
        ExtensionId = appId,
        TestCodeunitFilter = request.Get("codeunit"),
        TestType = TestService.TestType(request),
        RequiredTestIsolation = isolation,
        TestRunnerCodeunitId = isolation == 1 ? 130451 : 130450,
        DisabledTestsJson = disabled,
        Authentication = target.Authentication,
        UserName = target.Username,
        Password = target.Password,
        AccessToken = _accessToken,
    };

    public static string BuildODataUrl(TargetConnection target) => target.IsCloud
        ? $"https://api.businesscentral.dynamics.com/v2.0/{Uri.EscapeDataString(target.Tenant!)}/{Uri.EscapeDataString(target.Environment!)}/ODataV4"
        : new UriBuilder(target.Server) { Port = target.OdataPort, Path = $"{target.ServerInstance}/ODataV4" }.Uri.AbsoluteUri.TrimEnd('/');

    public static string FindCompiler(string altool, ITestFileSystem files)
    {
        var folder = Path.GetDirectoryName(altool)!;
        foreach (var name in new[] { "alc.dll", "alc.exe" })
        {
            var path = Path.Combine(folder, name);
            if (files.FileExists(path)) return path;
        }
        throw new BcDevEnvException("The AL tool package has no AL compiler (alc). Set BCDEVENV_ALTOOL to a complete Microsoft AL tool package.");
    }

    private async Task CopySourcesAsync(string source, string target, CancellationToken cancellationToken)
    {
        if (!files.DirectoryExists(source)) throw new BcDevEnvException($"Test runner source folder is missing: '{source}'.");
        foreach (var path in files.EnumerateFiles(source, "*", true).Where(p => p.EndsWith(".al", StringComparison.OrdinalIgnoreCase) ||
                     Path.GetFileName(p).Equals("app.json", StringComparison.OrdinalIgnoreCase)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var output = Path.Combine(target, Path.GetRelativePath(source, path));
            files.CreateDirectory(Path.GetDirectoryName(output)!);
            await files.WriteAsync(output, await files.ReadAsync(path, cancellationToken), cancellationToken);
        }
    }

    private static readonly (string Part, string AppName)[] OptionalParts =
    [
        ("PermissionsMock", "Permissions Mock"),
        ("ApplicationTestLibrary", "Application Test Library"),
        ("SystemApplicationTestLibrary", "System Application Test Library"),
        ("TestLibraries", "Tests-TestLibraries"),
        ("ContosoTestData", "Contoso Coffee Demo Dataset"),
    ];
}
