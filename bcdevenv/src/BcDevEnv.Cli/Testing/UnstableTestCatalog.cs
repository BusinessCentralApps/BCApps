using System.Text.Json;
using BcDevEnv.Cli.V2;

namespace BcDevEnv.Cli.Testing;

public sealed class UnstableTestCatalog
{
    private sealed record Entry(string ExtensionId, int CodeunitId, string? CodeunitName, string Method);
    private readonly List<Entry> _entries = [];

    public static async Task<UnstableTestCatalog> LoadAsync(IEnumerable<string> paths, ITestFileSystem files,
        CancellationToken cancellationToken)
    {
        var catalog = new UnstableTestCatalog();
        foreach (var path in paths)
        {
            IEnumerable<string> sources = files.FileExists(path) ? [path] : files.DirectoryExists(path)
                ? files.EnumerateFiles(path, "*.json", true)
                : throw new UsageException($"Unstable tests path not found: '{path}'.");
            foreach (var source in sources)
            {
                using var json = JsonDocument.Parse(await files.ReadAsync(source, cancellationToken),
                    new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
                var tests = json.RootElement;
                if (tests.ValueKind == JsonValueKind.Object) tests = tests.GetProperty("tests");
                if (tests.ValueKind != JsonValueKind.Array) throw new UsageException($"Unstable tests '{source}' must contain a tests array.");
                foreach (var item in tests.EnumerateArray())
                {
                    var extension = item.GetProperty("extensionId").GetString();
                    var method = item.GetProperty("testMethod").GetString();
                    var id = item.GetProperty("codeunitId");
                    var codeunit = id.ValueKind == JsonValueKind.String ? int.Parse(id.GetString()!,
                        System.Globalization.CultureInfo.InvariantCulture) : id.GetInt32();
                    if (!Guid.TryParse(extension, out var guid) || codeunit <= 0 || string.IsNullOrWhiteSpace(method))
                        throw new UsageException($"Unstable tests '{source}' needs an extensionId, positive codeunitId and testMethod.");
                    catalog._entries.Add(new Entry(guid.ToString(), codeunit,
                        item.TryGetProperty("codeunitName", out var name) ? name.GetString() : null, method));
                }
            }
        }
        return catalog;
    }

    public bool Contains(TestCodeunitResult codeunit, string method) => _entries.Any(e =>
        Guid.TryParse(codeunit.ExtensionId, out var id) && id.ToString().Equals(e.ExtensionId, StringComparison.OrdinalIgnoreCase) &&
        e.CodeunitId == codeunit.CodeunitId && (string.IsNullOrWhiteSpace(e.CodeunitName) ||
            e.CodeunitName.Equals(codeunit.CodeunitName ?? codeunit.Name, StringComparison.OrdinalIgnoreCase)) &&
        e.Method.Equals(method, StringComparison.OrdinalIgnoreCase));
}
