using WinAutoTask.Core;
using WinAutoTask.Service;
using Xunit;

namespace WinAutoTask.Tests;

public sealed partial class EngineTests
{
    [Fact]
    public async Task DisplayProfileRunsThroughFourHundredDaysOfTicksAndCalendarOverrides()
    {
        // Jump between consecutive deadlines on a monotonic virtual clock. Exercise
        // actual claims, finishes, daily background maintenance and the read model.
        var start = clock.Now;
        string holidays = "2027-01-01,2027-12-25,2028-01-01";
        Schedule[] rules = [.. Enumerable.Range(0, 9).Select(i => Display with
        {
            Id = Guid.NewGuid(), Time = new TimeOnly(9 + i, 0),
            Action = i == 0 ? ActionKind.MonitorOn : ActionKind.MonitorOff,
            Dates = holidays, SkipUntil = i == 1 ? start.AddDays(3) : null
        })];
        Assert.Null(Send(Operation.Save, rules).Error);
        Assert.Null(Send(Operation.Resume).Error);
        int executed = 0, skipped = 0;
        for (int d = 0; d < 400; d++)
        {
            foreach (var rule in rules)
            {
                var due = start.AddDays(d).Date.Add(rule.Time.ToTimeSpan());
                var target = new DateTimeOffset(due, TimeSpan.Zero);
                Step(checked((int)(target - clock.Now).TotalMilliseconds));
            }
            var view = Read();
            var rows = view.History.Where(e => e.Due.Date == clock.Now.Date).ToArray();
            Assert.Equal(9, rows.Length);
            Assert.Equal(9, rows.DistinctBy(e => e.Id).Count());
            Assert.Equal(new Incidents(0, 0, 0), view.Attention);
            skipped += rows.Count(e => e.Intentional);
            executed += rows.Count(e => e.Status == Outcome.Success);
        }
        Assert.Equal(29, skipped); // 3 holidays x 9, plus 2 extra skipped slots
        Assert.Equal(400 * 9 - skipped, executed);
        Assert.Equal(0, calls);
        await engine.DisposeAsync();
        await db.BackupAsync(clock.Now, true);
        Assert.Single(db.Snapshots());
        Assert.Equal(0, CountIn("edits"));
        Assert.InRange(CountIn("runs"), 63L, 72L);
        Assert.Equal(3600L, CountIn("archive") + CountIn("runs"));
    }

    [Fact]
    public void ReplyCacheRetainsTheNewestRequestAcrossSeveralRotations()
    {
        for(int i=0;i<300;i++)
        {
            var pause=new Request(Operation.Pause);
            Assert.Null(engine.Handle(pause,op).Error);
            long version=db.Current.Version;
            Assert.Null(engine.Handle(pause,op).Error);
            Assert.Equal(version,db.Current.Version);
        }
    }

    [Fact]
    public void EarlyNoticesKeepOnlyTheLatestDistinctSlots()
    {
        var recent = new RecentSet<int>(1024);
        for(int i=0;i<4096;i++)
        {
            Assert.True(recent.Add(i));
            Assert.False(recent.Add(i));
        }
        Assert.Equal(1024,recent.Count);
        Assert.False(recent.Contains(3071));
        Assert.True(recent.Contains(3072));
        recent.Clear();
        Assert.True(recent.Add(4095));
    }

    [Fact]
    public void ClientFailuresDoNotUseTheFatalListenerBudget()
    {
        int n=0;
        for(int i=0;i<50;i++)n=PipeFaults.CountFailures(n,PipeFault.Client);
        Assert.Equal(0,n);
        for(int i=0;i<12;i++)n=PipeFaults.CountFailures(n,PipeFault.Dead);
        Assert.Equal(PipeFaults.MaxConsecutiveFailures,n);
    }

    [Fact]
    public void HistoryWriteFailureRequestsRestrictedStartup()
    {
        var history = new RestartHistory(folder);
        string file = Path.Combine(folder,"failures");
        File.WriteAllText(file,"");
        File.SetAttributes(file,FileAttributes.ReadOnly);
        try { Assert.Equal(3,history.BeginSafely(clock.Now,Uptime())); }
        finally { File.SetAttributes(file,FileAttributes.Normal); }
    }

    [Fact]
    public async Task StartupRetriesSharingViolationWithoutOverridingManualPause()
    {
        Ready(); Assert.Null(Send(Operation.Pause).Error);
        await engine.DisposeAsync();
        db.Dispose();
        using(var other=File.Open(Path.Combine(folder,"paused"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            db=new Store(folder,true,clock.Now,Uptime(),true);
            Assert.True(db.RetryOpen);
            engine=new(db,true,new SandboxRegistrar(),clock,Uptime,(_,_)=>throw new InvalidOperationException(),null,()=>active);
            Assert.Equal("Recovering",Read().Diagnostics!.Mode);
        }
        Step(1600);
        Assert.True(Read().Data.Paused);
        Assert.Single(Read().Data.Rules);
        Assert.Equal("Normal",Read().Diagnostics!.Mode);
    }
}
