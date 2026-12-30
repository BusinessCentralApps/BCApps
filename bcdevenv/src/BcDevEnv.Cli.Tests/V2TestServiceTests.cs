using System.Text.Json;
using System.Xml.Linq;
using BcDevEnv.Cli.Nav;
using BcDevEnv.Cli.Testing;
using BcDevEnv.Cli.V2;
using Xunit;

namespace BcDevEnv.Cli.Tests;

public sealed class V2TestServiceTests
{
    private const string AppId = "11111111-1111-1111-1111-111111111111";

    [Fact]
    public async Task AllAppsCompleteIsolatedPassBeforeDisabledIsolationAndReuseDisabledCatalogs()
    {
        const string secondId = "22222222-2222-2222-2222-222222222222";
        var fixture = new Fixture();
        fixture.Apps.Installed =
        [
            new(AppId, "App A", "Example", "1.0.0.0"),
            new(secondId, "App B", "Example", "1.0.0.0"),
        ];
        fixture.Files.Content["disabled.json"] = "[]";
        var request = Request("Passed");
        request.Values["app"] = [AppId, secondId];
        request.Values["disabled-tests"] = ["disabled.json"];

        var result = await fixture.Service.RunAsync("run", request);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(new[] { (AppId, 0), (secondId, 0), (AppId, 1), (secondId, 1) },
            fixture.Preparation.PrepareCalls);
        Assert.Equal(4, fixture.Preparation.EndCalls);
        Assert.Equal(2, fixture.Files.ReadPaths.Count(p => p == "disabled.json"));
    }

    [Fact]
    public async Task DisabledIsExcludedAndListedFailureIsRetriedThenToleratedInJUnit()
    {
        var fixture = new Fixture();
        fixture.Files.Content["disabled.json"] = """[{"codeunitId":50151,"codeunitName":"Example Tests","method":"Disabled"}]""";
        fixture.Files.Content["unstable.json"] = $$"""{"tests":[{"extensionId":"{{AppId}}","codeunitId":50151,"codeunitName":"Example Tests","testMethod":"Unstable"}]}""";
        var request = Request("Passed", "Disabled", "Unstable");
        request.Values["disabled-tests"] = ["disabled.json"];
        request.Values["unstable-tests"] = ["unstable.json"];

        var result = await fixture.Service.RunAsync("run", request);

        Assert.Equal(0, result.ExitCode);
        var value = Assert.IsType<TestCommandResult>(result.Value);
        Assert.Equal((3, 1, 0, 1, 2, 1), (value.Total, value.Passed, value.Failed, value.Tolerated, value.Skipped, value.Disabled));
        Assert.Equal(new[] { "Passed", "Unstable", "Unstable" }, fixture.Tool.ExecutedMethods);
        Assert.Equal(new[] { 0, 1 }, fixture.Preparation.Isolations);
        var xml = XDocument.Parse(fixture.Files.Content[value.Results]);
        Assert.Equal("50151 Example Tests", (string?)xml.Descendants("testsuite").Single().Attribute("name"));
        Assert.Contains(xml.Descendants("property"), p => (string?)p.Attribute("name") == "extensionId" && (string?)p.Attribute("value") == AppId);
        var tolerated = xml.Descendants("testcase").Single(c => (string?)c.Attribute("name") == "Unstable (tolerated)");
        Assert.StartsWith("Failed (tolerated: unstable test)", (string?)tolerated.Element("skipped")?.Attribute("message"));
        Assert.Equal("Disabled by DisabledTests", (string?)xml.Descendants("testcase").Single(c =>
            (string?)c.Attribute("name") == "Disabled").Element("skipped")?.Attribute("message"));
    }

    [Fact]
    public async Task SuccessfulRetryReplacesOnlyListedFailureAndPreservesOrdinaryFailure()
    {
        var fixture = new Fixture { Tool = { UnstablePassesOnRetry = true } };
        fixture.Files.Content["unstable.json"] = $$"""[{"extensionId":"{{AppId}}","codeunitId":50151,"testMethod":"Unstable"}]""";
        var request = Request("Passed", "Unstable", "Failure");
        request.Values["unstable-tests"] = ["unstable.json"];
        var result = await fixture.Service.RunAsync("run", request);
        var value = Assert.IsType<TestCommandResult>(result.Value);
        Assert.Equal(3, result.ExitCode);
        Assert.Equal((2, 1, 0), (value.Passed, value.Failed, value.Tolerated));
        Assert.Equal("Failure", Assert.Single(value.Failures).Method);
        Assert.Equal(new[] { "Passed", "Unstable", "Failure", "Unstable" }, fixture.Tool.ExecutedMethods);
    }

    [Fact]
    public async Task AllowFailuresNeverMasksInfrastructureAndInfrastructureIsNotTolerated()
    {
        var fixture = new Fixture { Tool = { InfrastructureFailure = true } };
        fixture.Files.Content["unstable.json"] = $$"""[{"extensionId":"{{AppId}}","codeunitId":50151,"testMethod":"Unstable"}]""";
        var request = Request("Unstable");
        request.Values["unstable-tests"] = ["unstable.json"];
        request.Flags.Add("allow-failures");
        var result = await fixture.Service.RunAsync("run", request);
        var value = Assert.IsType<TestCommandResult>(result.Value);
        Assert.Equal(1, result.ExitCode);
        Assert.Equal(0, value.Tolerated);
        Assert.NotEmpty(value.InfrastructureErrors);
        Assert.True(fixture.Files.Content.ContainsKey(value.Results));
    }

    [Fact]
    public async Task UnlistedFailuresCanBeAllowedButRemainFailuresInReport()
    {
        var fixture = new Fixture();
        var request = Request("Failure");
        request.Flags.Add("allow-failures");
        var result = await fixture.Service.RunAsync("run", request);
        Assert.Equal(0, result.ExitCode);
        var value = Assert.IsType<TestCommandResult>(result.Value);
        Assert.Equal(1, value.Failed);
        Assert.Single(XDocument.Parse(fixture.Files.Content[value.Results]).Descendants("failure"));
    }

    [Fact]
    public async Task ZeroRetriesToleratesOnlyTheExactExtensionAndMethod()
    {
        var fixture = new Fixture();
        fixture.Files.Content["unstable.json"] = $$"""[{"extensionId":"{{AppId}}","codeunitId":50151,"testMethod":"Unstable"},{"extensionId":"22222222-2222-2222-2222-222222222222","codeunitId":50151,"testMethod":"Failure"}]""";
        var request = Request("Unstable", "Failure");
        request.Values["unstable-tests"] = ["unstable.json"];
        request.Values["unstable-retries"] = ["0"];
        var result = await fixture.Service.RunAsync("run", request);
        var value = Assert.IsType<TestCommandResult>(result.Value);
        Assert.Equal((3, 1, 1), (result.ExitCode, value.Tolerated, value.Failed));
        Assert.Equal(new[] { "Unstable", "Failure" }, fixture.Tool.ExecutedMethods);
    }

    [Fact]
    public async Task TransientUnauthorizedBatchIsRetriedWithoutChangingItsSelection()
    {
        var fixture = new Fixture { Tool = { UnauthorizedOnce = true } };
        var result = await fixture.Service.RunAsync("run", Request("Passed"));
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(2, fixture.Tool.Invocations);
        Assert.Equal(new[] { "Passed" }, fixture.Tool.ExecutedMethods);
    }

    [Fact]
    public async Task FullyDisabledSelectionNeverStartsALTool()
    {
        var fixture = new Fixture();
        fixture.Files.Content["disabled.json"] = """[{"codeunitId":50151,"codeunitName":"Example Tests","method":"Disabled"}]""";
        var request = Request("Disabled");
        request.Values["disabled-tests"] = ["disabled.json"];
        var result = await fixture.Service.RunAsync("run", request);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(0, fixture.Tool.Invocations);
        var value = Assert.IsType<TestCommandResult>(result.Value);
        Assert.Equal((1, 1, 1), (value.Total, value.Skipped, value.Disabled));
    }

    [Fact]
    public async Task DisabledTestThatNeverthelessExecutesIsInfrastructureFailure()
    {
        var fixture = new Fixture { Tool = { ExecutesDisabledUnexpectedly = true } };
        fixture.Files.Content["disabled.json"] = """[{"codeunitId":50151,"codeunitName":"Example Tests","method":"Disabled"}]""";
        var request = Request("Passed", "Disabled");
        request.Values["disabled-tests"] = ["disabled.json"];
        var result = await fixture.Service.RunAsync("run", request);
        Assert.Equal(1, result.ExitCode);
        Assert.Contains(Assert.IsType<TestCommandResult>(result.Value).InfrastructureErrors,
            e => e.Contains("disabled test executed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task MissingAppDisabledFolderDoesNotLoadOtherAppsButAcceptsRootJson()
    {
        var fixture = new Fixture();
        fixture.Files.Directories.Add("DisabledTests");
        fixture.Files.Content[Path.Combine("DisabledTests", "Other_App", "tests.json")] =
            """[{"codeunitId":50151,"codeunitName":"Example Tests","method":"Passed"}]""";
        fixture.Files.Content[Path.Combine("DisabledTests", "tests.json")] =
            """[{"codeunitId":50151,"codeunitName":"Example Tests","method":"Disabled"}]""";
        var request = Request("Passed", "Disabled");
        request.Values["disabled-tests"] = ["DisabledTests"];
        var result = await fixture.Service.RunAsync("run", request);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(new[] { "Passed" }, fixture.Tool.ExecutedMethods);
        var value = Assert.IsType<TestCommandResult>(result.Value);
        Assert.Equal((1, 1), (value.Passed, value.Disabled));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ContainerInLegacyPermissionModeBlocksPreparationAndExecutionEvenWhenFailuresAreAllowed(bool allowFailures)
    {
        var processes = new BootstrapProcess { Reply = """{"restored":false,"modern":false}""" };
        var fixture = new Fixture(processes);
        var request = Request("Passed");
        request.Values["container"] = ["example"];
        if (allowFailures) request.Flags.Add("allow-failures");

        var result = await fixture.Service.RunAsync("run", request);

        Assert.Equal(1, result.ExitCode);
        Assert.NotEmpty(Assert.IsType<TestCommandResult>(result.Value).InfrastructureErrors);
        Assert.Equal(0, fixture.Preparation.EnsureCalls);
        Assert.Empty(fixture.Preparation.Isolations);
        Assert.Equal(0, fixture.Tool.Invocations);
        Assert.Equal(1, processes.BootstrapCalls);
        Assert.Equal(0, processes.ReadyChecks);
    }

    [Fact]
    public async Task RestoredContainerWaitsForReadinessBeforePreparationAndExecution()
    {
        var processes = new BootstrapProcess { Reply = """{"restored":true,"modern":true}""" };
        var fixture = new Fixture(processes);
        fixture.Preparation.OnEnsure = () => Assert.Equal((1, 1), (processes.BootstrapCalls, processes.ReadyChecks));
        fixture.Tool.OnRun = () => Assert.Equal((1, 1, 1), (processes.BootstrapCalls, processes.ReadyChecks, fixture.Preparation.EnsureCalls));
        var request = Request("Passed");
        request.Values["container"] = ["example"];

        var result = await fixture.Service.RunAsync("run", request);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(1, fixture.Preparation.EnsureCalls);
        Assert.Equal(new[] { "Passed" }, fixture.Tool.ExecutedMethods);
    }

    [Fact]
    public async Task AlreadyModernContainerDoesNotRestartOrWaitAgain()
    {
        var processes = new BootstrapProcess();
        var fixture = new Fixture(processes);
        var request = Request("Passed");
        request.Values["container"] = ["example"];
        var result = await fixture.Service.RunAsync("run", request);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal((1, 0), (processes.BootstrapCalls, processes.ReadyChecks));
        Assert.Equal(1, fixture.Tool.Invocations);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GenericAndCloudTargetsDoNotInvokeContainerPermissionBootstrap(bool cloud)
    {
        var processes = new BootstrapProcess();
        var fixture = new Fixture(processes);
        var request = Request("Passed");
        if (cloud)
        {
            request.Values["environment"] = ["Sandbox"];
            fixture.Targets.Target = new TargetConnection { Environment = "Sandbox", Tenant = "example.com" };
        }
        else request.Values["server"] = ["http://example"];
        var result = await fixture.Service.RunAsync("run", request);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal((0, 0), (processes.BootstrapCalls, processes.ReadyChecks));
        Assert.Equal(1, fixture.Preparation.EnsureCalls);
        Assert.Equal(1, fixture.Tool.Invocations);
    }

    [Fact]
    public void CloudCompositionAndExplicitIsolationPreserveTargetSelection()
    {
        var target = new TargetConnection { Environment = "sandbox", Tenant = "example.com", ClientId = "client" };
        var preparation = new TestPreparation(new FakeTool(new MemoryFiles()), new FakeApps(), new MemoryFiles(), new NoProcess());
        var request = Request("Passed");
        request.Values["test-type"] = ["AITest"];
        request.Values["required-isolation"] = ["Disabled"];
        request.Values["company"] = ["My Company"];
        request.Values["codeunit"] = ["50100..50199"];
        var options = preparation.Options(target, request, AppId, 1, "[]");
        Assert.Equal("https://api.businesscentral.dynamics.com/v2.0/example.com/sandbox/ODataV4", options.ODataBaseUrl);
        Assert.Equal((4, 1, 130451), (options.TestType, options.RequiredTestIsolation, options.TestRunnerCodeunitId));
        Assert.Equal("My Company", options.Company);
        Assert.Equal(AppId, options.ExtensionId);
        Assert.Equal("50100..50199", options.TestCodeunitFilter);
        Assert.Equal(new[] { 1 }, TestService.IsolationPasses(request));
    }

    private static CommandRequest Request(params string[] methods)
    {
        var request = new CommandRequest();
        request.Values["app"] = [AppId];
        request.Values["method"] = methods;
        request.Values["results"] = ["V2TestResults.xml"];
        return request;
    }

    private sealed class Fixture
    {
        public MemoryFiles Files { get; } = new();
        public FakeTool Tool { get; }
        public FakePreparation Preparation { get; } = new();
        public FakeTargets Targets { get; } = new();
        public FakeApps Apps { get; } = new();
        public TestService Service { get; }
        public Fixture(IProcessRunner? processes = null)
        {
            Tool = new FakeTool(Files);
            Service = new TestService(Targets, Tool, Apps, Preparation, files: Files, processes: processes);
        }
    }

    private sealed class FakeTargets : ITargetResolver
    {
        public TargetConnection Target { get; set; } = new();
        public Task<TargetConnection> ResolveAsync(CommandRequest request) => Task.FromResult(Target);
    }

    private sealed class FakeApps : IAppPublisher
    {
        public IReadOnlyList<AppDescriptor> Installed { get; set; } =
            [new(AppId, "Example App", "Example", "1.0.0.0")];
        public Task<IReadOnlyList<AppDescriptor>> ListAsync(TargetConnection target, CommandRequest request) =>
            Task.FromResult(Installed);
        public Task PublishAsync(string appPath, TargetConnection target, CommandRequest request) => Task.CompletedTask;
    }

    private sealed class FakePreparation : ITestPreparation
    {
        public List<int> Isolations { get; } = [];
        public List<(string AppId, int Isolation)> PrepareCalls { get; } = [];
        public int EndCalls { get; private set; }
        public int EnsureCalls { get; private set; }
        public Action? OnEnsure { get; set; }
        public Task<bool> EnsureAsync(TargetConnection target, CommandRequest request)
        {
            EnsureCalls++;
            OnEnsure?.Invoke();
            return Task.FromResult(false);
        }
        public Task EndAsync(TargetConnection target, CommandRequest request)
        {
            EndCalls++;
            return Task.CompletedTask;
        }
        public Task<NavTestService.PreparedSuite> PrepareAsync(AppDescriptor app, TargetConnection target,
            CommandRequest request, int isolation, string disabledTestsJson)
        {
            Isolations.Add(isolation);
            PrepareCalls.Add((app.Id, isolation));
            if (isolation == 1) return Task.FromResult(new NavTestService.PreparedSuite(new(), [], []));
            var codeunit = new NavTestService.PlannedCodeunit { CodeunitId = 50151, Name = "Example Tests", Run = true, Functions = 4 };
            var template = new TestRunResult();
            var unit = new TestCodeunitResult { Name = "Example Tests", CodeunitName = "Example Tests", CodeunitId = 50151 };
            using var catalog = JsonDocument.Parse(disabledTestsJson);
            var disabledMethods = catalog.RootElement.EnumerateArray()
                .Where(e => e.GetProperty("codeunitName").GetString() == "Example Tests")
                .SelectMany(e => e.GetProperty("methods").EnumerateArray()).Select(e => e.GetString()).ToArray();
            foreach (var name in new[] { "Passed", "Disabled", "Unstable", "Failure" })
            {
                var disabled = disabledMethods.Contains("*") || disabledMethods.Contains(name, StringComparer.OrdinalIgnoreCase);
                unit.Methods.Add(new TestMethodResult
                {
                    Name = name, Outcome = disabled ? TestOutcome.Skipped : TestOutcome.Failed,
                    Message = disabled ? TestSkipReasons.DisabledByDisabledTests : TestSkipReasons.NotExecutedPrefix,
                });
            }
            template.Codeunits.Add(unit);
            return Task.FromResult(new NavTestService.PreparedSuite(new(), [new(codeunit, template, true)], []));
        }
    }

    private sealed class FakeTool(MemoryFiles files) : IAlToolService
    {
        public List<string> ExecutedMethods { get; } = [];
        public bool UnstablePassesOnRetry { get; set; }
        public bool InfrastructureFailure { get; set; }
        public bool UnauthorizedOnce { get; set; }
        public bool ExecutesDisabledUnexpectedly { get; set; }
        public int Invocations { get; private set; }
        public Action? OnRun { get; set; }
        public Task<string> AcquireAsync(CommandRequest request) => Task.FromResult("altool.dll");
        public Task<ProcessResult> RunAsync(string command, IReadOnlyList<string> arguments, TargetConnection target, CommandRequest request)
        {
            Invocations++;
            OnRun?.Invoke();
            Assert.Equal("runtests", command);
            Assert.DoesNotContain("--fork", arguments);
            if (InfrastructureFailure) return Task.FromResult(new ProcessResult(1, "", "connection refused"));
            if (UnauthorizedOnce && Invocations == 1) return Task.FromResult(new ProcessResult(1, """{"message":"401 Unauthorized","data":{"results":[]}}""", ""));
            using var groups = JsonDocument.Parse(files.Content[arguments[1]]);
            var results = new List<object>();
            var failed = false;
            foreach (var group in groups.RootElement.EnumerateArray())
            {
                var id = group.GetProperty("codeunitId").GetInt32();
                foreach (var method in group.GetProperty("testMethods").EnumerateArray())
                {
                    var name = method.GetString()!;
                    var fail = false;
                    if (!AlToolTestRunner.IsStateResetCodeunit(id))
                    {
                        ExecutedMethods.Add(name);
                        fail = name == "Failure" || name == "Unstable" && (!UnstablePassesOnRetry || ExecutedMethods.Count(m => m == name) == 1);
                    }
                    if (ExecutesDisabledUnexpectedly)
                        results.Add(new { codeunitId = 50151, methodName = "Disabled", status = "passed", output = "", durationMs = 10 });
                    failed |= fail;
                    results.Add(new { codeunitId = id, methodName = name, status = fail ? "failed" : "passed", output = fail ? "Assertion failed" : "", durationMs = 10 });
                }
            }
            return Task.FromResult(new ProcessResult(failed ? 1 : 0, JsonSerializer.Serialize(new
            {
                errorDetails = new { code = failed ? "TestRunFailed" : "" }, data = new { results },
            }), ""));
        }
    }

    private sealed class MemoryFiles : ITestFileSystem
    {
        public Dictionary<string, string> Content { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> Directories { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<string> ReadPaths { get; } = [];
        public bool FileExists(string path) => Content.ContainsKey(path);
        public bool DirectoryExists(string path) => Directories.Contains(path);
        public IEnumerable<string> EnumerateFiles(string path, string pattern, bool recursive) => Content.Keys.Where(p =>
            p.StartsWith(path + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) &&
            (recursive || Path.GetDirectoryName(p) == path)).ToArray();
        public Task<string> ReadAsync(string path, CancellationToken cancellationToken)
        {
            ReadPaths.Add(path);
            return Task.FromResult(Content[path]);
        }
        public Task WriteAsync(string path, string contents, CancellationToken cancellationToken)
        {
            Content[path] = contents;
            return Task.CompletedTask;
        }
        public void CreateDirectory(string path) { }
        public void DeleteDirectory(string path) { }
    }

    private sealed class NoProcess : IProcessRunner
    {
        public Task<ProcessResult> RunAsync(string executable, IReadOnlyList<string> arguments, CancellationToken cancellationToken,
            IReadOnlyDictionary<string, string?>? environment = null, string? workingDirectory = null, string? standardInput = null) =>
            throw new NotSupportedException();
    }

    private sealed class BootstrapProcess : IProcessRunner
    {
        public string Reply { get; set; } = """{"restored":false,"modern":true}""";
        public int BootstrapCalls { get; private set; }
        public int ReadyChecks { get; private set; }
        public Task<ProcessResult> RunAsync(string executable, IReadOnlyList<string> arguments, CancellationToken cancellationToken,
            IReadOnlyDictionary<string, string?>? environment = null, string? workingDirectory = null, string? standardInput = null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Assert.Equal("docker", executable);
            if (arguments.Contains("--complete-permission-bootstrap"))
            {
                BootstrapCalls++;
                Assert.Contains("example", arguments);
                Assert.Contains("--require-modern-permissions", arguments);
                Assert.Contains("--instance", arguments);
                Assert.Contains("BC", arguments);
                return Task.FromResult(new ProcessResult(0, Reply, ""));
            }
            if (arguments[0] == "inspect") return Task.FromResult(new ProcessResult(0, "true", ""));
            Assert.Contains(@"C:\bcdevenv\Test-Ready.ps1", arguments);
            ReadyChecks++;
            return Task.FromResult(new ProcessResult(0, "", ""));
        }
    }
}
