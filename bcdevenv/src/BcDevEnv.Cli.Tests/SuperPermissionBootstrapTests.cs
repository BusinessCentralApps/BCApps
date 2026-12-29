using System.Management.Automation;
using System.Text.Json;
using BcDevEnv.Cli.Infra;
using BcDevEnv.Cli.Nav;
using Xunit;

namespace BcDevEnv.Cli.Tests;

public sealed class SuperPermissionBootstrapTests
{
    [Fact]
    public void Empty_platform_creates_system_SUPER_with_all_object_rights_before_assignment()
    {
        using var native = new NativeFixture();
        native.Grant();

        Assert.Equal("Get-NAVAppInfo", native.Calls[0].Command);
        Assert.Equal("default", native.Calls[0].Parameters["Tenant"]);
        Assert.Equal("false", Assert.Single(native.Calls, call => call.Command == "Set-NAVServerConfiguration").Parameters["KeyValue"]);
        Assert.True(native.Index("Start-NAVServerInstance") < native.Index("New-NAVServerPermissionSet"));
        var rights = native.Calls.Where(call => call.Command == "New-NAVServerPermission").ToArray();
        Assert.Equal(new[] { "TableData", "Table", "Report", "CodeUnit", "XmlPort", "MenuSuite", "Page", "Query", "System" },
            rights.Select(call => call.Parameters["ObjectType"]));
        Assert.All(rights, call =>
        {
            Assert.Equal("SUPER", call.Parameters["PermissionSetId"]);
            Assert.Equal(0, call.Parameters["ObjectId"]);
        });
        foreach (var right in new[] { "Read", "Insert", "Modify", "Delete" })
            Assert.Equal("Yes", rights[0].Parameters[right]);
        Assert.All(rights.Skip(1), call => Assert.Equal("Yes", call.Parameters["Execute"]));
        Assert.Equal("New-NAVServerUserPermissionSet", native.Calls[^1].Command);
        Assert.Equal("System", native.Calls[^1].Parameters["Scope"]);
        Assert.DoesNotContain(native.Calls, call => call.Command is "Publish-NAVApp" or "Install-NAVApp");
        using var marker = JsonDocument.Parse(File.ReadAllText(native.MarkerFile));
        Assert.True(marker.RootElement.GetProperty("OriginalMode").GetBoolean());
    }

    [Fact]
    public void App_backed_server_keeps_its_permission_model_and_only_assigns_SUPER()
    {
        using var native = new NativeFixture { SuperProviderInstalled = true };
        native.Grant();

        Assert.Equal(new[] { "Get-NAVAppInfo", "New-NAVServerUserPermissionSet" }, native.Calls.Select(call => call.Command));
        Assert.True(native.Mode);
        Assert.False(Directory.Exists(native.Root));
        native.Calls.Clear();
        Assert.False(native.Service.Complete("BC").Restored);
        Assert.Equal("Get-NAVServerUserPermissionSet", native.Calls[^1].Command);
        Assert.DoesNotContain(native.Calls, call => call.Command is "Start-NAVServerInstance" or "Get-NAVServerPermissionSet");
    }

    [Fact]
    public void Existing_platform_SUPER_is_preserved_not_recreated()
    {
        using var native = new NativeFixture { DefinitionCreated = true };
        native.Rights.UnionWith(NativeFixture.ObjectTypes);
        native.Service.Grant("BC", new Dictionary<string, object?> { ["WindowsAccount"] = @"DOMAIN\admin" });

        Assert.DoesNotContain(native.Calls, call => call.Command is "New-NAVServerPermissionSet" or "New-NAVServerPermission");
        Assert.Equal("New-NAVServerUserPermissionSet", native.Calls[^1].Command);
    }

    [Fact]
    public void Interrupted_bootstrap_completes_missing_permissions_without_overwriting_original_mode()
    {
        using var native = new NativeFixture { FailPermissionOnce = true };
        Assert.Throws<InvalidOperationException>(native.Grant);
        Assert.Empty(native.Assignments);
        Assert.False(native.Mode);
        Assert.True(File.Exists(native.MarkerFile));
        native.Grant();
        Assert.Equal(9, native.Rights.Count);
        Assert.Single(native.Calls, call => call.Command == "New-NAVServerPermissionSet");
        using var marker = JsonDocument.Parse(File.ReadAllText(native.MarkerFile));
        Assert.True(marker.RootElement.GetProperty("OriginalMode").GetBoolean());
    }

    [Fact]
    public void Completion_restores_then_restarts_then_regrants_and_verifies_before_removing_marker()
    {
        using var native = new NativeFixture();
        native.Grant();
        native.SuperProviderInstalled = true;
        native.Calls.Clear();
        native.OnReadAssignment = () => Assert.True(File.Exists(native.MarkerFile));

        Assert.True(native.Service.Complete("BC").Restored);

        Assert.True(native.Mode);
        Assert.True(native.Index("Set-NAVServerConfiguration") < native.Index("Stop-NAVServerInstance"));
        Assert.True(native.Index("Stop-NAVServerInstance") < native.Index("Start-NAVServerInstance"));
        Assert.True(native.Index("Start-NAVServerInstance") < native.Calls.FindIndex(call =>
            call.Command == "Get-NAVServerConfiguration" && call.Parameters.ContainsKey("KeyName")));
        Assert.True(native.Index("Get-NAVServerConfiguration") < native.Index("Remove-NAVServerUserPermissionSet"));
        Assert.True(native.Index("Remove-NAVServerUserPermissionSet") < native.Index("New-NAVServerUserPermissionSet"));
        Assert.Equal("Get-NAVServerUserPermissionSet", native.Calls[^1].Command);
        Assert.Equal("System", Assert.Single(native.Calls, call => call.Command == "New-NAVServerUserPermissionSet").Parameters["Scope"]);
        Assert.Empty(Directory.GetFiles(native.Root));
        native.Calls.Clear();
        native.OnReadAssignment = null;
        Assert.False(native.Service.Complete("BC").Restored);
        Assert.Equal("Get-NAVServerUserPermissionSet", native.Calls[^1].Command);
        Assert.DoesNotContain(native.Calls, call => call.Command is "Start-NAVServerInstance" or "Get-NAVServerPermissionSet");
    }

    [Fact]
    public void Completion_requires_installed_AL_SUPER_metadata_not_an_app_name_or_legacy_role()
    {
        using var native = new NativeFixture();
        native.Grant();
        native.OtherAppInstalled = true;
        native.Calls.Clear();

        Assert.False(native.Service.Complete("BC").Restored);

        Assert.False(native.Mode);
        Assert.True(File.Exists(native.MarkerFile));
        Assert.Equal(new[] { "Get-NAVAppInfo", "Get-NAVServerConfiguration" }, native.Calls.Select(call => call.Command));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Completion_failure_retains_marker_and_can_be_retried(bool failGrant)
    {
        using var native = new NativeFixture();
        native.Grant();
        native.SuperProviderInstalled = true;
        native.FailGrantOnce = failGrant;
        native.FailReadBack = !failGrant;

        if (failGrant)
            Assert.Throws<InvalidOperationException>(() => native.Service.Complete("BC"));
        else
            Assert.Throws<BcDevEnvException>(() => native.Service.Complete("BC"));
        Assert.True(File.Exists(native.MarkerFile));
        Assert.True(native.Mode);

        native.FailReadBack = false;
        Assert.True(native.Service.Complete("BC").Restored);
        Assert.Single(native.Assignments);
        Assert.Empty(Directory.GetFiles(native.Root));
    }

    [Fact]
    public void Missing_modern_SUPER_does_not_remove_the_recovery_marker()
    {
        using var native = new NativeFixture();
        native.Grant();
        native.SuperProviderInstalled = true;
        native.FailModernDefinition = true;
        native.Calls.Clear();

        Assert.Throws<BcDevEnvException>(() => native.Service.Complete("BC"));
        Assert.True(File.Exists(native.MarkerFile));
        Assert.Single(native.Calls, call => call.Command == "New-NAVServerUserPermissionSet");
    }

    [Fact]
    public void Marker_is_instance_scoped_preserves_original_false_and_contains_only_admin_identity()
    {
        using var native = new NativeFixture { Mode = false };
        native.Service.Grant("BC", new Dictionary<string, object?>
        {
            ["UserName"] = "admin",
            ["Password"] = "Must-not-be-persisted",
        });
        var text = File.ReadAllText(native.MarkerFile);
        Assert.DoesNotContain("Password", text);
        Assert.DoesNotContain("Must-not-be-persisted", text);
        Assert.DoesNotContain(native.Calls, call => call.Parameters.ContainsKey("Password"));
        using var marker = JsonDocument.Parse(text);
        Assert.False(marker.RootElement.GetProperty("OriginalMode").GetBoolean());
        native.SuperProviderInstalled = true;
        native.Calls.Clear();
        Assert.False(native.Service.Complete("OTHER").Restored);
        Assert.Equal("Get-NAVServerConfiguration", Assert.Single(native.Calls).Command);
        Assert.True(File.Exists(native.MarkerFile));
        Assert.True(native.Service.Complete("BC").Restored);
        Assert.False(native.Mode);
        Assert.Empty(Directory.GetFiles(native.Root));
    }

    [Fact]
    public void Completion_reauthorizes_all_recorded_administrators()
    {
        using var native = new NativeFixture();
        native.Grant();
        native.Service.Grant("BC", new Dictionary<string, object?> { ["WindowsAccount"] = @"DOMAIN\admin" });
        native.SuperProviderInstalled = true;
        native.Calls.Clear();

        Assert.True(native.Service.Complete("BC").Restored);

        Assert.Equal(2, native.Calls.Count(call => call.Command == "New-NAVServerUserPermissionSet"));
        Assert.Equal(2, native.Assignments.Count);
    }

    [Fact]
    public void Requiring_modern_permissions_fails_without_flapping_when_no_provider_is_installed()
    {
        using var native = new NativeFixture();
        native.Grant();
        native.Calls.Clear();

        Assert.Throws<BcDevEnvException>(() => native.Service.Complete("BC", requireModern: true));

        Assert.False(native.Mode);
        Assert.True(File.Exists(native.MarkerFile));
        Assert.DoesNotContain(native.Calls, call => call.Command == "Set-NAVServerConfiguration");
    }

    [Fact]
    public void Requiring_modern_permissions_rejects_an_explicit_original_legacy_model()
    {
        using var native = new NativeFixture { Mode = false };
        native.Grant();
        native.SuperProviderInstalled = true;
        native.Calls.Clear();

        Assert.Throws<BcDevEnvException>(() => native.Service.Complete("BC", requireModern: true));

        Assert.True(File.Exists(native.MarkerFile));
        Assert.Empty(native.Calls);
    }

    [Fact]
    public void A_completed_modern_server_reports_modern_without_restarting_again()
    {
        using var native = new NativeFixture { SuperProviderInstalled = true };
        native.Grant();
        native.Calls.Clear();
        var result = native.Service.Complete("BC", requireModern: true);
        Assert.False(result.Restored);
        Assert.True(result.Modern);
        Assert.Equal("Get-NAVServerUserPermissionSet", native.Calls[^1].Command);
        Assert.DoesNotContain(native.Calls, call => call.Command is "Start-NAVServerInstance" or "Get-NAVServerPermissionSet");
    }

    [Fact]
    public void File_only_permission_setting_restores_with_running_AL_SUPER_and_does_not_restart_on_repeat()
    {
        using var native = new NativeFixture { FileOnlyPermissionMode = true };
        native.Grant();
        native.SuperProviderInstalled = true;
        native.Calls.Clear();

        var result = native.Service.Complete("BC", requireModern: true);

        Assert.True(result.Restored);
        Assert.True(result.Modern);
        Assert.True(native.EffectiveMode);
        Assert.Single(native.Calls, call => call.Command == "Start-NAVServerInstance");
        Assert.Equal(2, native.Calls.Count(call => call.Command == "Get-NAVServerConfiguration" && call.Parameters.ContainsKey("AsXml")));
        Assert.Contains(native.Calls, call => call.Command == "Get-NAVServerConfiguration" && !call.Parameters.ContainsKey("InMemory"));
        Assert.DoesNotContain(native.Calls, call => call.Command == "Get-NAVServerPermissionSet");
        Assert.Single(native.Assignments);
        Assert.Empty(Directory.GetFiles(native.Root));
        native.Calls.Clear();
        var repeated = native.Service.Complete("BC", requireModern: true);
        Assert.False(repeated.Restored);
        Assert.True(repeated.Modern);
        Assert.DoesNotContain(native.Calls, call => call.Command is "Start-NAVServerInstance" or "Stop-NAVServerInstance");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void File_only_setting_does_not_claim_modern_when_restart_fails_and_retains_retry_marker(bool startThrows)
    {
        using var native = new NativeFixture { FileOnlyPermissionMode = true };
        native.Grant();
        native.SuperProviderInstalled = true;
        native.FailStartOnce = startThrows;
        native.StartRemainsStopped = !startThrows;
        native.Calls.Clear();

        if (startThrows)
            Assert.Throws<InvalidOperationException>(() => native.Service.Complete("BC", requireModern: true));
        else
            Assert.Throws<BcDevEnvException>(() => native.Service.Complete("BC", requireModern: true));
        Assert.True(native.Mode);
        Assert.False(native.EffectiveMode);
        Assert.True(File.Exists(native.MarkerFile));
        Assert.Single(native.Calls, call => call.Command == "Start-NAVServerInstance");
        Assert.DoesNotContain(native.Calls, call => call.Command == "New-NAVServerUserPermissionSet");
        native.StartRemainsStopped = false;
        native.Calls.Clear();
        Assert.True(native.Service.Complete("BC", requireModern: true).Restored);
        Assert.Single(native.Calls, call => call.Command == "Start-NAVServerInstance");
        Assert.True(native.EffectiveMode);
        Assert.Empty(Directory.GetFiles(native.Root));
    }

    [Fact]
    public void File_only_setting_still_requires_effective_SUPER_and_retains_marker_on_missing_definition()
    {
        using var native = new NativeFixture { FileOnlyPermissionMode = true };
        native.Grant();
        native.SuperProviderInstalled = true;
        native.FailModernDefinition = true;

        Assert.Throws<BcDevEnvException>(() => native.Service.Complete("BC", requireModern: true));
        Assert.True(File.Exists(native.MarkerFile));
        native.FailModernDefinition = false;
        Assert.True(native.Service.Complete("BC", requireModern: true).Restored);
    }

    [Fact]
    public void Other_in_memory_configuration_errors_are_not_hidden_by_the_file_getter()
    {
        using var native = new NativeFixture();
        native.Grant();
        native.SuperProviderInstalled = true;
        native.FailInMemoryRead = true;
        native.Calls.Clear();

        var error = Assert.Throws<BcDevEnvException>(() => native.Service.Complete("BC", requireModern: true));

        Assert.Contains("Management endpoint unavailable", error.Message);
        Assert.True(File.Exists(native.MarkerFile));
        Assert.DoesNotContain(native.Calls, call => call.Command == "Get-NAVServerConfiguration"
            && !call.Parameters.ContainsKey("InMemory"));
    }

    [Fact]
    public void Modern_completion_does_not_require_system_tenant_legacy_permission_set_rows()
    {
        using var native = new NativeFixture { FileOnlyPermissionMode = true };
        native.Grant();
        native.DefinitionCreated = false;
        native.SuperProviderInstalled = true;
        native.Calls.Clear();

        Assert.True(native.Service.Complete("BC", requireModern: true).Restored);

        Assert.DoesNotContain(native.Calls, call => call.Command == "Get-NAVServerPermissionSet");
        Assert.Single(native.Assignments);
        Assert.Empty(Directory.GetFiles(native.Root));
    }

    [Fact]
    public void Original_legacy_mode_still_requires_its_native_SUPER_definition()
    {
        using var native = new NativeFixture { Mode = false };
        native.Grant();
        native.SuperProviderInstalled = true;
        native.DefinitionCreated = false;

        var error = Assert.Throws<BcDevEnvException>(() => native.Service.Complete("BC"));

        Assert.Contains("Legacy SUPER definition guard failed", error.Message);
        Assert.True(File.Exists(native.MarkerFile));
    }

    [Fact]
    public void Losing_installed_AL_provider_after_restart_reports_its_guard_and_retains_marker()
    {
        using var native = new NativeFixture { FileOnlyPermissionMode = true };
        native.Grant();
        native.SuperProviderInstalled = true;
        native.LoseProviderOnStart = true;
        native.Calls.Clear();

        var error = Assert.Throws<BcDevEnvException>(() => native.Service.Complete("BC", requireModern: true));

        Assert.Contains("AL SUPER provider guard failed after restart", error.Message);
        Assert.Contains("installedAppRows=0", error.Message);
        Assert.True(File.Exists(native.MarkerFile));
        Assert.DoesNotContain(native.Calls, call => call.Command == "New-NAVServerUserPermissionSet");
    }

    [Fact]
    public void Completed_modern_model_without_canonical_runtime_SUPER_fails_defense()
    {
        using var native = new NativeFixture { FileOnlyPermissionMode = true, SuperProviderInstalled = true };

        var error = Assert.Throws<BcDevEnvException>(() => native.Service.Complete("BC", requireModern: true));

        Assert.Contains("Runtime SUPER assignment guard failed", error.Message);
        Assert.Contains("canonicalRows=0", error.Message);
        Assert.DoesNotContain(native.Calls, call => call.Command == "Start-NAVServerInstance");
    }

    private sealed class NativeFixture : IDisposable
    {
        public static readonly string[] ObjectTypes =
            ["TableData", "Table", "Report", "CodeUnit", "XmlPort", "MenuSuite", "Page", "Query", "System"];
        public string Root { get; } = Path.Combine(Environment.CurrentDirectory, ".permission-bootstrap-test-" + Guid.NewGuid().ToString("N"));
        public string MarkerFile => Assert.Single(Directory.GetFiles(Root, "*.json"));
        public List<(string Command, IDictionary<string, object?> Parameters)> Calls { get; } = [];
        public HashSet<string> Rights { get; } = [];
        public HashSet<string> Assignments { get; } = [];
        public bool Mode { get; set; } = true;
        public bool EffectiveMode { get; private set; } = true;
        public bool FileOnlyPermissionMode { get; set; }
        public bool FailInMemoryRead { get; set; }
        public bool FailStartOnce { get; set; }
        public bool StartRemainsStopped { get; set; }
        public bool LoseProviderOnStart { get; set; }
        private string serverState = "Running";
        public bool DefinitionCreated { get; set; }
        public bool SuperProviderInstalled { get; set; }
        public bool OtherAppInstalled { get; set; }
        public bool FailPermissionOnce { get; set; }
        public bool FailGrantOnce { get; set; }
        public bool FailReadBack { get; set; }
        public bool FailModernDefinition { get; set; }
        public Action? OnReadAssignment { get; set; }
        public SuperPermissionBootstrap Service => new(Invoke, Root, (_, apps) => SuperProviderInstalled && apps.Count > 0);
        public void Grant() => Service.Grant("BC", new Dictionary<string, object?> { ["UserName"] = "admin" });
        public int Index(string command) => Calls.FindIndex(call => call.Command == command);

        private IReadOnlyList<PSObject> Invoke(string command, IDictionary<string, object?> parameters)
        {
            Calls.Add((command, new Dictionary<string, object?>(parameters)));
            switch (command)
            {
                case "Get-NAVAppInfo":
                    if (SuperProviderInstalled)
                        return [PSObject.AsPSObject(new { AppId = Guid.NewGuid(), PackageId = Guid.NewGuid(), Name = "Any SUPER provider" })];
                    if (OtherAppInstalled)
                        return [PSObject.AsPSObject(new { AppId = Guid.NewGuid(), Name = "System Application" })];
                    return [];
                case "Get-NAVServerConfiguration":
                    if (parameters.ContainsKey("AsXml"))
                    {
                        var xml = new System.Xml.XmlDocument();
                        xml.LoadXml("<configuration><appSettings>" + (FileOnlyPermissionMode ? "" :
                            $"<add key=\"UsePermissionSetsFromExtensions\" value=\"{EffectiveMode.ToString().ToLowerInvariant()}\" />") +
                            "</appSettings></configuration>");
                        return [PSObject.AsPSObject(xml)];
                    }
                    if (parameters.ContainsKey("InMemory") && FailInMemoryRead)
                        throw new BcDevEnvException("Management endpoint unavailable");
                    if (parameters.ContainsKey("InMemory") && FileOnlyPermissionMode)
                        throw new BcDevEnvException("Get-NAVServerConfiguration failed: Setting UsePermissionSetsFromExtensions not found in in-memory configuration.");
                    return [PSObject.AsPSObject(parameters.ContainsKey("InMemory") ? EffectiveMode : Mode)];
                case "Set-NAVServerConfiguration":
                    Mode = bool.Parse((string)parameters["KeyValue"]!);
                    break;
                case "Stop-NAVServerInstance":
                    serverState = "Stopped";
                    break;
                case "Start-NAVServerInstance":
                    if (FailStartOnce)
                    {
                        FailStartOnce = false;
                        throw new InvalidOperationException("Server restart failed");
                    }
                    if (!StartRemainsStopped)
                    {
                        EffectiveMode = Mode;
                        serverState = "Running";
                        if (LoseProviderOnStart) SuperProviderInstalled = false;
                    }
                    break;
                case "Get-NAVServerInstance":
                    return [PSObject.AsPSObject(new { State = serverState })];
                case "Get-NAVServerPermissionSet":
                    return DefinitionCreated
                        ? [PSObject.AsPSObject(new { PermissionSetId = "SUPER" })] : [];
                case "New-NAVServerPermissionSet":
                    DefinitionCreated = true;
                    break;
                case "Get-NAVServerPermission":
                    return Rights.Contains((string)parameters["ObjectType"]!)
                        ? [PSObject.AsPSObject(new { ObjectId = 0 })] : [];
                case "New-NAVServerPermission":
                    var objectType = (string)parameters["ObjectType"]!;
                    if (FailPermissionOnce && objectType == "Report")
                    {
                        FailPermissionOnce = false;
                        throw new InvalidOperationException("Interrupted");
                    }
                    Assert.True(Rights.Add(objectType));
                    break;
                case "Get-NAVServerUserPermissionSet":
                    OnReadAssignment?.Invoke();
                    return (parameters.ContainsKey("UserName") || parameters.ContainsKey("WindowsAccount")
                        ? Assignments.Contains(Identity(parameters)) : Assignments.Count > 0)
                        ? [PSObject.AsPSObject(new
                        {
                            PermissionSetId = "SUPER",
                            Scope = "System",
                            AppId = FailReadBack ? Guid.NewGuid() : Guid.Empty,
                            CompanyName = "",
                        })] : [];
                case "Remove-NAVServerUserPermissionSet":
                    Assignments.Remove(Identity(parameters));
                    break;
                case "New-NAVServerUserPermissionSet":
                    if (EffectiveMode && (!SuperProviderInstalled || FailModernDefinition))
                        throw new BcDevEnvException("Native NewUserRole rejected missing AL SUPER.");
                    if (FailGrantOnce)
                    {
                        FailGrantOnce = false;
                        throw new InvalidOperationException("Grant failed");
                    }
                    Assignments.Add(Identity(parameters));
                    break;
            }
            return [];
        }

        private static string Identity(IDictionary<string, object?> parameters) =>
            parameters.TryGetValue("UserName", out var user) ? "UserName:" + user : "WindowsAccount:" + parameters["WindowsAccount"];

        public void Dispose()
        {
            if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
        }
    }
}
