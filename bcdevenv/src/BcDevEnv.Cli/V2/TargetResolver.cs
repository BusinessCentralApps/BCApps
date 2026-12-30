using System.Text.Json;
using BcDevEnv.Cli.Infra;

namespace BcDevEnv.Cli.V2;

public sealed class TargetResolver(IProcessRunner? processRunner = null) : ITargetResolver
{
    private readonly IProcessRunner _process = processRunner ?? new ProcessRunner();

    public async Task<TargetConnection> ResolveAsync(CommandRequest request)
    {
        request.CancellationToken.ThrowIfCancellationRequested();
        var container = request.Get("container");
        var server = request.Get("server");
        var environment = request.Get("environment");
        if (new[] { container, server, environment }.Count(v => !string.IsNullOrWhiteSpace(v)) != 1)
            throw new UsageException("Specify exactly one of --container, --server, or --environment.");

        if (environment is not null)
        {
            var tenant = request.Require("tenant");
            if (string.IsNullOrWhiteSpace(tenant))
                throw new UsageException("--tenant cannot be empty.");
            var clientId = request.Get("client-id");
            var secretVariable = request.GetOr("client-secret-env", "BCDEVENV_CLIENT_SECRET");
            var secret = Environment.GetEnvironmentVariable(secretVariable);
            if (clientId is not null && string.IsNullOrWhiteSpace(secret))
                throw new UsageException($"--client-id requires a secret in environment variable {secretVariable}.");
            if (clientId is null && request.Get("client-secret-env") is not null)
                throw new UsageException("--client-secret-env requires --client-id.");
            return new TargetConnection
            {
                Environment = environment, Tenant = tenant, Authentication = "AAD",
                ClientId = clientId, ClientSecret = clientId is null ? null : secret,
                Server = "https://api.businesscentral.dynamics.com",
            };
        }

        TargetConnection target;
        if (container is not null)
        {
            var result = await _process.RunAsync("docker", ["inspect", container], request.CancellationToken);
            if (result.ExitCode != 0)
                throw new BcDevEnvException($"Cannot inspect container '{container}'. Check its name and that Docker is running.");
            try
            {
                using var document = JsonDocument.Parse(result.StandardOutput);
                var labels = document.RootElement[0].GetProperty("Config").GetProperty("Labels");
                if (!labels.TryGetProperty("bcdevenv.connection", out var connection))
                    throw new BcDevEnvException($"Container '{container}' has no bcdevenv connection label. Use --server for containers not created by bcdevenv.");
                target = JsonSerializer.Deserialize<TargetConnection>(connection.GetString()!, JsonDefaults.Options)
                    ?? throw new JsonException();
                target = target with
                {
                    Container = container, Password = null, ClientSecret = null, ClientId = null,
                    Environment = null, Tenant = null,
                };
                if (Uri.TryCreate(target.Server, UriKind.Absolute, out var containerUri) &&
                    containerUri.Host.Equals(container, StringComparison.OrdinalIgnoreCase) &&
                    document.RootElement[0].TryGetProperty("NetworkSettings", out var networkSettings) &&
                    networkSettings.TryGetProperty("Networks", out var networks))
                {
                    var ip = networks.EnumerateObject().Select(n =>
                            n.Value.TryGetProperty("IPAddress", out var address) ? address.GetString() : null)
                        .FirstOrDefault(a => !string.IsNullOrWhiteSpace(a));
                    if (ip is not null)
                        target = target with { Server = new UriBuilder(containerUri) { Host = ip }.Uri.GetLeftPart(UriPartial.Path).TrimEnd('/') };
                }
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or ArgumentException)
            {
                throw new BcDevEnvException($"Container '{container}' has invalid connection labels. Recreate it or specify --server.");
            }
        }
        else
        {
            target = new TargetConnection
            {
                Server = server!,
                ServerInstance = request.GetOr("server-instance", "BC"),
                DevPort = request.Int("dev-port", 7049),
                OdataPort = request.Int("odata-port", 7048),
                Authentication = request.GetOr("auth", "UserPassword"),
            };
        }
        if (!Uri.TryCreate(target.Server, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https") || !string.IsNullOrEmpty(uri.UserInfo) ||
            !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            throw new UsageException("The target server must be an absolute HTTP(S) URL without embedded credentials, query, or fragment.");
        if (target.DevPort is < 1 or > 65535 || target.OdataPort is < 1 or > 65535)
            throw new UsageException("Target ports must be between 1 and 65535.");
        if (string.IsNullOrWhiteSpace(target.ServerInstance))
            throw new UsageException("--server-instance cannot be empty.");
        var authentication = request.Get("auth") ?? target.Authentication;
        if (AuthenticationNames.IsUserPassword(authentication))
            authentication = "UserPassword";
        else if (string.Equals(authentication, "Windows", StringComparison.OrdinalIgnoreCase))
            authentication = "Windows";
        else
            throw new UsageException("--auth must be UserPassword or Windows.");
        var username = request.Get("username") ?? Environment.GetEnvironmentVariable("BCDEVENV_USERNAME") ?? target.Username;
        var password = authentication == "UserPassword" ? await request.PasswordAsync() : null;
        if (authentication == "UserPassword" && (string.IsNullOrWhiteSpace(username) || string.IsNullOrEmpty(password)))
            throw new UsageException("UserPassword authentication requires --username (or BCDEVENV_USERNAME) and a password from --password-env or --password-stdin.");
        return target with { Authentication = authentication, Username = username, Password = password };
    }
}
