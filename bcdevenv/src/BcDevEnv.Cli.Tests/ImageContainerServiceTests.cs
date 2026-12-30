using System.Net;
using System.IO.Compression;
using System.Text.Json;
using BcDevEnv.Cli.Infra;
using BcDevEnv.Cli.Commands;
using BcDevEnv.Cli.Nav;
using BcDevEnv.Cli.V2;
using Xunit;

namespace BcDevEnv.Cli.Tests;

public sealed class ImageContainerServiceTests
{
    [Theory]
    [InlineData("SQL", "Login failed for user")]
    [InlineData("web endpoint", "HTTP 500")]
    [InlineData("developer endpoint", "HTTP 404")]
    public async Task Readiness_timeout_preserves_the_last_component_and_probe_exception(string component, string error)
    {
        var runner = new FakeRunner((_, arguments, _) => arguments[0] == "inspect"
            ? new(0, "true", "")
            : new(1, $"Readiness failed: {component}", error));
        var service = new ContainerService(runner, delay: (_, _) => throw new OperationCanceledException());
        var exception = await Assert.ThrowsAsync<BcDevEnvException>(() =>
            service.WaitForReadyAsync("bc", TimeSpan.FromSeconds(1), CancellationToken.None));
        Assert.Contains("Last readiness probe", exception.Message);
        Assert.Contains(component, exception.Message);
        Assert.Contains(error, exception.Message);
    }

    [Theory]
    [InlineData(401, "Microsoft-HTTPAPI/2.0", "", true)]
    [InlineData(401, "Microsoft-Dynamics-Nav", "{\"password\":\"Never-log-this\",\"access_token\":\"Never-log-token\"}", true)]
    [InlineData(404, "Microsoft-Dynamics-Nav", "{\"Message\":\"No published package matches the provided arguments.\"}", true)]
    [InlineData(404, "Microsoft-HTTPAPI/2.0", "<html><body>Not Found</body></html>", false)]
    [InlineData(404, "Microsoft-HTTPAPI/2.0", "{\"Message\":\"No published package matches the provided arguments.\"}", true)]
    [InlineData(404, "Microsoft-Dynamics-Nav", "{\"Message\":\"Not Found\"}", false)]
    [InlineData(405, "Microsoft-Dynamics-Nav", "Method not allowed", false)]
    [InlineData(500, "Microsoft-Dynamics-Nav", "Server failed", false)]
    [InlineData(503, "Microsoft-Dynamics-Nav", "oversized", false)]
    public async Task Developer_readiness_uses_GET_symbols_lookup_and_rejects_generic_route_failures(
        int statusCode, string server, string body, bool ready)
    {
        if (body == "oversized") body = "Service unavailable " + new string('x', 5000) + "Unread-body-tail";
        var definitions = ReadContainerFunctions("Test-Ready.ps1", "Get-HttpFailureDetails", "Get-DeveloperHttpDetails",
            "Test-HttpEndpoint", "Test-DeveloperEndpoint");
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var stopOnTimeout = timeout.Token.Register(listener.Stop);
        // The embedded probe blocks synchronously; do not queue its HTTP server on the same thread pool.
        var response = Task.Factory.StartNew(() =>
        {
            while (true)
            {
                timeout.Token.ThrowIfCancellationRequested();
                using var client = listener.AcceptTcpClient();
                using var closeOnTimeout = timeout.Token.Register(client.Dispose);
                using var stream = client.GetStream();
                stream.ReadTimeout = 20000;
                stream.WriteTimeout = 20000;
                using var reader = new StreamReader(stream, System.Text.Encoding.ASCII, leaveOpen: true);
                var request = reader.ReadLine();
                // A connection closed before sending any bytes is not an HTTP request.
                if (request is null) continue;
                var requestParts = request.Split(' ');
                if (requestParts.Length != 3)
                    throw new InvalidDataException($"Malformed loopback HTTP request: {request}");
                string? header;
                do
                {
                    header = reader.ReadLine();
                    if (header is null) throw new InvalidDataException($"Truncated loopback HTTP request: {request}");
                } while (header.Length != 0);
                const string expectedPath = "/BC/dev/packages?publisher=Microsoft&appName=System&versionText=0.0.0.0&tenant=default";
                var correctRoute = requestParts[0] == "GET" && requestParts[1] == expectedPath;
                var actualStatus = correctRoute ? statusCode : 404;
                var bytes = System.Text.Encoding.UTF8.GetBytes(correctRoute ? body : "<html>Not Found</html>");
                stream.Write(System.Text.Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 {actualStatus} Probe\r\nServer: {server}\r\nWWW-Authenticate: Basic realm=\"BC\"\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n\r\n"));
                stream.Write(bytes);
                return request;
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        try
        {
            using var runspace = new NavRunspace();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            using (var abandoned = new System.Net.Sockets.TcpClient())
                await abandoned.ConnectAsync(IPAddress.Loopback, port, timeout.Token);
            var result = runspace.InvokeScalar(definitions +
                $"\ntry {{ Test-DeveloperEndpoint -Port {port} }} catch {{ $_.Exception.Message }}")?.ToString() ?? "";
            Assert.StartsWith(ready ? $"developer endpoint HTTP {statusCode};" : $"developer endpoint returned HTTP {statusCode};", result);
            Assert.Contains($"url=http://localhost:{port}/BC/dev/packages?", result);
            Assert.Contains($"Server={server}", result);
            Assert.Contains($"bodyBytes={Math.Min(2048, System.Text.Encoding.UTF8.GetByteCount(body))}", result);
            Assert.DoesNotContain("Never-log-this", result);
            Assert.DoesNotContain("Never-log-token", result);
            Assert.DoesNotContain("Unread-body-tail", result);
            Assert.True(result.Length < 2600);
            if (server == "Microsoft-HTTPAPI/2.0" && !(ready && statusCode == 404))
                Assert.Contains("origin=HTTP.sys", result);
            if (ready && statusCode == 404) Assert.Contains("origin=BC package handler", result);
            Assert.Equal("GET /BC/dev/packages?publisher=Microsoft&appName=System&versionText=0.0.0.0&tenant=default HTTP/1.1", await response);
        }
        finally
        {
            var serverFinishedBeforeCleanup = response.IsCompleted;
            timeout.Cancel();
            listener.Stop();
            try { await response; }
            catch (OperationCanceledException) when (!serverFinishedBeforeCleanup && timeout.IsCancellationRequested) { }
            catch (System.Net.Sockets.SocketException) when (!serverFinishedBeforeCleanup && timeout.IsCancellationRequested) { }
            catch (IOException) when (!serverFinishedBeforeCleanup && timeout.IsCancellationRequested) { }
        }
    }

    [Fact]
    public void Developer_readiness_rejects_an_unreachable_listener()
    {
        var definitions = ReadContainerFunctions("Test-Ready.ps1", "Get-HttpFailureDetails", "Get-DeveloperHttpDetails",
            "Test-HttpEndpoint", "Test-DeveloperEndpoint");
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        using var runspace = new NavRunspace();
        var result = runspace.InvokeScalar(definitions +
            $"\ntry {{ Test-DeveloperEndpoint -Port {port} }} catch {{ $_.Exception.Message }}")?.ToString() ?? "";
        Assert.Contains("developer endpoint transport failed", result);
        Assert.Contains($":{port}/BC/dev/packages?publisher=Microsoft", result);
    }

    [Fact]
    public async Task Web_failure_reports_the_HTTP_error_body_without_HTML_style_noise_or_unbounded_output()
    {
        var definitions = ReadContainerFunctions("Test-Ready.ps1", "Get-HttpFailureDetails", "Test-HttpEndpoint");
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var response = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync(timeout.Token);
            await using var stream = client.GetStream();
            using var reader = new StreamReader(stream, System.Text.Encoding.ASCII, leaveOpen: true);
            while (!string.IsNullOrEmpty(await reader.ReadLineAsync(timeout.Token))) { }
            var body = "<html><style>" + new string('x', 8000) +
                "</style><body><h1>HTTP Error 500.19</h1><p>0x80070005: Access is denied &amp; configuration unreadable</p>" +
                new string('y', 18000) + "</body></html>";
            var bytes = System.Text.Encoding.UTF8.GetBytes(body);
            await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes(
                $"HTTP/1.1 500 Internal Server Error\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n\r\n"), timeout.Token);
            await stream.WriteAsync(bytes, timeout.Token);
        });
        try
        {
            using var runspace = new NavRunspace();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var error = runspace.InvokeScalar(definitions +
                $"\ntry {{ Test-HttpEndpoint 'web endpoint' 'http://127.0.0.1:{port}/BC/' }} catch {{ $_.Exception.Message }}")?.ToString() ?? "";
            Assert.Contains("HTTP Error 500.19", error);
            Assert.Contains("0x80070005", error);
            Assert.Contains("denied & configuration", error);
            Assert.DoesNotContain(new string('x', 100), error);
            Assert.True(error.Length < 1300);
        }
        finally
        {
            timeout.Cancel();
            listener.Stop();
            try { await response; }
            catch (OperationCanceledException) { }
            catch (System.Net.Sockets.SocketException) { }
            catch (IOException) { }
        }
    }

    [Fact]
    public void Web_content_prepares_writable_native_resource_folders_and_preserves_hosting_settings_idempotently()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var files = new Scratch();
        var directory = files.Directory("WebPublish");
        files.Write(@"WebPublish\web.config",
            "<configuration><system.webServer><aspNetCore processPath=\".\\Prod.Client.WebCoreApp.exe\" " +
            "requestTimeout=\"12:00:00\" hostingModel=\"OutOfProcess\" stdoutLogEnabled=\"false\" stdoutLogFile=\".\\logs\\stdout\">" +
            "<environmentVariables><environmentVariable name=\"ASPNETCORE_ENVIRONMENT\" value=\"Production\" /></environmentVariables>" +
            "</aspNetCore></system.webServer></configuration>");
        var definitions = ReadContainerFunctions("Start-WebClient.ps1", "Initialize-WebClientContent", "Enable-WebClientStartupLog");
        var path = directory.Replace("'", "''");
        var command = definitions + $"\nInitialize-WebClientContent '{path}'; Enable-WebClientStartupLog '{path}\\web.config'";
        using var runspace = new NavRunspace();
        runspace.InvokeScalar(command);
        foreach (var relative in new[] { @"wwwroot\Resources\ExtractedResources", @"wwwroot\Thumbnails", @"wwwroot\Reports", "logs" })
        {
            var folder = new DirectoryInfo(Path.Combine(directory, relative));
            Assert.True(folder.Exists);
            var rules = System.IO.FileSystemAclExtensions.GetAccessControl(folder).GetAccessRules(true, true,
                typeof(System.Security.Principal.SecurityIdentifier)).Cast<System.Security.AccessControl.FileSystemAccessRule>();
            Assert.Contains(rules, rule => OperatingSystem.IsWindows() && rule.IdentityReference.Value == "S-1-5-20" &&
                rule.AccessControlType == System.Security.AccessControl.AccessControlType.Allow &&
                (rule.FileSystemRights & System.Security.AccessControl.FileSystemRights.Modify) ==
                    System.Security.AccessControl.FileSystemRights.Modify);
        }
        var configPath = Path.Combine(directory, "web.config");
        var configuration = System.Xml.Linq.XDocument.Load(configPath);
        var hosting = configuration.Descendants("aspNetCore").Single();
        Assert.Equal(@".\Prod.Client.WebCoreApp.exe", hosting.Attribute("processPath")?.Value);
        Assert.Equal("OutOfProcess", hosting.Attribute("hostingModel")?.Value);
        Assert.Equal("12:00:00", hosting.Attribute("requestTimeout")?.Value);
        Assert.Equal("Production", hosting.Descendants("environmentVariable").Single().Attribute("value")?.Value);
        Assert.Equal("true", hosting.Attribute("stdoutLogEnabled")?.Value);
        Assert.Equal(@".\logs\stdout", hosting.Attribute("stdoutLogFile")?.Value);
        var unchanged = new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(configPath, unchanged);
        runspace.InvokeScalar(command);
        Assert.Equal(unchanged, File.GetLastWriteTimeUtc(configPath));
    }

    [Theory]
    [InlineData("<appSettings><add key=\"ServicesCertificateThumbprint\" value=\"\" /></appSettings>", "ServicesCertificateThumbprint")]
    [InlineData("<appSettings><add key=\"ClientServicesCertificateThumbprint\" value=\"\" /></appSettings>", "ClientServicesCertificateThumbprint")]
    public void Authentication_certificate_uses_the_actual_platform_key_not_an_unrecognized_legacy_setting(string configuration, string expectedKey)
    {
        using var files = new Scratch();
        files.Write("CustomSettings.config", configuration);
        var calls = new List<(string Key, string Value)>();
        var configure = typeof(ProvisionCommand).GetMethod("ConfigureServiceCertificate",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(configure);
        configure.Invoke(null, [Path.Combine(files.Root, "CustomSettings.config"), "ABCD",
            new Action<string, string>((key, value) => calls.Add((key, value)))]);
        Assert.Equal((expectedKey, "ABCD"), Assert.Single(calls));
    }

    [Fact]
    public void Ancm_diagnostics_capture_bounded_startup_error_and_tail_without_loading_IIS()
    {
        using var files = new Scratch();
        var directory = files.Directory("WebPublish");
        files.Write(@"WebPublish\web.config",
            "<configuration><system.webServer><aspNetCore processPath=\".\\Prod.Client.WebCoreApp.exe\" " +
            "hostingModel=\"OutOfProcess\" stdoutLogEnabled=\"true\" /></system.webServer></configuration>");
        files.Write(@"WebPublish\logs\stdout_123.log", "Startup failed: permission denied\n" +
            string.Join("\n", Enumerable.Repeat(new string('x', 200), 100)) + "\nUnhandled authentication certificate exception");
        var definitions = ReadContainerFunctions("Test-Ready.ps1", "Write-WebClientStartupDiagnostics");
        using var runspace = new NavRunspace();
        var output = runspace.InvokeScalar(definitions +
            $"\nWrite-WebClientStartupDiagnostics '{directory.Replace("'", "''")}' | Out-String")?.ToString() ?? "";
        Assert.Contains("Prod.Client.WebCoreApp.exe", output);
        Assert.Contains("stdout_123.log", output);
        Assert.Contains("Startup failed: permission denied", output);
        Assert.Contains("Unhandled authentication certificate exception", output);
        Assert.True(output.Length < 1600);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Pre_configuration_web_diagnostic_is_one_shot_redacted_and_cannot_bypass_post_configuration_health(bool throws)
    {
        const string password = "Web-diagnostic-secret-123!";
        var variable = "BCDEVENV_TEST_PASSWORD_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(variable, password);
        try
        {
            var messages = new List<string>();
            var runner = new FakeRunner((_, arguments, _) =>
            {
                if (arguments[0] == "create")
                    File.WriteAllText(arguments[arguments.ToList().IndexOf("--cidfile") + 1], "new-id");
                if (arguments.Contains("-WebOnly"))
                {
                    if (throws) throw new BcDevEnvException("HTTP 500 before configuration: " + password);
                    return new(1, "HTTP 500 before configuration: " + password, "");
                }
                if (arguments.Contains(@"C:\bcdevenv\Test-Ready.ps1") && !arguments.Contains("-ServicesOnly"))
                    return new(1, "web endpoint HTTP 500 after configuration", "");
                return new(0, arguments[0] == "info" ? "windows" : arguments[0] == "inspect" ? "true" : "", "");
            });
            var request = new CommandRequest();
            request.Values["image"] = ["image"];
            request.Values["password-env"] = [variable];
            var service = new ContainerService(runner, delay: (_, _) => throw new OperationCanceledException(), log: messages.Add);
            var exception = await Assert.ThrowsAsync<BcDevEnvException>(() => service.RunAsync("create", request));
            Assert.Contains("HTTP 500 after configuration", exception.Message);
            Assert.DoesNotContain(password, exception.Message);
            Assert.Single(runner.Calls, call => call.Arguments.Contains("-WebOnly"));
            var diagnosticIndex = runner.Calls.FindIndex(call => call.Arguments.Contains("-WebOnly"));
            var configurationIndex = runner.Calls.FindIndex(call => call.Arguments.Contains("--configure"));
            var healthIndex = runner.Calls.FindIndex(call => call.Arguments.Contains(@"C:\bcdevenv\Test-Ready.ps1") &&
                !call.Arguments.Contains("-ServicesOnly") && !call.Arguments.Contains("-WebOnly"));
            Assert.True(diagnosticIndex < configurationIndex && configurationIndex < healthIndex);
            Assert.Single(messages);
            Assert.Contains("[REDACTED]", messages[0]);
            Assert.DoesNotContain(password, messages[0]);
            Assert.Contains(runner.Calls, call => call.Arguments.SequenceEqual(new[] { "rm", "--force", "new-id" }));
        }
        finally { Environment.SetEnvironmentVariable(variable, null); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Permission_completion_waits_for_readiness_only_when_restored(bool restored)
    {
        var runner = new FakeRunner((_, arguments, input) =>
        {
            Assert.Null(input);
            if (arguments.Contains("--complete-permission-bootstrap"))
                return new(0, JsonSerializer.Serialize(new { restored, modern = true }), "");
            return new(0, arguments[0] == "inspect" ? "true" : "", "");
        });

        await new ContainerService(runner).CompletePermissionBootstrapAsync("bc", "BC", true, CancellationToken.None);

        Assert.Contains("--require-modern-permissions", runner.Calls[0].Arguments);
        Assert.Equal(restored ? 3 : 1, runner.Calls.Count);
        if (restored)
            Assert.Contains(@"C:\bcdevenv\Test-Ready.ps1", runner.Calls[^1].Arguments);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("not-json")]
    [InlineData("{\"restored\":\"false\",\"modern\":true}")]
    [InlineData("{\"restored\":false,\"modern\":true,\"extra\":1}")]
    [InlineData("{\"restored\":false,\"restored\":false,\"modern\":true}")]
    [InlineData("{\"restored\":false,\"modern\":false}")]
    public async Task Permission_completion_rejects_invalid_or_nonmodern_results_before_tests(string result)
    {
        var runner = new FakeRunner((_, _, _) => new(0, result, ""));
        await Assert.ThrowsAsync<BcDevEnvException>(() => new ContainerService(runner).CompletePermissionBootstrapAsync(
            "bc", "BC", true, CancellationToken.None));
        Assert.Single(runner.Calls);
    }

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
        files.Write(@"platform\Cronus.bclicense", "license");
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
        Assert.Contains(runner.StreamingCalls, call => call.Executable == "docker" && call.Arguments[0] == "build");
        Assert.DoesNotContain(runner.StreamingCalls, call => call.Arguments[0] == "info");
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
    public async Task Docker_failure_preserves_bounded_both_streams_and_redacts_known_passwords()
    {
        const string password = "Quoted\"/&-Secret!";
        var runner = new FakeRunner((_, _, _) => new(7,
            new string('x', 20000) + "\n{\"error\":\"SUPER restoration failed\"}\n" + password + "\n" +
                JsonSerializer.Serialize(password)[1..^1],
            new string('y', 20000) + "\n" + Uri.EscapeDataString(password) + "\nNative permission command failed"));
        var error = await Assert.ThrowsAsync<BcDevEnvException>(() =>
            new DockerClient(runner).RunAsync(["exec", "bc", "provision", "--complete-permission-bootstrap"],
                CancellationToken.None, password: password));
        Assert.Contains("exit 7", error.Message);
        Assert.Contains("{\"error\":\"SUPER restoration failed\"}", error.Message);
        Assert.Contains("Native permission command failed", error.Message);
        Assert.Contains("truncated", error.Message);
        Assert.Contains("[REDACTED]", error.Message);
        Assert.DoesNotContain(password, error.Message);
        Assert.DoesNotContain(JsonSerializer.Serialize(password)[1..^1], error.Message);
        Assert.DoesNotContain(Uri.EscapeDataString(password), error.Message);
        Assert.True(error.Message.Length < 17000);
    }

    [Fact]
    public async Task Docker_failure_with_secret_stdin_keeps_output_suppressed_and_reports_exit_code()
    {
        const string secret = "Never-log-secret-stdin";
        var runner = new FakeRunner((_, _, input) =>
        {
            Assert.Equal(secret, input);
            return new(9, secret, secret);
        });
        var error = await Assert.ThrowsAsync<BcDevEnvException>(() =>
            new DockerClient(runner).RunAsync(["exec", "bc", "configure"], CancellationToken.None, input: secret));
        Assert.Contains("exit 9", error.Message);
        Assert.Contains("suppressed", error.Message);
        Assert.DoesNotContain(secret, error.Message);
    }

    [Fact]
    public async Task Configuration_failure_preserves_actionable_output_and_redacts_all_known_password_forms()
    {
        const string password = "Quoted\"/&-Password-123!";
        var jsonPassword = JsonSerializer.Serialize(password)[1..^1];
        var urlPassword = Uri.EscapeDataString(password);
        var input = JsonSerializer.Serialize(new { username = "admin", password });
        var runner = new FakeRunner((_, args, stdin) =>
        {
            Assert.Equal(input, stdin);
            Assert.DoesNotContain(password, string.Join(' ', args));
            return new(1, new string('x', 20000) + "\nUser setup started\n" + password + "\n" + jsonPassword,
                "\n" + urlPassword + "\nNew-NAVServerUser failed: actionable management error");
        });
        var exception = await Assert.ThrowsAsync<BcDevEnvException>(() => new DockerClient(runner).ConfigureAsync(
            ["exec", "--interactive", "bc", @"C:\Program Files\dotnet\dotnet.exe", @"C:\bcdevenv\cli\bcdevenv.dll",
                "provision", "--configure", "--password-stdin"], CancellationToken.None, input, password));
        Assert.Contains("User setup started", exception.Message);
        Assert.Contains("actionable management error", exception.Message);
        Assert.Contains("[REDACTED]", exception.Message);
        Assert.Contains("truncated", exception.Message);
        Assert.True(exception.Message.Length < 17000);
        Assert.DoesNotContain(password, exception.ToString());
        Assert.DoesNotContain(jsonPassword, exception.ToString());
        Assert.DoesNotContain(urlPassword, exception.ToString());
    }

    [Fact]
    public void Web_startup_accepts_the_actual_BC30_web_core_application_layout()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var files = new Scratch();
        var webRoot = files.Directory("WebClient");
        files.Write(@"WebClient\WebPublish\Prod.Client.WebCoreApp.exe", "");
        files.Write(@"WebClient\WebPublish\navsettings.json", "{}");
        var runner = new FakeRunner((_, _, _) => new(0, "", ""));
        using var web = new WebClientService(webRoot, runner);
        web.Start("BC", "UserPassword");
        Assert.Single(runner.Calls);
        var windowsPowerShell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0");
        Assert.Equal(Path.Combine(windowsPowerShell, "powershell.exe"), runner.Calls[0].Executable);
        var environment = Assert.IsAssignableFrom<IReadOnlyDictionary<string, string?>>(runner.Environments[0]);
        Assert.Single(environment);
        Assert.Equal(Path.Combine(windowsPowerShell, "Modules"), environment["PSModulePath"]);
        using var settings = JsonDocument.Parse(File.ReadAllText(Path.Combine(webRoot, "WebPublish", "navsettings.json")));
        Assert.Equal("BC", settings.RootElement.GetProperty("NAVWebSettings").GetProperty("ServerInstance").GetString());
        Assert.True(settings.RootElement.GetProperty("NAVWebSettings").GetProperty("AuthenticateServer").GetBoolean());
        Assert.False(settings.RootElement.GetProperty("NAVWebSettings").TryGetProperty("ClientServicesCertificateValidationEnabled", out _));
        var settingsFile = Path.Combine(webRoot, "WebPublish", "navsettings.json");
        var unchanged = new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(settingsFile, unchanged);
        web.Start("BC", "UserPassword");
        Assert.Equal(unchanged, File.GetLastWriteTimeUtc(settingsFile));
    }

    [Theory]
    [InlineData("Start-WebClient.ps1")]
    [InlineData("Test-Ready.ps1")]
    public async Task Native_Windows_PowerShell_isolates_security_and_diagnostics_from_inherited_incompatible_modules(string fileName)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var files = new Scratch();
        var modules = files.Directory("incompatible-modules");
        files.Write(@"incompatible-modules\Microsoft.PowerShell.Security\Microsoft.PowerShell.Security.psd1",
            "@{ RootModule='Microsoft.PowerShell.Security.psm1'; ModuleVersion='99.0'; PowerShellVersion='99.0'; FunctionsToExport=@('Get-Acl') }");
        files.Write(@"incompatible-modules\Microsoft.PowerShell.Security\Microsoft.PowerShell.Security.psm1",
            "function Get-Acl { throw 'Incompatible SDK module selected' }");
        var definitions = ReadContainerFunctions(fileName, "Initialize-NativeWindowsPowerShellModules");
        var windowsPowerShell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var result = await new BcDevEnv.Cli.V2.ProcessRunner().RunAsync(Path.Combine(windowsPowerShell, "powershell.exe"),
            ["-NoProfile", "-ExecutionPolicy", "Bypass", "-Command",
                "$ErrorActionPreference='Stop'; $env:PSModulePath='" + modules.Replace("'", "''") + "'; " + definitions +
                "\nInitialize-NativeWindowsPowerShellModules; 'NativePSHome=' + $PSHOME; " +
                "(Get-Command Get-Acl).ModuleName; (Get-Command Get-WinEvent).ModuleName; " +
                "(Get-Module Microsoft.PowerShell.Security).Path; (Get-Module Microsoft.PowerShell.Diagnostics).Path"],
            timeout.Token, environment: new Dictionary<string, string?> { ["PSModulePath"] = modules });
        Assert.True(result.ExitCode == 0, result.StandardError);
        var homeLine = Assert.Single(result.StandardOutput.Split('\n').Select(line => line.Trim()),
            line => line.StartsWith("NativePSHome=", StringComparison.Ordinal));
        var nativeHome = homeLine["NativePSHome=".Length..];
        var windowsRoot = Environment.GetEnvironmentVariable("SystemRoot")!;
        Assert.Contains(new[]
        {
            Path.Combine(windowsRoot, "System32", "WindowsPowerShell", "v1.0"),
            Path.Combine(windowsRoot, "SysWOW64", "WindowsPowerShell", "v1.0"),
        }, allowed => string.Equals(allowed, nativeHome, StringComparison.OrdinalIgnoreCase));
        Assert.Contains(Path.Combine(nativeHome, "Modules", "Microsoft.PowerShell.Security"), result.StandardOutput, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(Path.Combine(nativeHome, "Modules", "Microsoft.PowerShell.Diagnostics"), result.StandardOutput, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(modules, result.StandardOutput, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Failed_startup_captures_bounded_redacted_logs_before_removing_owned_container()
    {
        var variable = "BCDEVENV_TEST_PASSWORD_" + Guid.NewGuid().ToString("N");
        const string password = "Startup-secret-123!";
        Environment.SetEnvironmentVariable(variable, password);
        try
        {
            var runner = new FakeRunner((_, args, _) =>
            {
                if (args[0] == "create")
                    File.WriteAllText(args[args.ToList().IndexOf("--cidfile") + 1], "owned-id");
                if (args[0] == "info") return new(0, "windows", "");
                if (args[0] == "inspect") return new(0, "false", "");
                if (args[0] == "logs")
                    return new(0, new string('x', 20000) + "\nIIS startup failed", "\nPassword=" + password);
                return new(0, "", "");
            });
            var request = new CommandRequest();
            request.Values["image"] = ["image"];
            request.Values["name"] = ["bc-failed"];
            request.Values["password-env"] = [variable];
            var exception = await Assert.ThrowsAsync<BcDevEnvException>(() => new ContainerService(runner).RunAsync("create", request));
            Assert.Contains("exited before", exception.Message);
            Assert.Contains("captured before cleanup", exception.Message);
            Assert.Contains("IIS startup failed", exception.Message);
            Assert.Contains("[REDACTED]", exception.Message);
            Assert.DoesNotContain(password, exception.ToString());
            Assert.True(exception.Message.Length < 17000);
            var logIndex = runner.Calls.FindIndex(call => call.Arguments.SequenceEqual(new[] { "logs", "--tail", "100", "bc-failed" }));
            var removeIndex = runner.Calls.FindIndex(call => call.Arguments.SequenceEqual(new[] { "rm", "--force", "owned-id" }));
            Assert.True(logIndex >= 0 && removeIndex > logIndex);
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

    [Theory]
    [InlineData("platform")]
    [InlineData("w1")]
    public async Task Public_BC29_artifacts_use_artifact_version_not_numeric_platform_build(string suppliedLeaf)
    {
        using var files = new Scratch();
        const string root = "https://bcartifacts-exdbf9fwegejdqak.b02.azurefd.net/sandbox/29.2.59433.60533/";
        const string platform = "{\"country\":\"W1\",\"version\":\"29.2.59433.60533\",\"platform\":\"29.0.60488.0\"}";
        const string application = "{\"country\":\"W1\",\"database\":\"BusinessCentral-W1.bak\",\"version\":\"29.2.59433.60533\",\"platform\":\"29.0.60488.0\"}";
        var handler = new ArtifactMapHandler(new Dictionary<string, string>
        {
            [root + "platform"] = platform,
            [root + "w1"] = application,
        });
        var request = new CommandRequest();
        request.Values["artifact-url"] = [root + suppliedLeaf];
        request.Values["version"] = ["29.2.59433.60533"];
        request.Values["apps"] = ["System Application"];

        var artifact = await new ArtifactService(new HttpClient(handler), files.Directory("cache")).AcquireAsync(request);

        Assert.Equal("29.2.59433.60533", artifact.Version);
        Assert.Equal("w1", artifact.Country);
        Assert.NotEqual(artifact.Platform, artifact.Application);
        Assert.True(File.Exists(Path.Combine(artifact.Platform, "ServiceTier", "platform-marker")));
        Assert.True(File.Exists(Path.Combine(artifact.Application, "Applications", "application-marker")));
        Assert.Equal(new[] { root + suppliedLeaf, root + (suppliedLeaf == "platform" ? "w1" : "platform") }, handler.Urls);
        Assert.DoesNotContain(handler.Urls, url => url.Contains("29.0.60488.0", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Explicit_platform_country_is_neutral_and_resolves_the_requested_localized_application()
    {
        using var files = new Scratch();
        const string root = "https://artifacts.example/sandbox/29.2.59433.60533/";
        var handler = new ArtifactMapHandler(new Dictionary<string, string>
        {
            [root + "platform"] = "{\"country\":\"W1\",\"version\":\"29.2.59433.60533\"}",
            [root + "us"] = "{\"country\":\"US\",\"version\":\"29.2.59433.60533\"}",
        });
        var request = new CommandRequest();
        request.Values["artifact-url"] = [root + "platform"];
        request.Values["country"] = ["us"];
        request.Values["apps"] = ["all"];

        var artifact = await new ArtifactService(new HttpClient(handler), files.Directory("cache")).AcquireAsync(request);

        Assert.Equal("us", artifact.Country);
        Assert.Equal(new[] { root + "platform", root + "us" }, handler.Urls);
    }

    [Theory]
    [InlineData("version", "{\"country\":\"W1\",\"version\":\"29.1.59433.60533\",\"platform\":\"29.0.60488.0\"}")]
    [InlineData("country", "{\"country\":\"US\",\"version\":\"29.2.59433.60533\",\"platform\":\"29.0.60488.0\"}")]
    [InlineData("platform build", "{\"country\":\"W1\",\"version\":\"29.2.59433.60533\",\"platform\":\"29.0.60000.0\"}")]
    public async Task Explicit_platform_rejects_mismatched_application_artifact(string mismatch, string application)
    {
        using var files = new Scratch();
        const string root = "https://artifacts.example/sandbox/29.2.59433.60533/";
        var handler = new ArtifactMapHandler(new Dictionary<string, string>
        {
            [root + "platform"] = "{\"country\":\"W1\",\"version\":\"29.2.59433.60533\",\"platform\":\"29.0.60488.0\"}",
            [root + "w1"] = application,
        });
        var request = new CommandRequest();
        request.Values["artifact-url"] = [root + "platform"];
        request.Values["apps"] = ["all"];

        var error = await Assert.ThrowsAsync<BcDevEnvException>(() =>
            new ArtifactService(new HttpClient(handler), files.Directory("cache")).AcquireAsync(request));

        Assert.Contains(mismatch, error.Message);
        Assert.Contains("does not match", error.Message);
        Assert.Equal(new[] { root + "platform", root + "w1" }, handler.Urls);
    }

    [Fact]
    public async Task Application_manifest_can_reference_an_explicit_matching_platform_URL()
    {
        using var files = new Scratch();
        const string applicationUrl = "https://artifacts.example/custom/application.zip";
        const string platformUrl = "https://artifacts.example/custom/platform.zip";
        var handler = new ArtifactMapHandler(new Dictionary<string, string>
        {
            [applicationUrl] = "{\"country\":\"W1\",\"version\":\"29.2.59433.60533\",\"platform\":\"" + platformUrl + "\"}",
            [platformUrl] = "{\"country\":\"W1\",\"version\":\"29.2.59433.60533\"}",
        });
        var request = new CommandRequest();
        request.Values["artifact-url"] = [applicationUrl];
        request.Values["apps"] = ["all"];

        var artifact = await new ArtifactService(new HttpClient(handler), files.Directory("cache")).AcquireAsync(request);

        Assert.Equal("29.2.59433.60533", artifact.Version);
        Assert.Equal(new[] { applicationUrl, platformUrl }, handler.Urls);
    }

    [Fact]
    public async Task Explicit_platform_without_application_keeps_empty_builds_but_rejects_requested_apps()
    {
        using var files = new Scratch();
        var handler = new ArtifactHandler();
        var service = new ArtifactService(new HttpClient(handler), files.Directory("cache"));
        var request = new CommandRequest();
        request.Values["artifact-url"] = ["https://artifacts.example/platform/30.0.59099.0/platform"];
        var artifact = await service.AcquireAsync(request);
        Assert.Empty(Directory.EnumerateFiles(artifact.Application));
        request.Values["apps"] = ["all"];
        var error = await Assert.ThrowsAsync<BcDevEnvException>(() => service.AcquireAsync(request));
        Assert.Contains("must match the platform version", error.Message);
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

    private static string ReadContainerFunctions(string fileName, params string[] names)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "container", fileName)))
            directory = directory.Parent;
        Assert.NotNull(directory);
        var script = System.Management.Automation.Language.Parser.ParseFile(
            Path.Combine(directory!.FullName, "container", fileName), out _, out var errors);
        Assert.Empty(errors);
        var functions = script.FindAll(ast => ast is System.Management.Automation.Language.FunctionDefinitionAst function
            && names.Contains(function.Name, StringComparer.OrdinalIgnoreCase), false);
        Assert.Equal(names.Length, functions.Count());
        return string.Join(Environment.NewLine, functions.Select(function => function.Extent.Text));
    }

    private sealed class ArtifactMapHandler(IReadOnlyDictionary<string, string> manifests) : HttpMessageHandler
    {
        public List<string> Urls { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.AbsoluteUri;
            Urls.Add(url);
            if (!manifests.TryGetValue(url, out var manifest))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            using var stream = new MemoryStream();
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, true))
            {
                using (var writer = new StreamWriter(zip.CreateEntry("manifest.json").Open())) writer.Write(manifest);
                var platform = request.RequestUri.AbsolutePath.EndsWith("/platform", StringComparison.Ordinal);
                using var marker = new StreamWriter(zip.CreateEntry(platform ? "ServiceTier/platform-marker" : "Applications/application-marker").Open());
                marker.Write("content");
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(stream.ToArray()) });
        }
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
        public List<IReadOnlyDictionary<string, string?>?> Environments { get; } = [];
        public List<(string Executable, IReadOnlyList<string> Arguments)> StreamingCalls { get; } = [];
        public Task<ProcessResult> RunAsync(string executable, IReadOnlyList<string> arguments, CancellationToken cancellationToken,
            IReadOnlyDictionary<string, string?>? environment = null, string? workingDirectory = null, string? standardInput = null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Calls.Add((executable, arguments.ToArray()));
            Environments.Add(environment is null ? null : new Dictionary<string, string?>(environment));
            return Task.FromResult(run(executable, arguments, standardInput));
        }
        public async Task<ProcessResult> RunStreamingAsync(string executable, IReadOnlyList<string> arguments,
            CancellationToken cancellationToken, Action<string> progress,
            IReadOnlyDictionary<string, string?>? environment = null, string? workingDirectory = null, string? standardInput = null)
        {
            StreamingCalls.Add((executable, arguments.ToArray()));
            var result = await RunAsync(executable, arguments, cancellationToken, environment, workingDirectory, standardInput);
            foreach (var line in (result.StandardOutput + result.StandardError).Split('\n', StringSplitOptions.RemoveEmptyEntries))
                progress(line);
            return result;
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
        public Task<IReadOnlyList<AppDescriptor>> ReadAsync(string application, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<AppDescriptor>>([]);
        public Task<IReadOnlyList<AppDescriptor>> ReadFilesAsync(IReadOnlyList<string> files, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<AppDescriptor>>([]);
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
