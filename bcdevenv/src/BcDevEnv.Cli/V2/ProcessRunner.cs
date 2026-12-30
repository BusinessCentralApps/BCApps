using System.Diagnostics;
using System.Text;
using BcDevEnv.Cli.Infra;

namespace BcDevEnv.Cli.V2;

public sealed record ProcessResult(int ExitCode, string StandardOutput, string StandardError);

public interface IProcessRunner
{
    Task<ProcessResult> RunAsync(string executable, IReadOnlyList<string> arguments,
        CancellationToken cancellationToken, IReadOnlyDictionary<string, string?>? environment = null,
        string? workingDirectory = null, string? standardInput = null);

    async Task<ProcessResult> RunStreamingAsync(string executable, IReadOnlyList<string> arguments,
        CancellationToken cancellationToken, Action<string> progress,
        IReadOnlyDictionary<string, string?>? environment = null,
        string? workingDirectory = null, string? standardInput = null)
    {
        var result = await RunAsync(executable, arguments, cancellationToken, environment, workingDirectory, standardInput);
        foreach (var line in (result.StandardOutput + result.StandardError).Split('\n', StringSplitOptions.RemoveEmptyEntries))
            progress(line.TrimEnd('\r'));
        return result;
    }
}

public sealed class ProcessRunner : IProcessRunner
{
    public Task<ProcessResult> RunAsync(string executable, IReadOnlyList<string> arguments,
        CancellationToken cancellationToken, IReadOnlyDictionary<string, string?>? environment = null,
        string? workingDirectory = null, string? standardInput = null) =>
        RunCoreAsync(executable, arguments, cancellationToken, environment, workingDirectory, standardInput, null);

    public Task<ProcessResult> RunStreamingAsync(string executable, IReadOnlyList<string> arguments,
        CancellationToken cancellationToken, Action<string> progress,
        IReadOnlyDictionary<string, string?>? environment = null,
        string? workingDirectory = null, string? standardInput = null) =>
        RunCoreAsync(executable, arguments, cancellationToken, environment, workingDirectory, standardInput, progress);

    private static async Task<ProcessResult> RunCoreAsync(string executable, IReadOnlyList<string> arguments,
        CancellationToken cancellationToken, IReadOnlyDictionary<string, string?>? environment,
        string? workingDirectory, string? standardInput, Action<string>? progress)
    {
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = standardInput is not null,
            WorkingDirectory = workingDirectory ?? Environment.CurrentDirectory,
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        if (environment is not null)
            foreach (var (name, value) in environment) start.Environment[name] = value;
        NativeWindowsPowerShell.Configure(start);
        using var process = new Process { StartInfo = start };
        if (!process.Start()) throw new BcDevEnvException($"Could not start '{executable}'.");
        var output = ReadAsync(process.StandardOutput, cancellationToken, progress, process);
        var error = ReadAsync(process.StandardError, cancellationToken, progress, process);
        try
        {
            if (standardInput is not null)
            {
                await process.StandardInput.WriteAsync(standardInput.AsMemory(), cancellationToken);
                process.StandardInput.Close();
            }
            await process.WaitForExitAsync(cancellationToken);
            return new(process.ExitCode, await output, await error);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(CancellationToken.None);
            throw;
        }
    }

    private static async Task<string> ReadAsync(StreamReader reader, CancellationToken cancellationToken,
        Action<string>? progress, Process process)
    {
        try
        {
            if (progress is null) return await reader.ReadToEndAsync(cancellationToken);
            var captured = new StringBuilder();
            while (await reader.ReadLineAsync(cancellationToken) is { } line)
            {
                captured.AppendLine(line);
                progress(line);
            }
            return captured.ToString();
        }
        catch
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            throw;
        }
    }
}
