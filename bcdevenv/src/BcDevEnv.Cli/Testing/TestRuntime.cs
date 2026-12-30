using BcDevEnv.Cli.Nav;
using BcDevEnv.Cli.V2;

namespace BcDevEnv.Cli.Testing;

public interface ITestFileSystem
{
    bool FileExists(string path);
    bool DirectoryExists(string path);
    IEnumerable<string> EnumerateFiles(string path, string pattern, bool recursive);
    Task<string> ReadAsync(string path, CancellationToken cancellationToken);
    Task WriteAsync(string path, string contents, CancellationToken cancellationToken);
    void CreateDirectory(string path);
    void DeleteDirectory(string path);
}

public sealed class TestFileSystem : ITestFileSystem
{
    public bool FileExists(string path) => File.Exists(path);
    public bool DirectoryExists(string path) => Directory.Exists(path);
    public IEnumerable<string> EnumerateFiles(string path, string pattern, bool recursive) =>
        Directory.EnumerateFiles(path, pattern, recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly);
    public Task<string> ReadAsync(string path, CancellationToken cancellationToken) => File.ReadAllTextAsync(path, cancellationToken);
    public Task WriteAsync(string path, string contents, CancellationToken cancellationToken) => File.WriteAllTextAsync(path, contents, cancellationToken);
    public void CreateDirectory(string path) => Directory.CreateDirectory(path);
    public void DeleteDirectory(string path) => Directory.Delete(path, recursive: true);
}

public interface ITestPreparation
{
    Task<bool> EnsureAsync(TargetConnection target, CommandRequest request);
    Task<NavTestService.PreparedSuite> PrepareAsync(AppDescriptor app, TargetConnection target,
        CommandRequest request, int isolation, string disabledTestsJson);
    Task EndAsync(TargetConnection target, CommandRequest request);
}

public interface ITestExecutor
{
    Task<AlToolTestRunner.AlToolRun> RunAsync(NavTestService.PreparedSuite suite, TargetConnection target,
        CommandRequest request, bool permissionsMock);
}

public sealed class ClientSessionTestExecutor(IAlToolService tool, ITestFileSystem files) : ITestExecutor
{
    public async Task<AlToolTestRunner.AlToolRun> RunAsync(NavTestService.PreparedSuite suite, TargetConnection target,
        CommandRequest request, bool permissionsMock)
    {
        var directory = Path.Combine(Environment.CurrentDirectory, ".bcdevenv", "tests-" + Guid.NewGuid().ToString("N"));
        files.CreateDirectory(directory);
        try
        {
            return await new AlToolTestRunner().RunAsync(suite, new AlToolTestRunner.Options
            {
                AlToolPath = "",
                BatchSize = request.Int("batch-size", AlToolTestRunner.DefaultBatchSize),
                PermissionsMock = permissionsMock,
            }, async (groups, cancellationToken) =>
            {
                var path = Path.Combine(directory, "testgroups.json");
                await files.WriteAsync(path, AlToolTestRunner.SerializeTestGroups(groups), cancellationToken);
                // AL tool creates one client session per invocation (no --fork switch in AL tool 30).
                var args = new List<string> { "--testgroups", path };
                if (request.Get("company") is { } company) args.AddRange(["--company", company]);
                var capture = await tool.RunAsync("runtests", args, target, request);
                return new Infra.ProcessCapture(capture.ExitCode, capture.StandardOutput, capture.StandardError, false);
            }, request.CancellationToken);
        }
        finally
        {
            files.DeleteDirectory(directory);
        }
    }
}
