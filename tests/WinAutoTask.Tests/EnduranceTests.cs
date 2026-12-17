using WinAutoTask.Core;
using WinAutoTask.Service;
using Xunit;

namespace WinAutoTask.Tests;

public sealed partial class EngineTests
{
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
