using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using BcDevEnv.Cli.Infra;
using BcDevEnv.Cli.V2;

namespace BcDevEnv.Cli.Testing;

public interface ITestFrameworkPrerequisite
{
    Task<IReadOnlyList<AppDescriptor>> EnsureAsync(TargetConnection target, CommandRequest request,
        IReadOnlyList<AppDescriptor> installed);
}

/// <summary>Acquires only the framework dependency closure from an exact-platform Microsoft artifact.</summary>
public sealed class TestFrameworkPrerequisite : ITestFrameworkPrerequisite
{
    public const string FrameworkId = "23de40a6-dfe8-4f80-80db-d70f83ce8caf";
    public const string SystemApplicationId = "63ca2fa4-4f03-4f2b-a480-172fef340d3f";
    private readonly IAlToolService _tool;
    private readonly IAppPublisher _publisher;
    private readonly IArtifactService _artifacts;
    private readonly ITestFileSystem _files;
    private readonly HttpMessageHandler? _http;
    private readonly Func<string, CancellationToken, Task<AppDescriptor>> _metadata;
    private readonly Func<TargetConnection, CommandRequest, Task<string>>? _platformVersion;
    private readonly Func<TargetConnection, CommandRequest, Task<string>>? _tokenProvider;

    public TestFrameworkPrerequisite(IAlToolService tool, IAppPublisher publisher, ITestFileSystem files,
        IArtifactService? artifacts = null, HttpMessageHandler? http = null,
        Func<string, CancellationToken, Task<AppDescriptor>>? metadata = null,
        Func<TargetConnection, CommandRequest, Task<string>>? platformVersion = null,
        Func<TargetConnection, CommandRequest, Task<string>>? tokenProvider = null)
    {
        _tool = tool;
        _publisher = publisher;
        _files = files;
        _artifacts = artifacts ?? new ArtifactService();
        _http = http;
        _metadata = metadata ?? new AppMetadataReader().ReadAsync;
        _platformVersion = platformVersion;
        _tokenProvider = tokenProvider;
    }

    public async Task<IReadOnlyList<AppDescriptor>> EnsureAsync(TargetConnection target, CommandRequest request,
        IReadOnlyList<AppDescriptor> installed)
    {
        request.CancellationToken.ThrowIfCancellationRequested();
        var system = installed.FirstOrDefault(a => a.Id.Equals(SystemApplicationId, StringComparison.OrdinalIgnoreCase))
            ?? throw new BcDevEnvException("Microsoft System Application is not installed. Install the target's matching base applications with 'app publish' before running tests.");
        if (installed.Any(a => a.Id.Equals(FrameworkId, StringComparison.OrdinalIgnoreCase))) return installed;
        var cancellationToken = request.CancellationToken;
        var platform = _platformVersion is not null
            ? await _platformVersion(target, request) : await PlatformVersionAsync(target, request);
        if (!Version.TryParse(platform, out var exactPlatform) || exactPlatform.Revision < 0)
            throw new BcDevEnvException("The target did not report a four-component platform version; cannot safely acquire its Test Runner.");
        var country = request.GetOr("country", "w1").ToLowerInvariant();
        var type = target.IsCloud ? "sandbox" : "onprem";
        var artifactUrl = Environment.GetEnvironmentVariable("BCDEVENV_TEST_ARTIFACT_URL")
            ?? $"https://bcartifacts-exdbf9fwegejdqak.b02.azurefd.net/{type}/{system.Version}/{country}";
        var artifactRequest = new CommandRequest { CancellationToken = cancellationToken };
        artifactRequest.Values["artifact-url"] = [artifactUrl];
        artifactRequest.Values["version"] = [system.Version];
        artifactRequest.Values["country"] = [country];
        artifactRequest.Values["type"] = [type];
        artifactRequest.Values["apps"] = ["all"];
        try
        {
            var artifact = await _artifacts.AcquireAsync(artifactRequest);
            using var manifest = JsonDocument.Parse(await _files.ReadAsync(Path.Combine(artifact.Platform, "manifest.json"), cancellationToken));
            var artifactPlatform = Text(manifest.RootElement, "version");
            if (!Version.TryParse(artifactPlatform, out var actualPlatform) || actualPlatform != exactPlatform)
                throw new BcDevEnvException($"The Test Runner artifact platform '{artifactPlatform ?? "unknown"}' does not match target platform {platform}. No version substitution is allowed.");
            var available = new List<AppDescriptor>();
            foreach (var path in _files.EnumerateFiles(artifact.Application, "*.app", true))
                available.Add(await _metadata(path, cancellationToken));
            var framework = available.FirstOrDefault(a => a.Id.Equals(FrameworkId, StringComparison.OrdinalIgnoreCase))
                ?? throw new BcDevEnvException("The exact-platform application artifact contains no Microsoft Test Runner package.");
            var selected = new Dictionary<string, AppDescriptor>(StringComparer.OrdinalIgnoreCase);
            void Select(AppDescriptor app)
            {
                if (!selected.TryAdd(app.Id, app)) return;
                foreach (var dependency in app.Dependencies ?? [])
                {
                    if (installed.Any(a => a.Id.Equals(dependency.Id, StringComparison.OrdinalIgnoreCase) &&
                        Version.Parse(a.Version) >= Version.Parse(dependency.Version))) continue;
                    if (dependency.Id.Equals(SystemApplicationId, StringComparison.OrdinalIgnoreCase) ||
                        dependency.Id.Equals("437dbf0e-84ff-417a-965d-ed2bb9650972", StringComparison.OrdinalIgnoreCase))
                        throw new BcDevEnvException($"The framework requires Microsoft '{dependency.Name}' >= {dependency.Version}. Install the target's matching base applications first.");
                    var candidate = available.FirstOrDefault(a => a.Id.Equals(dependency.Id, StringComparison.OrdinalIgnoreCase) &&
                        Version.Parse(a.Version) >= Version.Parse(dependency.Version))
                        ?? throw new BcDevEnvException($"The exact-platform artifact lacks framework dependency '{dependency.Name}' >= {dependency.Version}.");
                    Select(candidate);
                }
            }
            Select(framework);
            var ordered = AppMetadataReader.OrderAndValidate(selected.Values.ToArray(), installed);
            foreach (var app in ordered)
                await _publisher.PublishAsync(app.Path!, target, request);
            return installed.Concat(ordered).ToArray();
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is BcDevEnvException or HttpRequestException or IOException or JsonException or UsageException)
        {
            throw new BcDevEnvException($"Automatic Microsoft Test Runner setup for platform {platform} failed: {AlToolService.Redact(ex.Message, target)} " +
                "Set BCDEVENV_TEST_ARTIFACT_URL to an accessible official application artifact whose platform exactly matches this target, or publish that artifact's Test Runner package with 'app publish'.", ex);
        }
    }

    private async Task<string> PlatformVersionAsync(TargetConnection target, CommandRequest request)
    {
        using var client = _http is not null ? new HttpClient(_http, disposeHandler: false)
            : new HttpClient(new HttpClientHandler { UseDefaultCredentials = target.Authentication.Equals("Windows", StringComparison.OrdinalIgnoreCase) });
        var url = target.IsCloud
            ? $"https://api.businesscentral.dynamics.com/v2.0/{Uri.EscapeDataString(target.Tenant!)}/{Uri.EscapeDataString(target.Environment!)}/dev/serverinfo"
            : new UriBuilder(target.Server) { Port = target.DevPort, Path = $"{target.ServerInstance}/dev/serverinfo" }.Uri.AbsoluteUri;
        using var message = new HttpRequestMessage(HttpMethod.Get, url);
        if (target.IsCloud)
        {
            var token = _tokenProvider is not null ? await _tokenProvider(target, request)
                : _tool is AlToolService native ? await native.GetAccessTokenAsync(target, request)
                : Environment.GetEnvironmentVariable("BC_ACCESS_TOKEN")
                    ?? throw new BcDevEnvException("Cloud Test Runner acquisition requires an AL tool access-token provider or BC_ACCESS_TOKEN.");
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }
        else if (!target.Authentication.Equals("Windows", StringComparison.OrdinalIgnoreCase))
            message.Headers.Authorization = new AuthenticationHeaderValue("Basic",
                Convert.ToBase64String(Encoding.UTF8.GetBytes($"{target.Username}:{target.Password}")));
        using var response = await client.SendAsync(message, request.CancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new BcDevEnvException($"Cannot determine the exact target platform: development serverinfo returned HTTP {(int)response.StatusCode}. Enable the development endpoint or publish the matching Microsoft Test Runner with 'app publish'.");
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(request.CancellationToken));
        return Text(json.RootElement, "platformVersion") ?? Text(json.RootElement, "serverVersion")
            ?? throw new BcDevEnvException("Development serverinfo did not provide platformVersion/serverVersion; refusing to guess a Test Runner version.");
    }

    private static string? Text(JsonElement element, string name) => element.EnumerateObject()
        .Where(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == JsonValueKind.String)
        .Select(p => p.Value.GetString()).FirstOrDefault();
}
