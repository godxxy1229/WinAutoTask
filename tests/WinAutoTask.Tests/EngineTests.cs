using WinAutoTask.Core;
using WinAutoTask.Service;
using Xunit;

namespace WinAutoTask.Tests;

sealed class TestClock : TimeProvider
{
    public DateTimeOffset Now = new(2027, 1, 1, 8, 59, 59, TimeSpan.Zero);
    public override DateTimeOffset GetUtcNow() => Now;
    public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    public TimeProvider Monotonic { get; set; } = TimeProvider.System;
    public override long TimestampFrequency => Monotonic.TimestampFrequency;
    public override long GetTimestamp() => Monotonic.GetTimestamp();
    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
        Monotonic.CreateTimer(callback, state, dueTime, period);
}

public sealed partial class EngineTests : IAsyncLifetime
{
    readonly TestClock clock = new();
    readonly string folder = Path.Combine(Path.GetTempPath(), "wat-test-" + Guid.NewGuid().ToString("N"));
    readonly Schedule r = new() { Name = "전원", Time = new(9, 0), Start = new(2027, 1, 1), Action = ActionKind.Shutdown, Enabled = true };
    readonly Peer op = new(true);
    Store db = null!;
    Coordinator engine = null!;
    int calls;
    long active;
    DateTimeOffset boot = new(2027, 1, 1, 0, 0, 0, TimeSpan.Zero);
    long Uptime() => (long)(clock.Now - boot).TotalMilliseconds;
    public EngineTests() => Open();
    void Open(bool demo = true)
    {
        db?.Dispose();
        db = new Store(folder, demo, clock.Now, Uptime());
        engine = new(db, demo, new SandboxRegistrar(), clock, Uptime, (r, ct) => { Interlocked.Increment(ref calls); return Task.FromResult(Result.Ok("fake")); }, null, () => active);
    }
    public Task InitializeAsync() => Task.CompletedTask;
    public async Task DisposeAsync()
    {
        await engine.DisposeAsync();
        db.Dispose();
        // This fixture creates its own unique temporary database directory.
        if (Path.GetDirectoryName(folder) == Path.TrimEndingDirectorySeparator(Path.GetTempPath()) && Path.GetFileName(folder).StartsWith("wat-test-"))
        {
            foreach(var sub in Directory.GetDirectories(folder,"before-restore-*"))
            {
                foreach(var file in Directory.GetFiles(sub))File.Delete(file);
                Directory.Delete(sub);
            }
            foreach (var file in Directory.GetFiles(folder)) File.Delete(file);
            Directory.Delete(folder);
        }
    }
    Snapshot Read() => engine.Handle(new(Operation.Read), op).View!;
    Response Send(Operation operation, Schedule[]? schedules = null, DateTimeOffset? until = null) =>
        engine.Handle(new(operation) { Version = db.Current.Version, Rules = schedules, Until = until }, op);
    void Ready()
    {
        Assert.True(Read().Data.Paused);
        Assert.Null(Send(Operation.Save, [r]).Error);
        Assert.Null(Send(Operation.Resume).Error);
    }
    void Step(int ms, bool asleep = false)
    {
        clock.Now = clock.Now.AddMilliseconds(ms); if (!asleep) active += ms;
        engine.Tick();
    }
    [Fact]
    public void NearbyDisplaySchedulesRunSeparatelyAndSimultaneousNoticesKeepDistinctIds()
    {
        clock.Now = new(2027, 1, 1, 20, 59, 59, TimeSpan.Zero);
        var display = r with { Action = ActionKind.MonitorOff, Time = new(21, 0) };
        var later = display with { Id = Guid.NewGuid(), Time = new(21, 25) };
        var notice = display with { Id = Guid.NewGuid(), Action = ActionKind.Notice, Value = "A" };
        var second = notice with { Id = Guid.NewGuid(), Value = "B" };
        Assert.NotNull(Send(Operation.Save, [display, later with { Time = display.Time }]).Error);
        Assert.Null(Send(Operation.Save, [display, later, notice, second]).Error);
        Assert.Null(Send(Operation.Resume).Error);
        Step(1000);
        Assert.Equal(3, Read().History.Length);
        for (int i = 0; i < 25 * 60; i++) Step(1000);
        var history = Read().History;
        Assert.Equal(4, history.Length);
        foreach (var expected in new[] { display, later, notice, second })
        {
            var item = Assert.Single(history, entry => entry.Id == expected.Id);
            Assert.Equal(expected.Time, TimeOnly.FromDateTime(item.Due.UtcDateTime));
            Assert.Equal(Outcome.Success, item.Status);
            Assert.True(item.Demo);
        }
        Assert.Equal(0, calls);
    }
    [Fact]
    public void DemoDoesNotActuallyDispatch()
    {
        Ready(); Step(1000); Step(20); Open(); Step(2000);
        var e = Assert.Single(Read().History);
        Assert.True(e.Demo); Assert.Equal(Outcome.Success, e.Status); Assert.Equal(0, calls);
    }
    [Fact]
    public void PauseSurvivesRestartAndStaleVersion()
    {
        Ready();
        var req = new Request(Operation.Pause) { Version = 0 };
        Assert.Null(engine.Handle(req, op).Error);
        var v = db.Current.Version;
        engine.Handle(req, op);
        Assert.Equal(v, db.Current.Version);
        Open(); Step(1000); Assert.True(db.Current.Paused);
        Assert.Equal(Outcome.Skipped, Assert.Single(Read().History).Status);
        Assert.Null(Send(Operation.Resume).Error); Step(1000);
        Assert.Single(Read().History);
    }
    [Fact]
    public void InterruptedPauseFailsClosed()
    {
        Ready(); db.MarkPaused(); Open(); Open();
        Assert.True(db.Current.Paused); Assert.True(db.Uncertain);
        Assert.Contains(Read().Issues, x => x.Contains("중지 기록"));
    }
    [Fact]
    public void RefuseWritesFromUnauthorizedAndStaleClients()
    {
        Ready(); var v = db.Current.Version;
        Assert.NotNull(engine.Handle(new(Operation.Save) { Version = v, Rules = [] }, new(false)).Error);
        Assert.NotNull(engine.Handle(new(Operation.Save) { Version = v - 1, Rules = [] }, op).Error);
        Assert.NotNull(engine.Handle(new(Operation.Pulse), op).Error);
        Assert.Single(db.Current.Rules);
    }
    [Fact]
    public void MissingDeadlineOnSuspendNeverReplays()
    {
        Ready(); Step(2200, true); Step(500); Open();
        Assert.Equal(Outcome.Skipped, Assert.Single(Read().History).Status);
    }
    [Fact]
    public void AutoResumeAfterLongPauseRecordsMiss()
    {
        Ready(); Send(Operation.Pause, until: clock.Now.AddSeconds(5)); Step(65000, true);
        Assert.False(db.Current.Paused);
        Assert.Equal(Outcome.Skipped, Assert.Single(Read().History).Status);
        Assert.True(Read().History.Single().Intentional);
        Assert.Empty(db.History(0, null, clock.Now, true));
    }
    [Fact]
    public void EditUnrelatedAtBoundaryDoesNotDropDueWork()
    {
        Ready(); clock.Now = clock.Now.AddMilliseconds(1100); active += 1100;
        Send(Operation.Settings); Step(100);
        Assert.Equal(Outcome.Success, Assert.Single(Read().History).Status);
    }
    [Fact]
    public void StorageFaultStillAllowsPausing()
    {
        Ready(); engine.StopOnFault();
        Assert.True(Read().Data.Paused);
        Assert.NotNull(Send(Operation.Resume).Error);
        Send(Operation.Pause); Open();
        Assert.True(db.Current.Paused);
    }
    [Fact]
    public void CrashAfterClaimIsNotRetried()
    {
        Ready(); var item = Planner.Next(db.Current.Rules[0], clock.Now, clock.LocalTimeZone).Single();
        Assert.True(db.Claim(item, clock.Now)); Open(); Step(1200);
        Assert.False(db.Claim(item, clock.Now));
        Assert.Equal(Outcome.Unconfirmed, Assert.Single(Read().History).Status);
    }
    [Fact]
    public void DangerActionNoSessionIsSkipped()
    {
        Open(false); Ready(); Step(1100);
        Assert.Equal(Outcome.Skipped, Assert.Single(Read().History).Status); Assert.Equal(0, calls);
    }
    readonly Peer console = new(true, true, 1);
    Response Pulse(bool locked = false) => engine.Handle(new(Operation.Pulse)
    { Session = new(1, locked, 0, "epoch", ""), Version = db.Current.Generation }, console);
    Dispatch Prompt(ActionKind kind = ActionKind.Shutdown)
    {
        Open(false);
        Assert.Null(Send(Operation.Save, [r with { Action = kind }]).Error);
        Assert.Null(Send(Operation.Resume).Error);
        Pulse();
        Step(1100);
        var prompt = Assert.Single(Pulse().Jobs!);
        Assert.True(prompt.Prompt);
        Assert.Empty(Pulse().Jobs!);
        return prompt;
    }
    [Fact]
    public void PauseRevokesPendingPowerCountdown()
    {
        var prompt = Prompt();
        Assert.Null(Send(Operation.Pause).Error);
        Pulse(); Step(100);
        Assert.NotNull(engine.Handle(new(Operation.Confirm) { Token = prompt.Token }, console).Error);
        Assert.Single(Read().History);
        Assert.Equal(0, calls);
    }
    [Fact]
    public void DeferredLogoffUsesDistinctDeliveryTokens()
    {
        var first = Prompt(ActionKind.LogOff);
        Assert.Null(engine.Handle(new(Operation.Confirm) { Token = first.Token, Defer = true }, console).Error);
        Assert.NotNull(engine.Handle(new(Operation.Confirm) { Token = first.Token, Defer = true }, console).Error);
        Step(598000); Pulse(); Step(2000);
        var second = Assert.Single(Pulse().Jobs!);
        Assert.True(second.Prompt && second.Deferred);
        Assert.NotEqual(first.Token, second.Token);
        Step(58000); Pulse(); Step(2000);
        Assert.Null(engine.Handle(new(Operation.Confirm) { Token = second.Token }, console).Error);
        var action = Assert.Single(Pulse().Jobs!);
        Assert.False(action.Prompt);
        Assert.NotEqual(second.Token, action.Token);
        Assert.Null(engine.Handle(new(Operation.Report) { Token = action.Token, Result = Result.Skip("mock") }, console).Error);
        Assert.Single(Read().History);
        Assert.Equal(0, calls);
    }
    [Fact]
    public void RolledBackClockRevokesPowerAndPersistsGuard()
    {
        var prompt = Prompt();
        Step(-60000, true);
        Assert.NotNull(engine.Handle(new(Operation.Confirm) { Token = prompt.Token }, console).Error);
        Assert.Equal(Outcome.Skipped, Assert.Single(Read().History).Status);
        Open(false);
        Assert.Contains(Read().Issues, x => x.Contains("역행"));
        Step(61000);
        Assert.Equal(0, calls);
    }
    [Fact]
    public void ResumeDuringCountdownDoesNotApprovePower()
    {
        var prompt = Prompt();
        Step(60000, true); Pulse();
        Assert.NotNull(engine.Handle(new(Operation.Confirm) { Token = prompt.Token }, console).Error);
        Assert.Equal(Outcome.Skipped, Assert.Single(Read().History).Status);
        Assert.Equal(0, calls);
    }
    [Fact]
    public void UnverifiedMonitorBeforeLoginSkips()
    {
        Open(false);
        Assert.Null(Send(Operation.Save, [r with { Action = ActionKind.MonitorOff }]).Error);
        Assert.Null(Send(Operation.Resume).Error);
        Step(1100);
        Assert.Equal(Outcome.Skipped, Assert.Single(Read().History).Status);
        Assert.Equal(0, calls);
    }
    [Fact]
    public void YearOfflineNeverReplaysOrDuplicates()
    {
        Ready();
        clock.Now = clock.Now.AddDays(365);
        Open();
        var rows = Enumerable.Range(0, 9).SelectMany(i => db.History(i, null, clock.Now)).ToList();
        Assert.Equal(365, rows.Count);
        Assert.All(rows, x => Assert.Equal(Outcome.Skipped, x.Status));
        Assert.Equal(365, rows.DistinctBy(x => x.Due).Count());
        Open();
        Assert.Equal(15, db.History(7, null, clock.Now).Length);
        Assert.Equal(0, calls);
    }
    [Fact]
    public void RecoveryCancelsAnEarlierTimedResume()
    {
        Ready();
        Send(Operation.Pause, until: clock.Now.AddMinutes(1));
        File.WriteAllText(Path.Combine(folder, "paused"), "recovery");
        Open(); Step(62000);
        Assert.True(db.Uncertain);
        Assert.True(db.Current.Paused);
        Assert.Null(db.Current.Until);
    }
    [Fact]
    public async Task BackupIsReadableAndDoesNotResetPause()
    {
        Ready(); Step(1200); Send(Operation.Pause);
        await db.BackupAsync(clock.Now, true);
        var backup = Assert.Single(Directory.GetFiles(folder, "snapshot*.bak"));
        Assert.True(new FileInfo(backup).Length > 0);
        Assert.True(db.Current.Paused);
        Assert.Single(Read().History);
        var restored = Path.Combine(folder, "restore");
        Directory.CreateDirectory(restored);
        File.Copy(backup, Path.Combine(restored, "state.db"));
        File.WriteAllText(Path.Combine(restored, "paused"), "restore");
        using (var clone = new Store(restored, true, clock.Now, Uptime()))
        {
            Assert.True(clone.Current.Paused);
            Assert.Single(clone.Current.Rules);
            Assert.Single(clone.History(0, null, clock.Now));
        }
        foreach (var file in Directory.GetFiles(restored)) File.Delete(file);
        Directory.Delete(restored);
    }
}
