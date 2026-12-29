using System.Text.Json;
using BcDevEnv.Cli.Infra;
using BcDevEnv.Cli.Nav;

namespace BcDevEnv.Cli.V2;

public interface IImageAppCatalog
{
    IReadOnlyList<AppDescriptor> Read(string platform, string application);
    IReadOnlyList<AppDescriptor> ReadFiles(string platform, IReadOnlyList<string> files) =>
        files.Select(Path.GetDirectoryName).Distinct(StringComparer.OrdinalIgnoreCase)
            .SelectMany(directory => Read(platform, directory!))
            .Where(app => files.Contains(app.Path, StringComparer.OrdinalIgnoreCase)).ToArray();
}

public sealed class ImageAppCatalog : IImageAppCatalog
{
    public IReadOnlyList<AppDescriptor> Read(string platform, string application)
    {
        Paths.UsePlatform(platform);
        using var rs = new NavRunspace();
        rs.ImportManagementModules();
        var apps = new List<AppDescriptor>();
        foreach (var file in Directory.EnumerateFiles(application, "*.app", SearchOption.AllDirectories).Order(StringComparer.OrdinalIgnoreCase))
        {
            var info = rs.Invoke("Get-NAVAppInfo", new Dictionary<string, object?> { ["Path"] = file }).Single();
            string Field(string name) => info.Properties[name]?.Value?.ToString() ?? "";
            var dependencies = new List<AppDependency>();
            if (info.Properties["Dependencies"]?.Value is System.Collections.IEnumerable values)
                foreach (var value in values)
                {
                    var dependency = System.Management.Automation.PSObject.AsPSObject(value);
                    string D(string name) => dependency.Properties[name]?.Value?.ToString() ?? "";
                    dependencies.Add(new(D("AppId"), D("Name"), D("Publisher"), D("Version")));
                }
            apps.Add(new(Field("AppId"), Field("Name"), Field("Publisher"), Field("Version"), file, dependencies));
        }
        return apps;
    }
}

public sealed class ImageService : IImageService
{
    private readonly IProcessRunner runner;
    private readonly IArtifactService artifacts;
    private readonly IImageAppCatalog catalog;
    private readonly Func<string> toolRoot;
    private readonly Func<string> executableContentRoot;
    private readonly DockerClient docker;

    public ImageService() : this(new ProcessRunner(), new ArtifactService(), new ImageAppCatalog(), ImageFileSystem.ToolRoot) { }
    public ImageService(IProcessRunner runner, IArtifactService artifacts, IImageAppCatalog catalog,
        Func<string>? toolRoot = null, Func<string>? executableContentRoot = null)
    {
        this.runner = runner;
        this.artifacts = artifacts;
        this.catalog = catalog;
        this.toolRoot = toolRoot ?? ImageFileSystem.ToolRoot;
        this.executableContentRoot = executableContentRoot ?? (() => AppContext.BaseDirectory);
        docker = new(runner);
    }

    public async Task<CommandResult> RunAsync(string operation, CommandRequest request)
    {
        var ct = request.CancellationToken;
        if (operation == "list")
        {
            var result = await docker.RunAsync(["image", "ls", "--filter", "label=bcdevenv.image=true", "--format", "{{json .}}"], ct);
            return new(ParseLines(result.StandardOutput));
        }
        if (operation == "remove")
        {
            var tag = request.Paths.SingleOrDefault() ?? throw new UsageException("Specify the image tag to remove.");
            var args = new List<string> { "image", "rm" };
            if (request.Flag("force")) args.Add("--force");
            args.Add(tag);
            await docker.RunAsync(args, ct);
            return new(new { image = tag, removed = true });
        }
        if (operation != "build") throw new UsageException($"Unknown image operation '{operation}'.");
        Log.Info("Validating Docker availability and Windows-container mode...");
        await docker.RequireWindowsAsync(ct);
        Log.Info($"Resolving BC artifacts (version={request.Get("version") ?? "from artifact URL"}, country={request.GetOr("country", "w1")}, apps={request.GetOr("apps", "none")})...");
        var artifact = await artifacts.AcquireAsync(request);
        Log.Info($"Artifacts ready for BC {artifact.Version}/{artifact.Country}; resolving application dependencies...");
        var selection = request.GetOr("apps", "none");
        var customFiles = NavAppService.ResolveAppFiles(request.GetAll("app-file"));
        var custom = customFiles.Count > 0 ? catalog.ReadFiles(artifact.Platform, customFiles) : [];
        var available = selection.Equals("none", StringComparison.OrdinalIgnoreCase) && custom.Count == 0
            ? [] : catalog.Read(artifact.Platform, artifact.Application).Concat(custom).ToArray();
        if (!selection.Equals("none", StringComparison.OrdinalIgnoreCase) && available.Length == 0)
            throw new BcDevEnvException("The matching application artifact contains no Microsoft .app packages.");
        var selectedNames = selection.Equals("none", StringComparison.OrdinalIgnoreCase) ? "" : selection;
        if (!selection.Equals("all", StringComparison.OrdinalIgnoreCase))
            selectedNames = string.Join(',', new[] { selectedNames }.Concat(custom.Select(app => app.Name)).Where(name => name.Length > 0));
        var apps = available.Length == 0 ? [] : SelectApps(available, selectedNames);
        var tagName = request.Get("tag") ?? $"bcdevenv:{artifact.Version}-{artifact.Country}{(apps.Count > 0 ? "-apps" : "")}";
        var context = Path.Combine(Environment.CurrentDirectory, ".bcdevenv", "build", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(context);
        try
        {
            var root = toolRoot();
            Log.Info("Staging Dockerfile and container setup scripts...");
            foreach (var file in Directory.EnumerateFiles(Path.Combine(root, "container")))
                File.Copy(file, Path.Combine(context, Path.GetFileName(file)), true);

            var service = Directory.EnumerateFiles(artifact.Platform, "Microsoft.Dynamics.Nav.Server.exe", SearchOption.AllDirectories)
                .Select(Path.GetDirectoryName).FirstOrDefault() ?? throw new BcDevEnvException("The platform artifact contains no service tier.");
            Log.Info("Staging BC service-tier binaries...");
            ImageFileSystem.CopyTree(service!, Path.Combine(context, "binaries", "Service"), ct);
            var web = Path.Combine(artifact.Platform, "WebClient");
            Log.Info("Staging BC web-client binaries and test mock assemblies...");
            ImageFileSystem.CopyTree(web, Path.Combine(context, "binaries", "WebClient"), ct);
            foreach (var mock in Directory.EnumerateDirectories(artifact.Platform, "Mock Assemblies", SearchOption.AllDirectories))
                ImageFileSystem.CopyTree(mock, Path.Combine(context, "binaries", "Service", "Add-Ins"), ct);

            var t2embed = Directory.EnumerateFiles(artifact.Platform, "t2embed.dll", SearchOption.AllDirectories).FirstOrDefault()
                ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "t2embed.dll");
            if (!File.Exists(t2embed))
                throw new BcDevEnvException("T2Embed is missing from both the platform artifact and the host System32. Install the Windows font embedding component before building this image.");
            Directory.CreateDirectory(Path.Combine(context, "system32"));
            File.Copy(t2embed, Path.Combine(context, "system32", "t2embed.dll"));

            var license = request.Get("license") ??
                Directory.EnumerateFiles(artifact.Application, "*", SearchOption.AllDirectories)
                    .Concat(Directory.EnumerateFiles(artifact.Platform, "*", SearchOption.AllDirectories))
                    .FirstOrDefault(p => Path.GetFileName(p).Equals("Cronus.bclicense", StringComparison.OrdinalIgnoreCase)
                        || Path.GetFileName(p).Equals("Cronus.flf", StringComparison.OrdinalIgnoreCase));
            string? licenseLeaf = null;
            Log.Info("Staging license and optional application packages...");
            if (license is not null)
                licenseLeaf = Path.GetFileName(await artifacts.LicenseAsync(license, Path.Combine(context, "license"), ct));
            if (apps.Count > 0 && licenseLeaf is null)
                throw new BcDevEnvException("Microsoft apps require a license, but the artifact has no CRONUS license. Supply --license.");
            var leaves = new List<string>();
            Directory.CreateDirectory(Path.Combine(context, "apps"));
            for (var i = 0; i < apps.Count; i++)
            {
                var leaf = $"{i:D4}-{Path.GetFileName(apps[i].Path)}";
                File.Copy(apps[i].Path!, Path.Combine(context, "apps", leaf));
                leaves.Add(leaf);
            }
            var cli = Path.Combine(context, "cli");
            var project = Path.Combine(root, "src", "BcDevEnv.Cli", "BcDevEnv.Cli.csproj");
            if (File.Exists(project))
            {
                Log.Info("Publishing the CLI runtime from source for in-image provisioning...");
                var publish = await runner.RunStreamingAsync("dotnet", ["publish", project, "-c", "Release", "-r", "win-x64",
                    "--self-contained", "true", "-p:PublishSingleFile=false", "-o", cli], ct, Log.Info);
                if (publish.ExitCode != 0) throw new BcDevEnvException($"Could not stage CLI: {publish.StandardError}");
            }
            else
            {
                Log.Info("Staging the packaged CLI runtime (no source SDK required)...");
                ImageFileSystem.CopyTree(executableContentRoot(), cli, ct);
                if (!File.Exists(Path.Combine(cli, "bcdevenv.dll")))
                    throw new BcDevEnvException("The package has no bcdevenv.dll. Install the complete Windows CLI package.");
            }
            new BuildManifest
            {
                Country = artifact.Country, PlatformVersion = artifact.Version, DatabaseName = "BC",
                CreateDatabase = true, InitializeTestContext = request.Get("company") is not null || request.GetAll("company-codeunit").Count > 0,
                CredentialType = "NavUserPassword",
                ServerInstance = "BC", LicenseFile = licenseLeaf, AppFiles = leaves,
                CompanyName = request.Get("company"), EvaluationCompany = request.Flag("evaluation-company"),
                CompanyCodeunits = request.GetAll("company-codeunit").Select(CompanyCodeunitCall.Parse).ToList(),
                CompanyCodeunitTimeoutMinutes = BuildManifest.ParseCompanyCodeunitTimeout(request.Get("company-codeunit-timeout")),
                ServerSettings = BuildManifest.ParseServerSettings(request.GetAll("server-setting")),
            }.Save(Path.Combine(context, "build-manifest.json"));
            var args = new List<string> { "build", "--tag", tagName, "--label", "bcdevenv.image=true",
                "--label", $"bcdevenv.version={artifact.Version}", "--label", $"bcdevenv.country={artifact.Country}",
                "--build-arg", $"BASE_IMAGE={request.Get("base-image") ?? DefaultBaseImage()}" };
            if (request.Get("isolation") is { } isolation) { args.Add("--isolation"); args.Add(isolation); }
            if (request.Flag("no-cache")) args.Add("--no-cache");
            args.Add(context);
            Log.Info($"Building image '{tagName}' for BC {artifact.Version}/{artifact.Country} with {apps.Count} app(s); Docker build output follows...");
            await docker.BuildAsync(args, ct);
            Log.Success($"Built image '{tagName}'.");
            return new(new { image = tagName, version = artifact.Version, country = artifact.Country,
                apps = apps.Select(a => new { id = a.Id, name = a.Name, publisher = a.Publisher, version = a.Version }).ToArray() });
        }
        catch (OperationCanceledException)
        {
            // Docker can complete a layer/tag concurrently with cancellation; never remove a pre-existing tag.
            throw new OperationCanceledException($"Image build cancelled. Docker may retain cached layers or image '{tagName}'; inspect image list before removing it.", ct);
        }
        finally
        {
            Log.Info("Cleaning the staged Docker build context...");
            Directory.Delete(context, true);
        }
    }

    public static string DefaultBaseImage() => $"mcr.microsoft.com/windows/servercore:{(Environment.OSVersion.Version.Build >= 26100 ? "ltsc2025" : "ltsc2022")}";

    public static IReadOnlyList<AppDescriptor> SelectApps(IReadOnlyList<AppDescriptor> available, string selection)
    {
        var byId = available.GroupBy(a => a.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(a => Version.Parse(a.Version)).First(), StringComparer.OrdinalIgnoreCase);
        var selected = selection.Equals("all", StringComparison.OrdinalIgnoreCase) ? byId.Values.ToArray()
            : selection.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Select(name =>
                byId.Values.SingleOrDefault(a => a.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                ?? throw new UsageException($"Microsoft app '{name}' was not found in this application artifact.")).ToArray();
        var ordered = new List<AppDescriptor>();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var visiting = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Visit(AppDescriptor app)
        {
            if (visited.Contains(app.Id)) return;
            if (!visiting.Add(app.Id)) throw new BcDevEnvException($"App dependency cycle at '{app.Name}'.");
            foreach (var dependency in (app.Dependencies ?? []).OrderBy(d => d.Id, StringComparer.Ordinal))
            {
                if (dependency.Id.Equals("00000000-0000-0000-0000-000000000000", StringComparison.OrdinalIgnoreCase)) continue;
                if (!byId.TryGetValue(dependency.Id, out var found))
                    throw new BcDevEnvException($"Dependency '{dependency.Name}' of '{app.Name}' is missing from the artifact.");
                if (Version.Parse(found.Version) < Version.Parse(dependency.Version))
                    throw new BcDevEnvException($"Dependency '{dependency.Name}' is older than the version required by '{app.Name}'.");
                Visit(found);
            }
            visiting.Remove(app.Id);
            visited.Add(app.Id);
            ordered.Add(app);
        }
        foreach (var app in selected.OrderBy(a => a.Name, StringComparer.Ordinal)) Visit(app);
        return ordered;
    }

    internal static JsonElement[] ParseLines(string output) => output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(line => JsonSerializer.Deserialize<JsonElement>(line)).ToArray();
}
