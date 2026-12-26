using Microsoft.Data.Sqlite;
using WinAutoTask.Core;
using WinAutoTask.Setup;
using WinAutoTask.Service;
using Xunit;

namespace WinAutoTask.Tests;

public sealed partial class EngineTests
{
    [Fact]
    public void PollFastOnlyNearUnclaimedIdleThresholdOrDispatch()
    {
        Open(false);
        var rule = r with { Trigger=Trigger.Idle, Minutes=30, Action=ActionKind.MonitorOn };
        Assert.Null(Send(Operation.Save,[rule]).Error);
        Assert.Null(Send(Operation.Resume).Error);
        Response ReportIdle(int seconds, string epoch="a", bool locked=false) =>
            engine.Handle(new(Operation.Pulse) { Session=new(1,locked,seconds,epoch,""), Version=db.Current.Generation }, console);
        Assert.False(ReportIdle(0).FastPulse);
        Assert.False(ReportIdle(1796).FastPulse);
        Assert.Equal(1000,engine.DelayMilliseconds);
        Assert.True(ReportIdle(1797).FastPulse);
        Assert.Equal(250,engine.DelayMilliseconds);
        Assert.False(ReportIdle(0,"b").FastPulse);
        Assert.True(ReportIdle(1800,"b").FastPulse);
        Step(250);
        var result=ReportIdle(1800,"b");
        var job=Assert.Single(result.Jobs!);
        Assert.True(result.FastPulse);
        Assert.Null(engine.Handle(new(Operation.Report){ Token=job.Token, Result=Result.Unknown(AgentMessages.Panel) }, console).Error);
        Assert.False(ReportIdle(1805,"b").FastPulse);
        Assert.Equal(1000,engine.DelayMilliseconds);
        Assert.False(ReportIdle(1,"c",true).FastPulse);
        Assert.True(ReportIdle(1799,"d").FastPulse);
        Assert.Null(Send(Operation.Pause).Error);
        Assert.False(ReportIdle(1800,"d").FastPulse);
    }

    [Fact]
    public void LockedPowerPromptGivesReasonAndDoesNotReplay()
    {
        Open(false);
        Ready();
        Pulse(true); Step(1100);
        Assert.Empty(Pulse(true).Jobs!);
        Assert.Equal("PC 잠금으로 건너뜀",Assert.Single(Read().History).Reason);
        Assert.Empty(Pulse().Jobs!);
        Assert.Equal(0,calls);
    }

    [Theory]
    [InlineData("paused")]
    [InlineData("timed")]
    [InlineData("running")]
    public void BeforeInstallOnlyShownToOperatorUntilFirstChange(string before)
    {
        Ready();
        if (before != "running")
            Assert.Null(Send(Operation.Pause,until:before=="timed" ? clock.Now.AddMinutes(20) : null).Error);
        File.WriteAllText(Marker, SetupLayout.PauseReason);
        Open();
        Assert.Equal(before,Read().BeforeInstall);
        Assert.True(Read().Data.Paused);
        Assert.Null(Read().Data.Until);
        Assert.Null(engine.Handle(new(Operation.Read),new Peer(false)).View!.BeforeInstall);
        Assert.Null(Send(Operation.Resume).Error);
        Assert.Null(Read().BeforeInstall);
    }

    [Fact]
    public async Task MultiDeleteKeepsOneVerifiedCopyAcrossRestart()
    {
        var rules=Enumerable.Range(1,30).Select(i=>r with { Id=Guid.NewGuid(),Name="Test "+i,Enabled=false }).ToArray();
        Assert.Null(Send(Operation.Save,rules).Error);
        Assert.Null(Send(Operation.Save,rules[..1]).Error);
        var name=Assert.Single(db.Snapshots());
        Assert.Equal(30,db.SnapshotRuleCount(name));
        Assert.Equal(clock.Now,db.ReplacedAt);
        await engine.DisposeAsync();
        Open();
        Step(360000);
        await engine.DisposeAsync();
        Assert.Equal(name,Assert.Single(db.Snapshots()));
        Assert.Equal(30,db.SnapshotRuleCount(name));
        Open();
        var restored=engine.Handle(new(Operation.Restore){ Version=db.Current.Version, BackupName=name },op);
        Assert.Null(restored.Error);
        Assert.True(Read().Data.Paused);
        Assert.Equal(30,Read().Data.Rules.Length);
    }

    [Fact]
    public void BulkDeleteAfterReplaceKeepsTheActualDeletedRules()
    {
        var rules=Enumerable.Range(1,5).Select(i=>r with { Id=Guid.NewGuid(),Name="New "+i,Enabled=false }).ToArray();
        Assert.Null(Send(Operation.Replace,rules).Error);
        clock.Now=clock.Now.AddMinutes(1);
        Assert.Null(Send(Operation.Save,rules[..3]).Error);
        var full=Assert.Single(db.Snapshots());
        Assert.Equal(5,db.SnapshotRuleCount(full));
        clock.Now=clock.Now.AddMinutes(1);
        Assert.Null(Send(Operation.Save,rules[..1]).Error);
        Assert.Equal(full,Assert.Single(db.Snapshots()));
        Assert.Equal(clock.Now,db.ReplacedAt);
        Assert.Equal(5,db.SnapshotRuleCount(full));
    }

    [Fact]
    public async Task ArchiveMaintenancePreservesRecentSlotsInLargeHistory()
    {
        var path=Path.Combine(folder,"state.db");
        using var conn=new SqliteConnection(new SqliteConnectionStringBuilder { DataSource=path, Pooling=false }.ToString());
        conn.Open();
        using var cmd=conn.CreateCommand();
        cmd.CommandText="""
            WITH RECURSIVE keys(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM keys WHERE i<120000)
            INSERT INTO archive SELECT $id,'key/'||i,CASE WHEN i<=60000 THEN $expired ELSE $valid END FROM keys;
            """;
        cmd.Parameters.AddWithValue("$id",r.Id.ToString("N"));
        cmd.Parameters.AddWithValue("$expired",clock.Now.AddDays(-401).ToUnixTimeMilliseconds());
        cmd.Parameters.AddWithValue("$valid",clock.Now.AddDays(-399).ToUnixTimeMilliseconds());
        Assert.Equal(120000,cmd.ExecuteNonQuery());
        await db.BackupAsync(clock.Now,true);
        cmd.CommandText="SELECT COUNT(*) FROM archive";
        Assert.Equal(60000L,cmd.ExecuteScalar());
        cmd.CommandText="SELECT COUNT(*) FROM archive WHERE id=$id AND at=$valid";
        Assert.Equal(60000L,cmd.ExecuteScalar());
    }
}
