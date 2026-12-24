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
    public void AChangedListAsksForAnotherConfirmation()
    {
        Schedule[] rules = [Rule(ActionKind.MonitorOff), Rule(ActionKind.MonitorOn, 8)];
        var before = Preview(rules, approvals: [Device]);
        Assert.True(before.Same(Preview(rules, approvals: [Device])));
        // Another display setup changes no schedule and no settings version.
        Assert.False(before.Same(Preview(rules, device: "other", approvals: [Device])));
    }
}
