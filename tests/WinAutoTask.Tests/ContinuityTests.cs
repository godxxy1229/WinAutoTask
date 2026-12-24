using Microsoft.Data.Sqlite;
using WinAutoTask.Core;
using WinAutoTask.Service;
using Xunit;

namespace WinAutoTask.Tests;

public sealed partial class EngineTests
{
    [Fact]
    public async Task ATemporaryExclusiveFileLockAtStartupIsRetried()
    {
        Ready();
        await engine.DisposeAsync();
        db.Dispose();
        using (File.Open(Path.Combine(folder,"state.db"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            db=new Store(folder,true,clock.Now,Uptime(),true);
            engine=new(db,true,new SandboxRegistrar(),clock,Uptime,(_,_)=>throw new InvalidOperationException(),null,()=>active);
            Assert.Equal("Recovering",Read().Diagnostics!.Mode);
            Assert.NotNull(Send(Operation.Backup).Error);
        }
        Step(1500);
        Assert.Equal("Normal",Read().Diagnostics!.Mode);
        Assert.Equal(r.Id, Assert.Single(Read().Data.Rules).Id);
        Assert.Equal(Outcome.Skipped,Assert.Single(Read().History).Status);
    }

    [Theory]
    [InlineData(9)]
    [InlineData(32)]
    [InlineData(256)]
    public async Task LeapWhileStoppedCannotArchiveTheUpcomingSlot(int count)
    {
        var rules=Enumerable.Range(0,count).Select(i=>r with {Id=Guid.NewGuid(), Name="note "+i,
            Action=ActionKind.Notice,Value="demo",Time=r.Time.Add(TimeSpan.FromSeconds(i))}).ToArray();
        Assert.Null(Send(Operation.Save,rules).Error);
        Assert.Null(Send(Operation.Resume).Error);
        await db.BackupAsync(clock.Now);
        string original=Assert.Single(db.Snapshots());
        var initial=clock.Now;
        long mono=Uptime();
        async Task RestartAt(DateTimeOffset at)
        {
            await engine.DisposeAsync(); db.Dispose();
            clock.Now=at; mono+=2000;
            db=new Store(folder,true,clock.Now,mono,true);
            engine=new(db,true,new SandboxRegistrar(),clock,()=>mono,(_,_)=>throw new InvalidOperationException(),null,()=>mono);
        }
        await RestartAt(initial.AddDays(30));
        Assert.True(Read().ClockHold);
        mono+=360000; Step(360000);
        Assert.Empty(Read().History);
        await RestartAt(initial);
        Assert.Equal(original,Assert.Single(db.Snapshots()));
        Assert.Null(Send(Operation.AcceptClock).Error);
        Assert.Null(Send(Operation.Resume).Error);
        mono+=1000; Step(1000);
        Assert.Equal(Outcome.Success,Assert.Single(Read().History).Status);
    }

    [Fact]
    public void LockedConsoleIsDistinguishedFromMissingTray()
    {
        Open(false);
        Assert.False(Read().AgentOnline);
        Assert.Null(engine.Handle(new(Operation.Pulse) { Session=new(1, true, 0, "epoch", "") }, console).Error);
        var locked=Read();
        Assert.True(locked.AgentOnline);
        Assert.True(locked.AgentLocked);
        Step(5000);
        Assert.False(Read().AgentLocked);
        Assert.False(Read().AgentOnline);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingLiveFileNeverReplacesTheRemainingSnapshot(bool zeroBytes)
    {
        Ready();
        await db.BackupAsync(clock.Now);
        var file = Assert.Single(db.Snapshots());
        var bytes = File.ReadAllBytes(Path.Combine(folder, file));
        await engine.DisposeAsync();
        db.Dispose();
        var live = Path.Combine(folder, "state.db");
        if (zeroBytes) File.WriteAllBytes(live, []); else File.Delete(live);
        for (int i = 0; i < 2; i++)
        {
            if (i != 0) { await engine.DisposeAsync(); db.Dispose(); }
            db = new Store(folder, true, clock.Now, Uptime(), true);
            engine = new(db, true, new SandboxRegistrar(), clock, Uptime, (_,_) => throw new InvalidOperationException());
            Assert.Equal("NeedsOperator", Read().Diagnostics!.Mode);
            Assert.Equal(1, Read().Diagnostics!.BackupRuleCount);
            Assert.NotNull(Send(Operation.Backup).Error);
            Assert.NotNull(Send(Operation.Replace, [r]).Error);
            Step(305000);
            Step(86400000);
            Assert.Equal(file, Assert.Single(db.Snapshots()));
            Assert.Equal(bytes, File.ReadAllBytes(Path.Combine(folder, file)));
            Assert.Equal(zeroBytes, File.Exists(live));
        }
        Assert.Null(engine.Handle(new(Operation.Restore) { BackupName=file, Version=Read().Data.Version },op).Error);
        var state = Read().Data;
        Assert.True(state.Paused);
        Assert.Empty(state.VerifiedDisplays);
        Assert.Equal(r.Id,Assert.Single(state.Rules).Id);
    }

    [Theory]
    [InlineData(3, false)]
    [InlineData(30, true)]
    public async Task WallTimeLeapCannotConsumeRealDeadlinesOrExpireHistory(int days, bool restart)
    {
        await engine.DisposeAsync();
        var initial = clock.Now;
        long mono = 3600000;
        Coordinator New() => new(db, true, new SandboxRegistrar(), clock, () => mono,
            (_,_) => throw new InvalidOperationException(), null, () => mono);
        engine = New();
        // A jump spans more than 500 occurrences. The virtual uptime advances independently.
        var rules = Enumerable.Range(0, 180).Select(i => r with {
            Id=Guid.NewGuid(), Name="note "+i, Time=new TimeOnly(9,0).Add(TimeSpan.FromSeconds(i)),
            Action=ActionKind.Notice, Value="test" }).ToArray();
        Assert.Null(Send(Operation.Save, rules).Error);
        Assert.Null(Send(Operation.Resume).Error);
        void Tick(DateTimeOffset at) { mono+=1000; clock.Now=at; engine.Tick(); }
        Tick(initial.AddSeconds(1));
        Assert.Equal(Outcome.Success,Assert.Single(Read().History).Status);
        await db.BackupAsync(clock.Now);
        var copy = Assert.Single(db.Snapshots());
        Tick(initial.AddDays(days));
        Assert.True(Read().ClockHold);
        Assert.NotNull(Send(Operation.Backup).Error);
        if (restart)
        {
            await engine.DisposeAsync(); db.Dispose();
            db=new Store(folder,true,clock.Now,mono,true);
            engine=New();
            Assert.True(Read().ClockHold);
        }
        Tick(initial.AddSeconds(2));
        Assert.True(Read().ClockHold);
        Assert.Equal(copy,Assert.Single(db.Snapshots()));
        Assert.Null(Send(Operation.AcceptClock).Error);
        Assert.True(Read().Data.Paused);
        Assert.Single(Read().History, row=>row.Status==Outcome.Success);
        Assert.Equal(Outcome.Skipped,Assert.Single(Read().History, row=>row.Id==rules[1].Id).Status);
        Assert.Null(Send(Operation.Resume).Error);
        Tick(initial.AddSeconds(3));
        Tick(initial.AddSeconds(3));
        Assert.Equal(Outcome.Success,Assert.Single(Read().History, row=>row.Id==rules[2].Id).Status);
        mono+=86400000;
        clock.Now=clock.Now.AddDays(1);
        engine.Tick();
        // Maintenance waits until the last of today's schedules has passed.
        mono+=600000;
        clock.Now=clock.Now.AddMinutes(10);
        engine.Tick();
        await engine.DisposeAsync();
        Assert.NotEqual(copy,Assert.Single(db.Snapshots()));
    }
    [Fact]
    public void ClockAcceptancePreservesDeliveredAndUserExcludedSlots()
    {
        var now=clock.Now;
        var slots=Planner.Next(r,now,TimeZoneInfo.Utc,4).ToArray();
        Assert.True(db.Claim(slots[0],now));
        db.Finish(slots[0],Result.Ok("done"),now);
        db.SkipBatch([slots[1]],now,"서비스 또는 시계 공백");
        Assert.True(db.Claim(slots[2],now));
        db.Finish(slots[2],Result.Unknown("timeout"),now);
        db.SkipBatch([slots[3]],now,"전체 일시 중지");
        db.ResetClock(now);
        Assert.False(db.Claim(slots[0],now));
        Assert.True(db.Claim(slots[1],now));
        Assert.False(db.Claim(slots[2],now));
        Assert.False(db.Claim(slots[3],now));
    }
    [Fact]
    public void ContentionWhenWakingFromSleepDoesNotTriggerClockReview()
    {
        Ready();
        using var peer = new SqliteConnection(new SqliteConnectionStringBuilder {
            DataSource=Path.Combine(folder,"state.db"), Pooling=false }.ToString());
        peer.Open();
        using (var write = peer.BeginTransaction(deferred:false))
        {
            clock.Now = clock.Now.AddHours(8);
            engine.SafeTick();
            Assert.Equal("Recovering",Read().Diagnostics!.Mode);
            write.Rollback();
        }
        Step(2000);
        Assert.False(Read().ClockHold);
        Assert.Equal(Outcome.Skipped,Assert.Single(Read().History).Status);
        Assert.Equal("Normal",Read().Diagnostics!.Mode);
    }

    [Fact]
    public async Task LeapDuringLowDiskProtectionStillRequiresReview()
    {
        await engine.DisposeAsync();
        engine = new(db, true, new SandboxRegistrar(), clock, () => active,
            (_,_) => throw new InvalidOperationException(), null, () => active);
        Ready();
        engine.DiskStatus(0);
        clock.Now=clock.Now.AddDays(30);
        engine.DiskStatus(long.MaxValue);
        Step(6000);
        Assert.True(Read().ClockHold);
        Assert.Empty(db.Snapshots());
        Assert.Empty(Read().History);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BusyWriterDuringPauseRecoversWithoutRestart(bool timed)
    {
        Ready();
        DateTimeOffset? until=timed?clock.Now.AddHours(1):null;
        using(var peer=new SqliteConnection(new SqliteConnectionStringBuilder {
            DataSource=Path.Combine(folder,"state.db"),Pooling=false }.ToString()))
        {
            peer.Open();
            using var write=peer.BeginTransaction(deferred:false);
            var e=Assert.Throws<SqliteException>(()=>Send(Operation.Pause,until:until));
            engine.StorageError(e);
            Assert.NotNull(Send(Operation.Pause,until:until).Error);
            Assert.Equal("Recovering",Read().Diagnostics!.Mode);
            Assert.True(Read().Data.Paused);
            write.Rollback();
        }
        Step(2000);
        Assert.Equal("Normal",Read().Diagnostics!.Mode);
        Assert.True(Read().Data.Paused);
        Assert.Equal(until,Read().Data.Until);
        Assert.True(db.Probe());
        Assert.Null(Send(Operation.Resume).Error);
        Assert.Equal(0,calls);
    }
}
