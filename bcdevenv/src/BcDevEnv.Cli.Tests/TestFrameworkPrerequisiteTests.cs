using System.Text.Json;
using BcDevEnv.Cli.Infra;
using BcDevEnv.Cli.Testing;
using BcDevEnv.Cli.V2;
using Xunit;

namespace BcDevEnv.Cli.Tests;

public sealed class TestFrameworkPrerequisiteTests
{
    private static readonly AppDescriptor SystemApp = new(TestFrameworkPrerequisite.SystemApplicationId,
        "System Application", "Microsoft", "30.0.123.0");

    [Fact]
    public async Task MissingFrameworkPublishesOnlyExactArtifactDependencyClosureInOrder()
    {
        var fixture = new Fixture();
        var result = await fixture.Prerequisite.EnsureAsync(new TargetConnection { Environment = "Sandbox" }, new(), [SystemApp]);
        Assert.Equal(new[] { "Library", "Test Runner" }, fixture.Publisher.Published.Select(a => a.Name));
        Assert.Equal(3, result.Count);
        Assert.Equal("30.0.123.0", fixture.Artifacts.Request!.Get("version"));
        Assert.Equal("sandbox", fixture.Artifacts.Request.Get("type"));
        Assert.Equal("all", fixture.Artifacts.Request.Get("apps"));
        Assert.DoesNotContain(result, a => a.Name == "Unrelated App");
    }

    [Fact]
    public async Task ExistingFrameworkDoesNotDownloadOrPublishAnything()
    {
        var fixture = new Fixture();
        var installed = new[] { SystemApp, fixture.Framework };
        Assert.Same(installed, await fixture.Prerequisite.EnsureAsync(new TargetConnection(), new(), installed));
        Assert.Null(fixture.Artifacts.Request);
        Assert.Empty(fixture.Publisher.Published);
    }

    [Fact]
    public async Task MismatchedPlatformFailsBeforePublishingAndNeverSubstitutesVersions()
    {
        var fixture = new Fixture { Files = { Platform = "30.0.999.0" } };
        var error = await Assert.ThrowsAsync<BcDevEnvException>(() =>
            fixture.Prerequisite.EnsureAsync(new TargetConnection(), new(), [SystemApp]));
        Assert.Contains("does not match target platform 30.0.456.0", error.Message);
        Assert.Contains("BCDEVENV_TEST_ARTIFACT_URL", error.Message);
        Assert.Empty(fixture.Publisher.Published);
    }

    [Fact]
    public async Task UnavailableExactArtifactIsActionableAndDoesNotTryAnotherVersion()
    {
        var fixture = new Fixture { Artifacts = { Unavailable = true } };
        var error = await Assert.ThrowsAsync<BcDevEnvException>(() =>
            fixture.Prerequisite.EnsureAsync(new TargetConnection(), new(), [SystemApp]));
        Assert.Contains("exactly matches this target", error.Message);
        Assert.Equal(1, fixture.Artifacts.Attempts);
        Assert.Empty(fixture.Publisher.Published);
    }

    [Fact]
    public async Task MissingSystemBaseIsActionableWithoutDownloadingFramework()
    {
        var fixture = new Fixture();
        var error = await Assert.ThrowsAsync<BcDevEnvException>(() =>
            fixture.Prerequisite.EnsureAsync(new TargetConnection(), new(), []));
        Assert.Contains("System Application is not installed", error.Message);
        Assert.Null(fixture.Artifacts.Request);
    }

    [Fact]
    public async Task CloudAcquisitionReadsAuthenticatedExactPlatformFromDevelopmentEndpoint()
    {
        var fixture = new Fixture();
        var http = new ServerInfo();
        var prerequisite = new TestFrameworkPrerequisite(new NoTool(), fixture.Publisher, fixture.Files,
            fixture.Artifacts, http, metadata: (path, _) => Task.FromResult(fixture.Publisher.Available.Single(a => a.Path == path)),
            tokenProvider: (_, _) => Task.FromResult("test-token"));
        await prerequisite.EnsureAsync(new TargetConnection { Environment = "Sandbox", Tenant = "example.com" }, new(), [SystemApp]);
        Assert.Equal("https://api.businesscentral.dynamics.com/v2.0/example.com/Sandbox/dev/serverinfo", http.Url);
        Assert.Equal("Bearer test-token", http.Authorization);
        Assert.Equal(new[] { "Library", "Test Runner" }, fixture.Publisher.Published.Select(a => a.Name));
    }

    private sealed class Fixture
    {
        public Files Files { get; } = new();
        public Artifacts Artifacts { get; } = new();
        public Publisher Publisher { get; } = new();
        public AppDescriptor Framework { get; }
        public TestFrameworkPrerequisite Prerequisite { get; }
        public Fixture()
        {
            var library = new AppDescriptor("11111111-1111-1111-1111-111111111111", "Library", "Microsoft", "30.0.123.0",
                Path.Combine("application", "Library.app"));
            Framework = new AppDescriptor(TestFrameworkPrerequisite.FrameworkId, "Test Runner", "Microsoft", "30.0.123.0",
                Path.Combine("application", "TestRunner.app"),
                [new(SystemApp.Id, SystemApp.Name, "Microsoft", SystemApp.Version), new(library.Id, library.Name, "Microsoft", library.Version)]);
            var unrelated = new AppDescriptor("22222222-2222-2222-2222-222222222222", "Unrelated App", "Microsoft", "30.0.123.0",
                Path.Combine("application", "Unrelated.app"));
            var available = new[] { Framework, unrelated, library };
            Files.AppPaths.AddRange(available.Select(a => a.Path!));
            Publisher.Available.AddRange(available);
            Prerequisite = new TestFrameworkPrerequisite(new NoTool(), Publisher, Files, Artifacts,
                metadata: (path, _) => Task.FromResult(available.Single(a => a.Path == path)),
                platformVersion: (_, _) => Task.FromResult("30.0.456.0"));
        }
    }

    private sealed class Artifacts : IArtifactService
    {
        public CommandRequest? Request { get; private set; }
        public int Attempts { get; private set; }
        public bool Unavailable { get; set; }
        public Task<ArtifactSet> AcquireAsync(CommandRequest request)
        {
            Attempts++;
            Request = request;
            if (Unavailable) throw new HttpRequestException("Exact artifact returned HTTP 404.");
            return Task.FromResult(new ArtifactSet("platform", "application", "30.0.123.0", "w1"));
        }
        public Task<string> LicenseAsync(string source, string directory, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class Publisher : IAppPublisher
    {
        public List<AppDescriptor> Available { get; } = [];
        public List<AppDescriptor> Published { get; } = [];
        public Task<IReadOnlyList<AppDescriptor>> ListAsync(TargetConnection target, CommandRequest request) => throw new NotSupportedException();
        public Task PublishAsync(string appPath, TargetConnection target, CommandRequest request)
        {
            Published.Add(Available.Single(a => a.Path == appPath));
            return Task.CompletedTask;
        }
    }

    private sealed class Files : ITestFileSystem
    {
        public string Platform { get; set; } = "30.0.456.0";
        public List<string> AppPaths { get; } = [];
        public bool FileExists(string path) => true;
        public bool DirectoryExists(string path) => true;
        public IEnumerable<string> EnumerateFiles(string path, string pattern, bool recursive) => AppPaths;
        public Task<string> ReadAsync(string path, CancellationToken cancellationToken) =>
            Task.FromResult(JsonSerializer.Serialize(new { version = Platform }));
        public Task WriteAsync(string path, string contents, CancellationToken cancellationToken) => throw new NotSupportedException();
        public void CreateDirectory(string path) => throw new NotSupportedException();
        public void DeleteDirectory(string path) => throw new NotSupportedException();
    }

    private sealed class NoTool : IAlToolService
    {
        public Task<string> AcquireAsync(CommandRequest request) => throw new NotSupportedException();
        public Task<ProcessResult> RunAsync(string command, IReadOnlyList<string> arguments, TargetConnection target, CommandRequest request) =>
            throw new NotSupportedException();
    }

    private sealed class ServerInfo : HttpMessageHandler
    {
        public string? Url { get; private set; }
        public string? Authorization { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Url = request.RequestUri!.AbsoluteUri;
            Authorization = request.Headers.Authorization?.ToString();
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("""{"platformVersion":"30.0.456.0"}"""),
            });
        }
    }
}
