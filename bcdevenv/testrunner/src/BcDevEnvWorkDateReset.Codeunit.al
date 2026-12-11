// The work date step of the state reset (codeunit 50102 "BcDevEnv Test State Reset"), like codeunit 130453
// "ALTestRunner Reset Environment" of the Test Runner, which captures WorkDate() when its run starts and sets it back
// after every test codeunit. The first state reset of an AL tool invocation records the session's work date (a
// single-instance codeunit lives for the invocation's session; SessionId() differs in every test codeunit, so it is
// not keyed on it), and every later reset of that invocation sets it back when an earlier test codeunit changed it.
// With an AL tool batch size of 1 (one test codeunit per invocation), it only records.
namespace BcDevEnv.TestRunner;

codeunit 50114 "BcDevEnv Work Date Reset"
{
    Access = Internal;
    SingleInstance = true;

    var
        SessionWorkDate: Date;
        Recorded: Boolean;
        Restores: Integer;
        NotRecordedTxt: Label 'not recorded', Locked = true;
        RecordedTxt: Label 'recorded %1, restored %2 time(s)', Locked = true;

    /// <summary>
    /// Records the work date at the first call of the session and sets it back at every later call when it differs.
    /// </summary>
    procedure Restore()
    begin
        if not Recorded then begin
            SessionWorkDate := WorkDate();
            Recorded := true;
            exit;
        end;
        if WorkDate() = SessionWorkDate then
            exit;
        WorkDate(SessionWorkDate);
        Restores += 1;
    end;

    /// <summary>The recorded work date and how often it was set back, for the state probe.</summary>
    procedure GetText(): Text
    begin
        if not Recorded then
            exit(NotRecordedTxt);
        exit(StrSubstNo(RecordedTxt, Format(SessionWorkDate, 0, 9), Restores));
    end;
}
