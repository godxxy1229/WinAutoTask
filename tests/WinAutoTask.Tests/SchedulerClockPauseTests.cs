using WinAutoTask.Core;
using WinAutoTask.Service;
using Xunit;

namespace WinAutoTask.Tests;

public sealed partial class EngineTests
{
    async Task StartPausedClock(int expiry = 1100)
    {
        var later = r with { Id = Guid.NewGuid(), Time = new(9, 0, 2), Warn = false };
        Assert.Null(Send(Operation.Save, [r with { Warn = false }, later]).Error);
        Assert.Null(Send(Operation.Resume).Error);
        Assert.Null(Send(Operation.Pause, until: clock.Now.AddMilliseconds(expiry)).Error);
        await engine.DisposeAsync();
        db.Dispose();
    }

    async Task PausedClockBehindWriter(int wall, int elapsed, bool retry = false)
    {
        boot += Nine.AddMilliseconds(wall - 1000) - clock.Now - TimeSpan.FromMilliseconds(elapsed);
        clock.Now = Nine.AddMilliseconds(wall - 1000);
        active += elapsed;
        db = new Store(folder, true, clock.Now, Uptime());
        using (new BusyStore(folder))
        {
            engine = new(db, true, new SandboxRegistrar(), clock, Uptime, (_, _) => throw new InvalidOperationException(),
                awake: () => active);
            Assert.Equal("Recovering", engine.Status().Mode);
            Assert.Equal(Nine.AddSeconds(-1), db.Checkpoint);
            Assert.Empty(db.History(0, null, clock.Now));
            if (retry)
            {
                AdvanceWithoutTick(200);
                engine.SafeTick();
                Assert.Equal("Recovering", engine.Status().Mode);
            }
        }
        await engine.DisposeAsync();
        db.Dispose();
    }

    [Theory]
    [InlineData(1300, 1100, false, false, false)]
    [InlineData(1300, 1100, false, true, false)]
    [InlineData(1300, 900, true, false, false)]
    [InlineData(1300, 1000, true, true, false)]
    [InlineData(500, 1100, false, false, true)]
    [InlineData(500, 900, true, false, true)]
    public async Task SchedulerClockInterruptedStartupPreservesOnlyWitnessedKeys(int wall, int expiry,
        bool auto, bool retry, bool firstRuns)
    {
        await StartPausedClock(expiry);
        await PausedClockBehindWriter(wall, 1300, retry);
        RestoreWallTime(Nine.AddMilliseconds(-300));
        Open(false);
        if (auto)
        {
            Step(expiry - 700);
            WaitForPauseRegistration();
        }
        else Assert.Null(Send(Operation.Resume).Error);
        Assert.False(db.Current.Paused);
        Step((int)(Nine - clock.Now).TotalMilliseconds);
        await WaitForSlotResults(1);
        Assert.Equal(firstRuns ? 1 : 0, calls);
        if (!firstRuns) Assert.Equal("전체 일시 중지", Only(r).Reason);
        Step(2000);
        await WaitForSlotResults(2);
        Assert.Equal(firstRuns ? 2 : 1, calls);
        Assert.False(File.Exists(Path.Combine(folder, "pause-slots")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SchedulerClockFirstBusyWriteSurvivesRollbackAndAcceptance(bool replace)
    {
        await StartPausedClock();
        if (replace)
        {
            await PausedClockBehindWriter(1300, 1300);
            await PausedClockBehindWriter(2500, 1200);
            RestoreWallTime(Nine.AddMilliseconds(-3300));
            Open();
        }
        else
        {
            AdvanceWithoutTick(1300);
            db = new Store(folder, true, clock.Now, Uptime());
            using (new BusyStore(folder))
                engine = new(db, true, new SandboxRegistrar(), clock, Uptime, (_, _) => throw new InvalidOperationException(),
                    awake: () => active);
            Step(1200);
            Assert.False(db.Current.Paused);
            TimingSample(Nine.AddMilliseconds(-3300), 1000);
        }
        Assert.True(Read().ClockHold);
        Assert.Null(Send(Operation.AcceptClock).Error);
        Assert.Null(Send(Operation.Resume).Error);
        Step(3300);
        Assert.Equal("전체 일시 중지", Only(r).Reason);
        Step(2000);
        Assert.Single(Read().History, row => row.Status == Outcome.Success);
    }

    [Fact]
    public async Task SchedulerClockTornObservationRequiresReviewBeforeTimerRelease()
    {
        await StartPausedClock();
        File.WriteAllText(Path.Combine(folder, "pause-slots.new"), "[{");
        AdvanceWithoutTick(1200);
        Open();
        Step(100);
        Assert.True(db.Current.Paused && db.ClockReview);
        Assert.NotNull(Send(Operation.Resume).Error);
        Assert.Null(Send(Operation.AcceptClock).Error);
        Assert.Null(Send(Operation.Resume).Error);
        Step(1700);
        Assert.Equal(Outcome.Success, Assert.Single(Read().History, row => row.Id != r.Id).Status);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SchedulerClockUnavailableAtStartCannotLoseARollbackAcrossReopen(bool rollBack)
    {
        await StartPausedClock();
        AdvanceWithoutTick(1300);
        using (File.Open(ClockDatabase, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            db = new Store(folder, true, clock.Now, Uptime(), diagnostic: true);
            engine = new(db, true, new SandboxRegistrar(), clock, Uptime, (_, _) => throw new InvalidOperationException(),
                awake: () => active);
            Assert.True(db.RetryOpen);
            await engine.DisposeAsync();
            db.Dispose();
        }
        if (rollBack) RestoreWallTime(Nine.AddMilliseconds(-300));
        Open();
        Step(500);
        Assert.Equal(rollBack, db.ClockReview);
        Assert.Equal(rollBack, db.Current.Paused);
        if (rollBack)
        {
            Assert.Empty(Read().History);
            Assert.True(db.PauseReview);
            Assert.NotNull(Send(Operation.Resume).Error);
            Assert.Null(Send(Operation.AcceptClock).Error);
            Assert.Null(Send(Operation.Resume).Error);
        }
        Assert.True(Only(r).Intentional);
        Step((int)(Nine.AddSeconds(2) - clock.Now).TotalMilliseconds);
        Assert.Single(Read().History, row => row.Status == Outcome.Success);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SchedulerClockSlowResumeSpendsACalendarDeadlineCrossedDuringCommit(bool timer)
    {
        Ready();
        Assert.Null(Send(Operation.Pause, until: timer ? Nine.AddMilliseconds(-1) : null).Error);
        await engine.DisposeAsync();
        AdvanceWithoutTick(999);
        long Sample()
        {
            if (!db.Current.Paused && clock.Now < Nine) AdvanceWithoutTick(1);
            return Uptime();
        }
        engine = new(db, true, new SandboxRegistrar(), clock, Sample, (_, _) => throw new InvalidOperationException(),
            awake: () => active);
        if (!timer) Assert.Null(Send(Operation.Resume).Error);
        engine.Tick();
        Step(100);
        Assert.False(db.Current.Paused);
        Assert.Equal("전체 일시 중지", Only(r).Reason);
        Step(86400000);
        Assert.Single(Read().History, row => row.Status == Outcome.Success);
    }

    [Fact]
    public async Task SchedulerClockUnpairedLegacyTimerNeedsReviewOnlyUntilAccepted()
    {
        await StartPausedClock();
        RecoverySql(ClockDatabase, "DELETE FROM meta WHERE k IN ('scheduler-clock','scheduler-epoch')");
        AdvanceWithoutTick(301000);
        Open();
        Assert.True(db.PauseReview && db.ClockReview);
        Assert.Null(Send(Operation.AcceptClock).Error);
        Assert.Null(Send(Operation.Resume).Error);
        await engine.DisposeAsync();
        Open();
        Assert.False(db.PauseReview || db.ClockReview);
        Step((int)(Nine.AddDays(1) - clock.Now).TotalMilliseconds);
        Assert.Single(Read().History, row => row.Status == Outcome.Success);
    }

    sealed class ZoneClock(TestClock source) : TimeProvider
    {
        public TimeZoneInfo Zone = TimeZoneInfo.Utc;
        public override DateTimeOffset GetUtcNow() => source.Now;
        public override TimeZoneInfo LocalTimeZone => Zone;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SchedulerClockChangingZoneDoesNotReplayAPausedLocalKey(bool restart)
    {
        await engine.DisposeAsync();
        var time = new ZoneClock(clock);
        Coordinator NewClock() => new(db, true, new SandboxRegistrar(), time, Uptime,
            (_, _) => throw new InvalidOperationException(), awake: () => active);
        engine = NewClock();
        Ready();
        Assert.Null(Send(Operation.Pause, until: Nine).Error);
        time.Zone = TimeZoneInfo.CreateCustomTimeZone("west", TimeSpan.FromHours(-1), "west", "west");
        AdvanceWithoutTick(1100);
        if (restart)
        {
            await engine.DisposeAsync();
            db.Dispose();
            db = new Store(folder, true, clock.Now, Uptime());
            engine = NewClock();
        }
        engine.Tick();
        Assert.False(db.Current.Paused);
        Step(3599900);
        Assert.Equal("전체 일시 중지", Only(r).Reason);
        Step(86400000);
        Assert.Single(Read().History, row => row.Status == Outcome.Success);
    }

    [Theory]
    [InlineData(400)]
    [InlineData(401)]
    public async Task SchedulerClockLongGapIncludesLatestAndArchiveBoundary(int days)
    {
        await StartPausedClock();
        clock.Now = Nine.AddDays(days);
        active += days * 86400000L + 1000;
        Open();
        engine.Tick();
        Assert.False(db.Current.Paused);
        Assert.Equal("전체 일시 중지", Assert.Single(Read().History, e => e.Due == clock.Now).Reason);
        var oldest = Planner.Slots(r, clock.Now.AddDays(-400).AddTicks(-1), TimeZoneInfo.Utc).Single();
        Assert.False(db.Claim(oldest, clock.Now));
        Step(2000);
        Assert.Equal(Outcome.Success, Assert.Single(Read().History, e => e.Due == clock.Now).Status);
    }
}
