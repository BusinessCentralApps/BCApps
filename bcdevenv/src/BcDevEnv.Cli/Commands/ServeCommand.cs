using BcDevEnv.Cli.Cli;
using BcDevEnv.Cli.Infra;
using BcDevEnv.Cli.Nav;

namespace BcDevEnv.Cli.Commands;

/// <summary>
/// serve: the container ENTRYPOINT. Starts SQL + the NST and keeps the container alive,
/// restarting the NST if it stops.
/// </summary>
public static class ServeCommand
{
    public static int Run(ParsedArgs a)
    {
        if (!string.Equals(Environment.GetEnvironmentVariable("ACCEPT_EULA"), "Y", StringComparison.OrdinalIgnoreCase))
        {
            Log.Error("You must accept the EULA by passing -e ACCEPT_EULA=Y to 'docker run'.");
            return 1;
        }

        var sqlInstance = Environment.GetEnvironmentVariable("BCDEVENV_SQL_INSTANCE") ?? "SQLEXPRESS";
        var instance = a.GetOr("server-instance", Environment.GetEnvironmentVariable("BCDEVENV_INSTANCE") ?? "BC");

        // 1. Start SQL Server (native service control, not PowerShell).
        StartSqlService(sqlInstance);
        ProcessRunner.Run("sc", new[] { "start", "iphlpsvc" });
        ProcessRunner.Run("netsh", new[] { "interface", "portproxy", "add", "v4tov4", "listenport=7052",
            "listenaddress=0.0.0.0", "connectport=7048", "connectaddress=127.0.0.1" });

        // 2. Start the NST.
        using var rs = new NavRunspace();
        var server = new NavServerService(rs);
        var manifestPath = Path.Combine(Environment.CurrentDirectory, "build-manifest.json");
        var authentication = a.Get("authentication") ??
            (File.Exists(manifestPath) ? BuildManifest.Load(manifestPath).CredentialType : AuthenticationNames.Windows);
        server.SetConfiguration(instance, "ClientServicesCredentialType", AuthenticationNames.ServerCredentialType(authentication));
        server.Start(instance);
        WaitUntilRunning(server, instance, TimeSpan.FromMinutes(5));
        Log.Success($"Server instance '{instance}' is running.");
        using var web = new WebClientService();
        web.Start(instance, authentication);
        using var cancellation = new CancellationTokenSource();
        ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; cancellation.Cancel(); };
        Console.CancelKeyPress += cancel;

        // 3. Keep the container alive; restart the NST if it stops.
        try
        {
            while (!cancellation.IsCancellationRequested)
            {
                if (cancellation.Token.WaitHandle.WaitOne(TimeSpan.FromSeconds(30))) break;
                try
                {
                    StartSqlService(sqlInstance);
                    if (!server.IsRunning(instance))
                    {
                        Log.Warn($"Server instance '{instance}' is not running; restarting...");
                        server.Start(instance);
                    }
                    web.Start(instance, authentication);
                }
                catch (Exception ex)
                {
                    Log.Warn($"Health check failed: {ex.Message}");
                }
            }
        }
        finally { Console.CancelKeyPress -= cancel; server.Stop(instance); }
        return 130;
    }

    private static void StartSqlService(string sqlInstance)
    {
        var serviceName = sqlInstance.Equals("MSSQLSERVER", StringComparison.OrdinalIgnoreCase)
            ? "MSSQLSERVER"
            : $"MSSQL${sqlInstance}";
        EnsureServiceStarted(serviceName, optional: false);
        // Full-Text Search (BC's text-optimized indexes); absent on engine-only instances, which is fine.
        var fullTextServiceName = sqlInstance.Equals("MSSQLSERVER", StringComparison.OrdinalIgnoreCase)
            ? "MSSQLFDLauncher"
            : $"MSSQLFDLauncher${sqlInstance}";
        EnsureServiceStarted(fullTextServiceName, optional: true);
    }

    private static void EnsureServiceStarted(string serviceName, bool optional)
    {
        var runner = new BcDevEnv.Cli.V2.ProcessRunner();
        var query = runner.RunAsync("sc", ["query", serviceName], CancellationToken.None).GetAwaiter().GetResult();
        if (query.ExitCode == 1060 && optional) return;
        if (query.ExitCode != 0)
            throw new BcDevEnvException($"Cannot query service '{serviceName}': {query.StandardOutput} {query.StandardError}");
        if (System.Text.RegularExpressions.Regex.IsMatch(query.StandardOutput, @"STATE\s*:\s*4\s"))
            return;
        Log.Info($"Starting service '{serviceName}'...");
        var start = runner.RunAsync("sc", ["start", serviceName], CancellationToken.None).GetAwaiter().GetResult();
        if (start.ExitCode is not (0 or 1056))
            throw new BcDevEnvException($"Cannot start service '{serviceName}': {start.StandardOutput} {start.StandardError}");
        Thread.Sleep(TimeSpan.FromSeconds(5));
    }

    internal static void WaitUntilRunning(NavServerService server, string instance, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            try { if (server.IsRunning(instance)) return; }
            catch { /* instance may not be queryable yet */ }
            Thread.Sleep(TimeSpan.FromSeconds(5));
        }
        throw new BcDevEnvException($"Server instance '{instance}' did not reach Running within {timeout}.");
    }
}
