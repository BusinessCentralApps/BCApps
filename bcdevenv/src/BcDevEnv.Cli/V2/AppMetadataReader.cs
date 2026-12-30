using System.IO.Compression;
using System.Xml;
using System.Xml.Linq;
using BcDevEnv.Cli.Infra;

namespace BcDevEnv.Cli.V2;

public sealed class AppMetadataReader
{
    private const string ApplicationId = "c1335042-3002-4257-bf8a-75c898ccb1b8";

    public async Task<AppDescriptor> ReadAsync(string path, CancellationToken cancellationToken = default)
    {
        try
        {
            var bytes = await File.ReadAllBytesAsync(path, cancellationToken);
            // NAVX packages prepend a binary header to their ZIP payload.
            var offset = -1;
            for (var i = 0; i + 4 <= Math.Min(bytes.Length, 65536); i++)
                if (bytes[i] == 0x50 && bytes[i + 1] == 0x4b && bytes[i + 2] == 3 && bytes[i + 3] == 4)
                {
                    offset = i;
                    break;
                }
            if (offset < 0)
                throw new InvalidDataException("No NAVX ZIP payload.");
            using var stream = new MemoryStream(bytes, offset, bytes.Length - offset, writable: false);
            using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
            var manifest = zip.Entries.FirstOrDefault(e =>
                Path.GetFileName(e.FullName).Equals("NavxManifest.xml", StringComparison.OrdinalIgnoreCase));
            if (manifest is null)
                throw new InvalidDataException("No NavxManifest.xml in package.");
            await using var content = manifest.Open();
            using var reader = XmlReader.Create(content, new XmlReaderSettings
            {
                Async = true, DtdProcessing = DtdProcessing.Prohibit, MaxCharactersInDocument = 4 * 1024 * 1024,
            });
            var document = await XDocument.LoadAsync(reader, LoadOptions.None, cancellationToken);
            return FromXml(document, Path.GetFullPath(path));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is IOException or InvalidDataException or XmlException or FormatException)
        {
            throw new BcDevEnvException($"Cannot read app manifest from '{path}'. Supply a valid compiled .app package.");
        }
    }

    internal static AppDescriptor FromXml(XDocument document, string? path)
    {
        var app = document.Descendants().FirstOrDefault(e => e.Name.LocalName == "App")
            ?? throw new InvalidDataException("No App element.");
        static string Value(XElement e, params string[] names) =>
            e.Attributes().FirstOrDefault(a => names.Any(name => a.Name.LocalName.Equals(name, StringComparison.OrdinalIgnoreCase)))?.Value
            ?? throw new InvalidDataException($"Missing {names[0]}.");
        var id = Guid.Parse(Value(app, "Id")).ToString();
        var version = Version.Parse(Value(app, "Version")).ToString();
        var dependencies = document.Descendants().Where(e => e.Name.LocalName == "Dependency")
            .Select(e => new AppDependency(Guid.Parse(Value(e, "Id")).ToString(), Value(e, "Name"),
                Value(e, "Publisher"), Version.Parse(Value(e, "MinVersion", "Version")).ToString())).ToList();
        var application = app.Attributes().FirstOrDefault(a =>
            a.Name.LocalName.Equals("Application", StringComparison.OrdinalIgnoreCase))?.Value;
        if (!string.IsNullOrWhiteSpace(application) && id != ApplicationId)
            dependencies.Add(new(ApplicationId, "Application", "Microsoft",
                Version.Parse(application).ToString(), IsImplicit: true));
        return new(id, Value(app, "Name"), Value(app, "Publisher"), version, path, dependencies);
    }

    public static IReadOnlyList<string> ResolveFiles(IEnumerable<string> paths)
    {
        var result = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pattern in paths)
        {
            string[] matches;
            if (Directory.Exists(pattern))
                matches = Directory.GetFiles(pattern, "*.app", SearchOption.TopDirectoryOnly);
            else if (File.Exists(pattern))
                matches = [Path.GetFullPath(pattern)];
            else if (pattern.IndexOfAny(['*', '?']) >= 0)
            {
                var directory = Path.GetDirectoryName(pattern);
                directory = string.IsNullOrEmpty(directory) ? Environment.CurrentDirectory : directory;
                matches = Directory.Exists(directory)
                    ? Directory.GetFiles(directory, Path.GetFileName(pattern), SearchOption.TopDirectoryOnly) : [];
            }
            else
                matches = [];
            if (matches.Length == 0)
                throw new UsageException($"No .app files matched '{pattern}'.");
            foreach (var file in matches)
            {
                if (!Path.GetExtension(file).Equals(".app", StringComparison.OrdinalIgnoreCase))
                    throw new UsageException($"'{file}' is not an .app package.");
                result.Add(Path.GetFullPath(file));
            }
        }
        if (result.Count == 0)
            throw new UsageException("Specify at least one .app file, folder, or glob.");
        return result.ToArray();
    }

    public static IReadOnlyList<AppDescriptor> OrderAndValidate(IReadOnlyList<AppDescriptor> apps,
        IReadOnlyList<AppDescriptor> installed)
    {
        var byId = new Dictionary<string, AppDescriptor>(StringComparer.OrdinalIgnoreCase);
        foreach (var app in apps)
            if (!byId.TryAdd(app.Id, app))
                throw new UsageException($"More than one input package has app ID {app.Id}. Publish one version per app.");
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var active = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ordered = new List<AppDescriptor>();
        void Visit(AppDescriptor app)
        {
            if (visited.Contains(app.Id)) return;
            if (!active.Add(app.Id))
                throw new UsageException($"App dependency cycle contains '{app.Name}' ({app.Id}).");
            foreach (var dependency in (app.Dependencies ?? []).OrderBy(d => d.Id, StringComparer.OrdinalIgnoreCase))
            {
                if (byId.TryGetValue(dependency.Id, out var supplied))
                {
                    if (Version.Parse(supplied.Version) < Version.Parse(dependency.Version))
                        throw new UsageException($"'{app.Name}' requires '{dependency.Name}' >= {dependency.Version}, but input version is {supplied.Version}.");
                    Visit(supplied);
                }
                else if (!dependency.IsImplicit && !installed.Any(a => a.Id.Equals(dependency.Id, StringComparison.OrdinalIgnoreCase) &&
                             Version.Parse(a.Version) >= Version.Parse(dependency.Version)))
                    throw new UsageException($"'{app.Name}' requires missing dependency '{dependency.Name}' ({dependency.Id}) >= {dependency.Version}. Supply its package or install it on the target first.");
            }
            active.Remove(app.Id);
            visited.Add(app.Id);
            ordered.Add(app);
        }
        foreach (var app in apps.OrderBy(a => a.Id, StringComparer.OrdinalIgnoreCase))
            Visit(app);
        return ordered;
    }
}
