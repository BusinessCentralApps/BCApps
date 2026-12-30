using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BcDevEnv.Cli.Infra;

namespace BcDevEnv.Cli.V2;

public sealed record ArtifactSet(string Platform, string Application, string Version, string Country);

public interface IArtifactService
{
    Task<ArtifactSet> AcquireAsync(CommandRequest request);
    Task<string> LicenseAsync(string source, string directory, CancellationToken cancellationToken);
}

public sealed class ArtifactService : IArtifactService
{
    private readonly HttpClient http;
    private readonly string cache;

    public ArtifactService() : this(new HttpClient { Timeout = TimeSpan.FromMinutes(30) },
        Environment.GetEnvironmentVariable("BCDEVENV_CACHE") ??
        Path.Combine(Environment.CurrentDirectory, ".bcdevenv", "artifacts")) { }

    public ArtifactService(HttpClient http, string cache)
    {
        this.http = http;
        this.cache = Path.GetFullPath(cache);
    }

    public async Task<ArtifactSet> AcquireAsync(CommandRequest request)
    {
        var country = request.GetOr("country", "w1").ToLowerInvariant();
        var type = request.GetOr("type", "sandbox");
        if (type is not ("sandbox" or "onprem")) throw new UsageException("--type must be sandbox or onprem.");
        var version = request.Get("version");
        var explicitUrl = request.Get("artifact-url");
        if (explicitUrl is null && (!Version.TryParse(version, out var parsed) || parsed.Revision < 0))
            throw new UsageException("--version must contain four numeric components unless --artifact-url is supplied.");
        Nav.NavServerService.ApplicationFamilyFor(country);
        if (explicitUrl is null)
        {
            Log.Info($"Acquiring platform artifact {version}...");
            var platformFolder = await ExtractWithFallbackAsync([
                new Uri($"https://bcinsider-fvh2ekdjecfjd6gk.b02.azurefd.net/platform/{version}/platform"),
                new Uri($"https://bcartifacts-exdbf9fwegejdqak.b02.azurefd.net/{type}/{version}/platform")], request.CancellationToken);
            string applicationFolder;
            try
            {
                Log.Info($"Acquiring matching {type} application artifact {version}/{country}...");
                applicationFolder = await ExtractWithFallbackAsync([
                    new Uri($"https://bcinsider-fvh2ekdjecfjd6gk.b02.azurefd.net/{type}/{version}/{country}"),
                    new Uri($"https://bcartifacts-exdbf9fwegejdqak.b02.azurefd.net/{type}/{version}/{country}")], request.CancellationToken);
            }
            catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                if (!request.GetOr("apps", "none").Equals("none", StringComparison.OrdinalIgnoreCase))
                    throw new BcDevEnvException($"No application artifact exists for {version}/{country}. Microsoft apps must match the platform version; supply --artifact-url for the exact matching application artifact.");
                applicationFolder = Path.Combine(cache, $"{version}-{country}-no-application");
                Directory.CreateDirectory(applicationFolder);
                Log.Warn($"No application artifact exists for {version}/{country}; continuing with the requested platform-only image. Supply --license if required.");
            }
            return new(platformFolder, applicationFolder, version!, country);
        }
        if (!Uri.TryCreate(explicitUrl, UriKind.Absolute, out var uri) || uri.Scheme != "https")
            throw new UsageException("--artifact-url must be an absolute HTTPS URL.");
        var downloaded = await ExtractAsync(uri, request.CancellationToken);
        var metadata = await ReadMetadataAsync(downloaded, request.CancellationToken);
        version ??= ArtifactVersion(uri) ?? metadata.Version;
        RequireVersion(metadata, version, "Supplied");
        var urlVersion = ArtifactVersion(uri);
        if (urlVersion is not null && !urlVersion.Equals(version, StringComparison.OrdinalIgnoreCase))
            throw new BcDevEnvException($"The artifact URL version '{urlVersion}' does not match requested artifact version '{version}'.");

        var leaf = uri.AbsolutePath.TrimEnd('/').Split('/')[^1];
        var isPlatform = leaf.Equals("platform", StringComparison.OrdinalIgnoreCase)
            || Directory.Exists(Path.Combine(downloaded, "ServiceTier"));
        string platform;
        string application;
        if (isPlatform)
        {
            platform = downloaded;
            Log.Info($"Acquiring the matching application artifact {version}/{country}...");
            try
            {
                application = await ExtractAsync(SiblingArtifact(uri, version, country), request.CancellationToken);
                var app = await ReadMetadataAsync(application, request.CancellationToken);
                RequireVersion(app, version, "Application");
                RequireCountry(app.Country ?? country, country);
                RequirePlatformBuild(metadata, app);
            }
            catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                if (!request.GetOr("apps", "none").Equals("none", StringComparison.OrdinalIgnoreCase))
                    throw new BcDevEnvException($"No application artifact exists for {version}/{country}. Microsoft apps must match the platform version; supply an exact matching application artifact.");
                application = Path.Combine(cache, $"{version}-{country}-no-application");
                Directory.CreateDirectory(application);
                Log.Warn($"No application artifact exists for {version}/{country}; continuing with the requested platform-only image.");
            }
        }
        else
        {
            application = downloaded;
            var uriCountry = leaf.Length is 2 or 3 && leaf.All(char.IsLetter) ? leaf : null;
            country = (request.Get("country") ?? metadata.Country ?? uriCountry ?? country).ToLowerInvariant();
            RequireCountry(metadata.Country ?? country, country);
            if (leaf.Length is 2 or 3 && leaf.All(char.IsLetter)) RequireCountry(leaf, country);
            Nav.NavServerService.ApplicationFamilyFor(country);
            // Numeric manifest.platform is the server build, not an artifact URL version.
            // Public BC29, for example, has artifact version 29.2 and platform build 29.0.
            Uri platformUri;
            if (Uri.TryCreate(metadata.Platform, UriKind.Absolute, out var reference))
            {
                if (reference.Scheme != "https") throw new UsageException("The platform artifact reference must use HTTPS.");
                var referenceVersion = ArtifactVersion(reference);
                if (referenceVersion is not null && !referenceVersion.Equals(version, StringComparison.OrdinalIgnoreCase))
                    throw new BcDevEnvException($"The platform artifact URL version '{referenceVersion}' does not match requested artifact version '{version}'.");
                platformUri = reference;
            }
            else platformUri = SiblingArtifact(uri, version, "platform");
            Log.Info($"Acquiring the matching platform artifact {version}...");
            platform = await ExtractAsync(platformUri, request.CancellationToken);
            var matchingPlatform = await ReadMetadataAsync(platform, request.CancellationToken);
            RequireVersion(matchingPlatform, version, "Platform");
            RequirePlatformBuild(matchingPlatform, metadata);
        }
        return new(platform, application, version, country);
    }

    private sealed record ArtifactMetadata(string Version, string? Country, string? Platform);

    private static async Task<ArtifactMetadata> ReadMetadataAsync(string directory, CancellationToken ct)
    {
        using var manifest = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(directory, "manifest.json"), ct));
        var version = Text(manifest.RootElement, "version");
        if (!Version.TryParse(version, out var parsed) || parsed.Revision < 0)
            throw new BcDevEnvException("Artifact manifest must contain a four-component version.");
        return new(version!, Text(manifest.RootElement, "country"), Text(manifest.RootElement, "platform"));
    }

    private static string? ArtifactVersion(Uri uri)
    {
        var segments = uri.AbsolutePath.TrimEnd('/').Split('/');
        return segments.Length >= 3 && Version.TryParse(segments[^2], out var version) && version.Revision >= 0
            ? segments[^2] : null;
    }

    private static Uri SiblingArtifact(Uri uri, string version, string leaf)
    {
        var builder = new UriBuilder(uri);
        var segments = builder.Path.TrimEnd('/').Split('/');
        if (segments.Length < 4 || ArtifactVersion(uri) is null)
            throw new UsageException("Artifact URL must identify a type, four-component artifact version and platform/country.");
        segments[^2] = version;
        segments[^1] = leaf;
        builder.Path = string.Join('/', segments);
        return builder.Uri;
    }

    private static void RequireVersion(ArtifactMetadata metadata, string expected, string kind)
    {
        if (!metadata.Version.Equals(expected, StringComparison.OrdinalIgnoreCase))
            throw new BcDevEnvException($"The {kind} artifact version '{metadata.Version}' does not match requested artifact version '{expected}'.");
    }

    private static void RequireCountry(string actual, string expected)
    {
        if (!actual.Equals(expected, StringComparison.OrdinalIgnoreCase))
            throw new BcDevEnvException($"Application artifact country '{actual}' does not match requested country '{expected}'.");
    }

    private static void RequirePlatformBuild(ArtifactMetadata platform, ArtifactMetadata application)
    {
        if (Version.TryParse(platform.Platform, out var platformBuild) && Version.TryParse(application.Platform, out var appBuild)
            && platformBuild != appBuild)
            throw new BcDevEnvException($"Application artifact platform build '{appBuild}' does not match platform build '{platformBuild}'.");
    }

    private async Task<string> ExtractWithFallbackAsync(IReadOnlyList<Uri> sources, CancellationToken ct)
    {
        for (var index = 0; index < sources.Count; index++)
        {
            try { return await ExtractAsync(sources[index], ct); }
            catch (HttpRequestException ex) when (ex.StatusCode is System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.Forbidden && index < sources.Count - 1) { }
        }
        throw new BcDevEnvException("No matching artifact was found.");
    }

    private static string? Text(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private async Task<string> ExtractAsync(Uri uri, CancellationToken ct)
    {
        Directory.CreateDirectory(cache);
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(uri.AbsoluteUri)));
        var destination = Path.Combine(cache, key);
        if (File.Exists(Path.Combine(destination, ".complete")))
        {
            Log.Info("Using a completed artifact from the local cache.");
            return destination;
        }
        var staging = Path.Combine(cache, key + "." + Guid.NewGuid().ToString("N"));
        var archive = staging + ".zip";
        try
        {
            await DownloadAsync(uri, archive, ct);
            Directory.CreateDirectory(staging);
            Log.Info("Download complete; extracting artifact...");
            using var zip = ZipFile.OpenRead(archive);
            foreach (var entry in zip.Entries)
            {
                ct.ThrowIfCancellationRequested();
                var target = Path.GetFullPath(Path.Combine(staging, entry.FullName.Replace('/', Path.DirectorySeparatorChar)));
                if (!target.StartsWith(staging + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    throw new BcDevEnvException("Artifact archive contains a path outside its extraction directory.");
                if (entry.Name.Length == 0) { Directory.CreateDirectory(target); continue; }
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                await using var input = entry.Open();
                await using var output = File.Create(target);
                await input.CopyToAsync(output, ct);
            }
            await File.WriteAllTextAsync(Path.Combine(staging, ".complete"), "complete", ct);
            try { Directory.Move(staging, destination); }
            catch (IOException) when (File.Exists(Path.Combine(destination, ".complete"))) { }
            Log.Info("Artifact extraction complete.");
            return destination;
        }
        finally
        {
            if (File.Exists(archive)) File.Delete(archive);
            if (Directory.Exists(staging)) Directory.Delete(staging, true);
        }
    }

    private async Task DownloadAsync(Uri uri, string destination, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                using var response = await http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct);
                response.EnsureSuccessStatusCode();
                var length = response.Content.Headers.ContentLength;
                Log.Info($"Downloading from {uri.Host}{(length is not null ? $" ({length.Value / 1048576d:F1} MiB)" : "")}...");
                await using var input = await response.Content.ReadAsStreamAsync(ct);
                await using var output = File.Create(destination);
                var buffer = new byte[1024 * 1024];
                long downloaded = 0;
                var nextProgress = DateTimeOffset.UtcNow.AddSeconds(10);
                int count;
                while ((count = await input.ReadAsync(buffer, ct)) != 0)
                {
                    await output.WriteAsync(buffer.AsMemory(0, count), ct);
                    downloaded += count;
                    if (DateTimeOffset.UtcNow < nextProgress) continue;
                    Log.Info($"Downloaded {downloaded / 1048576d:F1} MiB{(length is > 0 ? $" / {length.Value / 1048576d:F1} MiB ({100d * downloaded / length.Value:F0}%)" : "")}...");
                    nextProgress = DateTimeOffset.UtcNow.AddSeconds(10);
                }
                return;
            }
            catch (HttpRequestException ex) when (attempt < 2 &&
                (ex.StatusCode is null || (int)ex.StatusCode >= 500 || (int)ex.StatusCode == 429))
            {
                Log.Warn($"Download interrupted; retrying attempt {attempt + 2}/3.");
                await Task.Delay(TimeSpan.FromSeconds(2 * (attempt + 1)), ct);
            }
            catch (IOException) when (attempt < 2)
            {
                Log.Warn($"Download transfer interrupted; retrying attempt {attempt + 2}/3.");
                await Task.Delay(TimeSpan.FromSeconds(2 * (attempt + 1)), ct);
            }
        }
    }

    public async Task<string> LicenseAsync(string source, string directory, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(directory);
        var target = Path.Combine(directory, "license.bclicense");
        if (Uri.TryCreate(source, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
            await DownloadAsync(uri, target, cancellationToken);
        else
        {
            if (!File.Exists(source)) throw new UsageException($"License file not found: '{source}'.");
            File.Copy(source, target, true);
        }
        return target;
    }
}

public static class ImageFileSystem
{
    public static void CopyTree(string source, string destination, CancellationToken ct)
    {
        if (!Directory.Exists(source)) throw new BcDevEnvException($"Required image content is missing: '{source}'.");
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.EnumerateFiles(source))
        {
            ct.ThrowIfCancellationRequested();
            var target = Path.Combine(destination, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, true);
        }
        foreach (var directory in Directory.EnumerateDirectories(source))
        {
            if (Path.GetFullPath(destination).StartsWith(Path.GetFullPath(directory) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                || Path.GetFullPath(directory).Equals(Path.GetFullPath(destination), StringComparison.OrdinalIgnoreCase))
                continue;
            if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
                throw new BcDevEnvException($"Cannot stage a symbolic link/junction in image content: '{directory}'.");
            CopyTree(directory, Path.Combine(destination, Path.GetFileName(directory)), ct);
        }
    }

    public static string ToolRoot()
    {
        var configured = Environment.GetEnvironmentVariable("BCDEVENV_TOOL_ROOT");
        if (configured is not null) return Path.GetFullPath(configured);
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "container", "Dockerfile"))) return dir.FullName;
        throw new BcDevEnvException("Container content not found beside the executable. Reinstall the complete package or set BCDEVENV_TOOL_ROOT.");
    }
}

public sealed class DockerClient(IProcessRunner runner)
{
    public Task<ProcessResult> ProbeAsync(IReadOnlyList<string> arguments, CancellationToken ct) =>
        runner.RunAsync("docker", arguments, ct);

    public async Task<ProcessResult> ConfigureAsync(IReadOnlyList<string> arguments, CancellationToken ct,
        string input, string? password)
    {
        var result = await runner.RunAsync("docker", arguments, ct, standardInput: input);
        if (result.ExitCode != 0)
        {
            var diagnostic = SensitiveOutput.Tail(result.StandardOutput + "\n" + result.StandardError, password);
            throw new BcDevEnvException($"Container credential configuration failed (exit {result.ExitCode})."
                + (diagnostic.Length == 0 ? " The configuration process returned no output."
                    : "\nConfiguration process output (password redacted):\n" + diagnostic));
        }
        return result;
    }

    public async Task<ProcessResult> BuildAsync(IReadOnlyList<string> arguments, CancellationToken ct)
    {
        var result = await runner.RunStreamingAsync("docker", arguments, ct, Log.Info);
        if (result.ExitCode != 0)
            throw new BcDevEnvException($"Docker build failed: {result.StandardError.Trim()}");
        return result;
    }

    public async Task<ProcessResult> RunAsync(IReadOnlyList<string> arguments, CancellationToken ct, string? input = null,
        string? password = null)
    {
        var result = await runner.RunAsync("docker", arguments, ct, standardInput: input);
        if (result.ExitCode != 0)
        {
            var stdout = input is null ? SensitiveOutput.Tail(result.StandardOutput, password, 8192) : "";
            var stderr = input is null ? SensitiveOutput.Tail(result.StandardError, password, 8192) : "";
            var diagnostic = (stdout.Length == 0 ? "" : "stdout:\n" + stdout)
                + (stderr.Length == 0 ? "" : "\nstderr:\n" + stderr);
            throw new BcDevEnvException(input is null
                ? $"Docker {arguments.FirstOrDefault()} failed (exit {result.ExitCode})."
                    + (diagnostic.Length == 0 ? " The process returned no output." : "\nProcess output:\n" + diagnostic)
                : $"Container credential configuration failed (exit {result.ExitCode}). Inspect the container service health and retry; secret-bearing process output was suppressed.");
        }
        return result;
    }

    public async Task RequireWindowsAsync(CancellationToken ct)
    {
        var result = await RunAsync(["info", "--format", "{{.OSType}}"], ct);
        if (!result.StandardOutput.Trim().Equals("windows", StringComparison.OrdinalIgnoreCase))
            throw new BcDevEnvException("Docker must be running Windows containers. Switch Docker to Windows containers and retry.");
    }
}

internal static class SensitiveOutput
{
    public static string Tail(string text, string? password, int limit = 16384)
    {
        text = Redact(text, password).Trim();
        return text.Length <= limit ? text : "[earlier process output truncated]\n" + text[^limit..];
    }

    public static string Redact(string text, string? password)
    {
        if (string.IsNullOrEmpty(password)) return text;
        foreach (var secret in new[] { password, JsonSerializer.Serialize(password)[1..^1], Uri.EscapeDataString(password) }
            .Distinct(StringComparer.Ordinal).OrderByDescending(value => value.Length))
            text = text.Replace(secret, "[REDACTED]", StringComparison.Ordinal);
        return text;
    }
}
