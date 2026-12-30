using System.CommandLine;
using System.CommandLine.Parsing;
using System.Text.Json;
using BcDevEnv.Cli.Infra;

namespace BcDevEnv.Cli.V2;

public sealed class CliApplication
{
    private readonly Func<string, string, CommandRequest, Task<CommandResult>> dispatch;
    private readonly TextWriter output;
    private readonly TextWriter error;

    public CliApplication(Func<string, string, CommandRequest, Task<CommandResult>> dispatch,
        TextWriter? output = null, TextWriter? error = null)
    {
        this.dispatch = dispatch;
        this.output = output ?? Console.Out;
        this.error = error ?? Console.Error;
    }

    public RootCommand CreateRoot()
    {
        var root = new RootCommand("Build, run, publish to, and test Business Central environments.");
        var verbosity = new Option<string>("--verbosity", "-v")
        {
            Description = "Log detail (BCDEVENV_VERBOSITY).",
            Recursive = true,
            DefaultValueFactory = _ => Environment.GetEnvironmentVariable("BCDEVENV_VERBOSITY") ?? "normal",
        };
        verbosity.AcceptOnlyFromAmong("quiet", "minimal", "normal", "detailed", "diagnostic");
        var format = new Option<string>("--output", "-o")
        {
            Description = "Result format: stdout contains only the result.",
            Recursive = true,
            DefaultValueFactory = _ => "text",
        };
        format.AcceptOnlyFromAmong("text", "json");
        var noColor = new Option<bool>("--no-color")
        {
            Description = "Disable colors (also honors NO_COLOR).",
            Recursive = true,
        };
        root.Options.Add(verbosity);
        root.Options.Add(format);
        root.Options.Add(noColor);

        var image = Group(root, "image", "Build and manage Windows images with an empty BC database.");
        Add(image, "build", "Build a platform-matched SQL/BC/web image; Docker only, no host SQL.",
            [
                Value("version", "BC platform artifact version x.y.z.w."),
                Value("artifact-url", "Explicit platform artifact URL."),
                Choice("type", "Artifact type.", "sandbox", "sandbox", "onprem"),
                Value("country", "Country/application family.", "w1"),
                Value("apps", "Microsoft apps: none, all, or comma-separated names.", "none"),
                Many("app-file", "Additional .app packages to install during image provisioning."),
                Value("license", "Optional license path or HTTPS URL; defaults to artifact CRONUS license."),
                Value("tag", "Docker image tag."),
                Choice("isolation", "Windows container isolation.", null, "process", "hyperv"),
                Value("base-image", "Windows Server Core image; defaults to the host OS."),
                Flag("no-cache", "Do not reuse Docker build layers."),
                Value("company", "Optional company created during provisioning."),
                Flag("evaluation-company", "Create an evaluation company."),
                Many("company-codeunit", "Codeunit ID[:method] to initialize the company."),
                Many("server-setting", "BC configuration key=value."),
            ], verbosity, format, noColor);
        Add(image, "list", "List bcdevenv images.", [], verbosity, format, noColor);
        Add(image, "remove", "Remove an image (force required when in use).",
            [Flag("force", "Force image removal.")], verbosity, format, noColor, "tag", 1, 1);

        var container = Group(root, "container", "Run and manage SQL/BC/web containers.");
        Add(container, "create", "Run an image and wait for SQL, BC and the web client.",
            [
                Required("image", "Docker image tag."),
                Value("name", "Container name (generated if omitted)."),
                Choice("auth", "Authentication.", "UserPassword", "UserPassword", "Windows"),
                Username(), Value("password-env", "Password environment variable.", "BCDEVENV_PASSWORD"),
                Flag("password-stdin", "Read password from redirected stdin."),
                Value("memory", "Container memory limit."),
                Choice("isolation", "Windows container isolation.", null, "process", "hyperv"),
                Many("publish", "Publish host:container TCP ports."),
                Value("wait-timeout", "Readiness deadline, e.g. 15m.", "15m"),
                Value("license", "Optional runtime license path or HTTPS URL."),
            ], verbosity, format, noColor);
        foreach (var operation in new[] { "start", "stop", "info" })
            Add(container, operation, $"{operation} a container.", [], verbosity, format, noColor, "name", 1, 1);
        Add(container, "remove", "Remove a container (force required when running).",
            [Flag("force", "Force container removal.")], verbosity, format, noColor, "name", 1, 1);
        Add(container, "list", "List bcdevenv containers.", [], verbosity, format, noColor);
        Add(container, "logs", "Read container logs.",
            [Flag("follow", "Follow until cancelled.")], verbosity, format, noColor, "name", 1, 1);

        var app = Group(root, "app", "Publish and install apps on Docker, on-premises or SaaS.");
        Add(app, "publish", "Validate dependencies, publish, sync and install .app files.",
            TargetOptions().Concat([
                Flag("no-install", "Publish without syncing/installing."),
                Choice("sync-mode", "Schema synchronization mode.", "add", "add", "forcesync", "clean", "development"),
                new Option<bool>("--skip-installed")
                {
                    Description = "Skip an already installed ID/version; use --skip-installed false to disable.",
                    DefaultValueFactory = _ => true,
                },
                Flag("force", "Republish an installed app version."),
            ]).ToArray(), verbosity, format, noColor, "path", 1, int.MaxValue);
        Add(app, "list", "List installed apps on the target.", TargetOptions(), verbosity, format, noColor);

        var test = Group(root, "test", "Run app tests in a BC client session and write JUnit XML.");
        Add(test, "run", "Prepare the test runner, exclude disabled tests, retry/tolerate unstable failures.",
            TargetOptions().Concat([
                Many("app", "Test .app path or extension ID (repeatable)."),
                Value("codeunit", "Codeunit filter, e.g. 130000..139999|50100."),
                Many("method", "Test method name (repeatable)."),
                Choice("test-type", "Test category.", "All", "UnitTest", "IntegrationTest", "Uncategorized", "AITest", "All"),
                Value("required-isolation", "Required isolation filter; omitted runs all apps' isolated tests before Disabled-isolation tests."),
                Many("disabled-tests", "DisabledTests JSON file or directory."),
                Many("unstable-tests", "Unstable test JSON file or directory."),
                Value("unstable-retries", "Retries for listed unstable failing methods.", "1"),
                Value("results", "JUnit XML destination.", "TestResults.xml"),
                Value("suite-name", "Result suite name.", "BusinessCentral"),
                Value("batch-size", "Codeunits per fresh client session (1..50).", "20"),
                Value("timeout", "Whole test run deadline, e.g. 4h.", "4h"),
                Flag("allow-failures", "Return success for test failures, never infrastructure errors."),
            ]).ToArray(), verbosity, format, noColor);
        return root;
    }

    public async Task<int> InvokeAsync(string[] args, CancellationToken cancellationToken = default)
    {
        var parsed = CreateRoot().Parse(args);
        if (parsed.Errors.Count > 0)
        {
            foreach (var parseError in parsed.Errors)
            {
                var message = parseError.Message.StartsWith("Unrecognized command or argument", StringComparison.Ordinal)
                    ? "Unrecognized command or argument. Run --help for supported options."
                    : parseError.Message;
                await error.WriteLineAsync(message);
            }
            return 2;
        }
        return await parsed.InvokeAsync(new InvocationConfiguration
        {
            Output = output,
            Error = error,
            EnableDefaultExceptionHandler = false,
        }, cancellationToken);
    }

    private void Add(Command group, string operation, string description, Option[] options,
        Option<string> verbosity, Option<string> format, Option<bool> noColor,
        string? argumentName = null, int minimum = 0, int maximum = 0)
    {
        var command = new Command(operation, description);
        group.Subcommands.Add(command);
        foreach (var option in options) command.Options.Add(option);
        Argument<string>? singlePath = null;
        Argument<string[]>? paths = null;
        if (argumentName is not null)
        {
            if (maximum == 1)
            {
                singlePath = new Argument<string>(argumentName) { Arity = new ArgumentArity(minimum, maximum) };
                command.Arguments.Add(singlePath);
            }
            else
            {
                paths = new Argument<string[]>(argumentName)
                {
                    Arity = maximum == int.MaxValue ? ArgumentArity.OneOrMore : new ArgumentArity(minimum, maximum),
                };
                command.Arguments.Add(paths);
            }
        }
        command.SetAction(async (ParseResult parsed, CancellationToken cancellationToken) =>
        {
            var request = new CommandRequest
            {
                CancellationToken = cancellationToken,
                Paths = singlePath is not null && parsed.GetValue(singlePath) is { } path
                    ? [path]
                    : paths is null ? [] : parsed.GetValue(paths) ?? [],
            };
            foreach (var option in options)
            {
                var name = option.Name.TrimStart('-');
                switch (option)
                {
                    case Option<string> value:
                        if (parsed.GetValue(value) is { } text) request.Values[name] = [text];
                        break;
                    case Option<string[]> values:
                        request.Values[name] = parsed.GetValue(values) ?? [];
                        break;
                    case Option<bool> flag when parsed.GetValue(flag):
                        request.Flags.Add(name);
                        break;
                }
            }
            var level = parsed.GetValue(verbosity) ?? "normal";
            Log.Verbosity = level;
            Log.NoColor = parsed.GetValue(noColor) || Environment.GetEnvironmentVariable("NO_COLOR") is not null;
            try
            {
                Validate(group.Name, operation, request);
                var result = await dispatch(group.Name, operation, request);
                if (result.Value is not null)
                {
                    var text = parsed.GetValue(format) == "json"
                        ? JsonSerializer.Serialize(result.Value, JsonDefaults.Options)
                        : TextResult(result.Value);
                    await output.WriteLineAsync(text);
                }
                return result.ExitCode;
            }
            catch (OperationCanceledException)
            {
                await error.WriteLineAsync("Cancelled. Any resources retained are identified in the logs.");
                return 130;
            }
            catch (Exception exception)
            {
                await error.WriteLineAsync(level == "diagnostic" ? exception.ToString() : exception.Message);
                return exception is UsageException ? 2 : 1;
            }
        });
    }

    public static void Validate(string group, string operation, CommandRequest request)
    {
        if (group == "image" && operation == "build")
        {
            if (request.Get("artifact-url") is null && request.Get("version") is null)
                throw new UsageException("Specify --version or --artifact-url.");
            if (request.Get("artifact-url") is null && request.Get("version") is { } version &&
                (!Version.TryParse(version, out var parsed) || parsed.Revision < 0))
                throw new UsageException("--version must have four numeric components (x.y.z.w).");
            if (request.Get("apps") is { } apps && string.IsNullOrWhiteSpace(apps))
                throw new UsageException("--apps cannot be empty; use none, all, or comma-separated names.");
        }
        if (group is "app" or "test")
        {
            if (new[] { "container", "server", "environment" }.Count(name => request.Get(name) is not null) != 1)
                throw new UsageException("Specify exactly one target: --container, --server, or --environment.");
            if (request.Get("environment") is not null && string.IsNullOrWhiteSpace(request.Get("tenant")))
                throw new UsageException("--environment requires --tenant.");
            if (request.Get("environment") is null && request.Get("client-id") is not null)
                throw new UsageException("--client-id requires --environment.");
            if (request.Get("server") is { } server &&
                (!Uri.TryCreate(server, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")))
                throw new UsageException("--server must be an absolute HTTP(S) URL.");
            ValidateInteger(request, "dev-port", 1, 65535);
            ValidateInteger(request, "odata-port", 1, 65535);
        }
        if (request.Flag("password-stdin") && request.GetOr("password-env", "BCDEVENV_PASSWORD") != "BCDEVENV_PASSWORD")
            throw new UsageException("--password-stdin and an explicit --password-env cannot be combined.");
        if (request.Get("artifact-url") is { } artifact &&
            (!Uri.TryCreate(artifact, UriKind.Absolute, out var artifactUri) || artifactUri.Scheme != "https"))
            throw new UsageException("--artifact-url must be an absolute HTTPS URL.");
        if (group == "test")
        {
            ValidateInteger(request, "batch-size", 1, 50);
            ValidateInteger(request, "unstable-retries", 0, 100);
            _ = request.Duration("timeout", TimeSpan.FromHours(4));
        }
        if (group == "container" && operation == "create")
        {
            _ = request.Duration("wait-timeout", TimeSpan.FromMinutes(15));
            foreach (var mapping in request.GetAll("publish"))
            {
                var parts = mapping.Split(':');
                if (parts.Length != 2 || parts.Any(part => !int.TryParse(part, out var port) || port is < 1 or > 65535))
                    throw new UsageException("--publish must be hostPort:containerPort with ports between 1 and 65535.");
            }
        }
    }

    private static void ValidateInteger(CommandRequest request, string name, int minimum, int maximum)
    {
        if (request.Get(name) is { } value &&
            (!int.TryParse(value, out var number) || number < minimum || number > maximum))
            throw new UsageException($"--{name} must be an integer between {minimum} and {maximum}.");
    }

    private static string TextResult(object value)
    {
        if (value is string text) return text;
        var result = JsonSerializer.SerializeToElement(value, JsonDefaults.Options);
        if (result.ValueKind == JsonValueKind.Array)
            return string.Join(Environment.NewLine, result.EnumerateArray().Select(SummaryRow));
        if (result.ValueKind != JsonValueKind.Object) return result.ToString();
        if (result.TryGetProperty("results", out var results) && result.TryGetProperty("total", out var total))
            return $"Tests: {total}; passed: {Field(result, "passed")}; failed: {Field(result, "failed")}; " +
                   $"tolerated: {Field(result, "tolerated")}; skipped: {Field(result, "skipped")}.{Environment.NewLine}Results: {results}";
        if (result.TryGetProperty("image", out var image))
        {
            if (result.TryGetProperty("name", out var name))
                return $"Container: {name}; image: {image}; authentication: {Field(result, "authentication")}.{Environment.NewLine}" +
                       $"Development endpoint: {Field(result, "devEndpointUrl")}";
            return $"Image: {image}; BC: {Field(result, "version")}; country: {Field(result, "country")}; " +
                   $"apps: {(result.TryGetProperty("apps", out var imageApps) ? imageApps.GetArrayLength() : 0)}.";
        }
        if (result.TryGetProperty("apps", out var apps) && apps.ValueKind == JsonValueKind.Array)
            return string.Join(Environment.NewLine, apps.EnumerateArray().Select(SummaryRow));
        return string.Join(Environment.NewLine, result.EnumerateObject().Select(property => $"{property.Name}: {property.Value}"));
    }

    private static string Field(JsonElement value, string name) =>
        value.TryGetProperty(name, out var field) ? field.ToString() : "-";

    private static string SummaryRow(JsonElement value) => value.ValueKind == JsonValueKind.Object
        ? string.Join("  ", value.EnumerateObject()
            .Where(property => property.Value.ValueKind is not (JsonValueKind.Array or JsonValueKind.Object))
            .Select(property => $"{property.Name}: {property.Value}"))
        : value.ToString();

    private static Command Group(RootCommand root, string name, string description)
    {
        var group = new Command(name, description);
        root.Subcommands.Add(group);
        return group;
    }

    private static Option<string> Value(string name, string description, string? fallback = null) =>
        new($"--{name}") { Description = description, DefaultValueFactory = _ => fallback! };

    private static Option<string> Required(string name, string description) =>
        new($"--{name}") { Description = description, Required = true };

    private static Option<string> Choice(string name, string description, string? fallback, params string[] choices)
    {
        var option = Value(name, description, fallback);
        option.AcceptOnlyFromAmong(choices);
        return option;
    }

    private static Option<bool> Flag(string name, string description) => new($"--{name}") { Description = description };
    private static Option<string[]> Many(string name, string description) => new($"--{name}")
    {
        Description = description,
        Arity = ArgumentArity.OneOrMore,
        AllowMultipleArgumentsPerToken = false,
    };

    private static Option<string> Username() => new("--username")
    {
        Description = "User name (BCDEVENV_USERNAME; default admin).",
        DefaultValueFactory = _ => Environment.GetEnvironmentVariable("BCDEVENV_USERNAME") ?? "admin",
    };

    private static Option[] TargetOptions() =>
    [
        Value("container", "bcdevenv container name (connection resolved from labels)."),
        Value("server", "On-premises HTTP(S) server URL."),
        Value("server-instance", "BC server instance (default BC; container labels when targeting a container)."),
        Value("dev-port", "Development endpoint TCP port (default 7049; container labels for containers)."),
        Value("odata-port", "OData TCP port (default 7048; container labels for containers)."),
        Choice("auth", "On-premises authentication (default UserPassword; container labels for containers).", null, "UserPassword", "Windows"),
        Value("environment", "SaaS environment name."),
        Value("tenant", "Entra tenant ID or domain."),
        Value("client-id", "SaaS service principal application ID."),
        Value("client-secret-env", "Service principal secret environment variable.", "BCDEVENV_CLIENT_SECRET"),
        Value("username", "Username (BCDEVENV_USERNAME, otherwise container labels or admin).",
            Environment.GetEnvironmentVariable("BCDEVENV_USERNAME")),
        Value("password-env", "Password environment variable.", "BCDEVENV_PASSWORD"),
        Flag("password-stdin", "Read password from redirected stdin."),
        Value("company", "Company name."),
        Value("altool", "AL tool executable/DLL (BCDEVENV_ALTOOL)."),
        Value("altool-version", "Development Tools NuGet package version.", "30.0.44.47290-beta"),
    ];
}
