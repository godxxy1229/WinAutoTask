using WinAutoTask.Core;
using Xunit;

namespace WinAutoTask.Tests;

// Rules for schedules that name one screen. Nothing here reads or controls a display.
public sealed class DisplayRestoreTests
{
    const string A = "0123456789ABCDEF", B = "FEDCBA9876543210";
    // Friday 2027-01-01 12:00 UTC.
    static readonly DateTimeOffset Now = new(2027, 1, 1, 12, 0, 0, TimeSpan.Zero);
    static readonly DateOnly Today = new(2027, 1, 1);
    static Schedule At(int hour, string? screen, ActionKind action = ActionKind.MonitorOn) => new()
    { Name = "Screen", Enabled = true, Start = Today, Time = new(hour, 0), Action = action, Display = screen };
    static Guid[] Plan(params Schedule[] rules) =>
        DisplayRestore.Plan(rules, Now.AddHours(-24), Now, TimeZoneInfo.Utc).Select(o => o.Rule.Id).ToArray();
    static void Expect(Schedule[] expected, Guid[] actual) => Assert.Equal(expected.Select(r => r.Id).ToArray(), actual);
    static string? Check(params Schedule[] rules) => Validation.All(rules, new());

    [Fact]
    public void OnlySchedulesThatReachTheSameScreenCollide()
    {
        Assert.Null(Check(At(9, A), At(9, B, ActionKind.MonitorOff)));
        Assert.NotNull(Check(At(9, A), At(9, A, ActionKind.MonitorOff)));
        Assert.NotNull(Check(At(9, A), At(9, null)));
        Assert.NotNull(Check(At(9, null), At(9, B)));
        Assert.NotNull(Check(At(9, null), At(9, null)));
        Assert.NotNull(Check(At(9, A), At(9, B), At(9, null)));
        Assert.Null(Check(At(9, A), At(10, null)));
        Assert.True(Planner.SameTarget(At(9, A), At(10, null)));
        Assert.False(Planner.SameTarget(At(9, A), At(9, B)));
        // An ID that cannot be read may be any screen.
        Assert.True(Planner.SameTarget(At(9, A), At(9, "lobby")));
    }

    [Fact]
    public void OtherTargetsKeepTheirCollisionRules()
    {
        var key = At(9, A) with { Trigger = Trigger.Hotkey, Hotkey = "Ctrl.Alt.F8" };
        Assert.NotNull(Check(key, key with { Id = Guid.NewGuid(), Display = B }));
        Assert.Null(Check(key, key with { Id = Guid.NewGuid(), Display = B, Hotkey = "Ctrl.Alt.F9" }));
        Schedule Do(ActionKind action, string value = "") => At(9, null, action) with { Value = value };
        Assert.True(Planner.SameTarget(Do(ActionKind.Shutdown), Do(ActionKind.Sleep)));
        Assert.True(Planner.SameTarget(Do(ActionKind.Launch, @"C:\Apps\a.exe"), Do(ActionKind.CloseApp, @"c:\apps\A.EXE")));
        Assert.False(Planner.SameTarget(Do(ActionKind.Launch, @"C:\Apps\a.exe"), Do(ActionKind.Launch, @"C:\Apps\b.exe")));
        Assert.False(Planner.SameTarget(Do(ActionKind.Notice, "a"), Do(ActionKind.Notice, "a")));
        Assert.False(Planner.SameTarget(Do(ActionKind.MonitorOn), Do(ActionKind.Shutdown)));
    }

    [Fact]
    public void EachScreenKeepsItsOwnLastSlot()
    {
        var (a, a2, b) = (At(8, A), At(10, A, ActionKind.MonitorOff), At(9, B));
        Assert.Equal(new[] { a2.Id, b.Id }.Order(), Plan(a, a2, b).Order());
    }

    [Fact]
    public void TheLastAllScreenSlotIsTheBaseForLaterScreens()
    {
        var (early, all, late) = (At(7, A), At(8, null), At(9, B, ActionKind.MonitorOff));
        Expect([all, late], Plan(late, early, all));
        Expect([all], Plan(early, all));
        // Without targets the latest slot alone is chosen, as before.
        var last = At(10, null, ActionKind.MonitorOff);
        Expect([last], Plan(all, last));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ASkippedOrOneTimeSlotHoldsEveryOlderCommandForThatScreen(bool once)
    {
        Schedule Hold(Schedule rule) => once ? rule with { Trigger = Trigger.Once } : rule with { Dates = "2027-01-01" };
        var (all, a, b) = (At(8, null), At(9, A), Hold(At(10, B)));
        // The all-screen command would also reach B, so only A is restored.
        Expect([a], Plan(all, a, b));
        Expect([a], Plan(At(7, B), a, b));
        Assert.Empty(Plan(At(8, A), At(8, B), Hold(At(9, null))));
        Expect([a], Plan(Hold(all), At(7, B), a));
    }

    [Fact]
    public void ATemporarySkipOfOneScreenLeavesTheOther()
    {
        var (a, b) = (At(9, A), At(9, B) with { SkipUntil = Now });
        Expect([a], Plan(a, b));
    }

    [Fact]
    public void AHolidaySubstituteWinsOverTheSkippedSlotAtTheSameTime()
    {
        var usual = At(9, A, ActionKind.MonitorOff) with { Dates = "2027-01-01" };
        var holiday = At(9, A) with { Dates = "2027-01-01", OnlyDates = true };
        Expect([holiday], Plan(usual, holiday));
        Expect([holiday], Plan(holiday, usual with { Display = null }));
        var wide = holiday with { Display = null };
        Expect([wide], Plan(usual, wide));
    }

    [Fact]
    public void DisabledAndNonCalendarSchedulesAreIgnored()
    {
        var idle = At(9, A) with { Trigger = Trigger.Idle };
        Assert.Empty(Plan(At(9, A) with { Enabled = false }, idle, At(13, B)));
    }
}
