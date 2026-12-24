using WinAutoTask.Core;
using Xunit;

namespace WinAutoTask.Tests;

// Checks shown before a save or an import. The IDs are synthetic and no screen is read or controlled.
public sealed class DisplayReadinessTests
{
    const string Here = "0123456789ABCDEF", Elsewhere = "FEDCBA9876543210", Topology = "TOPOLOGY";
    static readonly DateTimeOffset Now = new(2027, 1, 10, 1, 0, 0, TimeSpan.Zero);
    static readonly DateOnly Today = DateOnly.FromDateTime(Now.DateTime);
    static Schedule Rule(int hour, ActionKind action = ActionKind.MonitorOff, string? display = null) => new()
    {
        Name = action + " " + hour, Enabled = true, Start = Today, Time = new(hour, 0), Action = action, Display = display
    };
    static DisplayReadiness Check(Schedule rule, string[]? approvals = null, string? topology = Topology, Schedule? other = null) =>
        DisplayReadiness.Check(rule, other == null ? new[] { rule } : new[] { rule, other }, approvals ?? [], new[] { Here }, topology, Now, TimeZoneInfo.Utc);

    [Fact]
    public void AScreenIsMissingUnapprovedOrReadyWhetherTheScheduleIsOnOrOff()
    {
        string[] approved = [DisplayTargets.Approval(Here)];
        foreach (bool on in new[] { true, false })
        {
            Assert.Equal(ScreenCheck.Missing, Check(Rule(9, display: Elsewhere) with { Enabled = on }, approved).Screen);
            Assert.Equal(ScreenCheck.Unapproved, Check(Rule(9, display: Here) with { Enabled = on }).Screen);
            Assert.Equal(ScreenCheck.Ready, Check(Rule(9, display: Here) with { Enabled = on }, approved).Screen);
        }
        // An approval does not help while the screen is not connected.
        Assert.True(Check(Rule(9, display: Elsewhere), [DisplayTargets.Approval(Elsewhere)]).Held);
        Assert.False(Check(Rule(9)).Held);
        Assert.Equal(new DisplayReadiness(ScreenCheck.Ready, false, false), Check(Rule(9, ActionKind.SyncTime)));
    }

    [Fact]
    public void ApprovingOneScreenDoesNotApproveUnattendedUse()
    {
        string[] screen = [DisplayTargets.Approval(Here)], both = [Topology, DisplayTargets.Approval(Here)];
        var on = Rule(8, ActionKind.MonitorOn, Here);
        Assert.False(Check(on, screen).Held);
        Assert.True(Check(on, screen).Unattended);
        Assert.False(Check(on, both).Unattended);
        // A changed or unknown setup is not approved. Null means that the caller cannot tell which setup is connected.
        Assert.True(Check(on, both, "OTHER").Unattended);
        Assert.True(Check(on, both, "").Unattended);
        Assert.False(Check(on, both, null).Unattended);
        Assert.True(Check(on, screen, null).Unattended);
        // These need a signed-in user in any case.
        Assert.False(Check(on with { Trigger = Trigger.Hotkey, Hotkey = "Ctrl.Alt.M" }).Unattended);
        Assert.False(Check(on with { Trigger = Trigger.Idle }).Unattended);
    }

    [Fact]
    public void TurningOffOneScreenAsksForAScheduleThatTurnsTheSameScreenOn()
    {
        var off = Rule(21, display: Here);
        var on = Rule(8, ActionKind.MonitorOn, Here);
        Assert.True(Check(off).NoWayOn);
        Assert.False(Check(off, other: on).NoWayOn);
        Assert.False(Check(off with { Enabled = false }, other: on with { Enabled = false }).NoWayOn);
        Assert.False(Check(off, other: on with { Trigger = Trigger.Hotkey, Hotkey = "Ctrl.Alt.M" }).NoWayOn);
        foreach (var other in new[]
        {
            on with { Display = Elsewhere }, on with { Display = null }, on with { Action = ActionKind.MonitorOff },
            on with { Enabled = false }, on with { Trigger = Trigger.Once, Start = Today.AddDays(-1) }
        })
            Assert.True(Check(off, other: other).NoWayOn);
        Assert.False(Check(on).NoWayOn);
    }

    [Fact]
    public void TurningOffEveryScreenNeedsAScheduleThatTurnsEveryScreenOn()
    {
        var off = Rule(21);
        var on = Rule(8, ActionKind.MonitorOn);
        Assert.True(Check(off) is { NoWayOn: true, EveryScreen: true, WayOnDisabled: false });
        Assert.False(Check(off, other: on).NoWayOn);
        // One screen coming back leaves the others off.
        Assert.True(Check(off, other: on with { Display = Here }) is { NoWayOn: true, WayOnDisabled: false });
        // A schedule that is only turned off has a different remedy.
        Assert.True(Check(off, other: on with { Enabled = false }) is { NoWayOn: true, WayOnDisabled: true });
        Assert.True(Check(Rule(21, display: Here), other: on with { Display = Here, Enabled = false }).WayOnDisabled);
    }

    [Fact]
    public void OnlyARunAfterTheNextOffCountsAsAWayBackOn()
    {
        var off = Rule(21) with { Trigger = Trigger.Once };
        var on = Rule(8, ActionKind.MonitorOn) with { Trigger = Trigger.Once };
        // Both are still ahead, but the screens come on at 08:00 and go off at 21:00.
        Assert.True(Check(off, other: on).NoWayOn);
        Assert.False(Check(off, other: on with { Start = Today.AddDays(1) }).NoWayOn);
        // Nothing is left to warn about once the off run has passed.
        Assert.False(Check(off with { Start = Today.AddDays(-1) }).NoWayOn);
        // A condition can be met at any time.
        Assert.True(Check(off with { Trigger = Trigger.Idle, Minutes = 30 }).NoWayOn);
    }

    [Fact]
    public void LockNotesMatchWhatTheServiceSkipsWhileLocked()
    {
        foreach (bool verified in new[] { true, false })
            foreach (bool warn in new[] { true, false })
                foreach (var trigger in new[] { Trigger.Weekly, Trigger.AfterBoot, Trigger.Idle })
                    foreach (var action in Enum.GetValues<ActionKind>())
                    {
                        var rule = Rule(9, action) with { Warn = warn, Trigger = trigger };
                        string[] approvals = verified ? [Topology] : [];
                        var view = new Snapshot(new State { Paused = false, Rules = [rule], VerifiedDisplays = approvals }, Now.AddDays(-1), Now,
                            false, true, true, [], [], Topology, 0, null) { AgentLocked = true };
                        Assert.Equal(Readiness.Of(rule, view) == RunBlock.Locked, Check(rule, approvals).SkippedWhileLocked);
                    }
        Assert.True(Check(Rule(9, ActionKind.Shutdown)).SkippedWhileLocked);
        Assert.False(Check(Rule(9, ActionKind.Shutdown) with { Warn = false }).SkippedWhileLocked);
        // Nobody can press a hotkey on a locked PC, so there is nothing to explain.
        Assert.False(Check(Rule(9, ActionKind.Notice) with { Trigger = Trigger.Hotkey, Hotkey = "Ctrl.Alt.M" }).SkippedWhileLocked);
    }

    [Fact]
    public void MappingChangesOnlyTheChosenScreenAndNeverTheApproval()
    {
        string third = new string('0', 14) + "AA";
        Schedule[] rules = [Rule(8, ActionKind.MonitorOn, Elsewhere), Rule(21, display: Elsewhere), Rule(22, display: third), Rule(23)];
        var plan = ScheduleChanges.FromJson(Json.Write(new Configuration(1, new(), rules)));
        Assert.Same(plan, ScheduleChanges.MapScreens(plan, new Dictionary<string, string>()));
        var mapped = ScheduleChanges.MapScreens(plan, new Dictionary<string, string> { [Elsewhere] = Here, [third] = "not an id" });
        Assert.Equal(new string?[] { Here, Here, third, null }, mapped.Rules.Select(r => r.Display));
        Assert.Equal(rules.Select(r => r.Time), mapped.Rules.Select(r => r.Time));

        var state = new State();
        var added = ScheduleChanges.Preview(state, mapped, true, ImportMode.Preserve, false, Now, TimeZoneInfo.Utc);
        Assert.Null(added.Error);
        Assert.Empty(state.VerifiedDisplays);
        // The target is right but the operator has not tested it here, so the schedule is still held.
        Assert.Equal(ScreenCheck.Unapproved, DisplayReadiness.Check(added.Added[0], added.Added, state.VerifiedDisplays,
            new[] { Here }, null, Now, TimeZoneInfo.Utc).Screen);
        // A schedule that is already here is recognised after the mapping.
        var local = new State { Rules = [Rule(21, display: Here)] };
        Assert.Equal(ImportDisposition.Duplicate,
            ScheduleChanges.Preview(local, mapped, true, ImportMode.Preserve, false, Now, TimeZoneInfo.Utc).Rows[1].Status);
    }
}
