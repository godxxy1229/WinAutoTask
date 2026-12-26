using WinAutoTask.Core;
using Xunit;

namespace WinAutoTask.Tests;

public sealed class ReadinessTests
{
    const string Device = "device", Screen = "0123456789ABCDEF";
    static readonly TimeZoneInfo Zone = TimeZoneInfo.Utc;
    // Monday 2027-01-11 20:00 UTC.
    static readonly DateTimeOffset Now = new(2027, 1, 11, 20, 0, 0, TimeSpan.Zero);
    static readonly DateOnly Today = DateOnly.FromDateTime(Now.DateTime);

    static Schedule Rule(ActionKind action, int hour = 21, int minute = 0) =>
        new() { Name = action.ToString(), Enabled = true, Start = Today, Time = new(hour, minute), Action = action, Warn = false };
    static Snapshot View(Schedule[] rules, bool agent = false, bool locked = false, bool edit = true, string? verified = null, string? mode = null) =>
        new(new State { Paused = false, Rules = rules, VerifiedDisplays = verified == null ? [] : [verified] }, Now.AddDays(-1), Now, false, edit, agent,
            [], [], edit ? Device : "", 0, null, false, mode == null ? null : new Diagnostics(mode, "", 0, 0, 0, 0, 0, 0, null, [], 0, false))
        { AgentLocked = locked };
    static RunBlock Of(Schedule rule, bool agent = false, bool locked = false, bool edit = true, string? verified = null) =>
        Readiness.Of(rule, View([rule], agent, locked, edit, verified));

    [Fact]
    public void SessionActionsAreExactlyTheNineTheTrayCarriesOut()
    {
        Assert.Equal(new[] { ActionKind.LogOff, ActionKind.Launch, ActionKind.CloseApp, ActionKind.RestartApp, ActionKind.Keys,
            ActionKind.Click, ActionKind.Volume, ActionKind.Sound, ActionKind.Notice }, Enum.GetValues<ActionKind>().Where(a => Readiness.NeedsSession(a)));
    }

    [Theory]
    [InlineData(ActionKind.Wake)]
    [InlineData(ActionKind.Shutdown)]
    [InlineData(ActionKind.Restart)]
    [InlineData(ActionKind.Sleep)]
    [InlineData(ActionKind.SyncTime)]
    public void UnattendedWorkNeverAsksForTheTray(ActionKind action)
    {
        Assert.Equal(RunBlock.None, Of(Rule(action)));
        Assert.Equal(RunBlock.None, Of(Rule(action), agent: true, locked: true));
        Assert.Null(Readiness.Find(View([Rule(action)]), RunBlock.Tray, Now, Zone));
    }

    [Fact]
    public void SessionWorkSeparatesAMissingTrayFromALockedPc()
    {
        var prompt = Rule(ActionKind.Shutdown) with { Warn = true };
        var key = Rule(ActionKind.MonitorOff) with { Trigger = Trigger.Hotkey, Hotkey = "Ctrl.Alt.M" };
        foreach (var rule in new[] { Rule(ActionKind.Notice), prompt, key })
        {
            Assert.Equal(RunBlock.Tray, Of(rule, verified: Device));
            Assert.Equal(RunBlock.Locked, Of(rule, agent: true, locked: true, verified: Device));
            Assert.Equal(RunBlock.None, Of(rule, agent: true));
        }
        // A lock flag without a connected tray is an old value.
        Assert.Equal(RunBlock.Tray, Of(Rule(ActionKind.Notice), locked: true));
    }

    [Theory]
    [InlineData(ActionKind.SyncTime)]
    [InlineData(ActionKind.Shutdown)]
    [InlineData(ActionKind.MonitorOn)]
    public void OnlyIdleNeedsAnUnlockedTrayForOtherwiseUnattendedWork(ActionKind action)
    {
        var idle = Rule(action) with { Trigger = Trigger.Idle };
        Assert.Equal(RunBlock.Tray, Of(idle, verified: Device));
        Assert.Equal(RunBlock.Locked, Of(idle, agent: true, locked: true, verified: Device));
        Assert.Equal(RunBlock.None, Of(idle, agent: true, verified: Device));
        Assert.True(DisplayReadiness.SkipsWhileLocked(idle, [Device], Device));

        var boot = idle with { Trigger = Trigger.AfterBoot };
        Assert.Equal(RunBlock.None, Of(boot, verified: Device));
        Assert.Equal(RunBlock.None, Of(boot, agent: true, locked: true, verified: Device));
        Assert.Equal(RunBlock.None, Of(boot, agent: true, verified: Device));
        Assert.False(DisplayReadiness.SkipsWhileLocked(boot, [Device], Device));
    }

    [Fact]
    public void DisplayWorkFollowsTheDeviceAndScreenApprovals()
    {
        var all = Rule(ActionKind.MonitorOff);
        Assert.Equal(RunBlock.Tray, Of(all));
        Assert.Equal(RunBlock.Locked, Of(all, agent: true, locked: true));
        Assert.Equal(RunBlock.None, Of(all, verified: Device));
        Assert.Equal(RunBlock.None, Of(all, agent: true, locked: true, verified: Device));
        // Read-only users receive no approvals. The view must not claim a certain failure.
        Assert.Equal(RunBlock.TrayUnknown, Of(all, edit: false));
        Assert.Equal(RunBlock.None, Of(all, agent: true, locked: true, edit: false));

        var one = all with { Display = Screen };
        Assert.Equal(RunBlock.Screen, Of(one, agent: true));
        Assert.Equal(RunBlock.Screen, Of(one, verified: Device));
        Assert.Equal(RunBlock.None, Of(one, agent: true, verified: DisplayTargets.Approval(Screen)));
        Assert.NotEqual(RunBlock.Screen, Of(one, agent: true, edit: false));
    }

    [Fact]
    public void TheNextStoppedRunIsNamedAndExpiredOrDisabledWorkIsIgnored()
    {
        var later = Rule(ActionKind.Notice, 23);
        var first = Rule(ActionKind.Volume, 21);
        var expired = Rule(ActionKind.Notice, 9) with { Trigger = Trigger.Once };
        var off = Rule(ActionKind.Notice, 20, 30) with { Enabled = false };
        var unattended = Rule(ActionKind.SyncTime, 20, 15);
        var skipped = Rule(ActionKind.Notice, 20, 45) with { SkipUntil = Now.AddHours(1) };

        var risk = Readiness.Find(View([later, first, expired, off, unattended, skipped]), RunBlock.Tray, Now, Zone);
        Assert.Equal(first.Id, risk!.Rule.Id);
        Assert.Equal(Now.AddHours(1), risk.Next!.Value.Due);
        Assert.Equal(3, risk.Count);
        Assert.Null(Readiness.Find(View([expired, off, unattended]), RunBlock.Tray, Now, Zone));
        // While paused nothing has a run time, but the work still depends on the tray.
        var paused = Readiness.Find(View([later]), RunBlock.Tray, null, Zone);
        Assert.Equal(1, paused!.Count);
        Assert.False(paused.Next.HasValue);
        // Recovery runs calendar display schedules only.
        Assert.Null(Readiness.Find(View([later], mode: "MonitorOnly"), RunBlock.Tray, Now, Zone));
    }

    [Fact]
    public void AnOverduePauseHasAReasonAndNeverAFutureEnd()
    {
        var view = View([Rule(ActionKind.Notice)]);
        Snapshot Paused(DateTimeOffset? until, string? reason = null, DateTimeOffset? waiting = null) => view with
        { Data = view.Data with { Paused = true, Until = until }, ResumeHoldReason = reason, ResumeWaitingSince = waiting };
        Assert.Null(Readiness.ResumeHold(view));
        Assert.Null(Readiness.ResumeHold(Paused(null)));
        Assert.Null(Readiness.ResumeHold(Paused(Now.AddMinutes(1))));
        Assert.Equal(Readiness.Checking, Readiness.ResumeHold(Paused(Now)));
        Assert.Equal(Readiness.Checking, Readiness.ResumeHold(Paused(Now.AddSeconds(-15))));
        // A service that sends no reason.
        Assert.Equal(Readiness.PendingHold, Readiness.ResumeHold(Paused(Now.AddSeconds(-16))));
        Assert.Equal(Readiness.TrayHold, Readiness.ResumeHold(Paused(Now.AddSeconds(-1), waiting: Now.AddSeconds(-1))));
        foreach (var token in new[] { "tray-confirmation", "cancel-unconfirmed", "task-scheduler", "pending" })
            Assert.Equal(token, Readiness.ResumeHold(Paused(Now.AddMinutes(-1), token)));
    }
}
