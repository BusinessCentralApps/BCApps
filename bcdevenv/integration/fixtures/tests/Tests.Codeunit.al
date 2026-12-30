codeunit 50151 "BcDevEnv Integration Tests"
{
    Subtype = Test;
    TestPermissions = Disabled;

    [Test]
    procedure Passed()
    var
        Sample: Codeunit "BcDevEnv Integration Sample";
        PermissionSet: Record "Aggregate Permission Set";
        FixtureAppId: Guid;
    begin
        if Sample.Value() <> 1 then
            Error('The published sample app returned an unexpected result.');
        Evaluate(FixtureAppId, 'b9e7e64b-0a36-46f3-89bd-580f8da67180');
        PermissionSet.SetRange("App ID", FixtureAppId);
        PermissionSet.SetRange("Role ID", 'BCDEVENV FIXTURE');
        if PermissionSet.IsEmpty() then
            Error('Extension-defined permissions were not available after app publication.');
    end;

    [Test]
    procedure Disabled()
    begin
        Error('A disabled test must never execute.');
    end;

    [Test]
    procedure DeliberatelyUnstable()
    begin
        Error('An unstable failure is retried and then tolerated.');
    end;

    [Test]
    procedure DeliberatelyFail()
    begin
        Error('An unlisted failure must return exit code 3.');
    end;
}
