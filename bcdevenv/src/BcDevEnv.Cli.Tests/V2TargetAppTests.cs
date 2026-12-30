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
    private const string SuperProviderId = "7f319098-27c6-4bbf-a41c-5974302c4a5f";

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
    public async Task Manifest_application_attribute_orders_consumer_after_application_and_base()
    {
        using var directory = new TestDirectory();
        const string applicationId = "c1335042-3002-4257-bf8a-75c898ccb1b8";
        var consumer = await new AppMetadataReader().ReadAsync(await WriteAppAsync(directory.Path, FirstId, manifest: $"""
            <Package><App Id="{FirstId}" Name="Manufacturing" Publisher="Microsoft"
                Version="30.0.0.0" Application="30.0.0.0" Platform="99.0.0.0" /></Package>
            """));
        var application = await new AppMetadataReader().ReadAsync(await WriteAppAsync(directory.Path, applicationId, manifest: $"""
            <Package><App Id="{applicationId}" Name="Application" Publisher="Microsoft"
                Version="30.0.0.0" Application="30.0.0.0" />
                <Dependency Id="{SecondId}" Name="Base Application" Publisher="Microsoft" MinVersion="30.0.0.0" />
            </Package>
            """));
        var foundation = new AppDescriptor(SecondId, "Base Application", "Microsoft", "30.0.0.0");
        var dependency = Assert.Single(consumer.Dependencies!);
        Assert.Equal(new(applicationId, "Application", "Microsoft", "30.0.0.0", IsImplicit: true), dependency);
        Assert.Single(application.Dependencies!);
        Assert.Equal([SecondId, applicationId, FirstId],
            AppMetadataReader.OrderAndValidate([consumer, application, foundation], []).Select(a => a.Id));
        var foundationPath = await WriteAppAsync(directory.Path, SecondId, manifest: $"""
            <Package><App Id="{SecondId}" Name="Base Application" Publisher="Microsoft"
                Version="30.0.0.0" /></Package>
            """);
        var imageApps = await new ImageAppCatalog().ReadFilesAsync(
            [consumer.Path!, application.Path!, foundationPath], CancellationToken.None);
        Assert.Equal([SecondId, applicationId, FirstId],
            ImageService.SelectApps(imageApps, "Manufacturing").Select(a => a.Id));
        Assert.Equal("30.0.0.0", Assert.Single(imageApps.Single(a => a.Id == applicationId).Dependencies!).Version);
        Assert.Throws<UsageException>(() => AppMetadataReader.OrderAndValidate(
            [consumer, application with { Version = "29.0.0.0" }, foundation], []));
        Assert.Single(AppMetadataReader.OrderAndValidate([consumer], []));
        Assert.Single(AppMetadataReader.OrderAndValidate([consumer], [application]));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public async Task Empty_application_and_platform_attributes_do_not_add_dependencies(string application)
    {
        using var directory = new TestDirectory();
        var app = await new AppMetadataReader().ReadAsync(await WriteAppAsync(directory.Path, FirstId, manifest: $"""
            <Package><App Id="{FirstId}" Name="App" Publisher="Publisher"
                Version="30.0.0.0" Application="{application}" Platform="99.0.0.0" /></Package>
            """));
        Assert.Empty(app.Dependencies!);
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Publish_failure_json_retains_bounded_tool_stdout_and_stderr_without_leaking_secrets(bool includeStderr)
    {
        using var directory = new TestDirectory();
        var first = await WriteAppAsync(directory.Path, FirstId);
        var second = await WriteAppAsync(directory.Path, SecondId, FirstId);
        const string password = "Tool\"\\password-123!";
        const string clientSecret = "Client\"\\secret-123!";
        var tool = new FakeTool
        {
            Result = new(17, new string('x', 20000) + "\n" + JsonSerializer.Serialize(new
            {
                data = new { error = new { message = $"Server rejected extension: {password}; {clientSecret}" } },
            }), includeStderr ? "Secondary native tool diagnostic" : ""),
        };
        var process = new FakeProcess { Result = new(0, "[]", "") };
        var service = new AppService(new FixedTarget(new TargetConnection
        {
            Container = "bc", Username = "admin", Password = password, ClientSecret = clientSecret,
        }), tool, processRunner: process,
            completePermissionBootstrap: (_, _) => throw new InvalidOperationException("Failed publishing must not complete permissions."));
        var request = Request();
        request.Paths = [second, first];
        var result = await service.RunAsync("publish", request);
        Assert.Equal(1, result.ExitCode);
        var apps = JsonSerializer.SerializeToElement(result.Value, JsonDefaults.Options).GetProperty("apps");
        Assert.All(apps.EnumerateArray(), app => Assert.Equal("failed", app.GetProperty("status").GetString()));
        var message = apps[0].GetProperty("message").GetString()!;
        Assert.Contains("exit 17", message, StringComparison.Ordinal);
        Assert.Contains("Process stdout", message, StringComparison.Ordinal);
        Assert.Contains("Server rejected extension", message, StringComparison.Ordinal);
        Assert.Contains("truncated", message, StringComparison.Ordinal);
        Assert.Equal(includeStderr, message.Contains("Secondary native tool diagnostic", StringComparison.Ordinal));
        foreach (var secret in new[] { password, clientSecret })
        {
            Assert.DoesNotContain(secret, message, StringComparison.Ordinal);
            Assert.DoesNotContain(JsonSerializer.Serialize(secret)[1..^1], message, StringComparison.Ordinal);
        }
        Assert.True(message.Length < 8400);
        Assert.Single(tool.Calls);
        Assert.Contains("required input dependency failed", apps[1].GetProperty("message").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Native_publish_only_failure_json_retains_both_process_streams_and_exit_code()
    {
        using var directory = new TestDirectory();
        var path = await WriteAppAsync(directory.Path, FirstId);
        const string password = "Native\"\\password-123!";
        var process = new FakeProcess
        {
            Respond = (_, arguments) => arguments.Contains("list") ? new(0, "[]", "")
                : arguments.Contains("_app-management") && arguments.Contains("publish")
                    ? new(8, "Publish-NAVApp rejected package " + JsonSerializer.Serialize(password),
                        "Native management diagnostic " + password)
                    : new(0, "", ""),
        };
        var service = new AppService(new FixedTarget(new TargetConnection { Container = "bc", Password = password }),
            processRunner: process);
        var request = Request();
        request.Paths = [path];
        request.Flags.Add("no-install");
        var result = await service.RunAsync("publish", request);
        Assert.Equal(1, result.ExitCode);
        var app = JsonSerializer.SerializeToElement(result.Value, JsonDefaults.Options).GetProperty("apps")[0];
        Assert.Equal("failed", app.GetProperty("status").GetString());
        var message = app.GetProperty("message").GetString()!;
        Assert.Contains("exit 8", message, StringComparison.Ordinal);
        Assert.Contains("Publish-NAVApp rejected package", message, StringComparison.Ordinal);
        Assert.Contains("Native management diagnostic", message, StringComparison.Ordinal);
        Assert.DoesNotContain(password, message, StringComparison.Ordinal);
        Assert.DoesNotContain(JsonSerializer.Serialize(password)[1..^1], message, StringComparison.Ordinal);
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
    public async Task Cloud_dev_publish_failure_json_retains_response_error_but_not_bearer_or_client_secret()
    {
        using var directory = new TestDirectory();
        var path = await WriteAppAsync(directory.Path, FirstId);
        const string token = "private-bearer-token";
        const string secret = "private-client-secret";
        var http = new HttpClient(new FakeHttp(message => Task.FromResult(message.Method == HttpMethod.Post
            ? new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StringContent(JsonSerializer.Serialize(new
                {
                    error = new { message = $"Dev server rejected extension; {token}; {secret}" },
                })),
            }
            : new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(message.RequestUri!.AbsolutePath.EndsWith("/companies", StringComparison.Ordinal)
                    ? """{"value":[{"id":"aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa","name":"Company"}]}"""
                    : """{"value":[]}"""),
            })));
        var service = new AppService(new FixedTarget(new TargetConnection
        {
            Environment = "Sandbox", Tenant = "tenant", ClientId = "client", ClientSecret = secret,
        }), httpClient: http, tokenProvider: (_, _) => Task.FromResult(token));
        var request = Request();
        request.Paths = [path];
        var result = await service.RunAsync("publish", request);
        Assert.Equal(1, result.ExitCode);
        var app = JsonSerializer.SerializeToElement(result.Value, JsonDefaults.Options).GetProperty("apps")[0];
        Assert.Equal("failed", app.GetProperty("status").GetString());
        var message = app.GetProperty("message").GetString()!;
        Assert.Contains("HTTP 400", message, StringComparison.Ordinal);
        Assert.Contains("Dev server rejected extension", message, StringComparison.Ordinal);
        Assert.DoesNotContain(token, message, StringComparison.Ordinal);
        Assert.DoesNotContain(secret, message, StringComparison.Ordinal);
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Native_app_list_supplies_required_default_tenant_and_preserves_empty_or_installed_results(bool installed)
    {
        using var directory = new TestDirectory();
        await WriteManagementModulesAsync(directory.Path, installed
            ? $$"""
                [pscustomobject]@{AppId=[guid]'{{FirstId}}';Name='App';Publisher='Publisher';
                    Version=[version]'1.0.0.0';Scope='Global';IsInstalled=$true}
                """
            : "");
        var originalDirectory = Environment.GetEnvironmentVariable("BCDEVENV_MGMT_DIR");
        var originalModules = Environment.GetEnvironmentVariable("PSModulePath");
        try
        {
            Environment.SetEnvironmentVariable("BCDEVENV_MGMT_DIR", directory.Path);
            var result = await AppManagementHost.RunAsync("list", "Custom", null, CancellationToken.None);
            Assert.Equal(0, result.ExitCode);
            using var json = JsonDocument.Parse(result.StandardOutput);
            Assert.Equal(JsonValueKind.Array, json.RootElement.ValueKind);
            Assert.Equal(installed ? 1 : 0, json.RootElement.GetArrayLength());
            if (installed)
            {
                Assert.Equal(FirstId, json.RootElement[0].GetProperty("id").GetString());
                Assert.True(json.RootElement[0].GetProperty("installed").GetBoolean());
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("BCDEVENV_MGMT_DIR", originalDirectory);
            Environment.SetEnvironmentVariable("PSModulePath", originalModules);
        }
    }

    [Fact]
    public async Task Native_app_list_failure_preserves_bounded_redacted_actual_error_instead_of_empty_result()
    {
        using var directory = new TestDirectory();
        const string secret = "Native-host-secret-123!";
        await WriteManagementModulesAsync(directory.Path,
            "throw ('x'*5000 + ' native database unavailable " + secret + "')");
        var variable = "BCDEVENV_NATIVE_TEST_PASSWORD_" + Guid.NewGuid().ToString("N");
        var originalDirectory = Environment.GetEnvironmentVariable("BCDEVENV_MGMT_DIR");
        var originalModules = Environment.GetEnvironmentVariable("PSModulePath");
        Environment.SetEnvironmentVariable(variable, secret);
        try
        {
            Environment.SetEnvironmentVariable("BCDEVENV_MGMT_DIR", directory.Path);
            var error = await Assert.ThrowsAsync<BcDevEnvException>(() =>
                AppManagementHost.RunAsync("list", "BC", null, CancellationToken.None));
            Assert.Contains("native database unavailable", error.Message, StringComparison.Ordinal);
            Assert.Contains("[REDACTED]", error.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(secret, error.Message, StringComparison.Ordinal);
            Assert.True(error.Message.Length < 2300);
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
            Environment.SetEnvironmentVariable("BCDEVENV_MGMT_DIR", originalDirectory);
            Environment.SetEnvironmentVariable("PSModulePath", originalModules);
        }
    }

    [Fact]
    public async Task Container_app_list_error_retains_native_exit_and_binding_error_without_leaking_credentials()
    {
        const string password = "native\"\\password-123!";
        var escaped = JsonSerializer.Serialize(password)[1..^1];
        var process = new FakeProcess
        {
            Result = new(23, new string('x', 20000) + password,
                escaped + "\n" + Uri.EscapeDataString(password) +
                "\nGet-NAVAppInfo ParameterBindingException: mandatory Tenant is missing."),
        };
        var error = await Assert.ThrowsAsync<BcDevEnvException>(() =>
            new AppService(processRunner: process).ListAsync(new TargetConnection
            {
                Container = "bc", Password = password,
            }, Request()));
        Assert.Contains("code 23", error.Message, StringComparison.Ordinal);
        Assert.Contains("ParameterBindingException", error.Message, StringComparison.Ordinal);
        Assert.Contains("Tenant", error.Message, StringComparison.Ordinal);
        Assert.Contains("truncated", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(password, error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(escaped, error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(Uri.EscapeDataString(password), error.Message, StringComparison.Ordinal);
        Assert.True(error.Message.Length < 2500);
    }

    [Fact]
    public async Task Symbols_only_package_is_not_listed_installed_or_used_for_dependencies_and_skipping()
    {
        using var directory = new TestDirectory();
        var dependencyPath = await WriteAppAsync(directory.Path, SecondId, FirstId);
        var appPath = await WriteAppAsync(directory.Path, FirstId);
        var process = new FakeProcess
        {
            Respond = (_, arguments) => new(0, arguments.Contains("list")
                ? $$"""[{"id":"{{FirstId}}","name":"System","publisher":"Microsoft","version":"2.0.0.0","scope":"Global","isSymbolsOnly":true,"installed":false}]"""
                : """{"restored":false,"modern":false}""", ""),
        };
        var tool = new FakeTool();
        var target = new TargetConnection { Container = "bc", Username = "admin", Password = "env-secret" };
        var service = new AppService(new FixedTarget(target), tool, processRunner: process);
        var listed = await service.RunAsync("list", Request());
        Assert.Empty(Assert.IsAssignableFrom<IReadOnlyList<AppListEntry>>(listed.Value));
        Assert.Empty(await service.ListAsync(target, Request()));
        var request = Request();
        request.Paths = [dependencyPath];
        request.Flags.Add("skip-installed");
        await Assert.ThrowsAsync<UsageException>(() => service.RunAsync("publish", request));
        Assert.Empty(tool.Calls);
        request.Paths = [appPath];
        var published = await service.RunAsync("publish", request);
        Assert.Equal(0, published.ExitCode);
        var app = JsonSerializer.SerializeToElement(published.Value, JsonDefaults.Options).GetProperty("apps")[0];
        Assert.Equal("installed", app.GetProperty("status").GetString());
        Assert.Single(tool.Calls);
    }

    [Theory]
    [InlineData(false, "installed")]
    [InlineData(true, "published")]
    public async Task Container_publish_uses_dev_endpoint_credentials_unless_publish_only(bool publishOnly, string expectedStatus)
    {
        using var directory = new TestDirectory();
        var appPath = await WriteAppAsync(directory.Path, FirstId);
        var toolPath = System.IO.Path.Combine(directory.Path, "altool.dll");
        await File.WriteAllTextAsync(toolPath, "");
        var connection = JsonSerializer.Serialize(new
        {
            Server = "http://bc", ServerInstance = "Custom", DevPort = 7149,
            Authentication = "UserPassword", Username = "bootstrap-admin",
        }, JsonDefaults.Options);
        var inspection = JsonSerializer.Serialize(new[]
        {
            new
            {
                Config = new { Labels = new Dictionary<string, string> { ["bcdevenv.connection"] = connection } },
                NetworkSettings = new { Networks = new { nat = new { IPAddress = "172.22.1.3" } } },
            },
        });
        var process = new FakeProcess
        {
            Respond = (_, arguments) => arguments is ["inspect", "bc"]
                ? new(0, inspection, "")
                : arguments.Contains("list") ? new(0, "[]", "")
                : arguments.Contains("--complete-permission-bootstrap") ? new(0, """{"restored":false,"modern":false}""", "")
                : new(0, "", ""),
        };
        var variable = "BCDEVENV_TEST_PASSWORD_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(variable, "bootstrap-env-secret");
        try
        {
            var request = Request(("container", "bc"), ("password-env", variable), ("altool", toolPath));
            request.Paths = [appPath];
            request.Flags.Add("skip-installed");
            if (publishOnly) request.Flags.Add("no-install");
            var result = await new AppService(processRunner: process).RunAsync("publish", request);
            Assert.Equal(0, result.ExitCode);
            var app = JsonSerializer.SerializeToElement(result.Value, JsonDefaults.Options).GetProperty("apps")[0];
            Assert.Equal(expectedStatus, app.GetProperty("status").GetString());
            Assert.Contains(process.Calls, c => c.Executable == "docker" &&
                c.Arguments.Contains("_app-management") && c.Arguments.Contains("list"));
            if (!publishOnly)
            {
                var publish = Assert.Single(process.Calls, c => c.Executable == "dotnet");
                Assert.Equal([toolPath, "publishapp", appPath, "--schemaupdatemode", "Synchronize",
                    "--server", "http://172.22.1.3", "--serverinstance", "Custom",
                    "--port", "7149", "--authentication", "UserPassword"], publish.Arguments);
                Assert.Equal("bootstrap-admin", publish.Environment!["BC_SERVER_USERNAME"]);
                Assert.Equal("bootstrap-env-secret", publish.Environment["BC_SERVER_PASSWORD"]);
                Assert.DoesNotContain("bootstrap-env-secret", publish.Arguments);
                Assert.DoesNotContain(process.Calls, c => c.Executable == "docker" &&
                    (c.Arguments.Contains("cp") || c.Arguments.Contains("publish")));
            }
            else
            {
                Assert.DoesNotContain(process.Calls, c => c.Executable == "dotnet");
                var publish = Assert.Single(process.Calls, c => c.Executable == "docker" &&
                    c.Arguments.Contains("_app-management") && c.Arguments.Contains("publish"));
                Assert.Equal(["exec", "bc", @"C:\Program Files\dotnet\dotnet.exe",
                    @"C:\bcdevenv\cli\bcdevenv.dll", "_app-management", "publish", "Custom"],
                    publish.Arguments.Take(7));
                var copy = Assert.Single(process.Calls, c => c.Arguments[0] == "cp");
                Assert.Equal(["cp", appPath, "bc:" + publish.Arguments[^1]], copy.Arguments);
            }
        }
        finally { Environment.SetEnvironmentVariable(variable, null); }
    }

    [Fact]
    public async Task Arbitrary_super_provider_completes_permissions_before_dependants_and_restores_at_most_once()
    {
        using var directory = new TestDirectory();
        var providerPath = await WriteAppAsync(directory.Path, SuperProviderId);
        var dependentPath = await WriteAppAsync(directory.Path, SecondId, SuperProviderId);
        var events = new List<string>();
        var publisher = new FakePublisher
        {
            OnPublish = path => events.Add(path == providerPath ? "publish:provider" : "publish:dependent"),
        };
        var completions = 0;
        var process = new FakeProcess
        {
            Respond = (_, arguments) =>
            {
                if (arguments.Contains("--complete-permission-bootstrap"))
                {
                    completions++;
                    events.Add(completions == 1 ? "complete:restored" : "complete:no-op");
                    return new(0, completions == 1
                        ? """{"restored":true,"modern":true}"""
                        : """{"restored":false,"modern":true}""", "");
                }
                if (arguments[0] == "inspect") return new(0, "true", "");
                events.Add("ready");
                return new(0, "", "");
            },
        };
        var service = new AppService(new FixedTarget(new TargetConnection
        {
            Container = "bc", ServerInstance = "Custom", Username = "admin", Password = "secret-from-env",
        }), publisher: publisher, processRunner: process);
        var request = Request();
        request.Paths = [dependentPath, providerPath];
        var result = await service.RunAsync("publish", request);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(["publish:provider", "complete:restored", "ready", "publish:dependent", "complete:no-op"], events);
        Assert.Equal(2, completions);
        Assert.Single(process.Calls, c => c.Arguments.Contains(@"C:\bcdevenv\Test-Ready.ps1"));
        Assert.All(process.Calls.Where(c => c.Arguments.Contains("--complete-permission-bootstrap")), completion =>
        {
            Assert.Equal("docker", completion.Executable);
            Assert.Equal(["exec", "bc", @"C:\Program Files\dotnet\dotnet.exe", @"C:\bcdevenv\cli\bcdevenv.dll",
                "provision", "--complete-permission-bootstrap", "--instance", "Custom"], completion.Arguments);
            Assert.Null(completion.Environment);
            Assert.DoesNotContain("secret-from-env", completion.Arguments);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Permission_completion_or_readiness_failure_reports_failed_and_stops_all_further_publication(bool failReadiness)
    {
        using var directory = new TestDirectory();
        var providerPath = await WriteAppAsync(directory.Path, SuperProviderId);
        var dependentPath = await WriteAppAsync(directory.Path, SecondId, SuperProviderId);
        var unrelatedPath = await WriteAppAsync(directory.Path, "ffffffff-ffff-ffff-ffff-ffffffffffff");
        var publisher = new FakePublisher();
        var process = new FakeProcess
        {
            Respond = (_, arguments) => arguments.Contains("--complete-permission-bootstrap")
                ? new(failReadiness ? 0 : 1, """{"restored":true,"modern":true}""", "")
                : new(0, "false", ""),
        };
        var service = new AppService(new FixedTarget(new TargetConnection { Container = "bc" }),
            publisher: publisher, processRunner: process);
        var request = Request();
        request.Paths = [unrelatedPath, dependentPath, providerPath];
        var result = await service.RunAsync("publish", request);
        Assert.Equal(1, result.ExitCode);
        Assert.Equal(providerPath, Assert.Single(publisher.Published));
        Assert.Equal(failReadiness ? 1 : 0, process.Calls.Count(c => c.Arguments[0] == "inspect"));
        var apps = JsonSerializer.SerializeToElement(result.Value, JsonDefaults.Options).GetProperty("apps");
        Assert.Equal(3, apps.GetArrayLength());
        Assert.All(apps.EnumerateArray(), app => Assert.Equal("failed", app.GetProperty("status").GetString()));
        Assert.Contains("Retry app publish", apps[0].GetProperty("message").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Skipped_installed_arbitrary_provider_retries_failed_completion_before_publishing_dependants()
    {
        using var directory = new TestDirectory();
        var providerPath = await WriteAppAsync(directory.Path, SuperProviderId);
        var dependentPath = await WriteAppAsync(directory.Path, SecondId, SuperProviderId);
        var publisher = new FakePublisher
        {
            Apps = [new(SuperProviderId, "Custom SUPER provider", "Publisher", "2.0.0.0")],
        };
        var attempts = 0;
        var process = new FakeProcess
        {
            Respond = (_, arguments) =>
            {
                if (!arguments.Contains("--complete-permission-bootstrap"))
                    return new(0, arguments[0] == "inspect" ? "true" : "", "");
                attempts++;
                return new(attempts == 1 ? 1 : 0, attempts == 2
                    ? """{"restored":true,"modern":true}"""
                    : """{"restored":false,"modern":true}""", "");
            },
        };
        var service = new AppService(new FixedTarget(new TargetConnection { Container = "bc" }),
            publisher: publisher, processRunner: process);
        var request = Request();
        request.Paths = [dependentPath, providerPath];
        request.Flags.Add("skip-installed");
        var failed = await service.RunAsync("publish", request);
        Assert.Equal(1, failed.ExitCode);
        Assert.Empty(publisher.Published);
        var retried = await service.RunAsync("publish", request);
        Assert.Equal(0, retried.ExitCode);
        Assert.Equal(3, attempts);
        Assert.Single(process.Calls, c => c.Arguments.Contains(@"C:\bcdevenv\Test-Ready.ps1"));
        Assert.Equal(dependentPath, Assert.Single(publisher.Published));
        var apps = JsonSerializer.SerializeToElement(retried.Value, JsonDefaults.Options).GetProperty("apps");
        Assert.Equal("skipped", apps[0].GetProperty("status").GetString());
        Assert.Equal("installed", apps[1].GetProperty("status").GetString());
    }

    [Theory]
    [InlineData("server")]
    [InlineData("cloud")]
    [InlineData("container-publish-only")]
    [InlineData("container-publish-only-skipped")]
    public async Task Permission_completion_does_not_affect_generic_cloud_or_publish_only_packages(string kind)
    {
        using var directory = new TestDirectory();
        var path = await WriteAppAsync(directory.Path, SuperProviderId);
        var process = new FakeProcess();
        var target = kind switch
        {
            "cloud" => new TargetConnection { Environment = "Sandbox", Tenant = "tenant" },
            "container-publish-only" or "container-publish-only-skipped" => new TargetConnection { Container = "bc" },
            _ => new TargetConnection(),
        };
        var publisher = new FakePublisher
        {
            Apps = kind == "container-publish-only-skipped"
                ? [new(SuperProviderId, "Custom provider", "Publisher", "2.0.0.0")] : [],
        };
        var service = new AppService(new FixedTarget(target), publisher: publisher, processRunner: process,
            completePermissionBootstrap: (_, _) => throw new InvalidOperationException("Unexpected container bootstrap completion."));
        var request = Request();
        request.Paths = [path];
        if (kind.StartsWith("container-publish-only", StringComparison.Ordinal)) request.Flags.Add("no-install");
        if (kind == "container-publish-only-skipped") request.Flags.Add("skip-installed");
        var result = await service.RunAsync("publish", request);
        Assert.Equal(0, result.ExitCode);
        Assert.Empty(process.Calls);
    }

    [Theory]
    [InlineData("UserPassword")]
    [InlineData("Windows")]
    public async Task Onprem_list_uses_automation_http_and_target_authentication_without_remoting(string authentication)
    {
        var seen = new List<(Uri Uri, string? Authorization)>();
        var http = new HttpClient(new FakeHttp(message =>
        {
            seen.Add((message.RequestUri!, message.Headers.Authorization?.ToString()));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(message.RequestUri!.AbsolutePath.EndsWith("/companies", StringComparison.Ordinal)
                    ? """{"value":[{"id":"aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa","name":"Company"}]}"""
                    : $$"""{"value":[{"packageId":"bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb","id":"{{FirstId}}","displayName":"Foundation","publisher":"Publisher","versionMajor":2,"versionMinor":1,"versionBuild":3,"versionRevision":4,"scope":0,"isInstalled":true}]}"""),
            });
        }));
        var target = new TargetConnection
        {
            Server = "https://bc.contoso.example", ServerInstance = "BC Custom", OdataPort = 7148,
            Authentication = authentication, Username = "admin", Password = "secret from env",
        };
        var process = new FakeProcess();
        var service = new AppService(new FixedTarget(target), processRunner: process, httpClient: http);
        var result = await service.RunAsync("list", Request(("company", "Company")));
        var entry = Assert.Single(Assert.IsAssignableFrom<IReadOnlyList<AppListEntry>>(result.Value));
        Assert.Equal(FirstId, entry.Id);
        Assert.Equal("Foundation", entry.Name);
        Assert.Equal("2.1.3.4", entry.Version);
        Assert.Equal("Global", entry.Scope);
        Assert.True(entry.Installed);
        Assert.Equal(2, seen.Count);
        Assert.Equal("https://bc.contoso.example:7148/BC%20Custom/api/microsoft/automation/v2.0/companies", seen[0].Uri.AbsoluteUri);
        Assert.Equal("https://bc.contoso.example:7148/BC%20Custom/api/microsoft/automation/v2.0/companies(aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa)/extensions", seen[1].Uri.AbsoluteUri);
        foreach (var call in seen)
        {
            Assert.Equal(authentication == "UserPassword"
                ? "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("admin:secret from env")) : null,
                call.Authorization);
            Assert.DoesNotContain("secret", call.Uri.AbsoluteUri, StringComparison.Ordinal);
        }
        Assert.Empty(process.Calls);
    }

    [Theory]
    [InlineData(true, "skipped")]
    [InlineData(false, "installed")]
    public async Task Generic_onprem_publish_uses_http_preflight_then_altool_without_management(bool skipInstalled, string expectedStatus)
    {
        using var directory = new TestDirectory();
        var path = await WriteAppAsync(directory.Path, FirstId);
        var http = new HttpClient(new FakeHttp(message => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(message.RequestUri!.AbsolutePath.EndsWith("/companies", StringComparison.Ordinal)
                ? """{"value":[{"id":"aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa","name":"Company"}]}"""
                : $$"""{"value":[{"id":"{{FirstId}}","displayName":"App","publisher":"Publisher","versionMajor":2,"versionMinor":0,"versionBuild":0,"versionRevision":0,"isInstalled":true}]}"""),
        })));
        var process = new FakeProcess();
        var tool = new FakeTool();
        var target = new TargetConnection
        {
            Server = "http://remote.example", Authentication = "UserPassword", Username = "admin", Password = "secret",
        };
        var service = new AppService(new FixedTarget(target), tool, processRunner: process, httpClient: http);
        var request = Request();
        request.Paths = [path];
        if (skipInstalled) request.Flags.Add("skip-installed");
        var result = await service.RunAsync("publish", request);
        Assert.Equal(0, result.ExitCode);
        var entry = JsonSerializer.SerializeToElement(result.Value, JsonDefaults.Options).GetProperty("apps")[0];
        Assert.Equal(expectedStatus, entry.GetProperty("status").GetString());
        Assert.Empty(process.Calls);
        if (skipInstalled) Assert.Empty(tool.Calls);
        else
        {
            var call = Assert.Single(tool.Calls);
            Assert.Equal("publishapp", call.Command);
            Assert.Equal([path, "--schemaupdatemode", "Synchronize"], call.Arguments);
        }
    }

    [Fact]
    public async Task Unavailable_onprem_api_fails_before_publish_with_capability_guidance_and_no_secret_echo()
    {
        using var directory = new TestDirectory();
        var path = await WriteAppAsync(directory.Path, FirstId);
        var http = new HttpClient(new FakeHttp(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)
        {
            Content = new StringContent("debug response echoed hidden-password"),
        })));
        var tool = new FakeTool();
        var service = new AppService(new FixedTarget(new TargetConnection
        {
            Server = "http://remote.example", Username = "admin", Password = "hidden-password",
        }), tool, httpClient: http);
        var request = Request();
        request.Paths = [path];
        var error = await Assert.ThrowsAsync<BcDevEnvException>(() => service.RunAsync("publish", request));
        Assert.Contains("Automation API", error.Message, StringComparison.Ordinal);
        Assert.Contains("--odata-port", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("hidden-password", error.Message, StringComparison.Ordinal);
        Assert.Empty(tool.Calls);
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

    private static async Task<string> WriteAppAsync(string directory, string id, string? dependency = null,
        string? manifest = null)
    {
        var path = System.IO.Path.Combine(directory, id + ".app");
        using var payload = new MemoryStream();
        using (var zip = new ZipArchive(payload, ZipArchiveMode.Create, leaveOpen: true))
        {
            var entry = zip.CreateEntry("NavxManifest.xml");
            await using var content = entry.Open();
            var xml = manifest ?? $$"""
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

    private static async Task WriteManagementModulesAsync(string directory, string body)
    {
        await File.WriteAllTextAsync(System.IO.Path.Combine(directory, "Microsoft.BusinessCentral.Management.psd1"),
            "@{ModuleVersion='1.0.0';GUID='0b2c8f44-4d76-4f36-96b0-446f242a089e';FunctionsToExport=@()}");
        await File.WriteAllTextAsync(System.IO.Path.Combine(directory, "Microsoft.BusinessCentral.Apps.Management.psd1"),
            "@{RootModule='Apps.psm1';ModuleVersion='1.0.0';GUID='94035e20-76ae-4369-af9c-8c6d918c3df5';FunctionsToExport=@('Get-NAVAppInfo')}");
        await File.WriteAllTextAsync(System.IO.Path.Combine(directory, "Apps.psm1"), """
            function Get-NAVAppInfo {
                [CmdletBinding(DefaultParameterSetName='Properties')]
                param(
                    [Parameter(Mandatory)][string]$ServerInstance,
                    [Parameter(Mandatory,ParameterSetName='TenantSpecificProperties')][string]$Tenant,
                    [Parameter(ParameterSetName='TenantSpecificProperties')][switch]$TenantSpecificProperties
                )
                if($Tenant -ne 'default' -or -not $TenantSpecificProperties){throw 'Expected explicit default tenant with tenant-specific properties'}
            """ + Environment.NewLine + body + Environment.NewLine +
            "}\nExport-ModuleMember -Function Get-NAVAppInfo");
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
        public Action<string>? OnPublish { get; init; }
        public Task<IReadOnlyList<AppDescriptor>> ListAsync(TargetConnection target, CommandRequest request)
        {
            ListCalls++;
            return Task.FromResult(Apps);
        }
        public Task PublishAsync(string appPath, TargetConnection target, CommandRequest request)
        {
            Published.Add(appPath);
            OnPublish?.Invoke(appPath);
            return Fail ? Task.FromException(new BcDevEnvException("Publishing failed.")) : Task.CompletedTask;
        }
    }

    private sealed class FakeProcess : IProcessRunner
    {
        public ProcessResult Result { get; init; } = new(0, "", "");
        public Func<string, IReadOnlyList<string>, ProcessResult>? Respond { get; init; }
        public List<(string Executable, IReadOnlyList<string> Arguments, IReadOnlyDictionary<string, string?>? Environment)> Calls { get; } = [];
        public Task<ProcessResult> RunAsync(string executable, IReadOnlyList<string> arguments, CancellationToken cancellationToken,
            IReadOnlyDictionary<string, string?>? environment = null, string? workingDirectory = null, string? standardInput = null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Calls.Add((executable, arguments.ToArray(), environment));
            return Task.FromResult(Respond?.Invoke(executable, arguments) ?? Result);
        }
    }

    private sealed class FakeTool : IAlToolService
    {
        public List<(string Command, IReadOnlyList<string> Arguments)> Calls { get; } = [];
        public ProcessResult Result { get; init; } = new(0, "", "");
        public Task<string> AcquireAsync(CommandRequest request) => Task.FromResult("altool.dll");
        public Task<ProcessResult> RunAsync(string command, IReadOnlyList<string> arguments,
            TargetConnection target, CommandRequest request)
        {
            Calls.Add((command, arguments.ToArray()));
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
