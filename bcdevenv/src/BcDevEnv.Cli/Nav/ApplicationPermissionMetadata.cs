using System.Management.Automation;
using Microsoft.Data.SqlClient;
using BcDevEnv.Cli.Infra;

namespace BcDevEnv.Cli.Nav;

internal static class ApplicationPermissionMetadata
{
    public static bool HasInstalledSuper(string instance, IReadOnlyList<PSObject> installedApps,
        Func<string, IDictionary<string, object?>, IReadOnlyList<PSObject>> invoke)
    {
        var packages = installedApps.Select(app => app.Properties["PackageId"]?.Value?.ToString())
            .Where(value => Guid.TryParse(value, out var id) && id != Guid.Empty)
            .Select(value => Guid.Parse(value!)).Distinct().ToArray();
        if (packages.Length == 0) return false;

        string Setting(string key)
        {
            var result = invoke("Get-NAVServerConfiguration", new Dictionary<string, object?>
            {
                ["ServerInstance"] = instance,
                ["KeyName"] = key,
            });
            if (result.Count != 1)
                throw new BcDevEnvException($"Could not read server setting '{key}' for permission metadata verification.");
            return (result[0].Properties["KeyValue"]?.Value ?? result[0].Properties["Value"]?.Value
                ?? result[0].BaseObject)?.ToString() ?? "";
        }

        var server = Setting("DatabaseServer");
        var sqlInstance = Setting("DatabaseInstance");
        var database = Setting("DatabaseName");
        using var connection = new SqlConnection(new SqlConnectionStringBuilder
        {
            DataSource = string.IsNullOrWhiteSpace(sqlInstance) ? server : $"{server}\\{sqlInstance}",
            InitialCatalog = database,
            IntegratedSecurity = true,
            TrustServerCertificate = true,
            ConnectTimeout = 30,
        }.ConnectionString);
        connection.Open();

        // Read the physical Application Object Metadata table (2000000207), not the
        // mode-dependent Aggregate Permission Set or the legacy Permission Set table.
        // Its package identity must match an installed app, so a bootstrap row or a
        // merely published application cannot trigger a permission-model restart.
        using var table = new SqlCommand("""
            SELECT QUOTENAME(s.name) + '.' + QUOTENAME(t.name),
                QUOTENAME(package.name), QUOTENAME(objectType.name), QUOTENAME(objectName.name)
            FROM sys.tables t JOIN sys.schemas s ON s.schema_id = t.schema_id
            CROSS APPLY (SELECT TOP (1) c.name FROM sys.columns c WHERE c.object_id = t.object_id
                AND c.name IN (N'Package ID', N'PackageId')) package
            CROSS APPLY (SELECT TOP (1) c.name FROM sys.columns c WHERE c.object_id = t.object_id
                AND c.name IN (N'Object Type', N'ObjectType')) objectType
            CROSS APPLY (SELECT TOP (1) c.name FROM sys.columns c WHERE c.object_id = t.object_id
                AND c.name IN (N'Object Name', N'ObjectName')) objectName
            WHERE EXISTS (SELECT 1 FROM sys.columns c WHERE c.object_id = t.object_id
                AND c.name IN (N'Runtime Package ID', N'RuntimePackageId'))
                AND EXISTS (SELECT 1 FROM sys.columns c WHERE c.object_id = t.object_id AND c.name = N'Metadata')
            """, connection);
        var tables = new List<(string Name, string Package, string Type, string ObjectName)>();
        using (var reader = table.ExecuteReader())
            while (reader.Read())
                tables.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3)));
        if (tables.Count == 0)
            throw new BcDevEnvException("Application Object Metadata is unavailable; refusing to guess whether AL SUPER exists.");

        var parameters = packages.Select((_, index) => "@package" + index).ToArray();
        foreach (var candidate in tables)
        {
            using var metadata = new SqlCommand($"""
                SELECT TOP (1) 1 FROM {candidate.Name}
                WHERE {candidate.Type} = @permissionSetType AND {candidate.ObjectName} = @role
                    AND {candidate.Package} IN ({string.Join(", ", parameters)})
                """, connection);
            // Verified against BC 30's signed ConvertTo-ObjectTypeInt.ps1.
            metadata.Parameters.AddWithValue("@permissionSetType", 20);
            metadata.Parameters.AddWithValue("@role", "SUPER");
            for (var index = 0; index < packages.Length; index++)
                metadata.Parameters.AddWithValue(parameters[index], packages[index]);
            if (metadata.ExecuteScalar() is not null) return true;
        }
        return false;
    }
}
