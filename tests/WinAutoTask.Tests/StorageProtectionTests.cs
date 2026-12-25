using WinAutoTask.Core;
using WinAutoTask.Service;
using WinAutoTask.Setup;
using Xunit;

namespace WinAutoTask.Tests;

public sealed partial class EngineTests
{
    [Theory]
    [InlineData("running")]
    [InlineData("timed")]
    [InlineData("paused")]
    public void FirstInstallPauseSurvivesRepairAndRestartUntilCommittedChange(string original)
    {
        Ready();
        if (original != "running")
            Assert.Null(Send(Operation.Pause, until: original == "timed" ? clock.Now.AddSeconds(20) : null).Error);
        for (int pass = 0; pass < 2; pass++)
        {
            File.WriteAllText(Marker, SetupLayout.PauseReason);
            Open();
            Assert.Equal(original, Read().BeforeInstall);
            Step(30000);
            Open();
            Assert.Equal(original, Read().BeforeInstall);
            Assert.True(Read().Data.Paused);
            Assert.Null(Read().Data.Until);
            Assert.Null(engine.Handle(new(Operation.Read), new Peer(false)).View!.BeforeInstall);
        }
        Assert.Null(Send(Operation.Backup).Error);
        using (File.Open(Marker, FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.NotNull(Send(Operation.Resume).Error);
        Open();
        Assert.Equal(original, Read().BeforeInstall);
        Assert.Null(Send(Operation.Save, [r with { Enabled = false }]).Error);
        Open();
        Assert.Null(Read().BeforeInstall);
        File.WriteAllText(Marker, SetupLayout.PauseReason);
        Open();
        Assert.Equal("paused", Read().BeforeInstall);
        Assert.Null(Send(Operation.Resume).Error);
        Open();
        Assert.Null(Read().BeforeInstall);
    }

    [Fact]
    public async Task RestoreClearsInstallNoticeFromBothProfiles()
    {
        Ready();
        File.WriteAllText(Marker, SetupLayout.PauseReason);
        Open();
        Assert.Equal("running", Read().BeforeInstall);
        await db.BackupAsync(clock.Now);
        Assert.Null(RestoreStorageSnapshot(Assert.Single(db.Snapshots())).Error);
        Assert.Null(Read().BeforeInstall);
        Open();
        Assert.Null(Read().BeforeInstall);
        Assert.True(Read().Data.Paused);
        Assert.False(Read().ClockHold);
    }

    [Fact]
    public async Task AcceptingEarlierTimeRestartsTheFullDayOfDeleteProtection()
    {
        var rules = Enumerable.Range(1, 30).Select(i => r with { Id = Guid.NewGuid(), Name = "Rule " + i, Enabled = false }).ToArray();
        Assert.Null(Send(Operation.Save, rules).Error);
        Assert.Null(Send(Operation.Save, rules[..1]).Error);
        var original = Assert.Single(db.Snapshots());
        Step(-3600000, true);
        Assert.True(Read().ClockHold);
        Assert.Null(Send(Operation.AcceptClock).Error);
        Assert.Equal(clock.Now, db.ReplacedAt);
        Open();
        Assert.Equal(clock.Now, db.ReplacedAt);
        Step(86400000 - 1);
        await engine.DisposeAsync();
        Assert.Equal(original, Assert.Single(db.Snapshots()));
        Assert.Equal(30, db.SnapshotRuleCount(original));
        Open();
        Step(300000);
        await engine.DisposeAsync();
        Assert.Equal(1, db.SnapshotRuleCount(Assert.Single(db.Snapshots())));
    }

    [Fact]
    public async Task MaintenanceRechecksProtectionEvenWhenTheStartIsInTheFuture()
    {
        await db.BackupAsync(clock.Now);
        var original = Assert.Single(db.Snapshots());
        Assert.True(db.Save(db.Current with { Rules = [r with { Enabled = false }] }, clock.Now.AddHours(1), true));
        Open();
        Assert.False(Read().ClockHold);
        Step(306000);
        await engine.DisposeAsync();
        Assert.Equal(original, Assert.Single(db.Snapshots()));
        Assert.Equal(0, db.SnapshotRuleCount(original));
    }

    [Theory]
    [InlineData(30, true)]
    [InlineData(30, false)]
    [InlineData(-1, true)]
    public async Task RestoreKeepsClockApprovalRequiredAcrossRestart(int days, bool tickFirst)
    {
        await engine.DisposeAsync();
        long mono = 3600000;
        engine = new(db, true, new SandboxRegistrar(), clock, () => mono,
            (_, _) => throw new InvalidOperationException(), null, () => mono);
        Assert.Null(Send(Operation.Save, [r with { Enabled = false }]).Error);
        await db.BackupAsync(clock.Now);
        var original = Assert.Single(db.Snapshots());
        mono += 1000;
        clock.Now = clock.Now.AddDays(days);
        if (tickFirst)
        {
            engine.Tick();
            Assert.True(Read().ClockHold);
        }
        Assert.Null(RestoreStorageSnapshot(original).Error);
        Assert.True(Read().ClockHold);
        Assert.True(Read().Data.Paused);
        Assert.NotNull(Send(Operation.Resume).Error);
        Open();
        Step(360000);
        Assert.True(Read().ClockHold);
        Assert.NotNull(Send(Operation.Backup).Error);
        Assert.NotNull(Send(Operation.Resume).Error);
        Assert.Equal(original, Assert.Single(db.Snapshots()));
        Assert.Null(Send(Operation.AcceptClock).Error);
        Assert.Null(Send(Operation.Resume).Error);
        Assert.Equal(0, calls);
    }
}
