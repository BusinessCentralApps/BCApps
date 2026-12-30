using System.Management.Automation;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BcDevEnv.Cli.Infra;

namespace BcDevEnv.Cli.Nav;

public sealed class SuperPermissionBootstrap(
    Func<string, IDictionary<string, object?>, IReadOnlyList<PSObject>> invoke,
    string? markerDirectory = null,
    Func<string, IReadOnlyList<PSObject>, bool>? hasInstalledSuper = null)
{
    private const string PermissionModeKey = "UsePermissionSetsFromExtensions";
    private sealed record Administrator(string ParameterName, string Value);
    private sealed record BootstrapMarker(string Instance, bool OriginalMode, List<Administrator> Administrators);

    public void Grant(string instance, IDictionary<string, object?> userParameters)
    {
        var administrator = ReadAdministrator(userParameters);
        var marker = LoadMarker(instance);
        var apps = InstalledApps(instance);
        if (marker is not null || apps.Count == 0)
        {
            marker ??= new(instance, ReadMode(instance), []);
            if (!marker.Administrators.Any(existing => existing.ParameterName == administrator.ParameterName
                    && string.Equals(existing.Value, administrator.Value, StringComparison.OrdinalIgnoreCase)))
                marker.Administrators.Add(administrator);
            SaveMarker(instance, marker);
            Log.Info("Initializing temporary platform SUPER permissions...");
            // An app-empty database has no AL-based SUPER. Persist the original permission
            // model before switching to native data-defined permissions, then restore it
            // explicitly after the genuine System Application has been installed.
            SetModeAndRestart(instance, false);

            var permissionSets = invoke("Get-NAVServerPermissionSet", new Dictionary<string, object?>
            {
                ["ServerInstance"] = instance,
                ["MaxRetries"] = 30,
            });
            if (!permissionSets.Any(set => string.Equals(
                    set.Properties["PermissionSetId"]?.Value?.ToString() ?? set.Properties["PermissionSet ID"]?.Value?.ToString()
                        ?? set.Properties["RoleID"]?.Value?.ToString() ?? set.Properties["Role ID"]?.Value?.ToString(),
                    "SUPER", StringComparison.OrdinalIgnoreCase)))
            {
                invoke("New-NAVServerPermissionSet", new Dictionary<string, object?>
                {
                    ["ServerInstance"] = instance,
                    ["PermissionSetId"] = "SUPER",
                    ["PermissionSetName"] = "All application objects",
                    ["MaxRetries"] = 30,
                    ["Force"] = true,
                });
            }
            foreach (var objectType in new[] { "TableData", "Table", "Report", "CodeUnit", "XmlPort", "MenuSuite", "Page", "Query", "System" })
            {
                var permission = new Dictionary<string, object?>
                {
                    ["ServerInstance"] = instance,
                    ["PermissionSetId"] = "SUPER",
                    ["ObjectType"] = objectType,
                    ["ObjectId"] = 0,
                    ["MaxRetries"] = 30,
                };
                if (invoke("Get-NAVServerPermission", permission).Count > 0)
                    continue;
                permission["Force"] = true;
                if (objectType == "TableData")
                {
                    permission["Read"] = "Yes";
                    permission["Insert"] = "Yes";
                    permission["Modify"] = "Yes";
                    permission["Delete"] = "Yes";
                }
                else
                    permission["Execute"] = "Yes";
                invoke("New-NAVServerPermission", permission);
            }
        }

        var assignment = ServerParameters(instance);
        assignment[administrator.ParameterName] = administrator.Value;
        assignment["PermissionSetId"] = "SUPER";
        assignment["Scope"] = "System";
        invoke("New-NAVServerUserPermissionSet", assignment);
    }

    public (bool Restored, bool Modern) Complete(string instance, bool requireModern = false)
    {
        var marker = LoadMarker(instance);
        if (marker is null)
        {
            var modern = ReadMode(instance, inMemory: true);
            if (requireModern && !modern)
                throw new BcDevEnvException("Modern AL permissions are required; the server is using legacy permissions.");
            if (modern)
            {
                RequireRunning(instance);
                var installed = InstalledApps(instance);
                if (!HasInstalledSuper(instance, installed))
                    throw new BcDevEnvException($"AL SUPER provider guard failed: installedAppRows={installed.Count}; no installed AL SUPER definition.");
                var users = ServerParameters(instance);
                users["Tenant"] = "default";
                var assignments = invoke("Get-NAVServerUserPermissionSet", users);
                if (!LogAssignmentGuard(assignments).Any(IsCanonicalSuper))
                    throw new BcDevEnvException($"Runtime SUPER assignment guard failed: {AssignmentDetails(assignments)}.");
            }
            return (false, modern);
        }
        if (requireModern && !marker.OriginalMode)
            throw new BcDevEnvException("Modern AL permissions are required, but the server's original permission mode was legacy.");
        var apps = InstalledApps(instance);
        if (!HasInstalledSuper(instance, apps))
        {
            if (requireModern)
                throw new BcDevEnvException("Cannot complete permission bootstrap: no installed application provides AL SUPER.");
            Log.Info("No installed application provides AL SUPER; temporary bootstrap remains active.");
            return (false, ReadMode(instance, inMemory: true));
        }

        Log.Info($"Restoring the original permission model on '{instance}'...");
        SetModeAndRestart(instance, marker.OriginalMode);
        if (ReadMode(instance, inMemory: true) != marker.OriginalMode)
            throw new BcDevEnvException("The running server did not restore its original permission model; bootstrap marker retained.");

        if (marker.OriginalMode)
        {
            var installed = InstalledApps(instance);
            if (!HasInstalledSuper(instance, installed))
                throw new BcDevEnvException($"AL SUPER provider guard failed after restart: installedAppRows={installed.Count}; bootstrap marker retained.");
        }
        else
        {
            // BC 30's V3 listing reads traditional table 2000000004 on the system
            // tenant, not the default tenant's AL aggregate. Use it only for legacy mode.
            var definitions = invoke("Get-NAVServerPermissionSet", ServerParameters(instance));
            if (!definitions.Any(IsSuper))
                throw new BcDevEnvException($"Legacy SUPER definition guard failed: rows={definitions.Count}; bootstrap marker retained.");
        }

        foreach (var administrator in marker.Administrators)
        {
            var identity = ServerParameters(instance);
            identity["Tenant"] = "default";
            identity[administrator.ParameterName] = administrator.Value;
            identity["PermissionSetId"] = "SUPER";
            var assignments = invoke("Get-NAVServerUserPermissionSet", identity);
            var assignment = new Dictionary<string, object?>(identity)
            {
                ["Scope"] = "System",
                ["Force"] = true,
            };
            // Regrant even an existing assignment: the native grant validates the aggregate
            // permission set against the restored model, not the legacy bootstrap definition.
            if (assignments.Any(IsCanonicalSuper))
                invoke("Remove-NAVServerUserPermissionSet", assignment);
            try
            {
                invoke("New-NAVServerUserPermissionSet", assignment);
            }
            catch (Exception)
            {
                Log.Warn("Runtime canonical SUPER grant guard: FAIL; bootstrap marker retained.");
                throw;
            }
            Log.Info("Runtime canonical SUPER grant guard: PASS.");
            var readback = LogAssignmentGuard(invoke("Get-NAVServerUserPermissionSet", identity));
            if (!readback.Any(IsCanonicalSuper))
                throw new BcDevEnvException($"Canonical System-scope SUPER assignment guard failed: {AssignmentDetails(readback)}; bootstrap marker retained.");
        }
        File.Delete(MarkerPath(instance));
        Log.Success($"Permission bootstrap completed on '{instance}'.");
        return (true, marker.OriginalMode);
    }

    private IReadOnlyList<PSObject> InstalledApps(string instance)
    {
        var parameters = ServerParameters(instance);
        parameters["Tenant"] = "default";
        return invoke("Get-NAVAppInfo", parameters);
    }

    private bool ReadMode(string instance, bool inMemory = false)
    {
        var parameters = ServerParameters(instance);
        parameters["KeyName"] = PermissionModeKey;
        if (inMemory) parameters["InMemory"] = true;
        IReadOnlyList<PSObject> settings;
        try
        {
            settings = invoke("Get-NAVServerConfiguration", parameters);
        }
        catch (BcDevEnvException ex) when (inMemory
            && ex.Message.Contains(PermissionModeKey, StringComparison.OrdinalIgnoreCase)
            && ex.Message.Contains("not found in in-memory configuration", StringComparison.OrdinalIgnoreCase))
        {
            // BC 30 does not expose this restart-required setting through its in-memory getter.
            // A file value alone is insufficient: restoration must have started successfully,
            // and the native server must expose SUPER with an installed AL provider.
            RequireRunning(instance);
            var mode = ReadMode(instance);
            Log.Info($"File-only permission setting guard: PASS; value={mode}; runtime AL/grant verification remains required.");
            return mode;
        }
        foreach (var setting in settings)
        {
            var value = setting.Properties["KeyValue"]?.Value ?? setting.Properties["Value"]?.Value ?? setting.BaseObject;
            if (bool.TryParse(value?.ToString(), out var mode)) return mode;
        }
        throw new BcDevEnvException("Could not read the original permission model; refusing to assume a default.");
    }

    private void SetModeAndRestart(string instance, bool mode)
    {
        LogLoadedPermissionMode(instance, "before restart");
        invoke("Set-NAVServerConfiguration", new Dictionary<string, object?>
        {
            ["ServerInstance"] = instance,
            ["KeyName"] = PermissionModeKey,
            ["KeyValue"] = mode ? "true" : "false",
            ["Force"] = true,
        });
        invoke("Stop-NAVServerInstance", new Dictionary<string, object?> { ["ServerInstance"] = instance });
        invoke("Start-NAVServerInstance", new Dictionary<string, object?> { ["ServerInstance"] = instance });
        RequireRunning(instance);
        LogLoadedPermissionMode(instance, "after restart");
    }

    private void LogLoadedPermissionMode(string instance, string phase)
    {
        try
        {
            var output = invoke("Get-NAVServerConfiguration", new Dictionary<string, object?>
            {
                ["ServerInstance"] = instance,
                ["InMemory"] = true,
                ["AsXml"] = true,
            });
            var keys = new List<System.Xml.Linq.XAttribute>();
            foreach (var item in output)
            {
                var text = item.BaseObject is System.Xml.XmlNode node ? node.OuterXml : item.BaseObject?.ToString();
                using var reader = System.Xml.XmlReader.Create(new StringReader(text ?? ""),
                    new System.Xml.XmlReaderSettings { DtdProcessing = System.Xml.DtdProcessing.Prohibit, XmlResolver = null });
                keys.AddRange(System.Xml.Linq.XDocument.Load(reader).Descendants().SelectMany(element => element.Attributes())
                    .Where(attribute => attribute.Name.LocalName is "key" or "KeyName"));
            }
            var setting = keys.FirstOrDefault(key => key.Value.Equals(PermissionModeKey, StringComparison.OrdinalIgnoreCase));
            var value = setting?.Parent?.Attribute("value")?.Value ?? setting?.Parent?.Attribute("KeyValue")?.Value;
            var mode = bool.TryParse(value, out var enabled) ? enabled.ToString() : "not reported";
            // Never dump configuration XML: it can include database credentials.
            Log.Info($"Native loaded-key diagnostics ({phase}): keys={keys.Count}; {PermissionModeKey} present={setting is not null}; value={mode}.");
        }
        catch (Exception ex)
        {
            Log.Warn($"Native loaded-key diagnostics ({phase}) unavailable ({ex.GetType().Name}).");
        }
    }

    private bool HasInstalledSuper(string instance, IReadOnlyList<PSObject> apps)
    {
        var packages = apps.Count(app => Guid.TryParse(app.Properties["PackageId"]?.Value?.ToString(), out var id) && id != Guid.Empty);
        bool found;
        try
        {
            found = hasInstalledSuper?.Invoke(instance, apps) ?? ApplicationPermissionMetadata.HasInstalledSuper(instance, apps, invoke);
        }
        catch (Exception)
        {
            Log.Warn($"AL SUPER provider guard: ERROR; installedAppRows={apps.Count}; validPackageRows={packages}.");
            throw;
        }
        Log.Info($"AL SUPER provider guard: {(found ? "PASS" : "FAIL")}; installedAppRows={apps.Count}; validPackageRows={packages}.");
        return found;
    }

    private static IReadOnlyList<PSObject> LogAssignmentGuard(IReadOnlyList<PSObject> rows)
    {
        Log.Info($"Runtime SUPER assignment readback guard: {(rows.Any(IsCanonicalSuper) ? "PASS" : "FAIL")}; {AssignmentDetails(rows)}.");
        return rows;
    }

    private static string AssignmentDetails(IReadOnlyList<PSObject> rows)
    {
        var supers = rows.Where(IsSuper).ToArray();
        var details = supers.Take(5).Select(row =>
        {
            var scope = row.Properties["Scope"]?.Value?.ToString();
            var appId = Guid.TryParse(row.Properties["AppId"]?.Value?.ToString(), out var id) ? id.ToString() : "unreported";
            return $"scope={(scope is "System" or "Tenant" or "0" or "1" ? scope : "unreported")},appId={appId},companyEmpty={string.IsNullOrEmpty(row.Properties["CompanyName"]?.Value?.ToString())}";
        });
        return $"rows={rows.Count}; SUPERrows={supers.Length}; canonicalRows={rows.Count(IsCanonicalSuper)}; " + string.Join("; ", details);
    }

    private void RequireRunning(string instance)
    {
        var servers = invoke("Get-NAVServerInstance", new Dictionary<string, object?> { ["ServerInstance"] = instance });
        var states = servers.Select(server => server.Properties["State"]?.Value?.ToString()).ToArray();
        var running = servers.Count == 1 && states[0]?.Equals("Running", StringComparison.OrdinalIgnoreCase) == true;
        Log.Info($"Running-state guard: {(running ? "PASS" : "FAIL")}; rows={servers.Count}; runningRows={states.Count(state => state?.Equals("Running", StringComparison.OrdinalIgnoreCase) == true)}.");
        if (!running)
            throw new BcDevEnvException("The server did not reach Running after permission configuration; bootstrap marker retained.");
    }

    private static Dictionary<string, object?> ServerParameters(string instance) => new()
    {
        ["ServerInstance"] = instance,
        ["MaxRetries"] = 30,
    };

    private static bool IsSuper(PSObject permission) => string.Equals(
        permission.Properties["PermissionSetId"]?.Value?.ToString() ?? permission.Properties["PermissionSet ID"]?.Value?.ToString()
            ?? permission.Properties["RoleID"]?.Value?.ToString() ?? permission.Properties["Role ID"]?.Value?.ToString(),
        "SUPER", StringComparison.OrdinalIgnoreCase);

    private static bool IsCanonicalSuper(PSObject permission)
    {
        var scope = permission.Properties["Scope"]?.Value?.ToString();
        var appId = permission.Properties["AppId"]?.Value?.ToString();
        return IsSuper(permission)
            && (string.Equals(scope, "System", StringComparison.OrdinalIgnoreCase) || scope == "0")
            && Guid.TryParse(appId, out var id) && id == Guid.Empty
            && string.IsNullOrEmpty(permission.Properties["CompanyName"]?.Value?.ToString());
    }

    private static Administrator ReadAdministrator(IDictionary<string, object?> parameters)
    {
        foreach (var name in new[] { "UserName", "WindowsAccount" })
            if (parameters.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value?.ToString()))
                return new(name, value!.ToString()!);
        throw new BcDevEnvException("A bootstrap administrator identity is required.");
    }

    private string MarkerPath(string instance)
    {
        var directory = markerDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "bcdevenv", "permission-bootstrap");
        var name = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(instance.ToUpperInvariant())));
        return Path.Combine(directory, name + ".json");
    }

    private BootstrapMarker? LoadMarker(string instance)
    {
        var path = MarkerPath(instance);
        if (!File.Exists(path)) return null;
        var marker = JsonSerializer.Deserialize<BootstrapMarker>(File.ReadAllText(path))
            ?? throw new BcDevEnvException("Invalid permission bootstrap marker.");
        if (!string.Equals(marker.Instance, instance, StringComparison.OrdinalIgnoreCase)
            || marker.Administrators is not { Count: > 0 }
            || marker.Administrators.Any(admin => admin.ParameterName is not ("UserName" or "WindowsAccount")
                || string.IsNullOrWhiteSpace(admin.Value)))
            throw new BcDevEnvException("Invalid permission bootstrap marker.");
        return marker;
    }

    private void SaveMarker(string instance, BootstrapMarker marker)
    {
        var path = MarkerPath(instance);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var staged = path + ".new";
        try
        {
            File.WriteAllText(staged, JsonSerializer.Serialize(marker));
            File.Move(staged, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(staged)) File.Delete(staged);
        }
    }
}
