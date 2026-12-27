using Microsoft.Data.Sqlite;
using WinAutoTask.Core;
using WinAutoTask.Service;
using Xunit;

namespace WinAutoTask.Tests;

public sealed partial class EngineTests
{
    [Theory]
    [InlineData(59900, -400, true)]
    [InlineData(59999, -495, true)]
    [InlineData(60000, 495, false)]
    [InlineData(60150, 400, false)]
    public async Task SchedulerClockBootUsesUptimeAtStart(int start, int correction, bool runs)
    {
        var rule = TimedCondition(Trigger.AfterBoot) with { Minutes = 1 };
        boot = clock.Now.AddMilliseconds(-58000);
        Run(rule);
        await engine.DisposeAsync();
        AdvanceWithoutTick(start - 58000);
        Open(false);
        TimingSample(clock.Now.AddMilliseconds(600 + correction), 600);
        await WaitForSlotResults(1);
        Step(500);
        Assert.Equal(runs ? 1 : 0, calls);
        Assert.Equal(runs ? Outcome.Success : Outcome.Skipped, Only(rule).Status);
        Assert.Equal(boot.AddMinutes(1), Only(rule).Due);
    }

    [Theory]
    [InlineData("enable", 59999, true)]
    [InlineData("enable", 60000, false)]
    [InlineData("enable", 60001, false)]
    [InlineData("add", 60200, false)]
    [InlineData("shorten", 60200, false)]
    public async Task SchedulerClockBootArmsOnlyBeforeThreshold(string edit, int at, bool runs)
    {
        var rule = TimedCondition(Trigger.AfterBoot) with { Minutes = 1 };
        boot = clock.Now.AddMilliseconds(-59900);
        Run(edit switch
        {
            "add" => [],
            "shorten" => [rule with { Minutes = 2 }],
            _ => [rule with { Enabled = false }]
        });
        AdvanceWithoutTick(at - 59900);
        Assert.Null(Send(Operation.Save, [rule]).Error);
        TimingSample(clock.Now.AddMilliseconds(60300 - at - 400), 60300 - at);
        await WaitForSlotResults(1);
        Assert.Equal(runs ? 1 : 0, calls);
        if (!runs) Assert.Equal("설정 변경 또는 대기", Only(rule).Reason);
        Assert.Null(Send(Operation.Save, [rule with { Minutes = 2 }]).Error);
        Step(59700);
        await WaitForSlotResults(2);
        Assert.Equal(runs ? 2 : 1, calls);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task SchedulerClockBootCrossesThresholdInsideCommit(bool resume, bool unrelated)
    {
        var rule = TimedCondition(Trigger.AfterBoot);
        if (resume || unrelated) Assert.Null(Send(Operation.Save, [rule]).Error);
        if (!resume) Assert.Null(Send(Operation.Resume).Error);
        await engine.DisposeAsync();
        AdvanceWithoutTick(999);
        long before = db.Current.Version;
        long Sample()
        {
            if (db.Current.Version > before && Uptime() < 540 * 60000L) AdvanceWithoutTick(1);
            return Uptime();
        }
        engine = new(db, true, new SandboxRegistrar(), clock, Sample, (_, _) => throw new InvalidOperationException(),
            awake: () => active);
        if (resume) Assert.Null(Send(Operation.Resume).Error);
        else Assert.Null(Send(Operation.Save, unrelated ? [db.Current.Rules.Single(), r with
            { Id = Guid.NewGuid(), Enabled = false }] : [rule]).Error);
        engine.Tick();
        Assert.Equal(unrelated ? Outcome.Success : Outcome.Skipped, Only(rule).Status);
        if (resume) Assert.True(Only(rule).Intentional);
    }

    [Theory]
    [InlineData(-1000, 300000, true)]
    [InlineData(5000, 300000, true)]
    [InlineData(5000, 299999, false)]
    [InlineData(-1000, 0, false)]
    public async Task SchedulerClockRestartUsesTheLastPairedCheckpoint(int before, int shift, bool review)
    {
        var initial = db.Boot;
        Ready();
        TimingSample(clock.Now.AddMilliseconds(30000 + before), 30000);
        Assert.Null(Send(Operation.Pause, until: clock.Now.AddMinutes(1)).Error);
        await engine.DisposeAsync();
        boot = boot.AddMilliseconds(shift);
        AdvanceWithoutTick(shift + 1001);
        Open();
        engine.Tick();
        Assert.Equal(review, db.ClockReview);
        Assert.Equal(initial, db.Boot);
        Assert.Equal(review || shift == 0, db.Current.Paused);
        if (review) Assert.NotNull(Send(Operation.Resume).Error);
    }

    [Fact]
    public async Task SchedulerClockRapidRebootChangesKeyButWallAdjustmentDoesNot()
    {
        boot = clock.Now.AddSeconds(-59);
        var rule = TimedCondition(Trigger.AfterBoot) with { Minutes = 1 };
        Run(rule);
        Step(1000);
        await WaitForSlotResults(1);
        string original = db.Boot;
        await engine.DisposeAsync();
        boot = boot.AddSeconds(90);
        AdvanceWithoutTick(40000);
        Open(false);
        Assert.True(db.NewBoot);
        Assert.NotEqual(original, db.Boot);
        Step(50000);
        await WaitForSlotResults(2);
        string current = db.Boot;
        await engine.DisposeAsync();
        boot = boot.AddSeconds(120);
        AdvanceWithoutTick(121000);
        Open(false);
        Step(100);
        Assert.False(db.NewBoot);
        Assert.Equal(current, db.Boot);
        Assert.Equal(2, calls);
    }

    [Fact]
    public void SchedulerClockPairRollsBackAsOneWrite()
    {
        string path = Path.Combine(folder, "state.db");
        const string query = "SELECT v FROM meta WHERE k='cursor'";
        var original = RecoverySql(path, query);
        RecoverySql(path, """
            CREATE TRIGGER reject_sample BEFORE INSERT ON meta WHEN NEW.k='scheduler-clock'
            BEGIN SELECT RAISE(ABORT,'test'); END;
            """);
        Assert.Throws<SqliteException>(() => db.Cursor(clock.Now.AddSeconds(1), Uptime() + 1000, TimeZoneInfo.Utc));
        Assert.Equal(original, RecoverySql(path, query));
        Assert.Equal(clock.Now, db.Checkpoint);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public void SchedulerClockUsesBootIdentityWhenAvailable(bool reboot, bool reset)
    {
        var original = Guid.NewGuid();
        db.SchedulerClock(clock.Now, Uptime(), original, TimeZoneInfo.Utc);
        db.Cursor(clock.Now, Uptime(), TimeZoneInfo.Utc);
        string prior = db.Boot;
        db.SchedulerClock(clock.Now.AddMilliseconds(150000), reset ? 10000 : Uptime() + 1000,
            reboot ? Guid.NewGuid() : original, TimeZoneInfo.Utc);
        Assert.Equal(reboot, prior != db.Boot);
        Assert.Equal(reset && !reboot, db.ClockReview);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SchedulerClockConsumedOffDoesNotBlockFreshBootOn(bool archived)
    {
        var off = Display with { Action = ActionKind.MonitorOff };
        var on = TimedCondition(Trigger.AfterBoot, ActionKind.MonitorOn) with { Id = Guid.NewGuid() };
        Run(off, on);
        var spent = Assert.Single(Planner.Slots(off, clock.Now, TimeZoneInfo.Utc));
        if (archived)
            RecoverySql(ClockDatabase, $"INSERT INTO archive VALUES('{off.Id:N}','{spent.Key}',{Nine.ToUnixTimeMilliseconds()})");
        else db.SkipBatch([spent], Nine, "전체 일시 중지");
        Step(1000);
        var job = Assert.Single(Pulse().Jobs!);
        Assert.Equal(on.Id, job.ScheduleId);
        Answer(job);
        Assert.Empty(Pulse().Jobs!);
    }

    [Theory]
    [InlineData(1999, false)]
    [InlineData(2000, true)]
    [InlineData(2100, true)]
    public void SchedulerClockOnlyLiveVolumeDeliveryReservesItsTarget(int elapsed, bool expires)
    {
        var early = r with { Action = ActionKind.Volume, Value = "40" };
        var next = early with { Id = Guid.NewGuid(), Time = new(9, 0, expires ? 2 : 1), Value = "80" };
        Run(early, next);
        Step(1000);
        Step(elapsed);
        var job = Assert.Single(Pulse().Jobs!);
        Assert.Equal(expires ? next.Id : early.Id, job.ScheduleId);
        Answer(job);
        Assert.Equal(expires ? "실행 시각 경과" : Collision, Only(expires ? early : next).Reason);
    }
}
