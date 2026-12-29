// The Tests-TestLibraries part of the BcDevEnv Test Runner: the D365 Full Access permission base for test methods
// that lower their permissions with "Library - Lower Permissions".AddPermissionSet without setting them first. The
// pipeline compiles this folder into the runner, with the dependency on Tests-TestLibraries (which brings
// Permissions Mock), only when Tests-TestLibraries is installed.
//
// The Test Runner runs 130302 "Set State Test Run" before every test method whose TestPermissions is not Disabled:
// the permissions mock gets the D365 Full Access base (All Objects, D365 Full Access, Test Tables, D365 Basic and
// LOCAL when present), so AddPermissionSet adds to that base. Under the AL tool, the server's test runner clears the
// effective permission sets after every test method (decompiled platform 30.0, not documented), also after the
// state reset's own method, so the base of the state reset (codeunit 50111) never reaches the test methods: they
// run with the user's permissions until they lower them, and AddPermissionSet then leaves only the added sets
// (139957's VerifyCanSelectDestinationBin_* lost Execute on Library Assert). With an armed reset (permissions mock
// started with the D365 Full Access base), the first AddPermissionSet of a test method adds the base, unless the
// method already pushed a permission set (PushPermissionSet, PushPermissionSetWithoutDefaults and the Set...
// procedures), which replaces the base as it does under the Test Runner. A test method is the outermost frame of
// the call stack, with the session.
//
// Blind spots: StartLoggingNAVPermissions(role), SetO365BasicISV, SetExactPermissionSet and direct Permissions Mock
// calls raise no event, so a later AddPermissionSet in the same method gets the base on top of them (in this
// repository only LoginPermissionsTests: SetExactPermissionSet('LOGIN'), then AddPermissionSet, which then has more
// permissions than it sets); a method that never lowers its permissions keeps running with the user's permissions,
// not D365 Full Access; the classic Test Runner is not affected (nothing arms it).
//
// The subscriber runs after the first permission set was added, under that set alone: InherentPermissions lets this
// codeunit run, and All Objects is added first, so that every later call has Execute permission. Permissions Mock's
// Assign itself has just run for AddPermissionSet.
namespace BcDevEnv.TestRunner;

using System.Security.AccessControl;
using System.TestLibraries.Security.AccessControl;

codeunit 50113 "BcDevEnv Lazy Perm. Base"
{
    Access = Internal;
    SingleInstance = true;
    InherentPermissions = X;
    InherentEntitlements = X;

    var
        Armed: Boolean;
        LastMethodKey: Text;
        AllObjectsTok: Label 'All Objects', Locked = true;
        FullAccessTok: Label 'D365 Full Access', Locked = true;
        TestTablesTok: Label 'Test Tables', Locked = true;
        BasicTok: Label 'D365 Basic', Locked = true;
        LocalTok: Label 'LOCAL', Locked = true;

    [EventSubscriber(ObjectType::Codeunit, Codeunit::"BcDevEnv Test State Reset", OnSetUpPermissionsMock, '', false, false)]
    local procedure ArmForTestCodeunit(StartPermissionsMock: Boolean; FullAccessBase: Boolean)
    begin
        Armed := StartPermissionsMock and FullAccessBase;
        LastMethodKey := '';
    end;

    [EventSubscriber(ObjectType::Codeunit, Codeunit::"Library - Lower Permissions", OnAfterPushPermissionSet, '', false, false)]
    local procedure RecordPushedPermissionSet()
    begin
        if Armed then
            LastMethodKey := CurrentTestMethodKey();
    end;

    [EventSubscriber(ObjectType::Codeunit, Codeunit::"Library - Lower Permissions", OnAfterAddPermissionSet, '', false, false)]
    local procedure AddFullAccessBase()
    var
        MethodKey: Text;
    begin
        if not Armed then
            exit;
        MethodKey := CurrentTestMethodKey();
        if MethodKey = LastMethodKey then
            exit;
        LastMethodKey := MethodKey;
        AssignBase();
    end;

    [EventSubscriber(ObjectType::Codeunit, Codeunit::"BcDevEnv Test State Reset", OnGetCompiledParts, '', false, false)]
    local procedure ReportCompiledPart(var TestLibrariesPart: Boolean)
    begin
        TestLibrariesPart := true;
    end;

    // The sets of 130302 (Library - Lower Permissions' StartLoggingNAVPermissions('D365 Full Access')), All Objects first.
    local procedure AssignBase()
    var
#pragma warning disable AL0432
        PermissionSet: Record "Permission Set";
#pragma warning restore AL0432
        PermissionsMock: Codeunit "Permissions Mock";
    begin
        PermissionsMock.Assign(AllObjectsTok);
        PermissionsMock.Assign(FullAccessTok);
        PermissionsMock.Assign(TestTablesTok);
        PermissionsMock.Assign(BasicTok);
        if PermissionSet.Get(LocalTok) then
            PermissionsMock.Assign(LocalTok);
    end;

    // The session and the outermost frame of the AL call stack (the test method), without its line number.
    local procedure CurrentTestMethodKey(): Text
    var
        CallStack: Text;
        Frame: Text;
        Separators: Text[2];
        Position: Integer;
    begin
        Separators[1] := 13;
        Separators[2] := 10;
        CallStack := DelChr(ConvertStr(SessionInformation.Callstack(), Separators, '\\'), '>', '\');
        Frame := CallStack.Substring(CallStack.LastIndexOf('\') + 1);
        Position := Frame.LastIndexOf(' line ');
        if Position > 0 then
            Frame := Frame.Substring(1, Position - 1);
        exit(Format(SessionId()) + ':' + Frame.Trim());
    end;
}
