using System.Text.Json;
using BcDevEnv.Cli.V2;
using Xunit;

namespace BcDevEnv.Cli.Tests;

public sealed class CliApplicationTests
{
    [Theory]
    [InlineData("image", "build")]
    [InlineData("image", "list")]
    [InlineData("image", "remove")]
    [InlineData("container", "create")]
    [InlineData("container", "start")]
    [InlineData("container", "stop")]
    [InlineData("container", "remove")]
    [InlineData("container", "list")]
    [InlineData("container", "logs")]
    [InlineData("container", "info")]
    [InlineData("app", "publish")]
    [InlineData("app", "list")]
    [InlineData("test", "run")]
    public async Task EveryCommandHasHelpWithoutExecuting(string group, string command)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var application = new CliApplication((_, _, _) => throw new InvalidOperationException("Executed help."), output, error);
        Assert.Equal(0, await application.InvokeAsync([group, command, "--help"]));
        Assert.Contains("--output", output.ToString(), StringComparison.Ordinal);
        Assert.Empty(error.ToString());
    }

    [Theory]
    [InlineData("image build")]
    [InlineData("image build --version 30.0")]
    [InlineData("image build --artifact-url http://example.com/artifact")]
    [InlineData("image build --version 30.0.59099.0 --apps ")]
    [InlineData("container create")]
    [InlineData("container create --image bc:test --auth Password")]
    [InlineData("container create --image bc:test --publish 0:7049")]
    [InlineData("container create --image bc:test --wait-timeout 0m")]
    [InlineData("image remove")]
    [InlineData("image remove first second")]
    [InlineData("container stop")]
    [InlineData("container stop first second")]
    [InlineData("app publish app.app")]
    [InlineData("app list --container bc --server http://localhost")]
    [InlineData("app list --environment sandbox")]
    [InlineData("app list --server not-a-url")]
    [InlineData("test run --container bc --batch-size 0")]
    [InlineData("test run --container bc --unstable-retries -1")]
    [InlineData("test run --container bc --timeout tomorrow")]
    [InlineData("test run --container bc --unknown value")]
    [InlineData("run-tests")]
    public async Task InvalidUsageNeverInvokesAService(string commandLine)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var application = new CliApplication((_, _, _) => throw new InvalidOperationException("Executed invalid usage."), output, error);
        Assert.Equal(2, await application.InvokeAsync(commandLine.Split(' ', StringSplitOptions.RemoveEmptyEntries)));
        Assert.NotEmpty(error.ToString());
        Assert.Empty(output.ToString());
    }

    [Fact]
    public async Task JsonResultIsSingleDocumentAndOptionsArePreserved()
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        CommandRequest? captured = null;
        var application = new CliApplication((group, operation, request) =>
        {
            Assert.Equal("test", group);
            Assert.Equal("run", operation);
            captured = request;
            return Task.FromResult(new CommandResult(new { total = 2, failed = 0, skipped = 1 }));
        }, output, error);
        Assert.Equal(0, await application.InvokeAsync([
            "-o", "json", "--no-color", "test", "run", "--container", "bc",
            "--app", "one.app", "--app", "two.app", "--method", "One", "--method", "Two",
            "--disabled-tests", "disabled1", "--disabled-tests", "disabled2",
            "--unstable-tests", "unstable.json", "--batch-size", "1", "--allow-failures",
        ]));
        Assert.NotNull(captured);
        Assert.Equal(["one.app", "two.app"], captured.GetAll("app"));
        Assert.Equal(["One", "Two"], captured.GetAll("method"));
        Assert.Equal(["disabled1", "disabled2"], captured.GetAll("disabled-tests"));
        Assert.True(captured.Flag("allow-failures"));
        using var json = JsonDocument.Parse(output.ToString());
        Assert.Equal(2, json.RootElement.GetProperty("total").GetInt32());
        Assert.Empty(error.ToString());
    }

    [Fact]
    public async Task PublishRetainsPathsAndExplicitSkipInstalledFalse()
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var application = new CliApplication((_, _, request) =>
        {
            Assert.Equal(["first.app", "folder"], request.Paths);
            Assert.False(request.Flag("skip-installed"));
            Assert.Equal("forcesync", request.Get("sync-mode"));
            return Task.FromResult(new CommandResult(new { apps = Array.Empty<object>() }));
        }, output, error);
        Assert.Equal(0, await application.InvokeAsync([
            "app", "publish", "first.app", "folder", "--server", "https://bc.example",
            "--skip-installed", "false", "--sync-mode", "forcesync",
        ]));
    }

    [Theory]
    [InlineData("image", "remove", "bcdevenv:ci-4e51", null)]
    [InlineData("image", "remove", "bcdevenv:ci-4e51", "--force")]
    [InlineData("container", "start", "bcdev-4e51", null)]
    [InlineData("container", "stop", "bcdev-4e51", null)]
    [InlineData("container", "info", "bcdev-4e51", null)]
    [InlineData("container", "remove", "bcdev-4e51", null)]
    [InlineData("container", "remove", "bcdev-4e51", "--force")]
    [InlineData("container", "logs", "bcdev-4e51", null)]
    [InlineData("container", "logs", "bcdev-4e51", "--follow")]
    [InlineData("app", "publish", @"C:\apps\sample app.app", null)]
    [InlineData("app", "publish", @"C:\apps\sample app.app", "--force")]
    public async Task PositionalCommandsParseAndDispatchThroughTheRoot(
        string group, string operation, string positional, string? flag)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var calls = 0;
        var application = new CliApplication((actualGroup, actualOperation, request) =>
        {
            calls++;
            Assert.Equal(group, actualGroup);
            Assert.Equal(operation, actualOperation);
            Assert.Equal([positional], request.Paths);
            Assert.Equal(flag == "--force", request.Flag("force"));
            Assert.Equal(flag == "--follow", request.Flag("follow"));
            return Task.FromResult(new CommandResult(new { name = positional }));
        }, output, error);
        var arguments = new List<string> { group, operation, positional };
        if (flag is not null) arguments.Add(flag);
        if (group == "app") arguments.AddRange(["--container", "bcdev-4e51"]);

        Assert.Equal(0, await application.InvokeAsync(arguments.ToArray()));
        Assert.Equal(1, calls);
        Assert.Empty(error.ToString());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task ServiceExitCodesAreNotRemapped(int exitCode)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var application = new CliApplication((_, _, _) => Task.FromResult(new CommandResult(new { failed = 1 }, exitCode)), output, error);
        Assert.Equal(exitCode, await application.InvokeAsync(["test", "run", "--container", "bc"]));
    }

    [Fact]
    public async Task CancellationProduces130()
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var application = new CliApplication((_, _, _) => throw new OperationCanceledException(), output, error);
        Assert.Equal(130, await application.InvokeAsync(["container", "list"]));
        Assert.Contains("Cancelled", error.ToString(), StringComparison.Ordinal);
        Assert.Empty(output.ToString());
    }

    [Fact]
    public async Task UnrecognizedSecretOptionDoesNotEchoItsValue()
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var application = new CliApplication((_, _, _) => throw new InvalidOperationException("Executed invalid usage."), output, error);
        Assert.Equal(2, await application.InvokeAsync(["container", "create", "--image", "bc", "--password", "secret-value"]));
        Assert.DoesNotContain("secret-value", error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task EmptyDurationIsUsageError()
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var application = new CliApplication((_, _, _) => throw new InvalidOperationException("Executed invalid usage."), output, error);
        Assert.Equal(2, await application.InvokeAsync(["test", "run", "--container", "bc", "--timeout", ""]));
    }

    [Fact]
    public async Task TextResultIsASummaryRatherThanJson()
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var application = new CliApplication((_, _, _) => Task.FromResult(new CommandResult(
            new { results = "results.xml", total = 2, passed = 1, failed = 0, tolerated = 1, skipped = 1 })), output, error);
        Assert.Equal(0, await application.InvokeAsync(["test", "run", "--container", "bc"]));
        Assert.Contains("Tests: 2; passed: 1; failed: 0; tolerated: 1; skipped: 1.", output.ToString(), StringComparison.Ordinal);
        Assert.Contains("Results: results.xml", output.ToString(), StringComparison.Ordinal);
    }
}
