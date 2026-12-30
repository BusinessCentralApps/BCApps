using System.Diagnostics;
using System.Text.Json;
using BcDevEnv.Cli.Infra;
using BcDevEnv.Cli.Nav;
using BcDevEnv.Cli.Testing;

namespace BcDevEnv.Cli.V2;

public sealed record TestFailure(string? ExtensionId, int? CodeunitId, string? CodeunitName, string Method, string? Message);
public sealed record TestCommandResult(string Results, int Total, int Passed, int Failed, int Tolerated,
    int Skipped, int Disabled, double DurationSeconds, IReadOnlyList<TestFailure> Failures,
    IReadOnlyList<string> InfrastructureErrors);

public sealed class TestService : ITestService
{
    private readonly ITargetResolver _targets;
    private readonly IAlToolService _tool;
    private readonly IAppPublisher _apps;
    private readonly ITestPreparation _preparation;
    private readonly ITestExecutor _executor;
    private readonly ITestFileSystem _files;
    private readonly ContainerService _containers;

    public TestService() : this(new TargetResolver(), new AlToolService(), new AppService()) { }

    public TestService(ITargetResolver targets, IAlToolService tool, IAppPublisher apps,
        ITestPreparation? preparation = null, ITestExecutor? executor = null, ITestFileSystem? files = null,
        IProcessRunner? processes = null, HttpMessageHandler? http = null)
    {
        _targets = targets;
        _tool = tool;
        _apps = apps;
        _files = files ?? new TestFileSystem();
        var processRunner = processes ?? new ProcessRunner();
        _containers = new ContainerService(processRunner);
        _preparation = preparation ?? new TestPreparation(tool, apps, _files, processRunner, http);
        _executor = executor ?? new ClientSessionTestExecutor(tool, _files);
    }

    public async Task<CommandResult> RunAsync(string operation, CommandRequest request)
    {
        if (operation != "run") throw new UsageException($"Unknown test operation '{operation}'.");
        Validate(request);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(request.CancellationToken);
        deadline.CancelAfter(request.Duration("timeout", TimeSpan.FromHours(4)));
        var active = CopyRequest(request, deadline.Token);
        var watch = Stopwatch.StartNew();
        var run = new TestRunResult();
        var errors = new List<string>();
        var tolerated = 0;
        var results = Path.GetFullPath(request.GetOr("results", "TestResults.xml"));
        try
        {
            var target = await _targets.ResolveAsync(active);
            if (active.Get("container") is { } container)
            {
                try
                {
                    await _containers.CompletePermissionBootstrapAsync(container, target.ServerInstance,
                        requireModern: true, active.CancellationToken);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    throw new BcDevEnvException("Tests cannot run until the container's modern extension-based permissions are restored: " + ex.Message, ex);
                }
            }
            var apps = await ResolveAppsAsync(target, active);
            var unstable = await UnstableTestCatalog.LoadAsync(active.GetAll("unstable-tests"), _files, deadline.Token);
            var permissionsMock = await _preparation.EnsureAsync(target, active);
            var selections = new List<(AppDescriptor App, DisabledTestCatalog Disabled)>();
            foreach (var app in apps)
            {
                var disabled = await LoadDisabledAsync(active.GetAll("disabled-tests"), app.Name, deadline.Token);
                selections.Add((app, disabled));
            }
            foreach (var isolation in IsolationPasses(active))
            {
                foreach (var (app, disabled) in selections)
                {
                    try
                    {
                        var prepared = await _preparation.PrepareAsync(app, target, active, isolation, disabled.ToRunnerJson());
                        prepared = SelectMethods(prepared, active.GetAll("method"), app);
                        var executed = await _executor.RunAsync(prepared, target, active, permissionsMock);
                        errors.AddRange(executed.RunnerErrors);
                        var verification = disabled.Verify(executed.Result);
                        if (!verification.IsValid)
                            errors.Add("A disabled test executed or an unlisted test was disabled; DisabledTests exclusion failed.");
                        if (executed.RunnerErrors.Count == 0 && verification.IsValid)
                            tolerated += await RetryUnstableAsync(prepared, executed.Result, unstable, target, active, permissionsMock, errors);
                        Merge(run, executed.Result);
                    }
                    finally
                    {
                        // Use the same cancellation token; an interrupted operation must not start more network work.
                        await _preparation.EndAsync(target, active);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (!request.CancellationToken.IsCancellationRequested)
        {
            errors.Add("The whole test run timed out. Increase --timeout or reduce the test selection.");
        }
        catch (OperationCanceledException) { throw; }
        catch (UsageException) { throw; }
        catch (Exception ex)
        {
            errors.Add(ex.Message);
        }

        var document = JUnitResultWriter.ToDocument(run, request.GetOr("suite-name", "BusinessCentral"));
        foreach (var properties in document.Descendants("properties"))
        {
            var legacy = properties.Elements("property").FirstOrDefault(p => (string?)p.Attribute("name") == "extensionid");
            if (legacy != null) properties.Add(new System.Xml.Linq.XElement("property",
                new System.Xml.Linq.XAttribute("name", "extensionId"), new System.Xml.Linq.XAttribute("value", (string?)legacy.Attribute("value") ?? "")));
        }
        _files.CreateDirectory(Path.GetDirectoryName(results)!);
        await _files.WriteAsync(results, document.ToString(), request.CancellationToken);
        var failures = run.Codeunits.SelectMany(c => c.Methods.Where(m => m.Outcome == TestOutcome.Failed)
            .Select(m => new TestFailure(c.ExtensionId, c.CodeunitId, c.CodeunitName ?? c.Name, m.Name, m.Message))).ToArray();
        var disabledCount = run.Codeunits.Sum(c => c.Methods.Count(m => m.Message == TestSkipReasons.DisabledByDisabledTests));
        var value = new TestCommandResult(results, run.Total, run.Passed, run.Failed, tolerated,
            run.Skipped, disabledCount, watch.Elapsed.TotalSeconds, failures, errors);
        foreach (var error in errors) await Console.Error.WriteLineAsync(error);
        return new CommandResult(value, errors.Count > 0 ? 1 : run.AnyFailed && !request.Flag("allow-failures") ? 3 : 0);
    }

    private async Task<IReadOnlyList<AppDescriptor>> ResolveAppsAsync(TargetConnection target, CommandRequest request)
    {
        var metadataRequest = CopyRequest(request, request.CancellationToken);
        metadataRequest.Values.Remove("company");
        var installed = await _apps.ListAsync(target, metadataRequest);
        if (request.GetAll("app").Count == 0)
            return installed.Where(a => !a.Id.Equals(TestPreparation.RunnerId, StringComparison.OrdinalIgnoreCase)).ToArray();
        var selected = new List<AppDescriptor>();
        foreach (var input in request.GetAll("app"))
        {
            AppDescriptor? app;
            if (Guid.TryParse(input, out var id))
                app = installed.FirstOrDefault(a => Guid.TryParse(a.Id, out var candidate) && id == candidate);
            else
            {
                if (!_files.FileExists(input)) throw new UsageException($"Test app not found: '{input}'.");
                var manifest = await _tool.RunAsync("GetPackageManifest", [Path.GetFullPath(input)], target, request);
                if (manifest.ExitCode != 0) throw new BcDevEnvException($"Could not read test app manifest: {manifest.StandardError}");
                using var json = AlToolTestRunner.ParseOutput(manifest.StandardOutput);
                var root = json.RootElement;
                if (root.TryGetProperty("data", out var data)) root = data;
                if (root.TryGetProperty("manifest", out var nested)) root = nested;
                app = new AppDescriptor(root.GetProperty("id").GetString()!, root.GetProperty("name").GetString()!,
                    root.GetProperty("publisher").GetString()!, root.GetProperty("version").GetString()!, input);
                if (!installed.Any(a => a.Id.Equals(app.Id, StringComparison.OrdinalIgnoreCase)))
                    throw new BcDevEnvException($"Test app '{app.Name}' is not installed. Publish it with 'app publish' first.");
            }
            if (app == null) throw new BcDevEnvException($"Test app '{input}' is not installed.");
            if (!selected.Any(a => a.Id.Equals(app.Id, StringComparison.OrdinalIgnoreCase))) selected.Add(app);
        }
        return selected;
    }

    private async Task<DisabledTestCatalog> LoadDisabledAsync(IReadOnlyList<string> paths, string appName, CancellationToken cancellationToken)
    {
        var entries = new List<DisabledTestEntry>();
        foreach (var path in paths)
        {
            IEnumerable<string> sources;
            if (_files.FileExists(path)) sources = [path];
            else if (_files.DirectoryExists(path))
            {
                var appFolder = Path.Combine(path, DisabledTestCatalog.AppFolderName(appName));
                sources = _files.DirectoryExists(appFolder) ? _files.EnumerateFiles(appFolder, "*.json", true)
                    : _files.EnumerateFiles(path, "*.json", false);
            }
            else throw new UsageException($"Disabled tests path not found: '{path}'.");
            foreach (var source in sources)
                entries.AddRange(DisabledTestCatalog.Parse(await _files.ReadAsync(source, cancellationToken), source));
        }
        return DisabledTestCatalog.FromEntries(entries);
    }

    private async Task<int> RetryUnstableAsync(NavTestService.PreparedSuite prepared, TestRunResult run,
        UnstableTestCatalog unstable, TargetConnection target, CommandRequest request, bool permissionsMock, List<string> errors)
    {
        for (var attempt = 0; attempt < request.Int("unstable-retries", 1); attempt++)
        {
            var retry = SelectFailed(prepared, run, unstable);
            if (retry.Codeunits.Count == 0) break;
            var rerun = await _executor.RunAsync(retry, target, request, permissionsMock);
            errors.AddRange(rerun.RunnerErrors);
            if (rerun.RunnerErrors.Count > 0) return 0;
            Replace(run, rerun.Result);
        }
        var count = 0;
        foreach (var codeunit in run.Codeunits)
            for (var i = 0; i < codeunit.Methods.Count; i++)
            {
                var method = codeunit.Methods[i];
                if (method.Outcome != TestOutcome.Failed || method.Message?.StartsWith(TestSkipReasons.NotExecutedPrefix, StringComparison.Ordinal) == true ||
                    !unstable.Contains(codeunit, method.Name)) continue;
                codeunit.Methods[i] = new TestMethodResult
                {
                    Name = method.Name + " (tolerated)",
                    Outcome = TestOutcome.Skipped,
                    Message = "Failed (tolerated: unstable test): " + method.Message,
                    StackTrace = method.StackTrace,
                    DurationSeconds = method.DurationSeconds,
                };
                count++;
            }
        return count;
    }

    private static NavTestService.PreparedSuite SelectFailed(NavTestService.PreparedSuite prepared, TestRunResult run,
        UnstableTestCatalog unstable)
    {
        var units = new List<NavTestService.PreparedCodeunit>();
        foreach (var source in prepared.Codeunits)
        {
            var template = new TestRunResult();
            foreach (var codeunit in run.Codeunits.Where(c => c.CodeunitId == source.Codeunit.CodeunitId))
            {
                var methods = codeunit.Methods.Where(m => m.Outcome == TestOutcome.Failed &&
                    m.Message?.StartsWith(TestSkipReasons.NotExecutedPrefix, StringComparison.Ordinal) != true &&
                    unstable.Contains(codeunit, m.Name)).ToArray();
                if (methods.Length > 0) template.Codeunits.Add(Clone(codeunit, methods.Select(m => new TestMethodResult
                {
                    Name = m.Name, Outcome = TestOutcome.Failed, Message = TestSkipReasons.NotExecutedPrefix,
                })));
            }
            if (template.Total > 0) units.Add(source with { Template = template });
        }
        return prepared with { Codeunits = units };
    }

    private static NavTestService.PreparedSuite SelectMethods(NavTestService.PreparedSuite prepared,
        IReadOnlyList<string> methods, AppDescriptor app)
    {
        var units = prepared.Codeunits.Select(source =>
        {
            var template = new TestRunResult();
            foreach (var codeunit in source.Template.Codeunits)
                template.Codeunits.Add(Clone(codeunit, codeunit.Methods.Where(m => methods.Count == 0 ||
                    methods.Contains(m.Name, StringComparer.OrdinalIgnoreCase)), app));
            return source with { Template = template };
        }).Where(c => c.Template.Total > 0).ToArray();
        return prepared with { Codeunits = units };
    }

    private static TestCodeunitResult Clone(TestCodeunitResult source, IEnumerable<TestMethodResult> methods, AppDescriptor? app = null)
    {
        var copy = new TestCodeunitResult
        {
            Name = source.Name, CodeunitId = source.CodeunitId, CodeunitName = source.CodeunitName,
            AppName = app?.Name ?? source.AppName, ExtensionId = app?.Id ?? source.ExtensionId,
        };
        copy.Methods.AddRange(methods);
        return copy;
    }

    private static void Merge(TestRunResult target, TestRunResult source)
    {
        foreach (var codeunit in source.Codeunits)
        {
            var existing = target.Codeunits.FirstOrDefault(c => c.CodeunitId == codeunit.CodeunitId && c.ExtensionId == codeunit.ExtensionId);
            if (existing == null) target.Codeunits.Add(codeunit);
            else foreach (var method in codeunit.Methods)
                if (!existing.Methods.Any(m => m.Name.Equals(method.Name, StringComparison.OrdinalIgnoreCase))) existing.Methods.Add(method);
        }
    }

    private static void Replace(TestRunResult target, TestRunResult source)
    {
        foreach (var codeunit in source.Codeunits)
        {
            var existing = target.Codeunits.First(c => c.CodeunitId == codeunit.CodeunitId && c.ExtensionId == codeunit.ExtensionId);
            foreach (var method in codeunit.Methods)
            {
                var index = existing.Methods.FindIndex(m => m.Name.Equals(method.Name, StringComparison.OrdinalIgnoreCase));
                if (index >= 0) existing.Methods[index] = new TestMethodResult
                {
                    Name = method.Name, Outcome = method.Outcome, Message = method.Message, StackTrace = method.StackTrace,
                    DurationSeconds = existing.Methods[index].DurationSeconds + method.DurationSeconds,
                };
            }
        }
    }

    public static int TestType(CommandRequest request) => request.GetOr("test-type", "All") switch
    {
        "All" => 0, "UnitTest" => 1, "IntegrationTest" => 2, "Uncategorized" => 3, "AITest" => 4,
        _ => throw new UsageException("Invalid --test-type."),
    };

    public static IReadOnlyList<int> IsolationPasses(CommandRequest request) => request.Get("required-isolation") switch
    {
        null => [0, 1],
        "None" => [4],
        "Disabled" => [1],
        "Codeunit" => [2],
        "Function" => [3],
        _ => throw new UsageException("Invalid --required-isolation."),
    };

    private static void Validate(CommandRequest request)
    {
        if (request.Int("batch-size", 20) is < 1 or > AlToolTestRunner.MaxBatchSize)
            throw new UsageException("--batch-size must be between 1 and 50.");
        if (request.Int("unstable-retries", 1) < 0) throw new UsageException("--unstable-retries must not be negative.");
        _ = TestType(request);
        _ = IsolationPasses(request);
    }

    private static CommandRequest CopyRequest(CommandRequest source, CancellationToken cancellationToken)
    {
        var copy = new CommandRequest { CancellationToken = cancellationToken, Paths = source.Paths };
        foreach (var pair in source.Values) copy.Values.Add(pair.Key, pair.Value);
        copy.Flags.UnionWith(source.Flags);
        return copy;
    }
}
