using WinAutoTask.Core;
using WinAutoTask.Service;
using Xunit;

namespace WinAutoTask.Tests;

public sealed partial class EngineTests
{
    [Fact]
    public void DeferredWarningPollsNormallyUntilTheNextPromptIsClose()
    {
        var first = Prompt(ActionKind.LogOff);
        Assert.True(Pulse().FastPulse);
        Assert.Null(engine.Handle(new(Operation.Confirm) { Token = first.Token, Defer = true }, console).Error);
        var warning = first.Expires.AddMinutes(9);
        Assert.False(Pulse().FastPulse);
        Assert.Equal(1000, engine.DelayMilliseconds);
        Step((int)(warning - clock.Now).TotalMilliseconds - 4000);
        Assert.False(Pulse().FastPulse);
        Assert.Equal(1000, engine.DelayMilliseconds);
        Step(1000);
        Assert.True(Pulse().FastPulse);
        Assert.Equal(250, engine.DelayMilliseconds);
        Step(2999);
        Assert.Empty(Pulse().Jobs!);
        Step(1);
        var second = Assert.Single(Pulse().Jobs!);
        Assert.True(second.Prompt && second.Deferred);
        Assert.NotEqual(first.Token, second.Token);
        Assert.Equal(warning.AddMinutes(1), second.Expires);
        Assert.Empty(Pulse().Jobs!);
        Assert.Null(Send(Operation.Pause).Error);
        Assert.True(Pulse().FastPulse);
        Step(250);
        Assert.False(Pulse().FastPulse);
        Assert.NotNull(engine.Handle(new(Operation.Confirm) { Token = second.Token }, console).Error);
        Assert.Equal(0, calls);
    }

    [Fact]
    public void DeferredPowerDoesNotHideAnotherDeadlineOrSurviveAPause()
    {
        var screen = OnScreen(null, ActionKind.MonitorOn, 1);
        var warning = DeferPower(screen);
        Assert.Equal(400, engine.DelayMilliseconds);
        Step(400);
        var reply = Pulse();
        Assert.True(reply.FastPulse);
        Answer(Assert.Single(reply.Jobs!));
        Assert.False(Pulse().FastPulse);
        Assert.Null(Send(Operation.Pause).Error);
        Assert.True(Pulse().Paused);
        Assert.Empty(JobsAt(warning));
        Assert.Equal(Outcome.Skipped, Only(r).Status);
        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NormalPollingStillCancelsDeferredPowerOnClockChangeOrSleep(bool sleep)
    {
        var warning = DeferPower();
        Assert.False(Pulse().FastPulse);
        if (!sleep) boot = boot.AddSeconds(2); // Only the wall clock advances.
        Step(2000, true);
        Assert.Empty(JobsAt(warning));
        Assert.Equal(Outcome.Skipped, Only(r).Status);
        Assert.Equal(0, calls);
    }

    [Fact]
    public void StorageProbeUsesRemainingAwakeTimeAndKeepsTheNormalHeartbeat()
    {
        Contend();
        Assert.Equal(200, engine.DelayMilliseconds);
        Step(125);
        Assert.Equal(75, engine.DelayMilliseconds);
        Step(5000, true);
        Assert.Equal(75, engine.DelayMilliseconds);
        Step(75);
        Assert.Equal("Normal", Read().Diagnostics!.Mode);
        Contend();
        Contend();
        Assert.Equal(400, engine.DelayMilliseconds);
        Contend();
        Assert.Equal(800, engine.DelayMilliseconds);
        Contend();
        Assert.Equal(1000, engine.DelayMilliseconds);
        Step(1000);
        Assert.Equal(600, engine.DelayMilliseconds);
        Step(600);
        Assert.Equal("Normal", Read().Diagnostics!.Mode);
    }

    [Theory]
    [InlineData(500, 500, 500, "scheduled")]
    [InlineData(1500, 1500, 1500, "scheduled")]
    [InlineData(3000, 3000, 3000, "late")]
    [InlineData(1500, 1500, 0, "resume")]
    [InlineData(1500, 0, 0, "clock")]
    [InlineData(300000, 1500, 1500, "clock")]
    [InlineData(301500, 1500, 1500, "hold")]
    [InlineData(-60000, 1500, 1500, "hold")]
    public void SlowSaveKeepsElapsedTimeSleepAndClockChangesDistinct(int wallMs, int upMs, int awakeMs, string expected)
    {
        Open(false);
        var screen = Display with { Time = new(9, 0, 1) };
        ConfigureDisplay(screen, r with { Id = Guid.NewGuid(), Action = ActionKind.SyncTime, Enabled = false });
        Pulse();
        Step(1000);
        // Place the delay inside the real SQLite save, after its clock sample.
        // A thread-pool worker starting late must not move this test's clocks.
        var connection = StoreConnection(db);
        int delayed = 0;
        connection.CreateFunction("advance_save", () =>
        {
            clock.Now = clock.Now.AddMilliseconds(wallMs);
            boot = boot.AddMilliseconds(wallMs - upMs);
            active += awakeMs;
            return ++delayed;
        });
        using var trigger = connection.CreateCommand();
        trigger.CommandText = """
            CREATE TEMP TRIGGER slow_save BEFORE INSERT ON meta WHEN new.k='state'
            BEGIN SELECT advance_save(); END
            """;
        trigger.ExecuteNonQuery();
        Assert.Null(Send(Operation.Save, [db.Current.Rules.Single(s => s.Id == screen.Id)]).Error);
        Assert.Equal(1, delayed);
        trigger.CommandText = "DROP TRIGGER slow_save";
        trigger.ExecuteNonQuery();
        Step(wallMs == 500 ? 600 : 100);
        var scheduled = Pulse().Jobs!;
        Assert.Equal(expected == "hold", Read().ClockHold);
        if (expected == "scheduled") Answer(Assert.Single(scheduled));
        else Assert.Empty(scheduled);
        if (expected is "clock" or "resume") Assert.Equal("서비스 또는 시계 공백", Only(screen).Reason);
        if (expected == "late") Assert.Equal("실행 시각 경과", Only(screen).Reason);
        Step(3100);
        var recovered = Pulse().Jobs!;
        if (expected == "resume") Answer(Assert.Single(recovered));
        else Assert.Empty(recovered);
        Assert.Equal(expected == "resume" ? 1 : 0, Recovered().Length);
    }

    [Theory]
    [InlineData(4, false)]
    [InlineData(6, false)]
    [InlineData(8, false)]
    [InlineData(13, false)]
    [InlineData(20, false)]
    [InlineData(22, true)]
    public void SilentRecoveryCannotBlockTheNextScheduledOn(int seconds, bool sendOff)
    {
        Open(false);
        var off = Display with { Action = ActionKind.MonitorOff };
        var on = OnScreen(null, ActionKind.MonitorOn, 32 + seconds, minute: 1);
        ConfigureDisplay(off, on);
        var (input, first) = WakeAfterSlots(); // 09:01:32.100
        if (sendOff) Assert.Equal(off.Id, Assert.Single(first).ScheduleId);
        else Assert.Empty(first);
        // The next tick after the timeout can also be the tick that sees the new slot.
        Step(seconds * 1000 - 2500);
        Assert.Empty(PulseWithInput(input).Jobs!);
        Step(2400);
        var next = Assert.Single(PulseWithInput(input).Jobs!);
        Assert.Equal(on.Id, next.ScheduleId);
        if (sendOff)
            Assert.NotNull(engine.Handle(new(Operation.Report)
                { Token = first[0].Token, Result = Result.Unknown(AgentMessages.Panel) }, console).Error);
        Answer(next);
        Step(1000);
        Assert.Empty(PulseWithInput(input).Jobs!);
        Assert.True(Only(on).Sent);
        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData(null, Lobby, false)]
    [InlineData(Lobby, null, false)]
    [InlineData(Lobby, Lobby, false)]
    [InlineData(Lobby, Ward, true)]
    public void WakeGuardFollowsTheActualScreenOverlap(string? before, string? after, bool sendOff)
    {
        Open(false);
        ApproveBothScreens();
        var off = OnScreen(before, ActionKind.MonitorOff, 0);
        var on = OnScreen(after, ActionKind.MonitorOn, 40, minute: 1);
        ConfigureDisplay(off, on);
        var (input, first) = WakeAfterSlots();
        if (sendOff) Assert.Equal(off.Id, Assert.Single(first).ScheduleId);
        else Assert.Empty(first);
        Step(6000);
        PulseWithInput(input);
        Step(1900);
        Assert.Equal(on.Id, Assert.Single(PulseWithInput(input).Jobs!).ScheduleId);
    }

    [Theory]
    [InlineData(Trigger.AfterBoot)]
    [InlineData(Trigger.Idle)]
    public void RecoveryLeavesRoomForAnUpcomingBootOrIdleDisplayTrigger(Trigger trigger)
    {
        Open(false);
        var on = Display with { Id = Guid.NewGuid(), Trigger = trigger, Minutes = trigger == Trigger.AfterBoot ? 542 : 1 };
        ConfigureDisplay(Display with { Action = ActionKind.MonitorOff }, on);
        Step(101000, true); // 09:01:40, both triggers will be due at 09:02:00.
        long input = Uptime() - 40000;
        PulseWithInput(input);
        Step(3100);
        Assert.Empty(PulseWithInput(input).Jobs!);
        Step(15000);
        PulseWithInput(input);
        Step(1900);
        var atDeadline = PulseWithInput(input).Jobs!;
        Step(250); // Pick up the tray's new idle sample.
        Assert.Equal(on.Id, Assert.Single(atDeadline.Concat(PulseWithInput(input).Jobs!)).ScheduleId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InputOrLockAtWakeNeverRestoresOffAheadOfTheNextOn(bool locked)
    {
        Open(false);
        var on = OnScreen(null, ActionKind.MonitorOn, 40, minute: 1);
        ConfigureDisplay(Display with { Action = ActionKind.MonitorOff }, on);
        Step(90000, true);
        long input = Uptime();
        Response SessionPulse() => locked ? Pulse(true) : PulseWithInput(input);
        SessionPulse();
        Step(3100);
        Assert.Empty(SessionPulse().Jobs!);
        Step(6000);
        Assert.Empty(PulseWithInput(input).Jobs!);
        Step(1900);
        Assert.Equal(on.Id, Assert.Single(PulseWithInput(input).Jobs!).ScheduleId);
        Assert.Empty(PulseWithInput(input).Jobs!);
        Assert.Equal(0, calls);
    }

    [Fact]
    public void ExcludedUpcomingSlotDoesNotReserveTheDisplay()
    {
        Open(false);
        var off = Display with { Action = ActionKind.MonitorOff };
        var excluded = OnScreen(null, ActionKind.MonitorOn, 36, minute: 1) with { Dates = "2027-01-01" };
        ConfigureDisplay(off, excluded);
        var (input, first) = WakeAfterSlots();
        Assert.Equal(off.Id, Assert.Single(first).ScheduleId);
        Answer(first[0]);
        Step(3900);
        Assert.Empty(PulseWithInput(input).Jobs!);
        Assert.Equal(DateRules.Holiday, Only(excluded).Reason);
    }

    [Fact]
    public void LateTrayPickupRechecksTheWholeReplyWindow()
    {
        Open(false);
        var on = OnScreen(null, ActionKind.MonitorOn, 53, minute: 1);
        ConfigureDisplay(Display with { Action = ActionKind.MonitorOff }, on);
        Step(90000, true);
        long input = Uptime() - 30000;
        Step(2500);
        PulseWithInput(input);
        Step(600);  // Ready, with 20.9 seconds left.
        Step(1000); // Only 19.9 seconds left at handoff.
        Assert.Empty(PulseWithInput(input).Jobs!);
        Assert.False(Assert.Single(Recovered()).Sent);
        Step(18000);
        PulseWithInput(input);
        Step(1900);
        Assert.Equal(on.Id, Assert.Single(PulseWithInput(input).Jobs!).ScheduleId);
    }

    [Fact]
    public void LateStorageRecoveryAlsoLeavesTheNextDisplaySlotFree()
    {
        var off = OnScreen(null, ActionKind.MonitorOff, 8);
        Run(Display, off);
        Contend();
        Step(1500);
        Assert.Empty(Pulse().Jobs!);
        Assert.Equal(Coordinator.StorageBusy, Only(Display).Reason);
        Step(6000);
        Pulse();
        Step(1500);
        Assert.Equal(off.Id, Assert.Single(Pulse().Jobs!).ScheduleId);
    }
}
