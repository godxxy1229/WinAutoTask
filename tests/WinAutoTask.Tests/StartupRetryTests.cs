using Microsoft.Data.Sqlite;
using WinAutoTask.Core;
using WinAutoTask.Service;
using Xunit;

namespace WinAutoTask.Tests;

public sealed partial class EngineTests
{
    [Theory]
    [InlineData(5, true)]
    [InlineData(6, true)]
    [InlineData(10, true)]
    [InlineData(14, true)]
    [InlineData(11, false)]
    [InlineData(26, false)]
    [InlineData(8, false)]
    public void OnlyRecognizedSqliteAccessFailuresGetOpenRetries(int code, bool retry)
    {
        var error = new SqliteException("test", code);
        Assert.Equal(retry, StorageErrors.RetryOpen(error));
        Assert.Equal(code is 10 or 14, StorageErrors.OpenIo(error));
    }

    async Task StartBehindFileLock(int failures = 0, int extraProbes = 0)
    {
        await engine.DisposeAsync();
        db.Dispose();
        using var held = File.Open(Path.Combine(folder, "state.db"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        db = new Store(folder, true, clock.Now, Uptime(), diagnostic: true);
        engine = new(db, true, new SandboxRegistrar(), clock, Uptime, (_, _) => throw new InvalidOperationException(),
            null, () => active, failures);
        foreach (int ms in new[] { 1000, 5000, 5000, 5000, 60_000, 120_000, 240_000, 300_000 }.Take(4 + extraProbes))
            Step(ms);
        Assert.True(db.RetryOpen);
        Assert.Equal("Recovering", Read().Diagnostics!.Mode);
        Assert.False(Read().Diagnostics!.CanRestore);
        Assert.NotNull(engine.Handle(new(Operation.Health), op).Error);
        Assert.NotNull(Send(Operation.Resume).Error);
    }

    [Theory]
    [InlineData(0, 60_000)]
    [InlineData(1, 120_000)]
    [InlineData(2, 240_000)]
    [InlineData(3, 300_000)]
    [InlineData(4, 300_000)]
    public async Task LongStartupLockRecoversOnPacedProbeWithoutReplayingMissedWork(int extraProbes, int delay)
    {
        var input = r with { Id = Guid.NewGuid(), Action = ActionKind.Keys, Value = "Ctrl.C", Time = new(9, 1, 14) };
        Assert.Null(Send(Operation.Save, [r, input]).Error);
        Assert.Null(Send(Operation.Resume).Error);
        await StartBehindFileLock(extraProbes: extraProbes);
        Step(delay - 1);
        Assert.True(db.Unavailable);
        Step(1);
        Assert.Null(engine.Handle(new(Operation.Health), op).Error);
        var view = Read();
        Assert.Equal("Normal", view.Diagnostics!.Mode);
        Assert.False(view.Data.Paused);
        Assert.False(db.RetryOpen);
        Assert.Equal(new[] { r.Id, input.Id }, view.Data.Rules.Select(x => x.Id));
        Assert.Equal(2, view.History.Length);
        Assert.All(view.History, entry => Assert.Equal(Outcome.Skipped, entry.Status));
        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 3)]
    public async Task DelayedOpenPreservesPauseOrMonitorRestriction(bool paused, int failures)
    {
        Ready();
        if (paused) Assert.Null(Send(Operation.Pause).Error);
        await StartBehindFileLock(failures);
        Step(60_000);
        var view = Read();
        Assert.Equal(paused, view.Data.Paused);
        Assert.Null(view.Data.Until);
        Assert.Equal(paused ? "Normal" : "MonitorOnly", view.Diagnostics!.Mode);
        Assert.Equal(failures >= 3, db.Limited);
        Assert.Equal(Outcome.Skipped, Assert.Single(view.History).Status);
    }

    [Fact]
    public async Task BootPowerDeadlineOneSecondBeforeUnlockIsNotDispatched()
    {
        boot = boot.AddSeconds(14);
        Assert.Null(Send(Operation.Save, [r with { Trigger = Trigger.AfterBoot, Minutes = 541 }]).Error);
        Assert.Null(Send(Operation.Resume).Error);
        await StartBehindFileLock();
        Step(60_000);
        Assert.Equal(541 * 60_000L + 1000, Uptime());
        Assert.Equal(Outcome.Skipped, Assert.Single(Read().History).Status);
    }

    [Fact]
    public async Task ClockReviewPersistedBeforeTheLockStillBlocksRecovery()
    {
        Ready();
        db.RequireClockReview();
        await StartBehindFileLock();
        Step(60_000);
        Assert.False(db.Unavailable);
        Assert.True(Read().ClockHold);
        Assert.Equal("NeedsOperator", Read().Diagnostics!.Mode);
        Assert.NotNull(Send(Operation.Resume).Error);
        Assert.Empty(Read().History);
    }

    [Fact]
    public async Task PauseDuringStartupWaitWinsOverExpiredTimedResume()
    {
        Ready();
        Assert.Null(Send(Operation.Pause, until: clock.Now.AddSeconds(10)).Error);
        await StartBehindFileLock();
        Send(Operation.Pause);
        Step(60_000);
        Assert.False(db.Unavailable);
        Assert.True(db.Current.Paused);
        Assert.Null(db.Current.Until);
        Open();
        Assert.True(db.Current.Paused);
        Assert.Null(db.Current.Until);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("empty")]
    [InlineData("damaged")]
    [InlineData("newer")]
    public async Task RetryNeverInitializesAnInvalidProfile(string change)
    {
        Ready();
        await StartBehindFileLock();
        var path = Path.Combine(folder, "state.db");
        switch (change)
        {
            case "missing": File.Delete(path); break;
            case "empty": File.WriteAllBytes(path, []); break;
            case "damaged": File.WriteAllText(path, "damaged"); break;
            case "newer":
                using (var writer = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
                {
                    writer.Open();
                    using var cmd = writer.CreateCommand();
                    cmd.CommandText = "PRAGMA user_version=2";
                    cmd.ExecuteNonQuery();
                }
                break;
        }
        Step(60_000);
        Assert.False(db.RetryOpen);
        Assert.True(db.Unavailable);
        Assert.Equal("NeedsOperator", Read().Diagnostics!.Mode);
        Assert.NotNull(Send(Operation.Resume).Error);
        Step(600_000);
        Assert.True(db.Unavailable);
        if (change == "missing") Assert.False(File.Exists(path));
        if (change == "empty") Assert.Equal(0, new FileInfo(path).Length);
        if (change == "damaged") Assert.Equal("damaged", File.ReadAllText(path));
    }

    [Fact]
    public async Task CorruptionFoundAfterUnlockAllowsOnlyExplicitPausedRestore()
    {
        Ready();
        await db.BackupAsync(clock.Now);
        string backup = Assert.Single(db.Snapshots());
        await StartBehindFileLock();
        File.WriteAllText(Path.Combine(folder, "state.db"), "damaged");
        Step(60_000);
        var view = Read();
        Assert.Equal("NeedsOperator", view.Diagnostics!.Mode);
        Assert.True(view.Diagnostics.CanRestore);
        Assert.Null(engine.Handle(new(Operation.Restore) { BackupName = backup, Version = view.Data.Version }, op).Error);
        Step(600_000);
        Assert.True(db.Current.Paused);
        Assert.Null(db.Current.Until);
        Assert.Equal(r.Id, Assert.Single(db.Current.Rules).Id);
    }

    [Theory]
    [InlineData("failures", FileShare.Read)]
    [InlineData("failures", FileShare.None)]
    [InlineData("watchdog-restart", FileShare.Read)]
    [InlineData("watchdog-restart", FileShare.None)]
    [InlineData("running", FileShare.Read)]
    [InlineData("running", FileShare.None)]
    public void RestartHistoryRetriesOnlyTheBlockedOperation(string name, FileShare sharing)
    {
        var failures = Path.Combine(folder, "failures");
        var watchdog = Path.Combine(folder, "watchdog-restart");
        File.WriteAllText(failures, "");
        var stamp = clock.Now.ToUnixTimeSeconds().ToString();
        File.WriteAllText(watchdog, stamp);
        File.WriteAllText(Path.Combine(folder, "running"), stamp);
        using var held = File.Open(Path.Combine(folder, name), FileMode.Open, FileAccess.Read, sharing);
        List<int> waits = [];
        var history = new RestartHistory(folder, ms => { waits.Add(ms); held.Dispose(); });
        Assert.Equal(1, history.BeginSafely(clock.Now, Uptime()));
        Assert.False(history.Unavailable);
        Assert.Equal(40, Assert.Single(waits));
        Assert.Equal(stamp, Assert.Single(File.ReadAllLines(failures)));
        Assert.False(File.Exists(watchdog));
    }

    [Fact]
    public void RestartHistoryPersistentWriteLockStillRestrictsAfterBoundedRetries()
    {
        var path = Path.Combine(folder, "failures");
        File.WriteAllText(path, "");
        using var held = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        List<int> waits = [];
        var history = new RestartHistory(folder, waits.Add);
        Assert.Equal(3, history.BeginSafely(clock.Now, Uptime()));
        Assert.True(history.Unavailable);
        Assert.Equal(new[] { 40, 80, 160 }, waits);
    }

    sealed class RetryRegistrar : IRegistrar
    {
        public volatile bool Fail = true;
        public volatile bool LastPaused;
        int count;
        public Registration Apply(State state)
        {
            LastPaused = state.Paused;
            return new(Fail ? ["test"] : [], Interlocked.Increment(ref count));
        }
    }

    async Task<RetryRegistrar> StartFailingRegistrar()
    {
        await engine.DisposeAsync();
        db.Dispose();
        return OpenWithFailingRegistrar();
    }

    RetryRegistrar OpenWithFailingRegistrar()
    {
        db = new Store(folder, false, clock.Now, Uptime(), diagnostic: true);
        var registrar = new RetryRegistrar();
        engine = new(db, false, registrar, clock, Uptime, (_, _) => throw new InvalidOperationException(), null, () => active);
        return registrar;
    }

    // Use the fake's increasing result count to wait for CheckBackground to
    // consume each result without advancing the virtual retry clock.
    async Task ObserveRegistration(int expected)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (Read().ExternalCount != expected)
        {
            await Task.Delay(5, deadline.Token);
            Step(0);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedWakeRemovalRetriesDuringStorageOrClockHold(bool clockHold)
    {
        Assert.Null(Send(Operation.Save, [r with { Action = ActionKind.Wake, Time = new(10, 0) }]).Error);
        Assert.Null(Send(Operation.Resume).Error);
        if (clockHold) db.RequireClockReview();
        await engine.DisposeAsync();
        db.Dispose();
        using var held = clockHold ? null : File.Open(Path.Combine(folder, "state.db"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var registrar = OpenWithFailingRegistrar();
        await ObserveRegistration(1);
        Assert.True(registrar.LastPaused);
        registrar.Fail = false;
        Step(59_999);
        Assert.Equal(1, Read().ExternalCount);
        Step(1);
        await ObserveRegistration(2);
        Assert.True(registrar.LastPaused);
        Assert.Equal(clockHold ? "NeedsOperator" : "Recovering", Read().Diagnostics!.Mode);
        Assert.Equal(clockHold, Read().ClockHold);
        Assert.NotNull(Send(Operation.Resume).Error);
        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RegistrationRetryReleasesOnlyAnExpiredTimedPause(bool manualPause)
    {
        var registrar = await StartFailingRegistrar();
        Assert.Null(Send(Operation.Resume).Error);
        Assert.Null(Send(Operation.Pause, until: clock.Now.AddSeconds(10)).Error);
        await ObserveRegistration(2); // initial check plus one coalesced change
        Step(26_000);
        Assert.Equal("task-scheduler", Read().ResumeHoldReason);
        registrar.Fail = false;
        Step(33_999);
        Assert.Equal(2, Read().ExternalCount);
        Assert.True(db.Current.Paused);
        Step(1);
        Assert.Equal(-1, Read().ExternalCount);
        if (manualPause) Assert.Null(Send(Operation.Pause).Error);
        await ObserveRegistration(4); // retry plus the new paused or resumed generation
        Assert.Equal(manualPause, db.Current.Paused);
        Assert.Null(db.Current.Until);
        Assert.Null(Read().ResumeHoldReason);
    }

    [Fact]
    public async Task RegistrationRetryDoublesToQuarterHourAndResetsAfterSuccess()
    {
        var registrar = await StartFailingRegistrar();
        int count = 1;
        await ObserveRegistration(count);
        async Task CheckAfter(int minutes)
        {
            Step(minutes * 60_000 - 1);
            Assert.Equal(count, Read().ExternalCount);
            Step(1);
            await ObserveRegistration(++count);
            Assert.True(db.Current.Paused);
        }
        foreach (int minutes in new[] { 1, 2, 4, 8, 15 }) await CheckAfter(minutes);
        registrar.Fail = false;
        await CheckAfter(15);
        registrar.Fail = true;
        await CheckAfter(15);
        await CheckAfter(1);
    }
}
