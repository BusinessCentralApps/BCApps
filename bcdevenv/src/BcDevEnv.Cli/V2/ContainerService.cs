using System.Text.Json;
using BcDevEnv.Cli.Infra;

namespace BcDevEnv.Cli.V2;

public sealed record ContainerConnection(string Name, string Image, string Authentication, string Username,
    string Server, string ServerInstance = "BC", int DevPort = 7049, int OdataPort = 7048, int ApiPort = 7052,
    string WebClientUrl = "", string DevEndpointUrl = "");

public sealed class ContainerService : IContainerService
{
    public const string ConnectionLabel = "bcdevenv.connection";
    private readonly DockerClient docker;
    private readonly IArtifactService artifacts;
    private readonly Func<TimeSpan, CancellationToken, Task> delay;
    private readonly Action<string> log;

    public ContainerService() : this(new ProcessRunner(), new ArtifactService()) { }
    public ContainerService(IProcessRunner runner, IArtifactService? artifacts = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null, Action<string>? log = null)
    {
        docker = new(runner);
        this.artifacts = artifacts ?? new ArtifactService();
        this.delay = delay ?? Task.Delay;
        this.log = log ?? Console.Error.WriteLine;
    }

    public async Task<CommandResult> RunAsync(string operation, CommandRequest request)
    {
        var ct = request.CancellationToken;
        if (operation == "create") return await CreateAsync(request);
        if (operation == "list")
        {
            var result = await docker.RunAsync(["container", "ls", "--all", "--filter", "label=bcdevenv.container=true", "--format", "{{json .}}"], ct);
            return new(ImageService.ParseLines(result.StandardOutput));
        }
        var name = request.Paths.SingleOrDefault() ?? throw new UsageException("Specify exactly one container name.");
        if (operation == "info") return new(await ResolveConnectionAsync(name, ct));
        if (operation == "logs")
        {
            if (request.Flag("follow"))
            {
                // Poll bounded snapshots to preserve the captured process-runner contract while
                // displaying live log updates on stderr (stdout remains the command result).
                var seen = new HashSet<string>(StringComparer.Ordinal);
                DateTimeOffset? since = null;
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    var started = DateTimeOffset.UtcNow;
                    var snapshot = new List<string> { "logs", "--timestamps" };
                    if (since is not null) { snapshot.Add("--since"); snapshot.Add(since.Value.ToString("O")); }
                    snapshot.Add(name);
                    var output = await docker.RunAsync(snapshot, ct);
                    foreach (var line in (output.StandardOutput + output.StandardError).Split('\n', StringSplitOptions.RemoveEmptyEntries))
                        if (seen.Add(line)) log(line);
                    if (seen.Count > 10000) seen.Clear();
                    since = started.AddSeconds(-1);
                    await delay(TimeSpan.FromSeconds(1), ct);
                }
            }
            var args = new List<string> { "logs" };
            args.Add(name);
            var result = await docker.RunAsync(args, ct);
            return new(new { name, logs = result.StandardOutput + result.StandardError });
        }
        if (operation is not ("start" or "stop" or "remove")) throw new UsageException($"Unknown container operation '{operation}'.");
        var command = new List<string> { operation == "remove" ? "rm" : operation };
        if (operation == "remove" && request.Flag("force")) command.Add("--force");
        command.Add(name);
        await docker.RunAsync(command, ct);
        if (operation == "start")
        {
            await WaitReadyAsync(name, request.Duration("wait-timeout", TimeSpan.FromMinutes(15)), ct);
            return new(await ResolveConnectionAsync(name, ct));
        }
        return new(new { name, status = operation == "stop" ? "stopped" : "removed" });
    }

    private async Task<CommandResult> CreateAsync(CommandRequest request)
    {
        var image = request.Require("image");
        var name = request.Get("name") ?? $"bcdevenv-{Guid.NewGuid():N}";
        if (!System.Text.RegularExpressions.Regex.IsMatch(name, "^[a-zA-Z0-9][a-zA-Z0-9_.-]*$"))
            throw new UsageException("--name must be a valid Docker container name.");
        var authentication = request.GetOr("auth", "UserPassword");
        if (!authentication.Equals("UserPassword", StringComparison.OrdinalIgnoreCase) && !authentication.Equals("Windows", StringComparison.OrdinalIgnoreCase))
            throw new UsageException("--auth must be UserPassword or Windows.");
        authentication = authentication.Equals("Windows", StringComparison.OrdinalIgnoreCase) ? "Windows" : "UserPassword";
        var username = request.Get("username") ?? Environment.GetEnvironmentVariable("BCDEVENV_USERNAME") ?? "admin";
        var password = authentication == "UserPassword" ? await request.PasswordAsync() : null;
        if (authentication == "UserPassword" && string.IsNullOrEmpty(password))
            throw new UsageException("UserPassword authentication requires a password from BCDEVENV_PASSWORD, --password-env or --password-stdin.");
        var ct = request.CancellationToken;
        var timeout = request.Duration("wait-timeout", TimeSpan.FromMinutes(15));
        await docker.RequireWindowsAsync(ct);
        var connection = ConnectionFor(name, image, authentication, username, request.GetAll("publish"));
        var ownershipDirectory = Path.Combine(Environment.CurrentDirectory, ".bcdevenv", "containers");
        Directory.CreateDirectory(ownershipDirectory);
        var cidFile = Path.Combine(ownershipDirectory, Guid.NewGuid().ToString("N") + ".cid");
        var args = new List<string> { "create", "--name", name, "--label", "bcdevenv.container=true",
            "--label", $"{ConnectionLabel}={JsonSerializer.Serialize(connection, JsonDefaults.Options)}",
            "--env", "ACCEPT_EULA=Y", "--cidfile", cidFile };
        if (request.Get("memory") is { } memory) { args.Add("--memory"); args.Add(memory); }
        if (request.Get("isolation") is { } isolation) { args.Add("--isolation"); args.Add(isolation); }
        foreach (var publish in request.GetAll("publish")) { args.Add("--publish"); args.Add(publish); }
        args.Add(image);
        args.Add("--authentication");
        args.Add(authentication);
        var created = false;
        var licenseDir = Path.Combine(Environment.CurrentDirectory, ".bcdevenv", "licenses", Guid.NewGuid().ToString("N"));
        try
        {
            await docker.RunAsync(args, ct);
            created = true;
            await docker.RunAsync(["start", name], ct);
            var readyDeadline = DateTimeOffset.UtcNow + timeout;
            // This first check includes SQL and the management endpoint, but the web/dev endpoints
            // are checked only after the SUPER credential has been configured.
            await WaitReadyAsync(name, timeout, ct, servicesOnly: true);
            string? licensePath = null;
            if (request.Get("license") is { } source)
            {
                var license = await artifacts.LicenseAsync(source, licenseDir, ct);
                licensePath = @"C:\bcdevenv\runtime.bclicense";
                await docker.RunAsync(["cp", license, $"{name}:{licensePath}"], ct);
            }
            var input = JsonSerializer.Serialize(new { username, password, license = licensePath, authentication }, JsonDefaults.Options);
            await docker.RunAsync(["exec", "--interactive", name, @"C:\Program Files\dotnet\dotnet.exe", @"C:\bcdevenv\cli\bcdevenv.dll",
                "provision", "--configure", "--password-stdin"], ct, input);
            var remaining = readyDeadline - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero)
                throw new BcDevEnvException($"Container '{name}' exceeded --wait-timeout during credential configuration.");
            await WaitReadyAsync(name, remaining, ct);
            return new(await ResolveConnectionAsync(name, ct));
        }
        catch (Exception ex) when (created || File.Exists(cidFile))
        {
            try
            {
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                var ownedId = File.Exists(cidFile) ? (await File.ReadAllTextAsync(cidFile, cleanup.Token)).Trim() : name;
                await docker.RunAsync(["rm", "--force", ownedId], cleanup.Token);
            }
            catch
            {
                if (ex is OperationCanceledException) throw new OperationCanceledException($"Cancelled; partial container '{name}' remains. Remove it with container remove {name} --force.", ex, ct);
                throw new BcDevEnvException($"Container creation failed; partial container '{name}' remains. Remove it with container remove {name} --force.");
            }
            throw;
        }
        finally
        {
            if (Directory.Exists(licenseDir)) Directory.Delete(licenseDir, true);
            if (File.Exists(cidFile)) File.Delete(cidFile);
        }
    }

    public static ContainerConnection ConnectionFor(string name, string image, string authentication, string username, IReadOnlyList<string> publish)
    {
        var ports = new Dictionary<int, int>();
        foreach (var value in publish)
        {
            var fields = value.Split(':');
            if (fields.Length is < 2 or > 3 || !int.TryParse(fields[^2], out var hostPort)
                || !int.TryParse(fields[^1], out var containerPort) || hostPort is < 1 or > 65535 || containerPort is < 1 or > 65535)
                throw new UsageException("--publish must be host:container (or host-ip:host:container) with valid ports.");
            ports[containerPort] = hostPort;
        }
        // Ports not published are reachable over the container's own IP on a Windows host.
        var apiPublished = new[] { 7049, 7048, 7052 }.All(ports.ContainsKey);
        var host = apiPublished ? "localhost" : name;
        var server = $"http://{host}";
        var dev = apiPublished ? ports[7049] : 7049;
        var web = ports.GetValueOrDefault(80, 80);
        return new(name, image, authentication, username, server, DevPort: dev,
            OdataPort: apiPublished ? ports[7048] : 7048, ApiPort: apiPublished ? ports[7052] : 7052,
            WebClientUrl: $"http://{(ports.ContainsKey(80) ? "localhost" : name)}{(web == 80 ? "" : $":{web}")}/BC/",
            DevEndpointUrl: $"{server}:{dev}/BC/dev");
    }

    public async Task<ContainerConnection> ResolveConnectionAsync(string name, CancellationToken ct = default)
    {
        var result = await docker.RunAsync(["inspect", name], ct);
        using var document = JsonDocument.Parse(result.StandardOutput);
        var root = document.RootElement[0];
        var labels = root.GetProperty("Config").GetProperty("Labels");
        if (!labels.TryGetProperty(ConnectionLabel, out var label))
            throw new BcDevEnvException($"Container '{name}' has no bcdevenv connection label. Use --server for containers created by other tools.");
        var connection = JsonSerializer.Deserialize<ContainerConnection>(label.GetString()!, JsonDefaults.Options)
            ?? throw new BcDevEnvException($"Container '{name}' has an invalid connection label.");
        if (root.TryGetProperty("NetworkSettings", out var network) && network.TryGetProperty("Networks", out var networks))
        {
            var ip = networks.EnumerateObject().Select(n => n.Value.TryGetProperty("IPAddress", out var value) ? value.GetString() : null)
                .FirstOrDefault(value => !string.IsNullOrEmpty(value));
            if (ip is not null)
                connection = connection with
                {
                    Server = connection.Server.Replace($"http://{connection.Name}", $"http://{ip}", StringComparison.OrdinalIgnoreCase),
                    WebClientUrl = connection.WebClientUrl.Replace($"http://{connection.Name}", $"http://{ip}", StringComparison.OrdinalIgnoreCase),
                    DevEndpointUrl = connection.DevEndpointUrl.Replace($"http://{connection.Name}", $"http://{ip}", StringComparison.OrdinalIgnoreCase),
                };
        }
        return connection;
    }

    private async Task WaitReadyAsync(string name, TimeSpan timeout, CancellationToken ct, bool servicesOnly = false)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout);
        try
        {
            while (true)
            {
                deadline.Token.ThrowIfCancellationRequested();
                var state = await docker.RunAsync(["inspect", "--format", "{{.State.Running}}", name], deadline.Token);
                if (!state.StandardOutput.Trim().Equals("true", StringComparison.OrdinalIgnoreCase))
                    throw new BcDevEnvException($"Container '{name}' exited before its services became ready. Inspect container logs {name}.");
                try
                {
                    var args = new List<string> { "exec", name, "powershell.exe", "-NoProfile", "-ExecutionPolicy", "Bypass",
                        "-File", @"C:\bcdevenv\Test-Ready.ps1" };
                    if (servicesOnly) args.Add("-ServicesOnly");
                    await docker.RunAsync(args, deadline.Token);
                    return;
                }
                catch (BcDevEnvException) { await delay(TimeSpan.FromSeconds(5), deadline.Token); }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new BcDevEnvException($"Container '{name}' did not become SQL/BC/web/developer-endpoint ready within {timeout}. Inspect container logs {name}.");
        }
    }
}
