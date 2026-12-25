using WinAutoTask.Core;
using Xunit;

namespace WinAutoTask.Tests;

// What the resume confirmation lists besides the next run. Synthetic snapshots only.
public sealed class ResumeNotesTests
{
    const string Device = "device", Screen = "0123456789ABCDEF";
    static readonly DateTimeOffset Now = new(2027, 1, 11, 20, 0, 0, TimeSpan.Zero);
    static readonly DateOnly Today = DateOnly.FromDateTime(Now.DateTime);

    static Schedule Rule(ActionKind action, int hour = 21, string? display = null) =>
        new() { Name = action.ToString(), Enabled = true, Start = Today, Time = new(hour, 0), Action = action, Display = display };
    static ResumePreview Preview(Schedule[] rules, bool demo = false, string device = Device, params string[] approvals) =>
        ResumePreview.Of(new(new State { Paused = true, Rules = rules, VerifiedDisplays = approvals }, Now.AddDays(-1), Now, demo, true, true,
            [], [], device, 0, null), TimeZoneInfo.Utc);
    static IEnumerable<Guid> Ids(params Schedule[] rules) => rules.Select(r => r.Id);

    [Fact]
    public void AMissingApprovalAndALockedPcAreListedSeparately()
    {
        var warned = Rule(ActionKind.Shutdown);
        var silent = Rule(ActionKind.Shutdown, 22) with { Warn = false };
        var every = Rule(ActionKind.MonitorOn, 8);
        var one = Rule(ActionKind.MonitorOn, 9, Screen);
        var preview = Preview([warned, silent, every, one]);
        Assert.Equal(Ids(one), Ids(preview.Held));
        Assert.Equal(Ids(warned, every), Ids(preview.SkippedWhileLocked));

        preview = Preview([warned, silent, every, one], approvals: [Device, DisplayTargets.Approval(Screen)]);
        Assert.Empty(preview.Held);
        Assert.Equal(Ids(warned), Ids(preview.SkippedWhileLocked));
    }

    [Fact]
    public void SchedulesThatCannotRunAgainAreNotListed()
    {
        var off = Rule(ActionKind.Shutdown) with { Enabled = false };
        var past = Rule(ActionKind.MonitorOff, 9) with { Trigger = Trigger.Once };
        var preview = Preview([off, past]);
        Assert.Empty(preview.SkippedWhileLocked);
        Assert.Empty(preview.NoWayOn);
        // Simulation has no lock and no device, but the plan itself can still leave the screens off.
        preview = Preview([Rule(ActionKind.Shutdown), Rule(ActionKind.MonitorOff), Rule(ActionKind.MonitorOn, 9, Screen)], demo: true);
        Assert.Empty(preview.Held);
        Assert.Empty(preview.SkippedWhileLocked);
        Assert.Single(preview.NoWayOn);
    }

    [Fact]
    public void ScreensLeftOffAreListedUntilAScheduleTurnsThemOn()
    {
        var off = Rule(ActionKind.MonitorOff);
        var on = Rule(ActionKind.MonitorOn, 8);
        Assert.Equal(Ids(off), Ids(Preview([off]).NoWayOn));
        Assert.Equal(Ids(off), Ids(Preview([off, on with { Enabled = false }]).NoWayOn));
        Assert.Empty(Preview([off, on]).NoWayOn);
    }

    [Fact]
    public void StartDelayIncludesItsBoundaryForEveryListButResumeSkipsNow()
    {
        var off = Rule(ActionKind.MonitorOff) with { Trigger = Trigger.Once };
        Schedule At(int second) => off with { Id = Guid.NewGuid(), Time = off.Time.Add(TimeSpan.FromSeconds(second)) };
        var before = At(-1);
        var after = At(1);
        var held = At(0) with { Display = Screen };
        var power = At(0) with { Action = ActionKind.Shutdown };
        var state = new State { Rules = [before, off, after, held, power], Settings = new(StartWait: 120) };
        var boundary = Now.AddHours(1);
        var view = new Snapshot(state, boundary.AddSeconds(-120), boundary.AddSeconds(-90), false, true, true, [], [], Device, 0, null);
        var preview = ResumePreview.Of(view, TimeZoneInfo.Utc);
        Assert.Equal(boundary, preview.First?.Due);
        Assert.Equal(power.Id, Assert.Single(preview.Power).Rule.Id);
        Assert.Equal(Ids(off, after, power), Ids(preview.SkippedWhileLocked));
        Assert.Equal(Ids(off, after), Ids(preview.NoWayOn));
        Assert.Equal(held.Id, Assert.Single(preview.Held).Id);
        var resumed = ResumePreview.Of(view with { Now = boundary }, TimeZoneInfo.Utc);
        Assert.Equal(after.Id, resumed.First?.Rule.Id);
        Assert.Equal(after.Id, Assert.Single(resumed.NoWayOn).Id);
        Assert.Empty(resumed.Power);
        Assert.Empty(resumed.Held);
    }

    [Fact]
    public void AHotkeyDoesNotClearTheWarningOrHideAChangedReturnTime()
    {
        var off = Rule(ActionKind.MonitorOff);
        var on = Rule(ActionKind.MonitorOn, 8);
        var hotkey = on with { Trigger = Trigger.Hotkey, Hotkey = "Ctrl.Alt.M" };
        var manual = Preview([off, hotkey]);
        Assert.Equal(off.Id, Assert.Single(manual.NoWayOn).Id);
        Assert.True(Assert.Single(manual.DisplayOns).Plan.Hotkey);
        Assert.False(manual.Same(Preview([off, hotkey with { Trigger = Trigger.Idle }])));
        var scheduled = Preview([off, on]);
        Assert.False(scheduled.Same(Preview([off, on with { Time = new(9, 0) }])));
    }

    [Fact]
    public void AChangedListAsksForAnotherConfirmation()
    {
        Schedule[] rules = [Rule(ActionKind.MonitorOff), Rule(ActionKind.MonitorOn, 8)];
        var before = Preview(rules, approvals: [Device]);
        Assert.True(before.Same(Preview(rules, approvals: [Device])));
        // Another display setup changes no schedule and no settings version.
        Assert.False(before.Same(Preview(rules, device: "other", approvals: [Device])));
    }
}
