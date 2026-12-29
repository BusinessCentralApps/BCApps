codeunit 50151 "BcDevEnv Integration Tests"
{
    Subtype = Test;
    TestPermissions = Disabled;

    [Test]
    procedure Passed()
    var
        Sample: Codeunit "BcDevEnv Integration Sample";
    begin
        if Sample.Value() <> 1 then
            Error('The published sample app returned an unexpected result.');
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
