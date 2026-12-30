namespace BcDevEnv.Cli.V2;

public interface IImageService
{
    Task<CommandResult> RunAsync(string operation, CommandRequest request);
}

public interface IContainerService
{
    Task<CommandResult> RunAsync(string operation, CommandRequest request);
}

public interface IAppService
{
    Task<CommandResult> RunAsync(string operation, CommandRequest request);
}

public interface ITestService
{
    Task<CommandResult> RunAsync(string operation, CommandRequest request);
}

public sealed record TargetConnection
{
    public string? Container { get; init; }
    public string Server { get; init; } = "http://localhost";
    public string ServerInstance { get; init; } = "BC";
    public int DevPort { get; init; } = 7049;
    public int OdataPort { get; init; } = 7048;
    public string Authentication { get; init; } = "UserPassword";
    public string? Username { get; init; }
    public string? Password { get; init; }
    public string? Environment { get; init; }
    public string? Tenant { get; init; }
    public string? ClientId { get; init; }
    public string? ClientSecret { get; init; }
    public bool IsCloud => Environment is not null;
}

public interface ITargetResolver
{
    Task<TargetConnection> ResolveAsync(CommandRequest request);
}

public sealed record AppDescriptor(string Id, string Name, string Publisher, string Version,
    string? Path = null, IReadOnlyList<AppDependency>? Dependencies = null);
public sealed record AppDependency(string Id, string Name, string Publisher, string Version,
    bool IsImplicit = false);

public interface IAlToolService
{
    Task<string> AcquireAsync(CommandRequest request);
    Task<ProcessResult> RunAsync(string command, IReadOnlyList<string> arguments,
        TargetConnection target, CommandRequest request);
}

public interface IAppPublisher
{
    Task<IReadOnlyList<AppDescriptor>> ListAsync(TargetConnection target, CommandRequest request);
    Task PublishAsync(string appPath, TargetConnection target, CommandRequest request);
}
