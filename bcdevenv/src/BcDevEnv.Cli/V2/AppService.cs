using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using BcDevEnv.Cli.Infra;

namespace BcDevEnv.Cli.V2;

public sealed class AppService : IAppService, IAppPublisher
{
    private readonly ITargetResolver _targets;
    private readonly IAlToolService _altool;
    private readonly IAppPublisher? _publisher;
    private readonly IProcessRunner _process;
    private readonly HttpClient _http;
    private readonly HttpClient _windowsHttp;
    private readonly AppMetadataReader _metadata;
    private readonly Func<TargetConnection, CommandRequest, Task<string>> _token;
    private readonly Func<TargetConnection, CommandRequest, Task> _completePermissionBootstrap;

    public AppService(ITargetResolver? targetResolver = null, IAlToolService? alToolService = null,
        IAppPublisher? publisher = null, IProcessRunner? processRunner = null, HttpClient? httpClient = null,
        AppMetadataReader? metadataReader = null,
        Func<TargetConnection, CommandRequest, Task<string>>? tokenProvider = null,
        Func<TargetConnection, CommandRequest, Task>? completePermissionBootstrap = null)
    {
        _process = processRunner ?? new ProcessRunner();
        _targets = targetResolver ?? new TargetResolver(_process);
        _http = httpClient ?? new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
        _windowsHttp = httpClient ?? new HttpClient(new HttpClientHandler
        {
            UseDefaultCredentials = true, AllowAutoRedirect = false,
        });
        var defaultAltool = new AlToolService(_process, httpClient);
        _altool = alToolService ?? defaultAltool;
        _publisher = publisher;
        _metadata = metadataReader ?? new AppMetadataReader();
        _token = tokenProvider ?? defaultAltool.GetAccessTokenAsync;
        _completePermissionBootstrap = completePermissionBootstrap ?? ((target, request) =>
            new ContainerService(_process).CompletePermissionBootstrapAsync(target.Container!,
                target.ServerInstance, requireModern: false, request.CancellationToken));
    }

    public async Task<CommandResult> RunAsync(string operation, CommandRequest request)
    {
        if (operation is not ("list" or "publish"))
            throw new UsageException($"Unknown app operation '{operation}'.");
        var syncMode = request.GetOr("sync-mode", "add").ToLowerInvariant();
        if (syncMode is not ("add" or "forcesync" or "clean" or "development"))
            throw new UsageException("--sync-mode must be add, forcesync, clean, or development.");
        if (request.Get("scope") is { } scope && scope is not ("Global" or "Tenant" or "All"))
            throw new UsageException("--scope must be Global, Tenant, or All.");
        var target = await _targets.ResolveAsync(request);
        if (operation == "list")
        {
            if (_publisher is not null)
            {
                var installed = await _publisher.ListAsync(target, request);
                return new(installed.Select(a => new AppListEntry(a.Id, a.Name, a.Publisher, a.Version, "Global", true)).ToArray());
            }
            return new(await ListEntriesAsync(target, request));
        }

        var files = AppMetadataReader.ResolveFiles(request.Paths);
        var apps = new List<AppDescriptor>();
        foreach (var file in files)
            apps.Add(await _metadata.ReadAsync(file, request.CancellationToken));
        if (target.IsCloud && request.Flag("no-install"))
            throw new UsageException("--no-install is not supported by the SaaS development endpoint. Use normal publish to sync and install.");
        var current = await (_publisher ?? this).ListAsync(target, request);
        var ordered = AppMetadataReader.OrderAndValidate(apps, current);
        var results = new List<AppPublishEntry>();
        var failedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var permissionBootstrapFailed = false;
        async Task CompleteBootstrapAsync()
        {
            if (target.Container is null || target.IsCloud || request.Flag("no-install"))
                return;
            try
            {
                await _completePermissionBootstrap(target, request);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                permissionBootstrapFailed = true;
                throw new BcDevEnvException("Container permission-bootstrap completion failed. " +
                    "Retry app publish (including installed packages) to restore permissions and readiness. " +
                    Diagnostic(ex.Message, target, 6144));
            }
        }
        foreach (var app in ordered)
        {
            request.CancellationToken.ThrowIfCancellationRequested();
            if (permissionBootstrapFailed)
            {
                failedIds.Add(app.Id);
                results.Add(new(app.Id, app.Name, app.Publisher, app.Version, "failed",
                    "Container permission-bootstrap completion failed; further publication was stopped. Retry app publish."));
                continue;
            }
            try
            {
                if (request.Flag("skip-installed") && !request.Flag("force") &&
                    current.Any(a => a.Id.Equals(app.Id, StringComparison.OrdinalIgnoreCase) &&
                                     Version.Parse(a.Version) == Version.Parse(app.Version)))
                {
                    await CompleteBootstrapAsync();
                    results.Add(new(app.Id, app.Name, app.Publisher, app.Version, "skipped", "Same version is already installed."));
                    continue;
                }
                if ((app.Dependencies ?? []).Any(d => failedIds.Contains(d.Id)))
                {
                    failedIds.Add(app.Id);
                    results.Add(new(app.Id, app.Name, app.Publisher, app.Version, "failed", "A required input dependency failed to publish."));
                    continue;
                }
                await (_publisher ?? this).PublishAsync(app.Path!, target, request);
                if (!request.Flag("no-install"))
                    await CompleteBootstrapAsync();
                results.Add(new(app.Id, app.Name, app.Publisher, app.Version,
                    request.Flag("no-install") ? "published" : "installed", ""));
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) when (ex is BcDevEnvException or HttpRequestException or IOException)
            {
                failedIds.Add(app.Id);
                results.Add(new(app.Id, app.Name, app.Publisher, app.Version, "failed", Diagnostic(ex.Message, target)));
            }
        }
        return new(new { Apps = results }, failedIds.Count > 0 ? 1 : 0);
    }

    public async Task<IReadOnlyList<AppDescriptor>> ListAsync(TargetConnection target, CommandRequest request) =>
        _publisher is not null ? await _publisher.ListAsync(target, request)
            : (await ListEntriesAsync(target, request)).Where(a => a.Installed)
                .Select(a => new AppDescriptor(a.Id, a.Name, a.Publisher, a.Version)).ToArray();

    private async Task<IReadOnlyList<AppListEntry>> ListEntriesAsync(TargetConnection target, CommandRequest request)
    {
        string json;
        if (target.Container is null)
        {
            var baseUri = target.IsCloud
                ? $"https://api.businesscentral.dynamics.com/v2.0/{Uri.EscapeDataString(target.Tenant!)}/{Uri.EscapeDataString(target.Environment!)}/api/microsoft/automation/v2.0/"
                : OnPremApiBase(target);
            var client = !target.IsCloud && target.Authentication == "Windows" ? _windowsHttp : _http;
            using var companiesRequest = new HttpRequestMessage(HttpMethod.Get, baseUri + "companies");
            await AuthorizeAsync(companiesRequest, target, request);
            using var companiesResponse = await client.SendAsync(companiesRequest, request.CancellationToken);
            await EnsureListSuccessAsync(companiesResponse, "list companies", target, request.CancellationToken);
            using var companies = JsonDocument.Parse(await companiesResponse.Content.ReadAsStringAsync(request.CancellationToken));
            var companyName = request.Get("company");
            var company = companies.RootElement.GetProperty("value").EnumerateArray()
                .FirstOrDefault(c => companyName is null ||
                    Text(c, "name", "displayName").Equals(companyName, StringComparison.OrdinalIgnoreCase));
            if (company.ValueKind == JsonValueKind.Undefined)
                throw new BcDevEnvException("No matching company exists. Check --company and Business Central permissions.");
            var companyId = Guid.Parse(Text(company, "id")).ToString();
            var entries = new List<AppListEntry>();
            string? next = baseUri + $"companies({companyId})/extensions";
            while (next is not null)
            {
                using var listRequest = new HttpRequestMessage(HttpMethod.Get, next);
                await AuthorizeAsync(listRequest, target, request);
                using var response = await client.SendAsync(listRequest, request.CancellationToken);
                await EnsureListSuccessAsync(response, "list extensions", target, request.CancellationToken);
                json = await response.Content.ReadAsStringAsync(request.CancellationToken);
                entries.AddRange(ParseEntries(json));
                using var page = JsonDocument.Parse(json);
                next = page.RootElement.TryGetProperty("@odata.nextLink", out var link) ? link.GetString() : null;
                if (next is not null)
                {
                    if (!Uri.TryCreate(new Uri(baseUri), next, out var nextUri) ||
                        !nextUri.AbsoluteUri.StartsWith(baseUri, StringComparison.Ordinal) ||
                        !string.IsNullOrEmpty(nextUri.UserInfo))
                        throw new BcDevEnvException("The extension API returned an invalid paging URL.");
                    next = nextUri.AbsoluteUri;
                }
            }
            return FilterAndSort(entries, request);
        }
        var result = await _process.RunAsync("docker", ["exec", target.Container!, @"C:\Program Files\dotnet\dotnet.exe",
            @"C:\bcdevenv\cli\bcdevenv.dll", "_app-management", "list", target.ServerInstance], request.CancellationToken);
        if (result.ExitCode != 0)
        {
            var details = SensitiveOutput.Tail(
                AlToolService.Redact(result.StandardOutput + Environment.NewLine + result.StandardError, target),
                target.Password, 2048);
            throw new BcDevEnvException($"Cannot list target apps: native container app management exited with code {result.ExitCode}. " +
                (details.Length == 0 ? "No process error output was captured. " : details + Environment.NewLine) +
                "Check the BC management modules and server instance inside the container.");
        }
        return FilterAndSort(ParseEntries(result.StandardOutput), request);
    }

    private static IReadOnlyList<AppListEntry> FilterAndSort(IEnumerable<AppListEntry> entries, CommandRequest request) =>
        entries.Where(a => a.Installed && (request.Get("scope") is null or "All" || a.Scope == request.Get("scope")))
            .OrderBy(a => a.Id, StringComparer.OrdinalIgnoreCase).ThenBy(a => Version.Parse(a.Version)).ToArray();

    private static string OnPremApiBase(TargetConnection target)
    {
        var uri = new UriBuilder(target.Server) { Port = target.OdataPort };
        uri.Path = uri.Path.TrimEnd('/') + "/" + Uri.EscapeDataString(target.ServerInstance) +
            "/api/microsoft/automation/v2.0/";
        return uri.Uri.AbsoluteUri;
    }

    private async Task AuthorizeAsync(HttpRequestMessage message, TargetConnection target, CommandRequest request)
    {
        if (target.IsCloud)
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await _token(target, request));
        else if (target.Authentication == "UserPassword")
        {
            if (string.IsNullOrEmpty(target.Username) || string.IsNullOrEmpty(target.Password))
                throw new UsageException("UserPassword API access requires a username and password from environment/stdin.");
            message.Headers.Authorization = new AuthenticationHeaderValue("Basic",
                Convert.ToBase64String(Encoding.UTF8.GetBytes(target.Username + ":" + target.Password)));
        }
        else if (target.Authentication != "Windows")
            throw new UsageException("On-premises API authentication must be UserPassword or Windows.");
    }

    private static Task EnsureListSuccessAsync(HttpResponseMessage response, string operation,
        TargetConnection target, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!response.IsSuccessStatusCode)
            throw new BcDevEnvException($"Cannot {operation} (HTTP {(int)response.StatusCode}). " +
                (target.IsCloud
                    ? "Check Entra/BC permissions and the selected company."
                    : "Enable the Business Central Automation API, expose its OData/API port (--odata-port, default 7048), and check credentials/permissions. Normal publishing does not require PowerShell remoting."));
        return Task.CompletedTask;
    }

    public async Task PublishAsync(string appPath, TargetConnection target, CommandRequest request)
    {
        var mode = request.GetOr("sync-mode", "add").ToLowerInvariant();
        var schemaMode = mode switch
        {
            "add" or "development" => "Synchronize", "forcesync" => "ForceSync", "clean" => "Recreate",
            _ => throw new UsageException("--sync-mode must be add, forcesync, clean, or development."),
        };
        if (request.Flag("no-install"))
        {
            if (target.IsCloud)
                throw new UsageException("--no-install is not supported by the SaaS development endpoint.");
            await PublishOnlyAsync(appPath, target, request);
            return;
        }
        if (target.IsCloud && target.ClientId is not null)
        {
            var url = $"https://api.businesscentral.dynamics.com/v2.0/{Uri.EscapeDataString(target.Tenant!)}/{Uri.EscapeDataString(target.Environment!)}/dev/apps?SchemaUpdateMode={schemaMode}&ForceUpgrade={request.Flag("force").ToString().ToLowerInvariant()}";
            using var message = new HttpRequestMessage(HttpMethod.Post, url);
            var token = await _token(target, request);
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var multipart = new MultipartFormDataContent();
            await using var stream = File.OpenRead(appPath);
            var package = new StreamContent(stream);
            package.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            multipart.Add(package, "file", Path.GetFileName(appPath));
            message.Content = multipart;
            using var response = await _http.SendAsync(message, request.CancellationToken);
            await EnsureSuccessAsync(response, "publish extension", target, token, request.CancellationToken);
            return;
        }
        var arguments = new List<string> { appPath, "--schemaupdatemode", schemaMode };
        if (request.Flag("force")) arguments.Add("--forceupgrade");
        var result = await _altool.RunAsync("publishapp", arguments, target, request);
        if (result.ExitCode != 0)
            throw ProcessFailure($"AL publishapp for '{Path.GetFileName(appPath)}'", result, target);
    }

    private async Task PublishOnlyAsync(string appPath, TargetConnection target, CommandRequest request)
    {
        string path = Path.GetFullPath(appPath);
        var copied = false;
        if (target.Container is null && !new Uri(target.Server).IsLoopback)
        {
            await PublishOnlyRemoteAsync(appPath, target, request);
            return;
        }
        if (target.Container is not null)
        {
            path = @"C:\Windows\Temp\bcdevenv-" + Guid.NewGuid().ToString("N") + ".app";
            var copy = await _process.RunAsync("docker", ["cp", Path.GetFullPath(appPath), $"{target.Container}:{path}"], request.CancellationToken);
            if (copy.ExitCode != 0)
                throw ProcessFailure("Container app package copy", copy, target);
            copied = true;
        }
        try
        {
            var result = target.Container is not null
                ? await _process.RunAsync("docker", ["exec", target.Container, @"C:\Program Files\dotnet\dotnet.exe",
                    @"C:\bcdevenv\cli\bcdevenv.dll",
                    "_app-management", "publish", target.ServerInstance, path], request.CancellationToken)
                : await AppManagementHost.RunAsync("publish", target.ServerInstance, path, request.CancellationToken);
            if (result.ExitCode != 0)
                throw ProcessFailure("Native publish-only", result, target);
        }
        finally
        {
            if (copied)
            {
                var cleanup = await _process.RunAsync("docker", ["exec", target.Container!, "powershell", "-NoProfile", "-NonInteractive",
                    "-Command", "$ErrorActionPreference='Stop';Remove-Item -LiteralPath " + Quote(path)], CancellationToken.None);
                if (cleanup.ExitCode != 0)
                    await Console.Error.WriteLineAsync($"Warning: could not remove copied package '{path}' from container '{target.Container}'.");
            }
        }
    }

    private async Task PublishOnlyRemoteAsync(string appPath, TargetConnection target, CommandRequest request)
    {
        var bytes = await File.ReadAllBytesAsync(appPath, request.CancellationToken);
        var credential = target.Authentication == "UserPassword"
            ? "$credential=[pscredential]::new($env:BC_SERVER_USERNAME,(ConvertTo-SecureString $env:BC_SERVER_PASSWORD -AsPlainText -Force));" : "";
        var script = "$ErrorActionPreference='Stop';" + credential +
            "$payload=[Convert]::FromBase64String([Console]::In.ReadToEnd());Invoke-Command -ComputerName " +
            Quote(new Uri(target.Server).Host) + (credential.Length > 0 ? " -Credential $credential" : "") +
            " -ConfigurationName PowerShell.7 -ArgumentList (,$payload) -ScriptBlock {param([byte[]]$bytes);" +
            "$ErrorActionPreference='Stop';$path=Join-Path $env:TEMP ('bcdevenv-'+[guid]::NewGuid().ToString('N')+'.app');" +
            "try{[IO.File]::WriteAllBytes($path,$bytes);" + ManagementPreamble(target) +
            "Publish-NAVApp -ServerInstance " + Quote(target.ServerInstance) +
            " -Path $path -Scope Global -SkipVerification}finally{if(Test-Path -LiteralPath $path){Remove-Item -LiteralPath $path}}}";
        var environment = new Dictionary<string, string?>
        {
            ["BC_SERVER_USERNAME"] = target.Username, ["BC_SERVER_PASSWORD"] = target.Password,
        };
        var result = await _process.RunAsync("powershell", ["-NoProfile", "-NonInteractive", "-Command", script],
            request.CancellationToken, environment, standardInput: Convert.ToBase64String(bytes));
        if (result.ExitCode != 0)
            throw ProcessFailure("Remote publish-only (requires BC management tools and a PowerShell.7 remoting endpoint)",
                result, target);
    }

    private static string ManagementPreamble(TargetConnection target) => AppManagementHost.Preamble(target.ServerInstance);

    private static string Quote(string value) => "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";

    private static string Diagnostic(string text, TargetConnection target, int limit = 8192) =>
        SensitiveOutput.Tail(AlToolService.Redact(text, target), null, limit);

    private static BcDevEnvException ProcessFailure(string operation, ProcessResult result, TargetConnection target)
    {
        var stdout = Diagnostic(result.StandardOutput, target, 3072);
        var stderr = Diagnostic(result.StandardError, target, 3072);
        return new BcDevEnvException($"{operation} failed (exit {result.ExitCode})." +
            (stdout.Length > 0 ? "\nProcess stdout:\n" + stdout : "") +
            (stderr.Length > 0 ? "\nProcess stderr:\n" + stderr : "") +
            (stdout.Length == 0 && stderr.Length == 0 ? " The process returned no stdout or stderr." : ""));
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, string operation,
        TargetConnection target, string token, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            var details = Diagnostic(SensitiveOutput.Redact(body, token), target, 4096);
            throw new BcDevEnvException($"Cannot {operation} (HTTP {(int)response.StatusCode}). " +
                "Check target access, Entra/BC permissions, and that developer services are enabled." +
                (details.Length > 0 ? "\nHTTP response:\n" + details : ""));
        }
    }

    internal static IReadOnlyList<AppListEntry> ParseEntries(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("value", out var value))
                root = value;
            var items = root.ValueKind == JsonValueKind.Array ? root.EnumerateArray().ToArray() : [root];
            return items.Select(a =>
            {
                var version = Text(a, "version");
                if (version.Length == 0)
                    version = string.Join(".", new[] { "versionMajor", "versionMinor", "versionBuild", "versionRevision" }
                        .Select(key => Text(a, key)));
                var installedText = Text(a, "installed", "isInstalled");
                return new AppListEntry(Guid.Parse(Text(a, "id", "appId")).ToString(),
                    Text(a, "name", "displayName"), Text(a, "publisher"), Version.Parse(version).ToString(),
                    Scope(a),
                    installedText.Length == 0 || bool.Parse(installedText));
            }).ToArray();
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException)
        {
            throw new BcDevEnvException("Target returned an invalid app list. Verify BC management/API compatibility.");
        }
    }

    private static string Scope(JsonElement app) => Text(app, "scope") switch
    {
        "0" => "Global",
        "1" => "Tenant",
        { Length: > 0 } scope => scope,
        _ => Text(app, "publishedAs").Equals("Global", StringComparison.OrdinalIgnoreCase) ? "Global" : "Tenant",
    };

    private static string Text(JsonElement element, params string[] names)
    {
        foreach (var property in element.EnumerateObject())
            if (names.Any(n => n.Equals(property.Name, StringComparison.OrdinalIgnoreCase)))
                return property.Value.ValueKind == JsonValueKind.Null ? "" : property.Value.ToString();
        return "";
    }
}

public sealed record AppListEntry(string Id, string Name, string Publisher, string Version, string Scope, bool Installed);
public sealed record AppPublishEntry(string Id, string Name, string Publisher, string Version, string Status, string Message);
