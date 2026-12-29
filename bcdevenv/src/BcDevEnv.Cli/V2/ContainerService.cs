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
            Log.Info($"Waiting for container '{name}' SQL and BC services...");
            await WaitReadyAsync(name, timeout, ct, servicesOnly: true);
            await CapturePreConfigurationWebDiagnosticAsync(name, password, readyDeadline - DateTimeOffset.UtcNow, ct);
            string? licensePath = null;
            if (request.Get("license") is { } source)
            {
                var license = await artifacts.LicenseAsync(source, licenseDir, ct);
                licensePath = @"C:\bcdevenv\runtime.bclicense";
                await docker.RunAsync(["cp", license, $"{name}:{licensePath}"], ct);
            }
            var input = JsonSerializer.Serialize(new { username, password, license = licensePath, authentication }, JsonDefaults.Options);
            Log.Info($"Configuring container '{name}' {authentication} authentication and SUPER access...");
            await docker.ConfigureAsync(["exec", "--interactive", name, @"C:\Program Files\dotnet\dotnet.exe", @"C:\bcdevenv\cli\bcdevenv.dll",
                "provision", "--configure", "--password-stdin"], ct, input, password);
            var remaining = readyDeadline - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero)
                throw new BcDevEnvException($"Container '{name}' exceeded --wait-timeout during credential configuration.");
            Log.Info($"Waiting for container '{name}' SQL/BC/web/developer endpoint readiness...");
            await WaitReadyAsync(name, remaining, ct, password: password);
            var readyConnection = await ResolveConnectionAsync(name, ct);
            Log.Success($"Container '{name}' is ready; {authentication} authentication and SUPER access configured.");
            return new(readyConnection);
        }
        catch (Exception ex) when (created || File.Exists(cidFile))
        {
            var diagnostics = await CaptureFailureDiagnosticsAsync(name, password);
            var message = SensitiveOutput.Redact(ex.Message, password) + diagnostics;
            try
            {
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                var ownedId = File.Exists(cidFile) ? (await File.ReadAllTextAsync(cidFile, cleanup.Token)).Trim() : name;
                await docker.RunAsync(["rm", "--force", ownedId], cleanup.Token);
            }
            catch
            {
                message += $"\nPartial container '{name}' remains. Remove it with container remove {name} --force.";
                if (ex is OperationCanceledException) throw new OperationCanceledException(message, ct);
                throw new BcDevEnvException(message);
            }
            if (ex is OperationCanceledException) throw new OperationCanceledException(message, ct);
            if (ex is UsageException) throw new UsageException(message);
            throw new BcDevEnvException(message);
        }
        finally
        {
            if (Directory.Exists(licenseDir)) Directory.Delete(licenseDir, true);
            if (File.Exists(cidFile)) File.Delete(cidFile);
        }
    }

    private async Task<string> CaptureFailureDiagnosticsAsync(string name, string? password)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var result = await docker.RunAsync(["logs", "--tail", "100", name], timeout.Token);
            var text = SensitiveOutput.Tail(result.StandardOutput + result.StandardError, password);
            return text.Length == 0 ? "\nContainer startup log tail was empty."
                : "\nContainer startup log tail (captured before cleanup):\n" + text;
        }
        catch
        {
            return "\nContainer startup log tail could not be captured within 10 seconds.";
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

    public Task WaitForReadyAsync(string name, TimeSpan timeout, CancellationToken ct) => WaitReadyAsync(name, timeout, ct);

    private async Task CapturePreConfigurationWebDiagnosticAsync(string name, string? password, TimeSpan remaining, CancellationToken ct)
    {
        if (remaining <= TimeSpan.Zero) return;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(remaining < TimeSpan.FromSeconds(15) ? remaining : TimeSpan.FromSeconds(15));
        try
        {
            var probe = await docker.ProbeAsync(["exec", name, "powershell.exe", "-NoProfile", "-ExecutionPolicy",
                "Bypass", "-File", @"C:\bcdevenv\Test-Ready.ps1", "-WebOnly"], deadline.Token);
            var diagnostic = SensitiveOutput.Tail(probe.StandardOutput + "\n" + probe.StandardError, password, 8192);
            log($"Container '{name}' web diagnostic before credential configuration (exit {probe.ExitCode}):\n{diagnostic}");
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            log($"Container '{name}' one-shot pre-configuration web diagnostic did not complete: "
                + SensitiveOutput.Tail(ex.Message, password, 1024));
        }
    }

    public async Task CompletePermissionBootstrapAsync(string containerName, string serverInstance,
        bool requireModern, CancellationToken ct)
    {
        var arguments = new List<string>
        {
            "exec", containerName, @"C:\Program Files\dotnet\dotnet.exe", @"C:\bcdevenv\cli\bcdevenv.dll",
            "provision", "--complete-permission-bootstrap", "--instance", serverInstance,
        };
        if (requireModern) arguments.Add("--require-modern-permissions");
        var process = await docker.RunAsync(arguments, ct);
        bool restored;
        bool modern;
        try
        {
            using var json = JsonDocument.Parse(process.StandardOutput);
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count() != 2
                || !root.TryGetProperty("restored", out var restore) || restore.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
                || !root.TryGetProperty("modern", out var mode) || mode.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new JsonException();
            restored = restore.GetBoolean();
            modern = mode.GetBoolean();
        }
        catch (JsonException)
        {
            throw new BcDevEnvException("Container permission bootstrap returned invalid JSON; expected exactly restored and modern booleans.");
        }
        if (requireModern && !modern)
            throw new BcDevEnvException("Modern AL permissions are required before running container tests.");
        if (restored) await WaitReadyAsync(containerName, TimeSpan.FromMinutes(15), ct);
    }

    private async Task WaitReadyAsync(string name, TimeSpan timeout, CancellationToken ct, bool servicesOnly = false, string? password = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout);
        string? lastProbe = null;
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
                    var probe = await docker.ProbeAsync(args, deadline.Token);
                    if (probe.ExitCode == 0) return;
                    var diagnostic = SensitiveOutput.Tail(probe.StandardOutput + "\n" + probe.StandardError, password, 8192);
                    if (diagnostic.Length == 0) diagnostic = $"Readiness probe exited {probe.ExitCode} without output.";
                    if (diagnostic != lastProbe) Log.Info($"Container '{name}' health probe:\n{diagnostic}");
                    lastProbe = diagnostic;
                    await delay(TimeSpan.FromSeconds(5), deadline.Token);
                }
                catch (BcDevEnvException ex)
                {
                    lastProbe = SensitiveOutput.Tail(ex.Message, password, 4096);
                    await delay(TimeSpan.FromSeconds(5), deadline.Token);
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new BcDevEnvException($"Container '{name}' did not become SQL/BC/web/developer-endpoint ready within {timeout}. Inspect container logs {name}."
                + "\nLast readiness probe:\n" + (lastProbe ?? "No probe returned component diagnostics."));
        }
    }
}
