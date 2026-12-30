using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using BcDevEnv.Cli.Infra;
using BcDevEnv.Cli.Testing;
using BcDevEnv.Cli.V2;
using Xunit;

namespace BcDevEnv.Cli.Tests;

public sealed class V2TestPreparationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CloudPreparationCompilesOptionalPartsCreatesCompanyAndIsIdempotent(bool missingBaseApplication)
    {
        var warnings = new List<string>();
        const string skipped = "Company initialization skipped: codeunit 2 is not installed (Base Application is absent).";
        var http = new Actions { InitializationResult = missingBaseApplication ? "initialized; " + skipped : "initialized" };
        var (preparation, files, processes, apps, tool) = CreateFixture(http, warnings.Add);
        var request = new CommandRequest();
        request.Values["company"] = ["New Company"];
        var target = new TargetConnection { Environment = "Sandbox", Tenant = "example.com" };

        Assert.True(await preparation.EnsureAsync(target, request));
        Assert.True(await preparation.EnsureAsync(target, request));

        Assert.Equal(1, processes.Compilations);
        Assert.Equal(1, apps.Publications);
        Assert.Single(tool.Commands);
        Assert.Equal("downloadsymbols", tool.Commands[0]);
        var manifest = Assert.IsType<JsonObject>(processes.Manifest);
        Assert.Equal("Cloud", manifest["target"]!.GetValue<string>());
        Assert.Equal("30.0.0.0", manifest["platform"]!.GetValue<string>());
        Assert.Contains(manifest["dependencies"]!.AsArray(), d =>
            d!["name"]!.GetValue<string>() == "System Application" &&
            d["version"]!.GetValue<string>() == "30.0.60031.0");
        Assert.Contains(manifest["dependencies"]!.AsArray(), d => d!["name"]!.GetValue<string>() == "Permissions Mock");
        Assert.Equal(new[] { "CreateCompany", "InitializeTestData", "CreateCompany", "InitializeTestData" }, http.Calls);
        Assert.All(http.Tokens, token => Assert.Equal("Bearer test-token", token));
        Assert.DoesNotContain(files.Directories, d => Path.GetFileName(d).StartsWith("runner-", StringComparison.Ordinal));
        Assert.Equal(missingBaseApplication ? new[] { skipped, skipped } : Array.Empty<string>(), warnings);
    }

    [Theory]
    [InlineData("All", "Existing codeunit 2 raised a runtime initialization error.")]
    [InlineData("IntegrationTest", "Mandatory company initialization codeunit 2 is not installed.")]
    [InlineData("Uncategorized", "Mandatory application codeunit 5691 is not installed.")]
    public async Task CompanyAndMandatoryDemoInitializationErrorsPropagateWithoutWarnings(string testType, string error)
    {
        var warnings = new List<string>();
        var http = new Actions { InitializationError = error };
        var (preparation, _, _, _, _) = CreateFixture(http, warnings.Add);
        var request = new CommandRequest();
        request.Values["company"] = ["New Company"];
        request.Values["test-type"] = [testType];

        var failure = await Assert.ThrowsAsync<BcDevEnvException>(() => preparation.EnsureAsync(
            new TargetConnection { Environment = "Sandbox", Tenant = "example.com" }, request));

        Assert.Contains(error, failure.Message);
        Assert.Equal(new[] { "CreateCompany", "InitializeTestData" }, http.Calls);
        Assert.Empty(warnings);
    }

    private static (TestPreparation Preparation, Files Files, Compiler Compiler, Apps Apps, Tool Tool) CreateFixture(
        Actions http, Action<string> warning)
    {
        var files = new Files();
        var source = Path.Combine(AppContext.BaseDirectory, "testrunner");
        var optional = Path.Combine(AppContext.BaseDirectory, "testrunner-optional", "PermissionsMock");
        files.CreateDirectory(source);
        files.CreateDirectory(optional);
        files.Content[Path.Combine(source, "app.json")] = """
            {"id":"b7f1d6c2-6a1e-4d3a-9d7c-9a2b5e4f0c11","name":"BcDevEnv Test Runner","version":"30.0.0.0","target":"OnPrem",
            "platform":"30.0.0.0","dependencies":[
            {"id":"63ca2fa4-4f03-4f2b-a480-172fef340d3f","name":"System Application","publisher":"Microsoft","version":"30.0.0.0"},
            {"id":"23de40a6-dfe8-4f80-80db-d70f83ce8caf","name":"Test Runner","publisher":"Microsoft","version":"30.0.0.0"}]}
            """;
        files.Content[Path.Combine(source, "src", "Core.al")] = "codeunit 50100 Core {}";
        files.Content[Path.Combine(optional, "Mock.al")] = "codeunit 50111 Mock {}";
        files.Content[Path.Combine(Environment.CurrentDirectory, "alc.dll")] = "";
        var processes = new Compiler(files);
        var apps = new Apps(processes);
        var tool = new Tool();
        var preparation = new TestPreparation(tool, apps, files, processes, http, (_, _) => Task.FromResult("test-token"),
            warning: warning);
        return (preparation, files, processes, apps, tool);
    }

    private sealed class Tool : IAlToolService
    {
        public List<string> Commands { get; } = [];
        public Task<string> AcquireAsync(CommandRequest request) => Task.FromResult(Path.Combine(Environment.CurrentDirectory, "altool.dll"));
        public Task<ProcessResult> RunAsync(string command, IReadOnlyList<string> arguments, TargetConnection target, CommandRequest request)
        {
            Commands.Add(command);
            Assert.True(target.IsCloud);
            Assert.Contains("--project", arguments);
            Assert.Contains("--packagecachepath", arguments);
            return Task.FromResult(new ProcessResult(0, "{}", ""));
        }
    }

    private sealed class Compiler(Files files) : IProcessRunner
    {
        public int Compilations { get; private set; }
        public JsonObject? Manifest { get; private set; }
        public Task<ProcessResult> RunAsync(string executable, IReadOnlyList<string> arguments, CancellationToken cancellationToken,
            IReadOnlyDictionary<string, string?>? environment = null, string? workingDirectory = null, string? standardInput = null)
        {
            Compilations++;
            Assert.EndsWith("dotnet.exe", executable, StringComparison.OrdinalIgnoreCase);
            Assert.EndsWith("alc.dll", arguments[0], StringComparison.OrdinalIgnoreCase);
            var project = arguments.Single(a => a.StartsWith("/project:", StringComparison.Ordinal))["/project:".Length..];
            Manifest = JsonNode.Parse(files.Content[Path.Combine(project, "app.json")])!.AsObject();
            Assert.True(files.Content.ContainsKey(Path.Combine(project, "optional", "PermissionsMock", "Mock.al")));
            files.Content[arguments.Single(a => a.StartsWith("/out:", StringComparison.Ordinal))["/out:".Length..]] = "compiled package";
            return Task.FromResult(new ProcessResult(0, "", ""));
        }
    }

    private sealed class Apps(Compiler compiler) : IAppPublisher
    {
        public int Publications { get; private set; }
        private readonly List<AppDescriptor> _installed =
        [
            new("63ca2fa4-4f03-4f2b-a480-172fef340d3f", "System Application", "Microsoft", "30.0.60031.0"),
            new("23de40a6-dfe8-4f80-80db-d70f83ce8caf", "Test Runner", "Microsoft", "30.0.123.0"),
            new("22222222-2222-2222-2222-222222222222", "Permissions Mock", "Microsoft", "30.0.123.0"),
        ];
        public Task<IReadOnlyList<AppDescriptor>> ListAsync(TargetConnection target, CommandRequest request)
        {
            Assert.Null(request.Get("company"));
            return Task.FromResult<IReadOnlyList<AppDescriptor>>(_installed);
        }
        public Task PublishAsync(string appPath, TargetConnection target, CommandRequest request)
        {
            Publications++;
            Assert.EndsWith("BcDevEnvTestRunner.app", appPath, StringComparison.Ordinal);
            _installed.Add(new AppDescriptor(TestPreparation.RunnerId, "BcDevEnv Test Runner", "BcDevEnv",
                compiler.Manifest!["version"]!.GetValue<string>()));
            return Task.CompletedTask;
        }
    }

    private sealed class Actions : HttpMessageHandler
    {
        public List<string> Calls { get; } = [];
        public List<string?> Tokens { get; } = [];
        public string InitializationResult { get; init; } = "initialized";
        public string? InitializationError { get; init; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Tokens.Add(request.Headers.Authorization?.ToString());
            var action = request.RequestUri!.AbsolutePath.Split('_').Last();
            Calls.Add(action);
            var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!.AsObject();
            if (action == "CreateCompany")
            {
                Assert.Equal("New Company", body["companyName"]!.GetValue<string>());
                Assert.DoesNotContain("company=", request.RequestUri.Query);
            }
            else
            {
                Assert.Equal("true", body["created"]!.GetValue<string>());
                Assert.Contains("company=New%20Company", request.RequestUri.Query);
                if (InitializationError is { } error)
                    return new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent(error) };
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(System.Text.Json.JsonSerializer.Serialize(new
                {
                    value = action == "CreateCompany" ? "true" : InitializationResult,
                }), Encoding.UTF8, "application/json"),
            };
        }
    }

    private sealed class Files : ITestFileSystem
    {
        public Dictionary<string, string> Content { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> Directories { get; } = new(StringComparer.OrdinalIgnoreCase);
        public bool FileExists(string path) => Content.ContainsKey(path);
        public bool DirectoryExists(string path) => Directories.Contains(path);
        public IEnumerable<string> EnumerateFiles(string path, string pattern, bool recursive) =>
            Content.Keys.Where(p => p.StartsWith(path + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) &&
                (pattern == "*" || Path.GetExtension(p) == ".al")).ToArray();
        public Task<string> ReadAsync(string path, CancellationToken cancellationToken) => Task.FromResult(Content[path]);
        public Task WriteAsync(string path, string contents, CancellationToken cancellationToken)
        {
            Content[path] = contents;
            return Task.CompletedTask;
        }
        public void CreateDirectory(string path) => Directories.Add(path);
        public void DeleteDirectory(string path)
        {
            Directories.RemoveWhere(p => p == path || p.StartsWith(path + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
            foreach (var file in Content.Keys.Where(p => p.StartsWith(path + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)).ToArray())
                Content.Remove(file);
        }
    }
}
