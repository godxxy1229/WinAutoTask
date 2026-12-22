using WinAutoTask.Core;
using Xunit;

namespace WinAutoTask.Tests;

public sealed class PausePreviewTests
{
    static readonly TimeZoneInfo Zone = TimeZoneInfo.Utc;
    // Monday 2027-01-11 23:00 UTC.
    static readonly DateTimeOffset Now = new(2027, 1, 11, 23, 0, 0, TimeSpan.Zero);
    static readonly DateOnly Today = DateOnly.FromDateTime(Now.DateTime);
    static DateTimeOffset At(int hour, int minute, int day = 0) => new(Today.AddDays(day).ToDateTime(new TimeOnly(hour, minute)), TimeSpan.Zero);
    static Schedule Rule(int hour, int minute, ActionKind action = ActionKind.MonitorOn) =>
        new() { Name = "Rule", Enabled = true, Start = Today, Time = new(hour, minute), Action = action };
    static Snapshot View(params Schedule[] rules) =>
        new(new State { Paused = false, Rules = rules }, Now.AddDays(-1), Now, false, true, true, [], [], "", 0, null);
    static DateTimeOffset[] Due(Snapshot view, DateTimeOffset? until) => [.. PausePreview.Create(view, Now, until, Zone).Runs.Select(o => o.Due)];

    [Fact]
    public void ARunAtTheEndIsLeftOutAndTheNextOneIsNot()
    {
        var view = View(Rule(23, 30), Rule(0, 0), Rule(0, 1), Rule(7, 10));
        Assert.Equal(new[] { At(23, 30), At(0, 0, 1) }, Due(view, At(0, 0, 1)));
        Assert.Equal(new[] { At(23, 30), At(0, 0, 1), At(0, 1, 1), At(7, 10, 1) }, Due(view, At(8, 0, 1)));
        Assert.Empty(Due(view, At(23, 29)));
    }

    [Fact]
    public void AnOpenEndedPauseListsOneDayAndConditionsAreOnlyCounted()
    {
        var hotkey = Rule(1, 0) with { Trigger = Trigger.Hotkey, Hotkey = "Ctrl.Alt.M" };
        var idle = Rule(1, 0) with { Trigger = Trigger.Idle };
        var view = View(Rule(23, 0), Rule(22, 59), hotkey, idle, idle with { Id = Guid.NewGuid(), Enabled = false });
        // The run at this very moment is not ahead any more. Tomorrow's run at the same time closes the window.
        Assert.Equal(new[] { At(22, 59, 1), At(23, 0, 1) }, Due(view, null));
        Assert.Equal(2, PausePreview.Create(view, Now, null, Zone).Conditional);
    }

    [Fact]
    public void RunsThatWouldNotHappenAnywayAreNotCounted()
    {
        var holiday = Rule(7, 0) with { Dates = Today.AddDays(1).ToString("yyyy-MM-dd") };
        var skipped = Rule(7, 10) with { SkipUntil = At(7, 10, 1) };
        var off = Rule(7, 20) with { Enabled = false };
        Assert.Empty(Due(View(holiday, skipped, off), null));

        // A start delay skips runs before it and keeps the run at its end.
        var view = View(Rule(23, 9), Rule(23, 10));
        view = view with { Started = Now, Data = view.Data with { Settings = new Preferences(StartWait: 600) } };
        Assert.Equal(new[] { At(23, 10) }, Due(view, At(0, 0, 1)));

        // Recovery runs calendar display schedules only.
        var recovery = View(Rule(23, 30), Rule(23, 40, ActionKind.SyncTime), Rule(1, 0) with { Trigger = Trigger.Idle });
        recovery = recovery with { Diagnostics = new Diagnostics("MonitorOnly", "", 0, 0, 0, 0, 0, 0, null, [], 0, false) };
        var plan = PausePreview.Create(recovery, Now, At(0, 0, 1), Zone);
        Assert.Equal(At(23, 30), Assert.Single(plan.Runs).Due);
        Assert.Equal(0, plan.Conditional);
    }

    [Fact]
    public void TurningEverythingOffWarnsOnlyWhenTurningOnCannotRestoreIt()
    {
        var display = Rule(7, 0);
        var power = Rule(19, 0, ActionKind.Shutdown);
        Assert.False(TurnOffImpact.Create([display, Rule(8, 0)]).Lossy);
        Assert.Equal(new TurnOffImpact(1, 0), TurnOffImpact.Create([display, Rule(8, 0) with { Enabled = false }]));
        Assert.Equal(new TurnOffImpact(0, 1), TurnOffImpact.Create([display, power]));
        // A power schedule that is already off stays off either way.
        Assert.False(TurnOffImpact.Create([display, power with { Enabled = false }]).Lossy);
    }
}
