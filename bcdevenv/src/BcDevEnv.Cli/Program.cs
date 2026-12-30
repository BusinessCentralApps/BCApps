using System.Runtime.InteropServices;
using BcDevEnv.Cli.Cli;
using BcDevEnv.Cli.Commands;
using BcDevEnv.Cli.Infra;
using BcDevEnv.Cli.V2;

using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, eventArgs) =>
{
    eventArgs.Cancel = true;
    cancellation.Cancel();
};
using var terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, context =>
{
    context.Cancel = true;
    cancellation.Cancel();
});

if (args.FirstOrDefault() == "_app-management")
{
    try
    {
        if (args.Length < 3 || (args[1] == "list" ? args.Length != 3 : args[1] != "publish" || args.Length != 4))
            throw new UsageException("Invalid private app management invocation.");
        var result = await AppManagementHost.RunAsync(args[1], args[2],
            args.Length == 4 ? args[3] : null, cancellation.Token);
        await Console.Out.WriteAsync(result.StandardOutput);
        await Console.Error.WriteAsync(result.StandardError);
        return result.ExitCode;
    }
    catch (Exception exception)
    {
        Log.Error(exception.Message);
        return exception is OperationCanceledException ? 130 : 1;
    }
}

// Only the image entrypoint invokes these private provisioning operations.
if (args.FirstOrDefault() is "provision" or "serve" or "set-password")
{
    try
    {
        var parsed = ParsedArgs.Parse(args.Skip(1).ToArray(),
            new HashSet<string>(StringComparer.Ordinal) { "password-stdin" });
        return args[0] switch
        {
            "provision" => ProvisionCommand.Run(parsed),
            "serve" => ServeCommand.Run(parsed),
            "set-password" => SetPasswordCommand.Run(parsed),
            _ => 2,
        };
    }
    catch (Exception exception)
    {
        Log.Error(exception.Message);
        return exception is OperationCanceledException ? 130 : 1;
    }
}

var application = new CliApplication((group, operation, request) => group switch
{
    "image" => new ImageService().RunAsync(operation, request),
    "container" => new ContainerService().RunAsync(operation, request),
    "app" => new AppService().RunAsync(operation, request),
    "test" => new TestService().RunAsync(operation, request),
    _ => throw new UsageException($"Unknown command group '{group}'."),
});
return await application.InvokeAsync(args, cancellation.Token);
