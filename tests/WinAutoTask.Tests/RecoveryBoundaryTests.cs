using WinAutoTask.Core;
using Xunit;

namespace WinAutoTask.Tests;

public sealed partial class EngineTests
{
    [Theory]
    [InlineData(-5, false)]
    [InlineData(0, false)]
    [InlineData(5, false)]
    [InlineData(-5, true)]
    [InlineData(0, true)]
    [InlineData(5, true)]
    public async Task ResumeCommitIsAnIdleBoundary(int delta, bool legacy)
    {
        Open(false); // Use the fixture's in-process tray and counting executor.
        var rule = TimedCondition(Trigger.Idle);
        Assert.Null(Send(Operation.Save, [rule]).Error);
        engine.ReadPowerConsole = _ => powerConsole;
        long since = Uptime() + 25 - 60_000;
        Assert.True(IdleBoundaryPulse(since, legacy: legacy).Paused);
        var connection = StoreConnection(db);
        connection.CreateFunction("delay_resume", () => { AdvanceWithoutTick(25 + delta); return 1; });
        using (var delay = connection.CreateCommand())
        {
            delay.CommandText = """
                CREATE TEMP TRIGGER cross_idle BEFORE INSERT ON meta WHEN new.k='state'
                BEGIN SELECT delay_resume(); END
                """;
            delay.ExecuteNonQuery();
        }
        Assert.Null(Send(Operation.Resume).Error);
        Assert.Equal(60_000 + delta, Uptime() - since);
        AdvanceWithoutTick(100);
        IdleBoundaryPulse(since, legacy: legacy);
        engine.Tick();
        IdleBoundaryPulse(since, legacy: legacy);
        engine.Tick();
        await WaitForSlotResults(1);
        Assert.Equal(delta < 0 ? Outcome.Success : Outcome.Skipped, Only(rule).Status);
        Assert.Equal(delta < 0 ? 1 : 0, calls);
        if (delta >= 0) Assert.True(Only(rule).Intentional);
    }

    [Theory]
    [InlineData(539)]
    [InlineData(541)]
    public async Task RestoredFutureBootThresholdIsIndependentOfPreviousEdits(int minutes)
    {
        Open(false);
        engine.ReadPowerConsole = _ => powerConsole;
        var original = TimedCondition(Trigger.AfterBoot);
        Assert.Null(Send(Operation.Save, [original]).Error);
        await db.BackupAsync(clock.Now);
        var backup = Assert.Single(db.Snapshots());
        Assert.Null(Send(Operation.Save, [original with { Minutes = minutes }]).Error);
        Assert.Null(RestoreStorageSnapshot(backup).Error);
        Assert.True(db.Current.Paused);
        Assert.Null(Send(Operation.Resume).Error);
        Pulse();
        Step(1000);
        await WaitForSlotResults(1);
        Assert.Equal(Outcome.Success, Only(original).Status);
        Step(100);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task RestoredProfileCanReviewAnInterruptedPauseWithoutRestarting()
    {
        Assert.Null(Send(Operation.Save, [r]).Error);
        await db.BackupAsync(clock.Now);
        var backup = Assert.Single(db.Snapshots());
        using (var abort = StoreConnection(db).CreateCommand())
        {
            abort.CommandText = "CREATE TEMP TRIGGER cut BEFORE INSERT ON runs BEGIN SELECT RAISE(ABORT,'cut'); END";
            abort.ExecuteNonQuery();
        }
        AdvanceWithoutTick(1000);
        engine.SafeTick();
        Assert.True(File.Exists(PauseFile));
        var result = RestoreStorageSnapshot(backup);
        Assert.Null(result.Error);
        Assert.NotNull(result.Alert);
        Assert.True(db.ClockReview && db.Current.Paused);
        Assert.False(Assert.Single(db.Current.Rules).Enabled);
        Assert.False(File.Exists(PauseFile));
        AdvanceWithoutTick(100);
        Assert.Null(Send(Operation.AcceptClock).Error);
        Assert.False(db.ClockReview);
        Assert.True(db.Current.Paused);
        Assert.Empty(Read().History);
        await engine.DisposeAsync();
        Open();
        Assert.True(db.Current.Paused);
        Assert.False(db.ClockReview);
        Assert.Empty(Read().History);
        Assert.Equal(0, calls);
    }
}
