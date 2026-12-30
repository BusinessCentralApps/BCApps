using System.Globalization;
using System.Text.Json;
using BcDevEnv.Cli.Infra;

namespace BcDevEnv.Cli.V2;

public sealed class CommandRequest
{
    public Dictionary<string, string[]> Values { get; } = new(StringComparer.Ordinal);
    public HashSet<string> Flags { get; } = new(StringComparer.Ordinal);
    public string[] Paths { get; set; } = [];
    public CancellationToken CancellationToken { get; init; }
    public string? Get(string name) => Values.TryGetValue(name, out var values) ? values.LastOrDefault() : null;
    public string GetOr(string name, string fallback) => Get(name) ?? fallback;
    public string Require(string name) => Get(name) ?? throw new UsageException($"--{name} is required.");
    public IReadOnlyList<string> GetAll(string name) => Values.TryGetValue(name, out var values) ? values : [];
    public bool Flag(string name) => Flags.Contains(name);
    public int Int(string name, int fallback) => Get(name) is { } value
        ? int.Parse(value, CultureInfo.InvariantCulture) : fallback;
    public TimeSpan Duration(string name, TimeSpan fallback)
    {
        if (Get(name) is not { } value) return fallback;
        if (string.IsNullOrWhiteSpace(value))
            throw new UsageException($"--{name} must be a positive duration, e.g. 15m.");
        if (TimeSpan.TryParse(value, CultureInfo.InvariantCulture, out var duration) && duration > TimeSpan.Zero)
            return duration;
        var suffix = value[^1];
        if (double.TryParse(value[..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out var amount) && amount > 0)
            return suffix switch
            {
                's' => TimeSpan.FromSeconds(amount),
                'm' => TimeSpan.FromMinutes(amount),
                'h' => TimeSpan.FromHours(amount),
                _ => throw new UsageException($"--{name} must be a positive duration, e.g. 15m."),
            };
        throw new UsageException($"--{name} must be a positive duration, e.g. 15m.");
    }

    public async Task<string?> PasswordAsync()
    {
        if (Flag("password-stdin"))
        {
            if (!Console.IsInputRedirected)
                throw new UsageException("--password-stdin requires redirected standard input.");
            return await Console.In.ReadLineAsync(CancellationToken);
        }
        return Environment.GetEnvironmentVariable(GetOr("password-env", "BCDEVENV_PASSWORD"));
    }
}

public sealed class UsageException(string message) : Exception(message);
public sealed record CommandResult(object? Value, int ExitCode = 0);

public static class JsonDefaults
{
    public static JsonSerializerOptions Options { get; } = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    };
}
