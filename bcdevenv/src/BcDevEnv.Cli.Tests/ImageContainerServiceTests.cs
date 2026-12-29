using System.Net;
using System.IO.Compression;
using System.Text.Json;
using BcDevEnv.Cli.Infra;
using BcDevEnv.Cli.V2;
using Xunit;

namespace BcDevEnv.Cli.Tests;

public sealed class ImageContainerServiceTests
{
    [Fact]
    public void Selected_Microsoft_apps_include_dependencies_in_order()
    {
        var core = new AppDescriptor("core", "Core", "Microsoft", "1.0.0.0");
        var app = new AppDescriptor("app", "Application", "Microsoft", "1.0.0.0",
            Dependencies: [new("core", "Core", "Microsoft", "1.0.0.0")]);
        Assert.Equal(new[] { "core", "app" }, ImageService.SelectApps([app, core], "Application").Select(a => a.Id));
        Assert.Throws<BcDevEnvException>(() => ImageService.SelectApps([app], "Application"));
        Assert.Throws<UsageException>(() => ImageService.SelectApps([core], "Unknown"));
    }

    [Fact]
    public void Dependency_cycles_and_insufficient_versions_fail_before_build()
    {
        var a = new AppDescriptor("a", "A", "Microsoft", "1.0.0.0", Dependencies: [new("b", "B", "Microsoft", "1.0.0.0")]);
        var b = new AppDescriptor("b", "B", "Microsoft", "1.0.0.0", Dependencies: [new("a", "A", "Microsoft", "1.0.0.0")]);
        Assert.Throws<BcDevEnvException>(() => ImageService.SelectApps([a, b], "all"));
        Assert.Throws<BcDevEnvException>(() => ImageService.SelectApps([a with
        {
            Dependencies = [new("b", "B", "Microsoft", "2.0.0.0")],
        }, b with { Dependencies = [] }], "A"));
    }

    [Fact]
    public async Task Empty_image_stages_in_build_database_creation_without_host_SQL()
    {
        using var files = new Scratch();
        var platform = files.Directory("platform");
        files.Write(@"platform\ServiceTier\300\Service\Microsoft.Dynamics.Nav.Server.exe", "");
        files.Write(@"platform\WebClient\Microsoft.Dynamics.Nav.Client.Web.dll", "");
        files.Write(@"platform\t2embed.dll", "");
        var application = files.Directory("application");
        files.Write(@"application\Cronus.bclicense", "license");
        files.Write(@"container\Dockerfile", "FROM test");
        files.Write(@"src\BcDevEnv.Cli\BcDevEnv.Cli.csproj", "");
        BuildManifest? observed = null;
        var runner = new FakeRunner((exe, args, input) =>
        {
            if (exe == "dotnet") { Directory.CreateDirectory(args[^1]); File.WriteAllText(Path.Combine(args[^1], "bcdevenv.exe"), ""); }
            if (args[0] == "build") observed = BuildManifest.Load(Path.Combine(args[^1], "build-manifest.json"));
            return new(0, args[0] == "info" ? "windows" : "", "");
        });
        var service = new ImageService(runner, new FakeArtifacts(new(platform, application, "30.0.59099.0", "w1")), new EmptyCatalog(), () => files.Root);
        var request = new CommandRequest();
        request.Values["version"] = ["30.0.59099.0"];
        var result = await service.RunAsync("build", request);
        Assert.Equal(0, result.ExitCode);
        Assert.NotNull(observed);
        Assert.True(observed.CreateDatabase);
        Assert.False(observed.InitializeTestContext);
        Assert.Empty(observed.BakFile);
        Assert.Empty(observed.AppFiles);
        Assert.NotNull(observed.LicenseFile);
        Assert.All(runner.Calls, call => Assert.Contains(call.Executable, new[] { "docker", "dotnet" }));
    }

    [Fact]
    public async Task Credentials_only_cross_stdin_and_partial_container_is_cleaned_on_failure()
    {
        var variable = "BCDEVENV_TEST_PASSWORD_" + Guid.NewGuid().ToString("N");
        const string password = "Never-in-argv-123!";
        Environment.SetEnvironmentVariable(variable, password);
        try
        {
            var runner = new FakeRunner((exe, args, input) =>
            {
                if (args[0] == "create")
                {
                    var index = args.ToList().IndexOf("--cidfile");
                    File.WriteAllText(args[index + 1], "owned-container-id");
                }

                if (input is not null)
                {
                    Assert.Contains(password, input);
                    return new(1, password, password);
                }
                return new(0, args[0] == "info" ? "windows" : args[0] == "inspect" ? "true" : "", "");
            });
            var request = new CommandRequest();
            request.Values["image"] = ["bcdevenv:test"];
            request.Values["password-env"] = [variable];
            request.Values["name"] = ["test-bc"];
            var error = await Assert.ThrowsAsync<BcDevEnvException>(() =>
                new ContainerService(runner).RunAsync("create", request));
            Assert.DoesNotContain(password, error.Message);
            Assert.All(runner.Calls, call => Assert.DoesNotContain(password, string.Join(' ', call.Arguments)));
            Assert.Contains(runner.Calls, call => call.Arguments.SequenceEqual(new[] { "rm", "--force", "owned-container-id" }));
        }
        finally { Environment.SetEnvironmentVariable(variable, null); }
    }

    [Fact]
    public async Task Packaged_tool_without_source_or_native_apphost_builds_without_SDK_publish()
    {
        using var files = new Scratch();
        var platform = files.Directory("platform");
        files.Write(@"platform\ServiceTier\300\Service\Microsoft.Dynamics.Nav.Server.exe", "");
        files.Write(@"platform\WebClient\Microsoft.Dynamics.Nav.Client.Web.dll", "");
        files.Write(@"platform\t2embed.dll", "");
        var application = files.Directory("application");
        files.Write(@"package\container\Dockerfile", "FROM test");
        files.Write(@"package\bcdevenv.dll", "managed entrypoint");
        files.Write(@"package\bcdevenv.runtimeconfig.json", "{}");
        var package = files.Directory("package");
        var runner = new FakeRunner((exe, args, _) =>
        {
            Assert.Equal("docker", exe);
            if (args[0] == "build")
            {
                Assert.True(File.Exists(Path.Combine(args[^1], "cli", "bcdevenv.dll")));
                Assert.False(File.Exists(Path.Combine(args[^1], "cli", "bcdevenv.exe")));
            }
            return new(0, args[0] == "info" ? "windows" : "", "");
        });
        var service = new ImageService(runner, new FakeArtifacts(new(platform, application, "30.0.59099.0", "w1")),
            new EmptyCatalog(), () => package, () => package);
        var request = new CommandRequest();
        request.Values["version"] = ["30.0.59099.0"];
        Assert.Equal(0, (await service.RunAsync("build", request)).ExitCode);
        Assert.DoesNotContain(runner.Calls, call => call.Executable == "dotnet");
    }

    [Fact]
    public async Task Info_uses_connection_labels_and_current_container_IP()
    {
        var connection = ContainerService.ConnectionFor("bc", "image", "UserPassword", "admin", []);
        var json = JsonSerializer.Serialize(new[]
        {
            new { Config = new { Labels = new Dictionary<string, string>
            {
                [ContainerService.ConnectionLabel] = JsonSerializer.Serialize(connection, JsonDefaults.Options),
            } }, NetworkSettings = new { Networks = new { nat = new { IPAddress = "172.20.0.9" } } } },
        });
        var runner = new FakeRunner((_, _, _) => new(0, json, ""));
        var result = await new ContainerService(runner).ResolveConnectionAsync("bc");
        Assert.Equal("http://172.20.0.9", result.Server);
        Assert.Equal("http://172.20.0.9/BC/", result.WebClientUrl);
        Assert.Equal("http://172.20.0.9:7049/BC/dev", result.DevEndpointUrl);
    }

    [Fact]
    public void Published_web_port_does_not_redirect_unpublished_developer_port_to_host()
    {
        var result = ContainerService.ConnectionFor("bc", "image", "UserPassword", "admin", ["8080:80"]);
        Assert.Equal("http://localhost:8080/BC/", result.WebClientUrl);
        Assert.Equal("http://bc:7049/BC/dev", result.DevEndpointUrl);
        Assert.Throws<UsageException>(() => ContainerService.ConnectionFor("bc", "image", "Windows", "admin", ["broken"]));
    }

    [Fact]
    public async Task Insider_platform_without_exact_application_supports_empty_but_rejects_Microsoft_apps()
    {
        using var files = new Scratch();
        var handler = new ArtifactHandler();
        var service = new ArtifactService(new HttpClient(handler), files.Directory("cache"));
        var request = new CommandRequest();
        request.Values["version"] = ["30.0.59099.0"];
        var artifact = await service.AcquireAsync(request);
        Assert.Equal("30.0.59099.0", artifact.Version);
        Assert.True(File.Exists(Path.Combine(artifact.Platform, "manifest.json")));
        Assert.Empty(System.IO.Directory.EnumerateFiles(artifact.Application));
        request.Values["apps"] = ["all"];
        var error = await Assert.ThrowsAsync<BcDevEnvException>(() => service.AcquireAsync(request));
        Assert.Contains("must match the platform version", error.Message);
        Assert.All(handler.Urls, url => Assert.Contains("30.0.59099.0", url));
    }

    [Fact]
    public async Task Cancellation_during_create_cleans_only_owned_container_ID()
    {
        using var cancellation = new CancellationTokenSource();
        var runner = new FakeRunner((_, args, _) =>
        {
            if (args[0] == "create")
            {
                File.WriteAllText(args[args.ToList().IndexOf("--cidfile") + 1], "new-id");
                cancellation.Cancel();
                throw new OperationCanceledException(cancellation.Token);
            }
            return new(0, args[0] == "info" ? "windows" : "", "");
        });
        var request = new CommandRequest { CancellationToken = cancellation.Token };
        request.Values["image"] = ["image"];
        request.Values["auth"] = ["Windows"];
        await Assert.ThrowsAsync<OperationCanceledException>(() => new ContainerService(runner).RunAsync("create", request));
        Assert.Contains(runner.Calls, call => call.Arguments.SequenceEqual(new[] { "rm", "--force", "new-id" }));
    }

    [Fact]
    public async Task Following_logs_streams_to_log_sink_without_process_runner_streaming_extension()
    {
        using var cancellation = new CancellationTokenSource();
        var lines = new List<string>();
        var polls = 0;
        var runner = new FakeRunner((_, _, _) => new(0, "2026-12-29T12:00:00Z Started\n", ""));
        var service = new ContainerService(runner, delay: (_, _) =>
        {
            if (++polls == 2) cancellation.Cancel();
            return Task.CompletedTask;
        }, log: lines.Add);
        var request = new CommandRequest { Paths = ["bc"], CancellationToken = cancellation.Token };
        request.Flags.Add("follow");
        await Assert.ThrowsAsync<OperationCanceledException>(() => service.RunAsync("logs", request));
        Assert.Single(lines);
        Assert.Equal(2, runner.Calls.Count);
    }

    private sealed class ArtifactHandler : HttpMessageHandler
    {
        public List<string> Urls { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Urls.Add(request.RequestUri!.AbsoluteUri);
            if (!request.RequestUri.AbsolutePath.EndsWith("/platform", StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            using var stream = new MemoryStream();
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, true))
            using (var writer = new StreamWriter(zip.CreateEntry("manifest.json").Open()))
                writer.Write("{\"version\":\"30.0.59099.0\"}");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(stream.ToArray()) });
        }
    }

    private sealed class FakeRunner(Func<string, IReadOnlyList<string>, string?, ProcessResult> run) : IProcessRunner
    {
        public List<(string Executable, IReadOnlyList<string> Arguments)> Calls { get; } = [];
        public Task<ProcessResult> RunAsync(string executable, IReadOnlyList<string> arguments, CancellationToken cancellationToken,
            IReadOnlyDictionary<string, string?>? environment = null, string? workingDirectory = null, string? standardInput = null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Calls.Add((executable, arguments.ToArray()));
            return Task.FromResult(run(executable, arguments, standardInput));
        }
    }

    private sealed class FakeArtifacts(ArtifactSet value) : IArtifactService
    {
        public Task<ArtifactSet> AcquireAsync(CommandRequest request) => Task.FromResult(value);
        public Task<string> LicenseAsync(string source, string directory, CancellationToken cancellationToken)
        {
            System.IO.Directory.CreateDirectory(directory);
            var target = Path.Combine(directory, Path.GetFileName(source));
            File.Copy(source, target);
            return Task.FromResult(target);
        }
    }
    private sealed class EmptyCatalog : IImageAppCatalog
    {
        public IReadOnlyList<AppDescriptor> Read(string platform, string application) => [];
    }
    private sealed class Scratch : IDisposable
    {
        public string Root { get; } = Path.Combine(Environment.CurrentDirectory, ".image-test-" + Guid.NewGuid().ToString("N"));
        public string Directory(string relative)
        {
            var path = Path.Combine(Root, relative);
            System.IO.Directory.CreateDirectory(path);
            return path;
        }
        public void Write(string relative, string value)
        {
            var path = Path.Combine(Root, relative);
            System.IO.Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, value);
        }
        public void Dispose() { if (System.IO.Directory.Exists(Root)) System.IO.Directory.Delete(Root, true); }
    }
}
