using Microsoft.Data.Sqlite;
using WinAutoTask.Core;
using WinAutoTask.Service;
using Xunit;

namespace WinAutoTask.Tests;

// Slots that come due while the database is busy, and maintenance next to scheduled work. The clocks, the tray session and
// the executor are fakes.
public sealed partial class EngineTests
{
    static readonly DateTimeOffset Nine = new(2027, 1, 1, 9, 0, 0, TimeSpan.Zero);
    Schedule[] WithSpares(Schedule rule) =>
        [rule, .. Enumerable.Range(0, 2).Select(_ => Display with { Id = Guid.NewGuid(), Enabled = false, Time = new(20, 0) })];
    void Run(params Schedule[] rules)
    {
        Open(false);
        Assert.Null(Send(Operation.Save, rules).Error);
        Assert.Null(Send(Operation.Resume).Error);
        Pulse();
    }
    Entry Only(Schedule rule) => Assert.Single(Read().History, e => e.Id == rule.Id);

    [Theory]
    [InlineData(1500, true)]
    [InlineData(1999, true)]
    [InlineData(2000, false)]
    [InlineData(6000, false)]
    public void MonitorOnAfterABusyClaimRunsOnceInsideTheNormalLimit(int late, bool runs)
    {
        Run(Display);
        using (new BusyStore(folder))
        {
            clock.Now = Nine;
            active += 1000;
            engine.SafeTick();
            Assert.Equal("Recovering", Read().Diagnostics!.Mode);
        }
        Step(late);
        Assert.Equal("Normal", Read().Diagnostics!.Mode);
        var jobs = Pulse().Jobs!;
        if (runs) Answer(Assert.Single(jobs)); else Assert.Empty(jobs);
        for (int i = 0; i < 3; i++) { Step(1000); Assert.Empty(Pulse().Jobs!); }
        var entry = Only(r);
        Assert.Equal(Nine, entry.Due);
        Assert.Equal(runs ? Outcome.Unconfirmed : Outcome.Skipped, entry.Status);
        if (!runs)
        {
            Assert.Equal("저장소 사용 중", entry.Reason);
            Assert.False(entry.Intentional);
        }
        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData("none", true)]
    [InlineData("pause", false)]
    [InlineData("timed pause", false)]
    [InlineData("refused edit", false)]
    [InlineData("refused deletion", false)]
    [InlineData("failed edit", false)]
    [InlineData("input", false)]
    [InlineData("lock", false)]
    [InlineData("screens", false)]
    [InlineData("sleep", false)]
    [InlineData("clock", false)]
    [InlineData("reopen", false)]
    [InlineData("disk", false)]
    [InlineData("monitor only", false)]
    public void AnyChangeDuringTheWaitKeepsTheMonitorOnFromRunningLate(string change, bool runs)
    {
        var rules = WithSpares(Display);
        Run(rules);
        Schedule[] edited = [Display with { Time = new(22, 0) }, .. rules[1..]];
        if (change == "failed edit")
            using (new BusyStore(folder))
                engine.StorageError(Assert.Throws<SqliteException>(() => Send(Operation.Save, edited)));
        else Contend();
        switch (change)
        {
            case "pause": Assert.NotNull(Send(Operation.Pause).Error); break;
            case "timed pause": Assert.NotNull(Send(Operation.Pause, until: clock.Now.AddHours(1)).Error); break;
            case "refused edit": Assert.NotNull(Send(Operation.Save, edited).Error); break;
            case "refused deletion": Assert.NotNull(Send(Operation.Save, rules[..1]).Error); break;
            case "input": PulseWithInput(Uptime()); break;
            case "lock": Pulse(true); break;
            case "screens": engine.DisplaysFound("other"); break;
            case "sleep": Step(1000, true); break;
            case "clock": clock.Now = clock.Now.AddSeconds(1); boot = boot.AddSeconds(1); break;
            case "reopen": engine.StorageError(new SqliteException("test", 10)); break;
            case "disk": engine.DiskStatus(0); engine.DiskStatus(long.MaxValue); break;
            case "monitor only": engine.StartRecovery(3, false); break;
        }
        Step(change is "sleep" or "clock" ? 500 : 1500);
        Assert.InRange(clock.Now - Nine, TimeSpan.FromMilliseconds(500), TimeSpan.FromMilliseconds(500));
        Assert.NotEqual("Recovering", Read().Diagnostics!.Mode);
        var jobs = Pulse().Jobs!;
        if (runs) Answer(Assert.Single(jobs)); else Assert.Empty(jobs);
        Step(1000);
        Assert.Empty(Pulse().Jobs!);
        Assert.Equal(runs ? Outcome.Unconfirmed : Outcome.Skipped, Only(r).Status);
        Assert.Equal(change.EndsWith("pause"), db.Current.Paused);
        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData(ActionKind.MonitorOff, false)]
    [InlineData(ActionKind.Shutdown, true)]
    [InlineData(ActionKind.Shutdown, false)]
    [InlineData(ActionKind.SyncTime, false)]
    [InlineData(ActionKind.Notice, false)]
    public void OtherActionsAreOnlyRecordedAfterAStorageWait(ActionKind action, bool warn)
    {
        Run(r with { Action = action, Warn = warn, Value = action == ActionKind.Notice ? "A" : "" });
        Contend();
        Step(1500);
        for (int i = 0; i < 3; i++) { Assert.Empty(Pulse().Jobs!); Step(1000); }
        Assert.Equal(Outcome.Skipped, Only(r).Status);
        Assert.Equal("저장소 사용 중", Only(r).Reason);
        Assert.Equal(0, calls);
    }

    [Fact]
    public void ACloseMonitorOffWinsOverALateMonitorOn()
    {
        var off = Display with { Id = Guid.NewGuid(), Action = ActionKind.MonitorOff, Time = new(9, 0, 4) };
        Run(Display, off);
        Contend();
        Step(1500);
        Assert.Empty(Pulse().Jobs!);
        Step(3500);
        Assert.Equal(off.Id, Assert.Single(Pulse().Jobs!).Rule.Id);
        Assert.Equal("저장소 사용 중", Only(r).Reason);
    }

    [Fact]
    public void AClaimedSlotIsNeverStartedAgainAfterAStorageWait()
    {
        Run(Display);
        Step(1000);
        Contend();
        Step(500);
        for (int i = 0; i < 3; i++) { Assert.Empty(Pulse().Jobs!); Step(500); }
        Assert.Equal(Outcome.Skipped, Only(r).Status);
    }

    [Theory]
    [InlineData("input")]
    [InlineData("late")]
    public void ALateMonitorOnIsDroppedWhenTheTrayAnswersDifferentlyOrTooLate(string answer)
    {
        Run(Display);
        Contend();
        Step(1500);
        if (answer == "late") clock.Now = Nine.AddSeconds(2);
        Assert.Empty((answer == "input" ? PulseWithInput(Uptime()) : Pulse()).Jobs!);
        Assert.Equal("저장소 사용 중", Only(r).Reason);
        Assert.Empty(Pulse().Jobs!);
    }

    [Fact]
    public async Task ApprovedScreensTurnOnOnceWithoutATray()
    {
        await engine.DisposeAsync();
        engine = new(db, false, new SandboxRegistrar(), clock, Uptime, (_, _) =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(Result.Unknown(AgentMessages.Panel));
        }, "layout", () => active);
        Assert.Null(Send(Operation.Save, [Display]).Error);
        Assert.Null(ApproveLayout("layout").Error);
        Assert.Null(Send(Operation.Resume).Error);
        Contend();
        Step(1500);
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref calls) == 1, 5000));
        Assert.True(SpinWait.SpinUntil(() => { Step(50); return Read().History.Length == 1; }, 5000));
        Step(5000);
        Assert.Equal(Outcome.Unconfirmed, Only(r).Status);
        Assert.Equal(1, calls);
    }

    [Fact]
    public void ClockAcceptanceCanReopenAFutureSlotSkippedForStorage()
    {
        var slot = Planner.Next(r, clock.Now, TimeZoneInfo.Utc).Single();
        db.SkipBatch([slot], clock.Now, "저장소 사용 중");
        Assert.False(db.Claim(slot, clock.Now));
        db.ResetClock(clock.Now);
        Assert.True(db.Claim(slot, clock.Now));
    }

    // The file name holds the time of the tick that started the backup. The first one is planned for 09:04:59.
    async Task<string> FirstBackup()
    {
        await engine.DisposeAsync();
        return Assert.Single(db.Snapshots())[18..24];
    }

    [Theory]
    [InlineData(false, "090530")]
    [InlineData(true, "090500")] // Nothing runs during an indefinite pause.
    public async Task MaintenanceWaitsForAScheduleThatIsAboutToRun(bool paused, string expected)
    {
        Assert.Null(Send(Operation.Save, [r with { Time = new(9, 5, 30) }]).Error);
        if (!paused) Assert.Null(Send(Operation.Resume).Error);
        Step(301000);
        Step(30000);
        Step(60000);
        Assert.Equal(paused ? Outcome.Skipped : Outcome.Success, Only(r).Status);
        Assert.Equal(expected, await FirstBackup());
    }

    [Theory]
    [InlineData(30, "093500")] // After half an hour a pause of a few seconds is enough.
    [InlineData(3, "100500")]  // After an hour it runs in any case.
    public async Task ABusyTimetableCannotPostponeMaintenanceForever(int second, string expected)
    {
        var rules = Enumerable.Range(0, 80).Select(i => r with
        { Id = Guid.NewGuid(), Action = ActionKind.Notice, Value = "A", Time = new TimeOnly(9, 5, second).AddMinutes(i) }).ToArray();
        Assert.Null(Send(Operation.Save, rules).Error);
        Assert.Null(Send(Operation.Resume).Error);
        Step(301000);
        for (int i = 0; i < 70; i++) Step(60000);
        Assert.Equal(expected, await FirstBackup());
    }
}
