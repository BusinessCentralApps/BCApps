namespace Microsoft.Test.QualityManagement;

using System.Security.AccessControl;
using System.Security.User;
using System.TestTools.TestRunner;

codeunit 139979 "Qlty. Permission Test Fixture"
{
    Access = Internal;
    SingleInstance = true;

    var
        UserSecurityIds: Dictionary of [Code[20], Guid];

    procedure GetUserSecurityId(RoleID: Code[20]): Guid
    var
        TestUser: Record User;
        UserSecurityId: Guid;
    begin
        // The subscribers below create the users only when the Test Runner runs the codeunit. Other test runners
        // raise no Test Runner - Mgt events, so create the user on first use, and again when a rollback removed it.
        if UserSecurityIds.Get(RoleID, UserSecurityId) then
            if TestUser.Get(UserSecurityId) then
                exit(UserSecurityId);
        exit(CreateUser(RoleID));
    end;

    [EventSubscriber(ObjectType::Codeunit, Codeunit::"Test Runner - Mgt", 'OnBeforeCodeunitRun', '', false, false)]
    local procedure PrepareUsers(var TestMethodLine: Record "Test Method Line")
    begin
        if TestMethodLine."Test Codeunit" <> Codeunit::"Qlty. Tests - Permission Mgmt." then
            exit;

        Clear(UserSecurityIds);
        CreateUser('QltyMgmt - Inspector');
        CreateUser('QltyMgmt - Admin');
        CreateUser('SUPER');
        Commit();
    end;

    [EventSubscriber(ObjectType::Codeunit, Codeunit::"Test Runner - Mgt", 'OnAfterCodeunitRun', '', false, false)]
    local procedure RemoveUsers(var TestMethodLine: Record "Test Method Line")
    var
        TestUser: Record User;
        AccessControl: Record "Access Control";
        TestUserSecurityId: Guid;
    begin
        if TestMethodLine."Test Codeunit" <> Codeunit::"Qlty. Tests - Permission Mgmt." then
            exit;

        foreach TestUserSecurityId in UserSecurityIds.Values() do begin
            AccessControl.SetRange("User Security ID", TestUserSecurityId);
            AccessControl.DeleteAll(true);
            TestUser.Get(TestUserSecurityId);
            TestUser.Delete(true);
        end;
        Clear(UserSecurityIds);
        Commit();
    end;

    local procedure CreateUser(RoleID: Code[20]): Guid
    var
        TestUser: Record User;
        AggregatePermissionSet: Record "Aggregate Permission Set";
        LibraryPermissions: Codeunit "Library - Permissions";
        UserPermissions: Codeunit "User Permissions";
    begin
        LibraryPermissions.CreateUser(TestUser, '', false);
        AggregatePermissionSet.SetRange(Scope, AggregatePermissionSet.Scope::System);
        AggregatePermissionSet.SetRange("Role ID", RoleID);
        AggregatePermissionSet.FindFirst();
        AggregatePermissionSet.SetRecFilter();
        UserPermissions.AssignPermissionSets(TestUser."User Security ID", '', AggregatePermissionSet);
        UserSecurityIds.Set(RoleID, TestUser."User Security ID");
        exit(TestUser."User Security ID");
    end;
}