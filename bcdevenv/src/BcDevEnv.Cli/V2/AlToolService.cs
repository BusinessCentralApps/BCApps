using System.Globalization;
using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using BcDevEnv.Cli.Infra;
using Microsoft.Identity.Client;

namespace BcDevEnv.Cli.V2;

public sealed class AlToolService(IProcessRunner? processRunner = null, HttpClient? httpClient = null) : IAlToolService
{
    public const string DefaultVersion = "30.0.44.47290-beta";
    private const string PackageId = "microsoft.dynamics.businesscentral.development.tools";
    private const string ResourceScope = "https://api.businesscentral.dynamics.com/.default";
    private const string PublicClientId = "996def3d-b36c-4153-8607-a6fd3c01b89f";
    private readonly IProcessRunner _process = processRunner ?? new ProcessRunner();
    private readonly HttpClient _http = httpClient ?? new HttpClient();
    private readonly SemaphoreSlim _acquisition = new(1, 1);
    private readonly ConcurrentDictionary<string, (string Token, DateTimeOffset Expires)> _tokens = new(StringComparer.Ordinal);

    public async Task<string> AcquireAsync(CommandRequest request)
    {
        request.CancellationToken.ThrowIfCancellationRequested();
        var explicitPath = request.Get("altool") ?? Environment.GetEnvironmentVariable("BCDEVENV_ALTOOL");
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            if (Directory.Exists(explicitPath))
                explicitPath = FindTool(explicitPath);
            if (explicitPath is null || !File.Exists(explicitPath))
                throw new UsageException("--altool / BCDEVENV_ALTOOL must identify an existing AL tool executable, DLL, or tools directory.");
            return Path.GetFullPath(explicitPath);
        }

        var version = request.GetOr("altool-version", DefaultVersion).ToLowerInvariant();
        if (!Regex.IsMatch(version, @"^\d+\.\d+\.\d+(?:\.\d+)?(?:-[0-9a-z.-]+)?$", RegexOptions.CultureInvariant))
            throw new UsageException("--altool-version must be a NuGet package version.");
        var cache = Environment.GetEnvironmentVariable("BCDEVENV_CACHE")
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "bcdevenv", "cache");
        var destination = Path.GetFullPath(Path.Combine(cache, "altool", version));
        await _acquisition.WaitAsync(request.CancellationToken);
        string? staging = null;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            await using var cacheLock = await LockCacheAsync(destination + ".lock", request.CancellationToken);
            var existing = Directory.Exists(destination) ? FindTool(destination) : null;
            if (existing is not null && File.Exists(Path.Combine(destination, ".complete")))
                return existing;
            staging = destination + ".download-" + Guid.NewGuid().ToString("N");
            Directory.CreateDirectory(staging);
            var package = Path.Combine(staging, "package.nupkg");
            using (var response = await DownloadAsync(version, request.CancellationToken))
            {
                await using var output = File.Create(package);
                await response.Content.CopyToAsync(output, request.CancellationToken);
            }
            using (var archive = ZipFile.OpenRead(package))
            {
                foreach (var entry in archive.Entries)
                {
                    request.CancellationToken.ThrowIfCancellationRequested();
                    var path = Path.GetFullPath(Path.Combine(staging, entry.FullName));
                    if (!path.StartsWith(staging + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("AL tool archive contains an invalid path.");
                    if (entry.FullName.EndsWith("/", StringComparison.Ordinal))
                    {
                        Directory.CreateDirectory(path);
                        continue;
                    }
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    await using var source = entry.Open();
                    await using var output = File.Create(path);
                    await source.CopyToAsync(output, request.CancellationToken);
                }
            }
            File.Delete(package);
            if (FindTool(staging) is null)
                throw new BcDevEnvException($"AL tool package {version} contains no supported altool executable.");
            await File.WriteAllTextAsync(Path.Combine(staging, ".complete"), version, request.CancellationToken);
            if (Directory.Exists(destination))
                Directory.Delete(destination, recursive: true);
            Directory.Move(staging, destination);
            staging = null;
            return FindTool(destination)!;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or UnauthorizedAccessException)
        {
            throw new BcDevEnvException($"Cannot acquire AL tool {version} from nuget.org. Check connectivity/cache permissions, or provide --altool.");
        }
        finally
        {
            if (staging is not null && Directory.Exists(staging))
                Directory.Delete(staging, recursive: true);
            _acquisition.Release();
        }
    }

    private static async Task<FileStream> LockCacheAsync(string path, CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (attempt < 600)
            {
                await Task.Delay(100, cancellationToken);
            }
        }
    }

    private async Task<HttpResponseMessage> DownloadAsync(string version, CancellationToken cancellationToken)
    {
        try
        {
            var result = await _http.GetAsync($"https://api.nuget.org/v3-flatcontainer/{PackageId}/{version}/{PackageId}.{version}.nupkg",
                HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (result.IsSuccessStatusCode)
                return result;
            result.Dispose();
        }
        catch (HttpRequestException) { }
        var fallback = await _http.GetAsync($"https://www.nuget.org/api/v2/package/{PackageId}/{version}",
            HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (fallback.IsSuccessStatusCode)
            return fallback;
        var status = fallback.StatusCode;
        fallback.Dispose();
        throw new HttpRequestException($"NuGet returned HTTP {(int)status}.");
    }

    private static string? FindTool(string directory) =>
        Directory.EnumerateFiles(directory, "altool.dll", SearchOption.AllDirectories)
            .OrderBy(p => p.Contains("net10.0", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(p => p, StringComparer.OrdinalIgnoreCase).FirstOrDefault()
        ?? Directory.EnumerateFiles(directory, "altool.exe", SearchOption.AllDirectories)
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase).FirstOrDefault();

    public async Task<ProcessResult> RunAsync(string command, IReadOnlyList<string> arguments,
        TargetConnection target, CommandRequest request)
    {
        var path = await AcquireAsync(request);
        var args = new List<string>();
        var executable = path;
        if (path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
        {
            executable = "dotnet";
            args.Add(path);
        }
        args.Add(command);
        args.AddRange(arguments);
        var environment = new Dictionary<string, string?>
        {
            ["BC_SERVER_USERNAME"] = null, ["BC_SERVER_PASSWORD"] = null, ["BC_ACCESS_TOKEN"] = null,
        };
        if (!command.Equals("GetPackageManifest", StringComparison.OrdinalIgnoreCase) &&
            !command.Equals("gpm", StringComparison.OrdinalIgnoreCase) &&
            !command.Equals("compile", StringComparison.OrdinalIgnoreCase))
        {
            if (target.IsCloud)
            {
                args.AddRange(["--environmentname", target.Environment!, "--tenant", target.Tenant!]);
                environment["BC_ACCESS_TOKEN"] = await GetAccessTokenAsync(target, request);
            }
            else
            {
                args.AddRange(["--server", target.Server, "--serverinstance", target.ServerInstance,
                    "--port", target.DevPort.ToString(CultureInfo.InvariantCulture), "--authentication", target.Authentication]);
                if (target.Authentication == "UserPassword")
                {
                    environment["BC_SERVER_USERNAME"] = target.Username;
                    environment["BC_SERVER_PASSWORD"] = target.Password;
                }
            }
        }
        var result = await _process.RunAsync(executable, args, request.CancellationToken, environment);
        return result with
        {
            StandardOutput = RedactToken(Redact(result.StandardOutput, target), environment["BC_ACCESS_TOKEN"]),
            StandardError = RedactToken(Redact(result.StandardError, target), environment["BC_ACCESS_TOKEN"]),
        };
    }

    private static string RedactToken(string value, string? token) =>
        string.IsNullOrEmpty(token) ? value : value.Replace(token, "[REDACTED]", StringComparison.Ordinal);

    internal static string Redact(string value, TargetConnection target)
    {
        foreach (var secret in new[] { target.Password, target.ClientSecret })
            if (!string.IsNullOrEmpty(secret))
            {
                value = value.Replace(secret, "[REDACTED]", StringComparison.Ordinal);
                value = value.Replace(Uri.EscapeDataString(secret), "[REDACTED]", StringComparison.Ordinal);
            }
        if (!string.IsNullOrEmpty(target.Password))
            value = value.Replace(Convert.ToBase64String(Encoding.UTF8.GetBytes(target.Username + ":" + target.Password)),
                "[REDACTED]", StringComparison.Ordinal);
        return value;
    }

    public async Task<string> GetAccessTokenAsync(TargetConnection target, CommandRequest request)
    {
        if (!target.IsCloud || string.IsNullOrWhiteSpace(target.Tenant))
            throw new UsageException("Entra authentication requires a cloud environment and tenant.");
        request.CancellationToken.ThrowIfCancellationRequested();
        var key = target.Tenant + "\n" + target.ClientId + "\n" + target.ClientSecret;
        if (_tokens.TryGetValue(key, out var cached) && cached.Expires > DateTimeOffset.UtcNow.AddMinutes(2))
            return cached.Token;
        if (target.ClientId is null && request.Flag("interactive"))
        {
            var client = PublicClientApplicationBuilder.Create(PublicClientId)
                .WithAuthority($"https://login.microsoftonline.com/{Uri.EscapeDataString(target.Tenant)}")
                .WithRedirectUri("http://localhost").Build();
            var result = await client.AcquireTokenInteractive([ResourceScope]).ExecuteAsync(request.CancellationToken);
            _tokens[key] = (result.AccessToken, result.ExpiresOn);
            return result.AccessToken;
        }
        var authority = $"https://login.microsoftonline.com/{Uri.EscapeDataString(target.Tenant)}/oauth2/v2.0";
        if (target.ClientId is not null)
        {
            if (string.IsNullOrEmpty(target.ClientSecret))
                throw new UsageException("Client credentials require a client secret environment variable.");
            using var content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = target.ClientId, ["client_secret"] = target.ClientSecret,
                ["grant_type"] = "client_credentials", ["scope"] = ResourceScope,
            });
            using var response = await _http.PostAsync(authority + "/token", content, request.CancellationToken);
            return await ReadTokenAsync(response, key, request.CancellationToken);
        }
        using var deviceContent = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = PublicClientId, ["scope"] = ResourceScope + " offline_access",
        });
        using var deviceResponse = await _http.PostAsync(authority + "/devicecode", deviceContent, request.CancellationToken);
        if (!deviceResponse.IsSuccessStatusCode)
            throw new BcDevEnvException($"Device authentication failed (HTTP {(int)deviceResponse.StatusCode}). Check the tenant and its Entra policies.");
        using var deviceJson = JsonDocument.Parse(await deviceResponse.Content.ReadAsStringAsync(request.CancellationToken));
        var root = deviceJson.RootElement;
        var deviceCode = root.GetProperty("device_code").GetString()!;
        await Console.Error.WriteLineAsync($"Sign in at {root.GetProperty("verification_uri").GetString()} using code {root.GetProperty("user_code").GetString()}.");
        var interval = root.TryGetProperty("interval", out var intervalJson) ? Math.Max(1, intervalJson.GetInt32()) : 5;
        var deadline = DateTimeOffset.UtcNow.AddSeconds(root.GetProperty("expires_in").GetInt32());
        while (DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(TimeSpan.FromSeconds(interval), request.CancellationToken);
            using var poll = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = PublicClientId, ["device_code"] = deviceCode,
                ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code",
            });
            using var response = await _http.PostAsync(authority + "/token", poll, request.CancellationToken);
            if (response.IsSuccessStatusCode)
                return await ReadTokenAsync(response, key, request.CancellationToken);
            using var error = JsonDocument.Parse(await response.Content.ReadAsStringAsync(request.CancellationToken));
            var code = error.RootElement.TryGetProperty("error", out var errorCode) ? errorCode.GetString() : null;
            if (code == "slow_down") interval += 5;
            else if (code != "authorization_pending")
                throw new BcDevEnvException("Device sign-in was denied or expired. Sign in again and check Entra policies.");
        }
        throw new BcDevEnvException("Device sign-in expired. Run the command again to sign in.");
    }

    private async Task<string> ReadTokenAsync(HttpResponseMessage response, string key, CancellationToken cancellationToken)
    {
        if (!response.IsSuccessStatusCode)
            throw new BcDevEnvException($"Entra token request failed (HTTP {(int)response.StatusCode}). Check tenant, client credentials, consent, and Business Central permissions.");
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        if (!document.RootElement.TryGetProperty("access_token", out var tokenJson) ||
            string.IsNullOrWhiteSpace(tokenJson.GetString()))
            throw new BcDevEnvException("Entra returned no access token.");
        var token = tokenJson.GetString()!;
        var seconds = document.RootElement.TryGetProperty("expires_in", out var expiry) ? expiry.GetInt32() : 3600;
        _tokens[key] = (token, DateTimeOffset.UtcNow.AddSeconds(seconds));
        return token;
    }
}
