using Microsoft.Data.Sqlite;
using WinAutoTask.Core;
using Xunit;

namespace WinAutoTask.Tests;

public sealed partial class EngineTests
{
    [Theory]
    [InlineData(600_000)]
    [InlineData(300_000)]
    public async Task AcceptedClockRestartBlocksANewLeapBeforeTimerResume(int jump)
    {
        Run(r with { Warn = false, Time = new(9, 0, 1) });
        string identity = db.Boot;
        TimingSample(clock.Now.AddMinutes(-10), 0);
        Assert.Null(Send(Operation.AcceptClock).Error);
        await ArmPause(60_000);
        Assert.False(db.PendingTrayAck);
        await engine.DisposeAsync();

        // The timer has expired on the wall clock. Only one second elapsed.
        boot = boot.AddMilliseconds(jump);
        AdvanceWithoutTick(jump + 1000);
        Open(false);
        Step(1000);
        Assert.Equal(identity, db.Boot);
        Assert.True(db.ClockReview && db.Current.Paused);
        Assert.NotNull(Send(Operation.Resume).Error);
        Assert.Empty(db.History(0, null, clock.Now));
        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData(302_000, false, false)]
    [InlineData(-600_000, false, false)]
    [InlineData(302_000, true, false)]
    [InlineData(-600_000, true, false)]
    [InlineData(302_000, false, true)]
    [InlineData(-600_000, true, true)]
    public async Task AcceptedClockRestartKeepsClaimsOnTheSameBootOnly(int adjustment, bool restore, bool reboot)
    {
        string identity = db.Boot;
        var rule = TimedCondition(Trigger.AfterBoot);
        Occurrence Slot() => new(rule, clock.Now, $"boot/{db.Boot}/{rule.Minutes}");
        await db.BackupAsync(clock.Now);
        var backup = Assert.Single(db.Snapshots());
        var first = Slot();
        Assert.True(db.Claim(first, clock.Now));
        db.Finish(first, Result.Ok("done"), clock.Now);
        TimingSample(clock.Now.AddMilliseconds(adjustment), 500);
        Assert.Null(Send(Operation.AcceptClock).Error);
        Assert.Equal(identity, db.Boot);
        await engine.DisposeAsync();
        if (restore) Assert.False(db.Restore(backup, clock.Now, Uptime()));
        Assert.Equal(identity, db.Boot);

        AdvanceWithoutTick(360_000);
        if (reboot) boot = clock.Now.AddSeconds(-20);
        Open();
        Assert.False(db.ClockReview);
        Assert.Equal(reboot, db.NewBoot);
        Assert.Equal(reboot, db.Boot != identity);
        Assert.False(db.Claim(first, clock.Now));
        Assert.Equal(reboot, db.Claim(Slot(), clock.Now));
        Open();
        Assert.False(db.ClockReview || db.NewBoot);
        Assert.False(db.Claim(Slot(), clock.Now));
    }

    [Fact]
    public async Task AcceptedClockRestartRecognizesRebootAtTheOldWallTime()
    {
        string identity = db.Boot;
        TimingSample(clock.Now.AddHours(-9), 0);
        Assert.Null(Send(Operation.AcceptClock).Error);
        await engine.DisposeAsync();
        AdvanceWithoutTick(21_000);
        boot = clock.Now.AddSeconds(-20); // The same midnight used by the original boot.
        Open();
        Assert.True(db.NewBoot);
        Assert.NotEqual(identity, db.Boot);
        Assert.False(db.ClockReview);
        Open();
        Assert.False(db.NewBoot);
        Assert.NotEqual(identity, db.Boot);
    }

    [Fact]
    public async Task AcceptedClockRestartDoesNotInferARebootFromLegacyRounding()
    {
        // Older profiles stored the boot timestamp in whole seconds. The
        // 750 ms fractional part must not count as a decrease in uptime.
        await engine.DisposeAsync();
        boot = boot.AddMilliseconds(750);
        AdvanceWithoutTick(750);
        db.Cursor(clock.Now);
        RecoverySql(Path.Combine(folder, "state.db"), "DELETE FROM meta WHERE k='clock-origin-ms'");
        boot = boot.AddMinutes(5);
        AdvanceWithoutTick(300_000);
        Open();
        Assert.True(db.ClockReview);
    }

    [Fact]
    public void AcceptedClockRestartRollsBackCursorAndGapIfBaselineWriteFails()
    {
        string live = Path.Combine(folder, "state.db");
        var slot = Assert.Single(Planner.Next(r, clock.Now, TimeZoneInfo.Utc));
        db.SkipBatch([slot], slot.Due, Reasons.Decode("clock_gap"));
        db.Cursor(slot.Due);
        db.RequireClockReview();
        RecoverySql(live, """
            CREATE TRIGGER reject_baseline BEFORE INSERT ON meta WHEN NEW.k='clock-origin-ms'
            BEGIN SELECT RAISE(ABORT,'interrupted acceptance'); END;
            """);
        Assert.Throws<SqliteException>(() => db.ResetClock(clock.Now, Uptime()));
        RecoverySql(live, "DROP TRIGGER reject_baseline");
        Open();
        Assert.True(db.ClockReview);
        Assert.Equal(slot.Due, db.Checkpoint);
        Assert.Null(RecoverySql(live, "SELECT v FROM meta WHERE k='clock-accepted'"));
        Assert.False(db.Claim(slot, clock.Now));
    }
}
