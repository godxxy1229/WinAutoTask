using Microsoft.Data.Sqlite;
using WinAutoTask.Core;
using WinAutoTask.Service;
using Xunit;

namespace WinAutoTask.Tests;

public sealed partial class EngineTests
{
    [Fact]
    public void CleanStopsAndFutureMarkersAreNotFailures()
    {
        var audit=new RestartHistory(folder);
        for(int i=0;i<5;i++){Assert.Equal(0,audit.Begin(clock.Now,Uptime()));audit.CleanStop();}
        audit.Beat(clock.Now.AddDays(1));
        Assert.Equal(0,audit.Begin(clock.Now,Uptime()));
        for(int i=1;i<=3;i++)Assert.Equal(i,audit.Begin(clock.Now,Uptime()));
        audit.CleanStop();
        Assert.Equal(0,audit.Begin(clock.Now.AddMinutes(11),Uptime()));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AutomaticRecoveryRunsOnlyUpcomingDisplayRules(bool disk)
    {
        var monitor=r with{Id=Guid.NewGuid(),Action=ActionKind.MonitorOn};
        Assert.Null(Send(Operation.Save,[r,monitor]).Error);
        Assert.Null(Send(Operation.Resume).Error);
        if(disk)
        {
            engine.DiskStatus(0);
            Assert.True(Read().Data.Paused);
            engine.DiskStatus(128*1024*1024);
            Assert.Equal("Protected",Read().Diagnostics!.Mode);
            engine.DiskStatus(501*1024*1024);
        }
        else engine.StartRecovery(3,false);
        Step(300);
        Assert.Equal("MonitorOnly",Read().Diagnostics!.Mode);
        Open(); Step(800);
        var log=Read().History;
        Assert.Equal(2,log.Length);
        Assert.Equal(ActionKind.MonitorOn,Assert.Single(log,x=>x.Status==Outcome.Success).Kind);
        Assert.Equal(ActionKind.Shutdown,Assert.Single(log,x=>x.Status==Outcome.Skipped).Kind);
        Assert.Null(Send(Operation.Resume).Error);
        Assert.Equal("Normal",Read().Diagnostics!.Mode);
        Assert.Equal(0,calls);
    }
    [Fact]
    public void NewMonitorRuleRequiresAnOperatorDecisionDuringAutomaticRecovery()
    {
        Ready();
        engine.StartRecovery(3,false);
        var monitor=r with{Id=Guid.NewGuid(),Action=ActionKind.MonitorOff};
        Assert.NotNull(Send(Operation.Save,[r,monitor]).Error);
        Assert.Null(Send(Operation.Pause).Error);
        Assert.Null(Send(Operation.Save,[r,monitor]).Error);
        Assert.True(Read().Data.Paused);
    }
    [Fact]
    public async Task BusyDatabaseAtStartupRetriesWithoutLosingSettings()
    {
        Ready();
        await engine.DisposeAsync();
        db.Dispose();
        using var writer = new SqliteConnection(new SqliteConnectionStringBuilder {
            DataSource=Path.Combine(folder,"state.db"),Pooling=false }.ToString());
        writer.Open();
        using(var tx=writer.BeginTransaction())
        {
            db=new Store(folder,true,clock.Now,Uptime(),true);
            Assert.True(db.RetryOpen);
            engine=new(db,true,new SandboxRegistrar(),clock,Uptime,(_,_)=>throw new InvalidOperationException(),null,()=>active);
            Assert.Equal("Recovering",Read().Diagnostics!.Mode);
            tx.Rollback();
        }
        Step(1500);
        Assert.Equal("Normal",Read().Diagnostics!.Mode);
        Assert.Single(Read().Data.Rules);
        Assert.Equal(Outcome.Skipped,Assert.Single(Read().History).Status);
    }

    [Fact]
    public void ManualPauseSurvivesDiskRecovery()
    {
        Ready(); Send(Operation.Pause);
        engine.DiskStatus(0);engine.DiskStatus(long.MaxValue);Step(200);
        Assert.True(Read().Data.Paused);
        Step(900);
        Assert.Equal(Outcome.Skipped,Assert.Single(Read().History).Status);
    }

    [Fact]
    public void TransientLockDoesNotMakeProtectionPermanent()
    {
        Ready();
        engine.StorageError(new SqliteException("test",5));
        Assert.Equal("Recovering",Read().Diagnostics!.Mode);
        Step(250);
        Assert.Equal("Normal",Read().Diagnostics!.Mode);
        Step(800);
        Assert.Equal(Outcome.Success, Assert.Single(Read().History).Status);
    }
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TimedPauseCannotBypassRestriction(bool disk)
    {
        Ready();
        Assert.Null(Send(Operation.Pause,until:clock.Now.AddMilliseconds(400)).Error);
        if(disk){engine.DiskStatus(0);engine.DiskStatus(long.MaxValue);}
        else engine.StartRecovery(3,false);
        Step(200);
        Assert.True(Read().Data.Paused);
        Step(400);
        Assert.Equal("MonitorOnly",Read().Diagnostics!.Mode);
        Step(500);
        Assert.Equal(Outcome.Skipped,Assert.Single(Read().History).Status);
    }
    [Fact]
    public void OperatorCanPauseDuringLowDisk()
    {
        Ready();engine.DiskStatus(0);
        Send(Operation.Pause);
        engine.DiskStatus(long.MaxValue);
        Step(100);
        Assert.True(Read().Data.Paused);
        Open();
        Assert.True(Read().Data.Paused);
        Assert.Null(Send(Operation.Resume).Error);
    }
    [Fact]
    public void PersistentContentionDoesNotChangeRecoveryPolicy()
    {
        Ready();
        for(int i=0;i<12;i++)engine.StorageError(new SqliteException("test",i%2+5));
        Step(5300);
        Assert.Equal("Normal",Read().Diagnostics!.Mode);
        Assert.False(db.Limited);
    }
    [Fact]
    public void LockedPauseFileKeepsBothStatesPausedAndResumeCanRetry()
    {
        Ready();
        Send(Operation.Pause);
        using (File.Open(Path.Combine(folder,"paused"),FileMode.Open,FileAccess.Read,FileShare.Read))
        {
            Assert.NotNull(Send(Operation.Resume).Error);
            Assert.True(Read().Data.Paused);
            Assert.True(db.Probe());
            Assert.Equal("Normal",Read().Diagnostics!.Mode);
        }
        Assert.Null(Send(Operation.Resume).Error);
    }

    [Fact]
    public void OperatorAcceptsClockWhileKeepingPause()
    {
        Ready();Step(-60000,true);
        Assert.True(Read().ClockHold);
        Assert.NotNull(engine.Handle(new(Operation.AcceptClock),new Peer(false)).Error);
        Assert.Null(Send(Operation.AcceptClock).Error);
        Open();
        Assert.True(Read().Data.Paused);
        Assert.False(Read().ClockHold);
    }
    [Fact]
    public void StaleTemporaryBackupsAreRemoved()
    {
        var tmp=Path.Combine(folder,"snapshot-20270101-000000-000.bak.tmp");
        File.WriteAllText(tmp,"unfinished");
        db.CleanTemporary();
        Assert.False(File.Exists(tmp));
    }

    [Fact]
    public async Task RestoreRequiresPauseOperatorAndValidSnapshot()
    {
        Ready();
        await db.BackupAsync(clock.Now);
        string name=Assert.Single(db.Snapshots());
        Response Restore(string path,bool admin=true)=>engine.Handle(new(Operation.Restore){Version=db.Current.Version,BackupName=path},new Peer(admin));
        Assert.NotNull(Restore(name).Error);
        Send(Operation.Pause);
        Assert.NotNull(Restore(name,false).Error);
        Assert.NotNull(Restore("..\\"+name).Error);
        var invalid="snapshot-20270101-121212-345.bak";
        File.WriteAllText(Path.Combine(folder,invalid),"bad");
        Assert.NotNull(Restore(invalid).Error);
        Assert.Single(Read().Data.Rules);
        Send(Operation.Save,[]);
        Assert.Null(Restore(name).Error);
        Assert.Single(Read().Data.Rules);
        Assert.True(Read().Data.Paused);
    }

    [Fact]
    public async Task CorruptedStartupIsReadableAndRecoverable()
    {
        Ready();
        await db.BackupAsync(clock.Now);
        var name=Assert.Single(db.Snapshots());
        await engine.DisposeAsync();db.Dispose();
        File.WriteAllText(Path.Combine(folder,"state.db"),"damaged");
        db=new Store(folder,true,clock.Now,Uptime(),true);
        engine=new(db,true,new SandboxRegistrar(),clock,Uptime,(_,_)=>throw new InvalidOperationException());
        Assert.Equal("NeedsOperator",Read().Diagnostics!.Mode);
        Assert.NotNull(Send(Operation.Resume).Error);
        Assert.Null(engine.Handle(new(Operation.Restore){BackupName=name,Version=Read().Data.Version},op).Error);
        Assert.True(Read().Data.Paused);
        Assert.Single(Read().Data.Rules);
    }
}
