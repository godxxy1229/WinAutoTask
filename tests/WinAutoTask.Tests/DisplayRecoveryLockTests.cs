using Microsoft.Data.Sqlite;
using WinAutoTask.Core;
using WinAutoTask.Service;
using Xunit;

namespace WinAutoTask.Tests;

// Display recovery while another process holds the database. The clocks, the tray session and the executor are fakes.
public sealed partial class EngineTests
{
    // Holds the write lock like a second program. A blocked write gives up after one second.
    sealed class BusyStore : IDisposable
    {
        readonly SqliteConnection peer;
        readonly SqliteTransaction write;
        public BusyStore(string folder)
        {
            peer = new(new SqliteConnectionStringBuilder { DataSource = Path.Combine(folder, "state.db"), Pooling = false }.ToString());
            peer.Open();
            write = peer.BeginTransaction(deferred: false);
        }
        public void Dispose() { write.Dispose(); peer.Dispose(); }
    }
    // Starts a storage wait without the delay of a real lock. The next probe is 200 ms of awake time away.
    void Contend() => engine.StorageError(new SqliteException("test", 5));
    void SleepWhileContended(int ms = 90000)
    {
        Contend();
        Step(ms, true);
        Assert.Equal("Recovering", Read().Diagnostics!.Mode);
    }
    // Ends the wait one second after the wake and returns the jobs once the recovery delay is over.
    Dispatch[] JobsAfterWait()
    {
        Step(1000);
        Pulse();
        Step(2100);
        return Pulse().Jobs!;
    }
    Entry[] Recovered() => Read().History.Where(e => e.DisplayRecovery).ToArray();

    [Fact]
    public void StoreLockedOnWakeDelaysOnlyTheDisplayRecovery()
    {
        Open(false);
        ConfigureDisplay(Display, r with { Id = Guid.NewGuid(), Warn = false });
        using (new BusyStore(folder))
        {
            clock.Now = clock.Now.AddMilliseconds(90000);
            engine.SafeTick();
            Assert.Equal("Recovering", Read().Diagnostics!.Mode);
        }
        Step(1000);
        Assert.Equal("Normal", Read().Diagnostics!.Mode);
        Assert.Empty(Pulse().Jobs!);
        Step(2100);
        var job = Assert.Single(Pulse().Jobs!);
        Assert.Equal(ActionKind.MonitorOn, job.Rule.Action);
        Answer(job);
        // Neither time nor another storage wait repeats it.
        Step(3000);
        Assert.Empty(Pulse().Jobs!);
        Contend();
        Assert.Empty(JobsAfterWait());
        Assert.Single(Recovered());
        Assert.Equal(2, Read().History.Count(e => e.Status == Outcome.Skipped));
        Assert.Equal(0, calls);
    }

    [Fact]
    public void WaitAfterTheWakeKeepsAPlannedRecovery()
    {
        Open(false);
        ConfigureDisplay(Display);
        Step(90000, true);
        Contend();
        Answer(Assert.Single(JobsAfterWait()));
        Assert.Single(Recovered());
    }

    [Theory]
    [InlineData(60000, 1)]
    [InlineData(95000, 0)]
    public void StorageWaitCannotExtendTheRecoveryWindow(int wait, int expected)
    {
        Open(false);
        ConfigureDisplay(Display);
        SleepWhileContended();
        Step(wait);
        Pulse(); Step(100);
        Assert.Equal(expected, Pulse().Jobs!.Length);
        Assert.Equal("Normal", Read().Diagnostics!.Mode);
    }

    [Theory]
    [InlineData(0, -30000, false)]
    [InlineData(0, 500, true)]
    [InlineData(5000, -4000, true)] // The first tick came late. This input woke the PC.
    public void InputSinceTheOriginalWakeVetoesDisplayOffAfterAStorageWait(int late, int input, bool veto)
    {
        Open(false);
        ConfigureDisplay(Display with { Action = ActionKind.MonitorOff });
        Contend();
        active += late;
        clock.Now = clock.Now.AddMilliseconds(late);
        Step(90000, true);
        long woke = Uptime(), last = woke + input;
        Step(1000);
        PulseWithInput(last);
        Step(2100);
        var jobs = PulseWithInput(last).Jobs!;
        if (veto)
        {
            Assert.Empty(jobs);
            Assert.Equal(AgentMessages.KeepDisplay, Assert.Single(Recovered()).Reason);
        }
        else Assert.Equal(woke - 2000, Assert.Single(jobs).NoInputSince);
        Assert.Equal(0, calls);
    }

    [Fact]
    public void DisplayCommandMissedDuringTheWaitReplacesTheOlderState()
    {
        Open(false);
        // Due two seconds after the wake at 09:01:29.
        var later = Display with { Id = Guid.NewGuid(), Action = ActionKind.MonitorOff, Time = new(9, 1, 31) };
        ConfigureDisplay(Display, later);
        SleepWhileContended();
        Step(3000);
        Pulse(); Step(3000);
        Assert.Empty(Pulse().Jobs!);
        Assert.Empty(Recovered());
        Assert.Equal(Outcome.Skipped, Assert.Single(Read().History, e => e.Id == later.Id).Status);
    }

    [Fact]
    public void AfterBootCommandThatHitsTheLockReplacesTheOlderState()
    {
        Open(false);
        // Due 542 minutes after the boot at midnight, while the recovery still waits for a session.
        ConfigureDisplay(Display, Display with { Id = Guid.NewGuid(), Action = ActionKind.MonitorOff, Trigger = Trigger.AfterBoot, Minutes = 542 });
        Step(90000, true);
        using (new BusyStore(folder))
        {
            clock.Now = clock.Now.AddMilliseconds(31000);
            active += 31000;
            engine.SafeTick();
            Assert.Equal("Recovering", Read().Diagnostics!.Mode);
        }
        Assert.Empty(JobsAfterWait());
        Assert.Empty(Recovered());
    }

    [Theory]
    [InlineData("none")]
    [InlineData("not opted in")]
    [InlineData("skipped")]
    [InlineData("paused")]
    [InlineData("stop refused")]
    [InlineData("skip refused")]
    [InlineData("revocation refused")]
    [InlineData("revoked")]
    [InlineData("monitor only")]
    [InlineData("clock changed")]
    public void StorageWaitDoesNotBypassRecoveryGates(string gate)
    {
        Open(false);
        Assert.Null(Approve(Lobby).Error);
        var rule = Display with { Display = Lobby, SkipUntil = gate == "skipped" ? clock.Now.AddMinutes(1) : null };
        if (gate == "not opted in") { Send(Operation.Save, [rule]); Send(Operation.Resume); }
        else ConfigureDisplay(rule);
        Response Revoke() => engine.Handle(new(Operation.RevokeDisplay)
        { Version = db.Current.Version, DisplayId = DisplayTargets.ClearScreens }, op);
        SleepWhileContended();
        switch (gate)
        {
            case "paused": Assert.NotNull(Send(Operation.Pause).Error); break;
            case "stop refused": Assert.NotNull(Send(Operation.Pause, until: clock.Now).Error); break;
            case "skip refused": Assert.NotNull(Send(Operation.Save, [rule with { SkipUntil = clock.Now }]).Error); break;
            case "revocation refused": Assert.NotNull(Revoke().Error); break;
            case "monitor only": engine.StartRecovery(3, false); break;
            case "clock changed": clock.Now = clock.Now.AddSeconds(-30); boot = boot.AddSeconds(-30); break;
        }
        Step(1000);
        Assert.False(Read().ClockHold);
        if (gate == "revoked") Assert.Null(Revoke().Error);
        Pulse(); Step(2100);
        Assert.Equal(gate == "none" ? 1 : 0, Pulse().Jobs!.Length);
        Assert.Equal(gate == "paused", db.Current.Paused);
        if (gate == "paused") Assert.Null(Send(Operation.Resume).Error);
        Step(1000);
        Assert.Empty(Pulse().Jobs!);
        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OperatorActionThatHitsTheLockStillCancelsTheRecovery(bool hotkey)
    {
        Open(false);
        var key = HotkeyRule with { Id = Guid.NewGuid(), Action = ActionKind.MonitorOff };
        ConfigureDisplay(Display, key);
        Step(90000, true);
        Pulse();
        using (new BusyStore(folder))
            engine.StorageError(Assert.Throws<SqliteException>(() => hotkey
                ? PressKeys(new HotkeyPress(key.Id, db.Current.Rules[1].Revision))
                : Send(Operation.Save, [Display with { Time = new(22, 0) }, key])));
        Assert.Empty(JobsAfterWait());
        Assert.Empty(Recovered());
        Assert.Equal(Display.Time, db.Current.Rules[0].Time);
    }

    [Theory]
    [InlineData(1500, true)]   // A slow write.
    [InlineData(90000, false)] // The PC suspends during a write.
    public async Task TimeSpentInsideTheStorageRecoveryKeepsTheDisplayRecovery(int spent, bool awake)
    {
        Open(false);
        await engine.DisposeAsync();
        var running = new TaskCompletionSource();
        engine = new(db, false, new SandboxRegistrar(), clock, Uptime, async (_, ct) =>
        {
            // The storage recovery cancels this job after it has read the time and before its last write.
            ct.Register(() => { clock.Now = clock.Now.AddMilliseconds(spent); if (awake) active += spent; });
            running.SetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return Result.Ok("fake");
        }, null, () => active);
        ConfigureDisplay(Display with { Time = new(9, 0, 1) }, r with { Id = Guid.NewGuid(), Action = ActionKind.SyncTime });
        Step(1000);
        await running.Task;
        if (awake) SleepWhileContended(); else Contend();
        Step(1000);
        Pulse(); Step(3100);
        Assert.Equal(ActionKind.MonitorOn, Assert.Single(Pulse().Jobs!).Rule.Action);
    }

    async Task StopService(bool reboot)
    {
        await engine.DisposeAsync();
        db.Dispose();
        clock.Now = clock.Now.AddMinutes(2);
        if (reboot) boot = clock.Now.AddSeconds(-20);
    }
    void StartService() => engine = new(db, false, new SandboxRegistrar(), clock, Uptime,
        (_, _) => throw new InvalidOperationException(), null, () => active);

    [Theory]
    [InlineData(true, 1000, 1)]
    [InlineData(false, 1000, 0)]  // Only the service restarted.
    [InlineData(true, 95000, 0)]  // The store opened after the recovery window.
    public async Task LockedStartupRecoversOnlyAConfirmedBoot(bool reboot, int wait, int expected)
    {
        ConfigureDisplay(Display);
        await StopService(reboot);
        using (new BusyStore(folder))
        {
            db = new Store(folder, false, clock.Now, Uptime(), true);
            Assert.True(db.RetryOpen);
            StartService();
            Assert.Equal("Recovering", Read().Diagnostics!.Mode);
        }
        Step(wait);
        Assert.Equal("Normal", Read().Diagnostics!.Mode);
        Pulse(); Step(2100);
        var jobs = Pulse().Jobs!;
        Assert.Equal(expected, jobs.Length);
        foreach (var job in jobs) Answer(job);
        Contend();
        Assert.Empty(JobsAfterWait());
        Assert.Equal(expected, Recovered().Length);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FailedOpenThatAlreadyRecordedTheBootDoesNotHideIt(bool reboot)
    {
        ConfigureDisplay(Display);
        await StopService(reboot);
        using (new FileStream(Path.Combine(folder, "paused"), FileMode.CreateNew, FileAccess.ReadWrite,
            FileShare.None, 8, FileOptions.DeleteOnClose))
        {
            db = new Store(folder, false, clock.Now, Uptime(), true);
            Assert.True(db.RetryOpen);
            StartService();
        }
        Assert.Equal(reboot ? 1 : 0, JobsAfterWait().Length);
        Assert.False(db.NewBoot);
        Assert.False(db.Uncertain);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LockBetweenTheOpenAndTheFirstWriteKeepsTheStartupRecovery(bool reboot)
    {
        ConfigureDisplay(Display);
        await StopService(reboot);
        db = new Store(folder, false, clock.Now, Uptime(), true);
        using (new BusyStore(folder)) StartService();
        Assert.Equal("Recovering", Read().Diagnostics!.Mode);
        Assert.Equal(reboot ? 1 : 0, JobsAfterWait().Length);
    }
}
