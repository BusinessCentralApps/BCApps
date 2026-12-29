using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using BcDevEnv.Cli.Infra;
using BcDevEnv.Cli.V2;
using Xunit;

namespace BcDevEnv.Cli.Tests;

[Collection("V2 target environment")]
public sealed class V2TargetAppTests
{
    private const string FirstId = "00000000-0000-0000-0000-000000000001";
    private const string SecondId = "00000000-0000-0000-0000-000000000002";

    [Theory]
    [InlineData(null, null, null)]
    [InlineData("bc", "http://localhost", null)]
    [InlineData(null, "http://localhost", "sandbox")]
    public async Task Requires_exactly_one_target(string? container, string? server, string? environment)
    {
        var request = Request(("container", container), ("server", server), ("environment", environment));
        await Assert.ThrowsAsync<UsageException>(() => new TargetResolver(new FakeProcess()).ResolveAsync(request));
    }

    [Fact]
    public async Task Resolves_container_labels_and_routed_ip_with_external_secret()
    {
        var variable = "BCDEVENV_TEST_PASSWORD_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(variable, "secret-only-env");
        try
        {
            var labels = JsonSerializer.Serialize(new
            {
                Server = "http://bc", ServerInstance = "Custom", DevPort = 7149,
                Authentication = "UserPassword", Username = "admin", Password = "never-trust-label",
            }, JsonDefaults.Options);
            var process = new FakeProcess
            {
                Result = new(0, JsonSerializer.Serialize(new[]
                {
                    new
                    {
                        Config = new { Labels = new Dictionary<string, string> { ["bcdevenv.connection"] = labels } },
                        NetworkSettings = new { Networks = new { nat = new { IPAddress = "172.22.1.3" } } },
                    },
                }), ""),
            };
            var target = await new TargetResolver(process).ResolveAsync(Request(("container", "bc"), ("password-env", variable)));
            Assert.Equal("http://172.22.1.3", target.Server);
            Assert.Equal("Custom", target.ServerInstance);
            Assert.Equal(7149, target.DevPort);
            Assert.Equal("secret-only-env", target.Password);
            Assert.Equal(["inspect", "bc"], Assert.Single(process.Calls).Arguments);
        }
        finally { Environment.SetEnvironmentVariable(variable, null); }
    }

    [Fact]
    public async Task Rejects_missing_container_labels_and_embedded_server_credentials()
    {
        var process = new FakeProcess { Result = new(0, """[{"Config":{"Labels":{}}}]""", "") };
        await Assert.ThrowsAsync<BcDevEnvException>(() => new TargetResolver(process).ResolveAsync(Request(("container", "foreign"))));
        await Assert.ThrowsAsync<UsageException>(() => new TargetResolver(process).ResolveAsync(
            Request(("server", "https://user:password@example.com"), ("auth", "Windows"))));
    }

    [Fact]
    public async Task Rejects_incomplete_cloud_client_credentials()
    {
        var request = Request(("environment", "sandbox"), ("tenant", "contoso.onmicrosoft.com"),
            ("client-id", "app-id"), ("client-secret-env", "BCDEVENV_NO_SUCH_SECRET_" + Guid.NewGuid().ToString("N")));
        await Assert.ThrowsAsync<UsageException>(() => new TargetResolver().ResolveAsync(request));
    }

    [Fact]
    public async Task Reads_navx_prefixed_package_and_minimum_dependency_version()
    {
        using var directory = new TestDirectory();
        var path = await WriteAppAsync(directory.Path, SecondId, FirstId);
        var metadata = await new AppMetadataReader().ReadAsync(path);
        Assert.Equal(SecondId, metadata.Id);
        Assert.Equal("2.0.0.0", metadata.Version);
        Assert.Equal("1.0.0.0", Assert.Single(metadata.Dependencies!).Version);
        Assert.Equal(System.IO.Path.GetFullPath(path), metadata.Path);
    }

    [Fact]
    public void Orders_dependencies_and_rejects_missing_old_or_cyclic_dependencies()
    {
        var dependency = new AppDependency(FirstId, "Foundation", "Publisher", "1.0.0.0");
        var first = new AppDescriptor(FirstId, "Foundation", "Publisher", "1.0.0.0");
        var second = new AppDescriptor(SecondId, "Consumer", "Publisher", "1.0.0.0", Dependencies: [dependency]);
        Assert.Equal([FirstId, SecondId], AppMetadataReader.OrderAndValidate([second, first], []).Select(a => a.Id));
        Assert.Throws<UsageException>(() => AppMetadataReader.OrderAndValidate([second], []));
        Assert.Throws<UsageException>(() => AppMetadataReader.OrderAndValidate([second], [first with { Version = "0.9.0.0" }]));
        Assert.Single(AppMetadataReader.OrderAndValidate([second], [first with { Version = "2.0.0.0" }]));
        Assert.Throws<UsageException>(() => AppMetadataReader.OrderAndValidate(
            [second, first with { Dependencies = [new(SecondId, "Consumer", "Publisher", "1.0.0.0")] }], []));
    }

    [Fact]
    public void Rejects_empty_glob_and_duplicate_app_ids()
    {
        using var directory = new TestDirectory();
        Assert.Throws<UsageException>(() => AppMetadataReader.ResolveFiles([System.IO.Path.Combine(directory.Path, "*.app")]));
        var app = new AppDescriptor(FirstId, "App", "Publisher", "1.0.0.0");
        Assert.Throws<UsageException>(() => AppMetadataReader.OrderAndValidate([app, app], []));
    }

    [Fact]
    public async Task Validates_all_dependencies_before_any_publish()
    {
        using var directory = new TestDirectory();
        var path = await WriteAppAsync(directory.Path, SecondId, FirstId);
        var publisher = new FakePublisher();
        var service = new AppService(new FixedTarget(), publisher: publisher);
        var request = Request();
        request.Paths = [path];
        await Assert.ThrowsAsync<UsageException>(() => service.RunAsync("publish", request));
        Assert.Empty(publisher.Published);
        Assert.Equal(1, publisher.ListCalls);
    }

    [Fact]
    public async Task Skips_identical_installed_version_and_force_overrides_skip()
    {
        using var directory = new TestDirectory();
        var path = await WriteAppAsync(directory.Path, FirstId);
        var publisher = new FakePublisher { Apps = [new(FirstId, "App", "Publisher", "2.0.0.0")] };
        var service = new AppService(new FixedTarget(), publisher: publisher);
        var request = Request();
        request.Paths = [path];
        request.Flags.Add("skip-installed");
        var result = await service.RunAsync("publish", request);
        Assert.Equal("skipped", JsonSerializer.SerializeToElement(result.Value, JsonDefaults.Options).GetProperty("apps")[0].GetProperty("status").GetString());
        Assert.Empty(publisher.Published);
        request.Flags.Add("force");
        await service.RunAsync("publish", request);
        Assert.Single(publisher.Published);
    }

    [Fact]
    public async Task Failed_dependency_blocks_dependants_and_sets_exit_one()
    {
        using var directory = new TestDirectory();
        var first = await WriteAppAsync(directory.Path, FirstId);
        var second = await WriteAppAsync(directory.Path, SecondId, FirstId);
        var publisher = new FakePublisher { Fail = true };
        var service = new AppService(new FixedTarget(), publisher: publisher);
        var request = Request();
        request.Paths = [second, first];
        var result = await service.RunAsync("publish", request);
        Assert.Equal(1, result.ExitCode);
        Assert.Single(publisher.Published);
        var json = JsonSerializer.SerializeToElement(result.Value, JsonDefaults.Options);
        Assert.All(json.GetProperty("apps").EnumerateArray(), app => Assert.Equal("failed", app.GetProperty("status").GetString()));
    }

    [Fact]
    public async Task Altool_uses_verified_onprem_flags_and_environment_only_credentials()
    {
        using var directory = new TestDirectory();
        var tool = System.IO.Path.Combine(directory.Path, "altool.dll");
        await File.WriteAllTextAsync(tool, "");
        var process = new FakeProcess { Result = new(0, "password echoed", "password echoed") };
        var target = new TargetConnection { Username = "admin", Password = "password" };
        var result = await new AlToolService(process).RunAsync("publishapp", ["app.app", "--schemaupdatemode", "Synchronize"],
            target, Request(("altool", tool)));
        var call = Assert.Single(process.Calls);
        Assert.Equal("dotnet", call.Executable);
        Assert.Equal([tool, "publishapp", "app.app", "--schemaupdatemode", "Synchronize",
            "--server", "http://localhost", "--serverinstance", "BC", "--port", "7049", "--authentication", "UserPassword"], call.Arguments);
        Assert.Equal("admin", call.Environment!["BC_SERVER_USERNAME"]);
        Assert.Equal("password", call.Environment["BC_SERVER_PASSWORD"]);
        Assert.DoesNotContain("password", call.Arguments);
        Assert.DoesNotContain("password", result.StandardError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Offline_manifest_does_not_receive_connection_options()
    {
        using var directory = new TestDirectory();
        var tool = System.IO.Path.Combine(directory.Path, "altool.dll");
        await File.WriteAllTextAsync(tool, "");
        var process = new FakeProcess();
        await new AlToolService(process).RunAsync("GetPackageManifest", ["app.app"], new(),
            Request(("altool", tool)));
        Assert.Equal([tool, "GetPackageManifest", "app.app"], Assert.Single(process.Calls).Arguments);
    }

    [Fact]
    public async Task Acquisition_uses_pinned_version_fallback_and_reuses_completed_cache()
    {
        using var directory = new TestDirectory();
        using var package = new MemoryStream();
        using (var archive = new ZipArchive(package, ZipArchiveMode.Create, leaveOpen: true))
        {
            var entry = archive.CreateEntry("tools/net10.0/any/altool.dll");
            await using var output = entry.Open();
            await output.WriteAsync(new byte[] { 1, 2, 3 });
        }
        var calls = new List<Uri>();
        var bytes = package.ToArray();
        var http = new HttpClient(new FakeHttp(message =>
        {
            calls.Add(message.RequestUri!);
            return Task.FromResult(message.RequestUri!.Host == "api.nuget.org"
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) });
        }));
        var original = Environment.GetEnvironmentVariable("BCDEVENV_CACHE");
        Environment.SetEnvironmentVariable("BCDEVENV_CACHE", directory.Path);
        try
        {
            var service = new AlToolService(httpClient: http);
            var path = await service.AcquireAsync(Request());
            Assert.EndsWith("altool.dll", path, StringComparison.Ordinal);
            Assert.True(File.Exists(path));
            Assert.Equal(path, await new AlToolService(httpClient: http).AcquireAsync(Request()));
            Assert.Equal(2, calls.Count);
            Assert.Equal($"https://api.nuget.org/v3-flatcontainer/microsoft.dynamics.businesscentral.development.tools/{AlToolService.DefaultVersion}/microsoft.dynamics.businesscentral.development.tools.{AlToolService.DefaultVersion}.nupkg", calls[0].AbsoluteUri);
            Assert.Equal($"https://www.nuget.org/api/v2/package/microsoft.dynamics.businesscentral.development.tools/{AlToolService.DefaultVersion}", calls[1].AbsoluteUri);
            Assert.Empty(Directory.GetDirectories(directory.Path, "*.download-*", SearchOption.AllDirectories));
        }
        finally { Environment.SetEnvironmentVariable("BCDEVENV_CACHE", original); }
    }

    [Fact]
    public async Task Cloud_client_credentials_and_dev_publish_compose_exact_secure_requests()
    {
        using var directory = new TestDirectory();
        var path = await WriteAppAsync(directory.Path, FirstId);
        var seen = new List<(Uri Uri, string Method, string Body, string? Authorization)>();
        var handler = new FakeHttp(async message =>
        {
            var body = await message.Content!.ReadAsStringAsync();
            seen.Add((message.RequestUri!, message.Method.Method, body, message.Headers.Authorization?.ToString()));
            return message.RequestUri!.AbsolutePath.EndsWith("/token", StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"access_token":"secure-bearer","expires_in":3600}""") }
                : new HttpResponseMessage(HttpStatusCode.NoContent);
        });
        var http = new HttpClient(handler);
        var target = new TargetConnection
        {
            Environment = "Sandbox One", Tenant = "contoso.onmicrosoft.com", ClientId = "client", ClientSecret = "hidden secret",
        };
        var altool = new AlToolService(httpClient: http);
        var request = Request(("sync-mode", "forcesync"));
        request.Flags.Add("force");
        var service = new AppService(httpClient: http, tokenProvider: altool.GetAccessTokenAsync);
        await service.PublishAsync(path, target, request);
        Assert.Equal(2, seen.Count);
        Assert.Equal("https://login.microsoftonline.com/contoso.onmicrosoft.com/oauth2/v2.0/token", seen[0].Uri.AbsoluteUri);
        Assert.Equal("client_id=client&client_secret=hidden+secret&grant_type=client_credentials&scope=https%3A%2F%2Fapi.businesscentral.dynamics.com%2F.default", seen[0].Body);
        Assert.Equal("POST", seen[1].Method);
        Assert.Equal("https://api.businesscentral.dynamics.com/v2.0/contoso.onmicrosoft.com/Sandbox%20One/dev/apps?SchemaUpdateMode=ForceSync&ForceUpgrade=true", seen[1].Uri.AbsoluteUri);
        Assert.Equal("Bearer secure-bearer", seen[1].Authorization);
        Assert.Contains("application/octet-stream", seen[1].Body, StringComparison.Ordinal);
        Assert.DoesNotContain("hidden secret", seen[1].Body, StringComparison.Ordinal);
    }

    [CollectionDefinition("V2 target environment", DisableParallelization = true)]
    public sealed class V2TargetEnvironmentCollection;

    [Fact]
    public async Task Cloud_oauth_failure_never_echoes_secret_response()
    {
        var http = new HttpClient(new FakeHttp(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)
        {
            Content = new StringContent("server echoed super-secret"),
        })));
        var target = new TargetConnection { Environment = "Sandbox", Tenant = "tenant", ClientId = "id", ClientSecret = "super-secret" };
        var error = await Assert.ThrowsAsync<BcDevEnvException>(() => new AlToolService(httpClient: http).GetAccessTokenAsync(target, Request()));
        Assert.Contains("HTTP 401", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("super-secret", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Cloud_list_preserves_scope_and_installed_status()
    {
        var handler = new FakeHttp(message => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(message.RequestUri!.AbsolutePath.EndsWith("/companies", StringComparison.Ordinal)
                ? """{"value":[{"id":"aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa","name":"Company"}]}"""
                : $$"""{"value":[{"id":"{{FirstId}}","displayName":"App","publisher":"Pub","versionMajor":2,"versionMinor":0,"versionBuild":1,"versionRevision":0,"scope":"Global","isInstalled":true},{"id":"{{SecondId}}","displayName":"Other","publisher":"Pub","versionMajor":2,"versionMinor":0,"versionBuild":0,"versionRevision":0,"isInstalled":false}]}"""),
        }));
        var service = new AppService(new FixedTarget(new TargetConnection { Environment = "Sandbox", Tenant = "tenant" }),
            httpClient: new HttpClient(handler), tokenProvider: (_, _) => Task.FromResult("token"));
        var result = await service.RunAsync("list", Request());
        var apps = Assert.IsAssignableFrom<IReadOnlyList<AppListEntry>>(result.Value);
        var app = Assert.Single(apps);
        Assert.True(app.Installed);
        Assert.Equal("Global", app.Scope);
        Assert.Equal("2.0.1.0", app.Version);
    }

    [Fact]
    public async Task Container_list_uses_native_management_host_not_windows_powershell()
    {
        var process = new FakeProcess
        {
            Result = new(0, $$"""[{"id":"{{FirstId}}","name":"App","publisher":"Publisher","version":"1.0.0.0","scope":"Global","installed":true}]""", ""),
        };
        var service = new AppService(processRunner: process);
        var apps = await service.ListAsync(new TargetConnection { Container = "bc", ServerInstance = "Custom" }, Request());
        Assert.Single(apps);
        var call = Assert.Single(process.Calls);
        Assert.Equal("docker", call.Executable);
        Assert.Equal(["exec", "bc", @"C:\Program Files\dotnet\dotnet.exe", @"C:\bcdevenv\cli\bcdevenv.dll",
            "_app-management", "list", "Custom"], call.Arguments);
    }

    [Fact]
    public async Task Cancellation_prevents_target_process_and_tool_acquisition()
    {
        var request = new CommandRequest { CancellationToken = new CancellationToken(canceled: true) };
        request.Values["container"] = ["bc"];
        var process = new FakeProcess();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new TargetResolver(process).ResolveAsync(request));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new AlToolService(process).AcquireAsync(request));
        Assert.Empty(process.Calls);
    }

    private static CommandRequest Request(params (string Name, string? Value)[] values)
    {
        var request = new CommandRequest();
        foreach (var (name, value) in values)
            if (value is not null) request.Values[name] = [value];
        return request;
    }

    private static async Task<string> WriteAppAsync(string directory, string id, string? dependency = null)
    {
        var path = System.IO.Path.Combine(directory, id + ".app");
        using var payload = new MemoryStream();
        using (var zip = new ZipArchive(payload, ZipArchiveMode.Create, leaveOpen: true))
        {
            var entry = zip.CreateEntry("NavxManifest.xml");
            await using var content = entry.Open();
            var xml = $$"""
                <Package xmlns="http://schemas.microsoft.com/nav/2015/package">
                  <App Id="{{id}}" Name="App" Publisher="Publisher" Version="2.0.0.0"/>
                  <Dependencies>{{(dependency is null ? "" : $"<Dependency Id=\"{dependency}\" Name=\"Foundation\" Publisher=\"Publisher\" MinVersion=\"1.0.0.0\"/>")}}</Dependencies>
                </Package>
                """;
            await content.WriteAsync(Encoding.UTF8.GetBytes(xml));
        }
        await File.WriteAllBytesAsync(path, Encoding.ASCII.GetBytes("NAVX").Concat(new byte[36]).Concat(payload.ToArray()).ToArray());
        return path;
    }

    private sealed class TestDirectory : IDisposable
    {
        public string Path { get; } = System.IO.Path.GetFullPath(".v2-app-tests-" + Guid.NewGuid().ToString("N"));
        public TestDirectory() => Directory.CreateDirectory(Path);
        public void Dispose() => Directory.Delete(Path, recursive: true);
    }

    private sealed class FixedTarget(TargetConnection? target = null) : ITargetResolver
    {
        public Task<TargetConnection> ResolveAsync(CommandRequest request) => Task.FromResult(target ?? new TargetConnection());
    }

    private sealed class FakePublisher : IAppPublisher
    {
        public IReadOnlyList<AppDescriptor> Apps { get; init; } = [];
        public List<string> Published { get; } = [];
        public int ListCalls { get; private set; }
        public bool Fail { get; init; }
        public Task<IReadOnlyList<AppDescriptor>> ListAsync(TargetConnection target, CommandRequest request)
        {
            ListCalls++;
            return Task.FromResult(Apps);
        }
        public Task PublishAsync(string appPath, TargetConnection target, CommandRequest request)
        {
            Published.Add(appPath);
            return Fail ? Task.FromException(new BcDevEnvException("Publishing failed.")) : Task.CompletedTask;
        }
    }

    private sealed class FakeProcess : IProcessRunner
    {
        public ProcessResult Result { get; init; } = new(0, "", "");
        public List<(string Executable, IReadOnlyList<string> Arguments, IReadOnlyDictionary<string, string?>? Environment)> Calls { get; } = [];
        public Task<ProcessResult> RunAsync(string executable, IReadOnlyList<string> arguments, CancellationToken cancellationToken,
            IReadOnlyDictionary<string, string?>? environment = null, string? workingDirectory = null, string? standardInput = null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Calls.Add((executable, arguments.ToArray(), environment));
            return Task.FromResult(Result);
        }
    }

    private sealed class FakeHttp(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return respond(request);
        }
    }
}
