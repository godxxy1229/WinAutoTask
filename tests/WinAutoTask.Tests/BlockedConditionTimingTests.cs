using Microsoft.Data.Sqlite;
using WinAutoTask.Core;
using WinAutoTask.Service;
using Xunit;

namespace WinAutoTask.Tests;

// Three virtual clocks, an in-process tray and the fixture's private SQLite file.
public sealed partial class EngineTests
{
    Schedule TimedCondition(Trigger trigger, ActionKind action = ActionKind.Shutdown) => r with
    {
        Trigger = trigger, Minutes = trigger == Trigger.AfterBoot ? 540 : 1, Action = action, Warn = false
    };

    Response TimingPulse(int seconds, string epoch = "1234") => engine.Handle(new(Operation.Pulse)
    {
        Version = db.Current.Generation, Session = new(1, false, seconds, epoch, "")
    }, console);

    Task ArmPause(int ms)
    {
        var until = clock.Now.AddMilliseconds(ms);
        Assert.Null(Send(Operation.Pause, until: until).Error);
        Assert.True(Pulse().Paused);
        var probe = until + Readiness.Grace + TimeSpan.FromSeconds(1);
        // Collect the existing check, then the queued check for this pause.
        // Neither requires a real timer or a change to the virtual clocks.
        engine.Tick();
        if (engine.ResumeHoldReason(probe) == Readiness.SchedulerHold) engine.Tick();
        Assert.Equal(Readiness.PendingHold, engine.ResumeHoldReason(probe));
        return Task.CompletedTask;
    }

    void AssertRetired(int count, bool intentional)
    {
        var rows = db.History(0, null, clock.Now);
        Assert.Equal(count, rows.Length);
        Assert.All(rows, row => Assert.Equal((Outcome.Skipped, false, intentional),
            (row.Status, row.Sent, row.Intentional)));
        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData(1000)]
    [InlineData(1250)]
    [InlineData(1750)]
    [InlineData(1999)]
    [InlineData(2000)]
    [InlineData(4000)]
    public async Task BlockedBootAndCalendarAreSpentBeforeTimerResume(int late)
    {
        AdvanceWithoutTick(2000); // 09:00:01. Both deadlines are at 10:00:00.
        var condition = TimedCondition(Trigger.AfterBoot) with { Minutes = 600 };
        var note = r with { Id = Guid.NewGuid(), Action = ActionKind.Notice, Value = "witness", Time = new(10, 0) };
        Run(condition, note);
        await ArmPause(3_600_000);
        Step(3_599_000 + late, asleep: true);
        Assert.False(db.Current.Paused);
        AssertRetired(2, true);
        Assert.Equal(boot.AddMinutes(600), Only(condition).Due);
        Assert.Equal(Only(note).Due, Only(condition).Due);
        await engine.DisposeAsync();
        Open(false);
        Step(100);
        AssertRetired(2, true);
        Assert.Equal(1000, engine.DelayMilliseconds);
    }

    [Theory]
    [InlineData(Trigger.AfterBoot, false)]
    [InlineData(Trigger.AfterBoot, true)]
    [InlineData(Trigger.Idle, false)]
    [InlineData(Trigger.Idle, true)]
    public async Task BlockedConditionAtTheExactReleaseIsRetired(Trigger trigger, bool manual)
    {
        Run(TimedCondition(trigger));
        await ArmPause(manual ? 60_000 : 1000);
        if (trigger == Trigger.Idle) Assert.True(TimingPulse(59).Paused);
        AdvanceWithoutTick(1000);
        if (trigger == Trigger.Idle) Assert.True(TimingPulse(60).Paused);
        if (manual) Assert.Null(Send(Operation.Resume).Error);
        engine.Tick();
        Assert.False(db.Current.Paused);
        AssertRetired(1, true);
        await engine.DisposeAsync();
        Open(false);
        if (trigger == Trigger.Idle) Assert.Empty(TimingPulse(60).Jobs!);
        Step(100);
        AssertRetired(1, true);
    }

    [Fact]
    public async Task BlockedIdleReportedJustAfterResumeDoesNotConsumeTheNextInputPeriod()
    {
        Run(TimedCondition(Trigger.Idle));
        await ArmPause(1000);
        TimingPulse(59);
        Step(1000);
        Assert.False(db.Current.Paused);
        Assert.Empty(db.History(0, null, clock.Now)); // No positive observation yet.
        AdvanceWithoutTick(250);
        TimingPulse(60);
        engine.Tick();
        AssertRetired(1, true);
        TimingPulse(0, "5678");
        AdvanceWithoutTick(60_000);
        TimingPulse(60, "5678");
        engine.Tick();
        await WaitForSlotResults(2);
        Assert.Single(db.History(0, null, clock.Now), e => e.Status == Outcome.Success);
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData(Trigger.AfterBoot, ActionKind.Shutdown, 1200)]
    [InlineData(Trigger.AfterBoot, ActionKind.MonitorOff, 1999)]
    [InlineData(Trigger.Idle, ActionKind.Shutdown, 1200)]
    [InlineData(Trigger.Idle, ActionKind.MonitorOff, 2000)]
    public async Task BlockedFirstClaimNeverReissuesPowerOrOff(Trigger trigger, ActionKind action, int late)
    {
        Run(TimedCondition(trigger, action));
        AdvanceWithoutTick(1000);
        if (trigger == Trigger.Idle) Assert.Empty(TimingPulse(60).Jobs!);
        using (new BusyStore(folder)) engine.SafeTick();
        Assert.Equal("Recovering", engine.Status().Mode);
        Assert.Empty(db.History(0, null, clock.Now));
        Step(late);
        Assert.Equal("Normal", engine.Status().Mode);
        Assert.Empty(TimingPulse(61).Jobs!);
        AssertRetired(1, false);
        Assert.Equal(Nine, Only(r).Due);
        await engine.DisposeAsync();
        Open(false);
        TimingPulse(61);
        Step(100);
        AssertRetired(1, false);
    }

    [Theory]
    [InlineData(Trigger.AfterBoot, 1999, true)]
    [InlineData(Trigger.AfterBoot, 2000, false)]
    [InlineData(Trigger.Idle, 1999, true)]
    [InlineData(Trigger.Idle, 2000, false)]
    public void BlockedDisplayOnClaimKeepsOnlyTheOriginalShortWindow(Trigger trigger, int late, bool runs)
    {
        Run(TimedCondition(trigger, ActionKind.MonitorOn));
        AdvanceWithoutTick(1000);
        TimingPulse(60);
        using (new BusyStore(folder)) engine.SafeTick();
        Assert.Equal("Recovering", engine.Status().Mode);
        // A further rounded report must not slide the deadline forward.
        AdvanceWithoutTick(late);
        TimingPulse(61);
        engine.Tick();
        var jobs = TimingPulse(62).Jobs!;
        if (runs) Answer(Assert.Single(jobs)); else Assert.Empty(jobs);
        Step(250);
        Assert.Empty(TimingPulse(62).Jobs!);
        var row = Assert.Single(db.History(0, null, clock.Now));
        Assert.Equal((Nine, runs), (row.Due, row.Sent));
        if (!runs) AssertRetired(1, false);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BlockedIdleClaimKeepsTheFailedInputKeyWhenTheSessionReportsNewInput(bool originalReturns)
    {
        Run(TimedCondition(Trigger.Idle, ActionKind.MonitorOn));
        AdvanceWithoutTick(1000);
        TimingPulse(60);
        using (new BusyStore(folder)) engine.SafeTick();
        Assert.True(TimingPulse(0, "5678").Paused);
        if (originalReturns) Assert.True(TimingPulse(60).Paused);
        Step(1200);
        AssertRetired(1, false);
        TimingPulse(61);
        Step(100);
        Assert.Empty(TimingPulse(61).Jobs!);
        AssertRetired(1, false);
    }

    [Theory]
    [InlineData(Trigger.AfterBoot, 100)]
    [InlineData(Trigger.AfterBoot, 1999)]
    [InlineData(Trigger.Idle, 100)]
    [InlineData(Trigger.Idle, 1999)]
    public void BlockedConditionsDuringAStorageWaitAreOnlyRecorded(Trigger trigger, int late)
    {
        Run(TimedCondition(trigger));
        if (trigger == Trigger.Idle) TimingPulse(59);
        Step(900);
        Contend();
        AdvanceWithoutTick(100);
        if (trigger == Trigger.Idle) Assert.True(TimingPulse(60).Paused);
        engine.Tick();
        Assert.Equal("Recovering", engine.Status().Mode);
        Step(late);
        Assert.Equal("Normal", engine.Status().Mode);
        AssertRetired(1, false);
        Assert.Equal(Nine, Only(r).Due);
    }

    [Theory]
    [InlineData(Trigger.AfterBoot, true)]
    [InlineData(Trigger.AfterBoot, false)]
    [InlineData(Trigger.Idle, true)]
    [InlineData(Trigger.Idle, false)]
    public async Task BlockedUntilJustBeforeThresholdStillAllowsOneNormalRun(Trigger trigger, bool pause)
    {
        Run(TimedCondition(trigger));
        if (pause) await ArmPause(900); else Contend();
        long input = Uptime() - 59_000;
        if (trigger == Trigger.Idle) PulseWithInput(input);
        Step(900);
        Assert.False(db.Current.Paused);
        Assert.Empty(db.History(0, null, clock.Now));
        AdvanceWithoutTick(100);
        if (trigger == Trigger.Idle) PulseWithInput(input);
        engine.Tick();
        await WaitForSlotResults(1);
        Step(250);
        Assert.Equal(Outcome.Success, Assert.Single(db.History(0, null, clock.Now)).Status);
        Assert.Equal(Nine, Only(r).Due);
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData(Trigger.AfterBoot, 1200)]
    [InlineData(Trigger.Idle, 1200)]
    [InlineData(Trigger.Idle, 250)]
    public async Task BlockedClaimFollowedByRestartBeforeProbeCannotRunLate(Trigger trigger, int late)
    {
        Run(TimedCondition(trigger));
        AdvanceWithoutTick(1000);
        if (trigger == Trigger.Idle) TimingPulse(60);
        using (new BusyStore(folder)) engine.SafeTick();
        Assert.Equal("Recovering", engine.Status().Mode);
        await engine.DisposeAsync();
        AdvanceWithoutTick(late);
        Open(false);
        if (trigger == Trigger.Idle) TimingPulse(60 + late / 1000);
        Step(100);
        AssertRetired(1, false);
    }

    [Fact]
    public void BlockedEditCannotReleaseAConditionThatPassedDuringTheWrite()
    {
        var rule = TimedCondition(Trigger.AfterBoot);
        Run(rule);
        using (new BusyStore(folder))
        {
            var busy = Assert.Throws<SqliteException>(() => Send(Operation.Save, [rule with { Name = "renamed" }]));
            Assert.Equal(5, busy.SqliteErrorCode);
            AdvanceWithoutTick(1000);
            engine.StorageError(busy);
            Step(100);
            Assert.Equal("Recovering", engine.Status().Mode);
        }
        Step(100);
        Assert.Equal("Normal", engine.Status().Mode);
        AssertRetired(1, false);
    }

    void TimingSample(DateTimeOffset wall, int elapsed)
    {
        boot += wall - clock.Now - TimeSpan.FromMilliseconds(elapsed);
        clock.Now = wall;
        active += elapsed;
        engine.Tick();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task BlockedRollbackOvershootRequiresDurableReview(bool timer, bool reopenDuringRollback)
    {
        var origin = clock.Now;
        Run(r with { Time = new(9, 5, 1), Warn = false },
            r with { Id = Guid.NewGuid(), Action = ActionKind.Notice, Value = "witness" });
        if (timer) await ArmPause(60_000);
        TimingSample(origin.AddSeconds(-10), 500);
        Assert.Equal("clock-rollback", engine.Status().Reason);
        if (reopenDuringRollback)
        {
            await engine.DisposeAsync();
            Open(false);
        }
        TimingSample(origin.AddSeconds(301), 500); // Exactly five minutes beyond actual uptime.
        Assert.True(db.ClockReview);
        Assert.Equal(origin, db.Checkpoint);
        await engine.DisposeAsync();
        Open(false);
        Step(1000);
        Assert.Equal("clock-review", engine.Status().Reason);
        Assert.Equal(timer, db.Current.Paused);
        Assert.Empty(db.History(0, null, clock.Now));
        Assert.NotNull(Send(Operation.Resume).Error);
        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData(0, 500)]
    [InlineData(300999, 500)]
    [InlineData(600000, 599500)]
    public void BlockedRollbackAllowsCatchupAndExplainedAdvance(int wall, int elapsed)
    {
        var origin = clock.Now;
        Ready();
        TimingSample(origin.AddSeconds(-10), 500);
        Assert.Equal("clock-rollback", engine.Status().Reason);
        TimingSample(origin.AddMilliseconds(wall), elapsed);
        Assert.False(db.ClockReview);
        Assert.Equal("Normal", engine.Status().Mode);
        Step(1000);
        Assert.Equal(wall == 0 ? Outcome.Success : Outcome.Skipped, Only(r).Status);
    }

    [Fact]
    public void BlockedClockReviewWriteSurvivesCorrectionBeforeRetry()
    {
        Ready();
        var origin = clock.Now;
        TimingSample(origin.AddSeconds(-10), 500);
        using (new BusyStore(folder))
        {
            var busy = Assert.Throws<SqliteException>(() => TimingSample(origin.AddSeconds(301), 500));
            Assert.Equal(5, busy.SqliteErrorCode);
            engine.StorageError(busy);
        }
        TimingSample(origin, 200);
        Assert.True(db.ClockReview);
        Assert.Equal("clock-review", engine.Status().Reason);
        Assert.Empty(db.History(0, null, clock.Now));
    }

    [Fact]
    public void BlockedClockLeapDuringProbeBackoffCannotBeErasedByCorrection()
    {
        Ready();
        var origin = clock.Now;
        TimingSample(origin.AddSeconds(-10), 500);
        Contend();
        TimingSample(origin.AddSeconds(302), 100);
        Assert.False(db.ClockReview);
        TimingSample(origin, 100);
        Assert.True(db.ClockReview);
        Assert.NotNull(Send(Operation.Resume).Error);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task BlockedPauseReusesSuccessfulRegistrationButRetriesFailure(bool failFirst, bool alreadyWaiting)
    {
        var registrar = await StartFailingRegistrar();
        await ObserveRegistration(1);
        registrar.Fail = false;
        Assert.Null(Send(Operation.Resume).Error);
        await ObserveRegistration(2);
        Assert.False(registrar.LastPaused);
        int expected = failFirst ? 4 : 3;
        using (new BusyStore(folder))
        {
            registrar.Fail = failFirst;
            if (alreadyWaiting)
            {
                Contend();
                Assert.NotNull(Send(Operation.Pause).Error); // Arms an immediate storage probe.
            }
            else
            {
                var busy = Assert.Throws<SqliteException>(() => Send(Operation.Pause));
                engine.StorageError(busy);
                await ObserveRegistration(3);
                Assert.True(registrar.LastPaused);
                registrar.Fail = false;
                AdvanceWithoutTick(200);
            }
            engine.SafeTick();
            Assert.Equal("Recovering", engine.Status().Mode);
            if (failFirst || alreadyWaiting) await ObserveRegistration(expected);
            Assert.True(registrar.LastPaused);
            Assert.Equal(expected, Read().ExternalCount);
            Assert.True(Pulse().Paused);
        }
        Step(400);
        Assert.True(db.Current.Paused);
        Assert.Equal(expected, Read().ExternalCount);
        Assert.Null(Send(Operation.Resume).Error);
        await ObserveRegistration(expected + 1);
        Assert.False(registrar.LastPaused);
    }
}
