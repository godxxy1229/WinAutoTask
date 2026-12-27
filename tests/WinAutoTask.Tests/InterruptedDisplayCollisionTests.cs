using Microsoft.Data.Sqlite;
using WinAutoTask.Core;
using WinAutoTask.Service;
using Xunit;

namespace WinAutoTask.Tests;

public sealed partial class EngineTests
{
    // Only this fixture's connection sees the trigger. Fail a particular write
    // without relying on a competing thread to take the lock at the right time.
    void InterruptDisplayWrite(Schedule rule, bool finish = false)
    {
        var connection = StoreConnection(db);
        connection.CreateFunction<int>("collision_busy", () => throw new SqliteException("synthetic busy", 5));
        using var command = connection.CreateCommand();
        command.CommandText = $"""
            CREATE TEMP TRIGGER interrupt_display BEFORE {(finish ? "UPDATE" : "INSERT")} ON runs
            WHEN NEW.id='{rule.Id:N}' BEGIN SELECT collision_busy(); END;
            """;
        command.ExecuteNonQuery();
    }

    void AllowDisplayWrites()
    {
        using var command = StoreConnection(db).CreateCommand();
        command.CommandText = "DROP TRIGGER interrupt_display";
        command.ExecuteNonQuery();
    }

    void DisplayBusyTick()
    {
        var busy = Assert.Throws<SqliteException>(engine.Tick);
        Assert.Equal(5, busy.SqliteErrorCode);
        engine.StorageError(busy);
        Assert.Equal("Recovering", engine.Status().Mode);
        Assert.Empty(Pulse().Jobs!);
    }

    void AssertDisplayCollision(Schedule off, Schedule on)
    {
        Assert.Equal("Normal", engine.Status().Mode);
        Assert.Empty(Pulse().Jobs!);
        Step(500);
        Assert.Empty(Pulse().Jobs!);
        Assert.Equal(2, Read().History.Length);
        foreach (var rule in new[] { off, on })
        {
            var row = Only(rule);
            Assert.Equal((Outcome.Skipped, false), (row.Status, row.Sent));
        }
        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData("none")]
    [InlineData("first claim")]
    [InlineData("first finish")]
    [InlineData("second claim")]
    [InlineData("repeat")]
    [InlineData("backstep")]
    public void InterruptedDisplayCollisionSurvivesPartialWrites(string cut)
    {
        var off = OnScreen(null, ActionKind.MonitorOff, 0);
        var on = OnScreen(null, ActionKind.MonitorOn, 1);
        Run(off, on);
        AdvanceWithoutTick(2000);
        if (cut == "none") engine.Tick();
        else
        {
            InterruptDisplayWrite(cut.StartsWith("first", StringComparison.Ordinal) ? off : on, cut == "first finish");
            DisplayBusyTick();
            if (cut == "second claim") Assert.Equal(Collision, Assert.Single(db.History(0, null, clock.Now)).Reason);
            if (cut == "repeat")
            {
                AdvanceWithoutTick(200);
                DisplayBusyTick();
            }
            AllowDisplayWrites();
        }
        // The earlier OFF can age out, or the clock can briefly move back
        // before the ON. Both are within the storage wait's drift tolerance.
        int wait = cut switch { "backstep" => 200, "first claim" => 1500, _ => 1250 };
        TimingSample(clock.Now.AddMilliseconds(wait - 400), wait);
        if (cut == "backstep") Step(200);
        AssertDisplayCollision(off, on);
    }

    [Fact]
    public void InterruptedDisplayCollisionDuringRecoverySurvivesAnotherBusyWrite()
    {
        var off = OnScreen(null, ActionKind.MonitorOff, 0);
        var on = OnScreen(null, ActionKind.MonitorOn, 1);
        Run(off, on);
        Contend();
        InterruptDisplayWrite(on);
        AdvanceWithoutTick(2000);
        DisplayBusyTick();
        AllowDisplayWrites();
        Assert.Empty(db.History(0, null, clock.Now));
        Step(1100);
        AssertDisplayCollision(off, on);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void InterruptedDisplayCollisionIgnoresPreviouslySpentSlots(bool archive, bool wait)
    {
        var off = OnScreen(null, ActionKind.MonitorOff, 0);
        var on = OnScreen(null, ActionKind.MonitorOn, 1);
        Run(off, on);
        var spent = Assert.Single(Planner.Slots(off, clock.Now, TimeZoneInfo.Utc));
        if (archive)
            RecoverySql(Path.Combine(folder, "state.db"),
                $"INSERT INTO archive VALUES('{off.Id:N}','{spent.Key}',{Nine.ToUnixTimeMilliseconds()})");
        else db.SkipBatch([spent], Nine, Collision);
        if (wait) Contend();
        Step(2000);
        var job = Assert.Single(Pulse().Jobs!);
        Assert.Equal(on.Id, job.ScheduleId);
        Answer(job);
        Step(100);
        Assert.Empty(Pulse().Jobs!);
        Assert.True(Only(on).Sent);
        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void InterruptedDisplayCollisionRespectsLiveTrayHandoffs(bool answered, bool wait)
    {
        var off = OnScreen(null, ActionKind.MonitorOff, 0);
        var on = OnScreen(null, ActionKind.MonitorOn, 1);
        Run(off, on);
        Step(1000);
        var first = Assert.Single(Pulse().Jobs!);
        if (answered) Answer(first);
        if (wait) Contend();
        Step(1000);
        var jobs = Pulse().Jobs!;
        if (answered)
        {
            var job = Assert.Single(jobs);
            Assert.Equal(on.Id, job.ScheduleId);
            Answer(job);
        }
        else Assert.Empty(jobs);
        Step(100);
        Assert.Empty(Pulse().Jobs!);
        Assert.Equal(answered, Only(on).Sent);
        Assert.Equal(0, calls);
    }

    [Fact]
    public void InterruptedDisplayCollisionDoesNotBlockAnotherScreen()
    {
        Open(false);
        ApproveBothScreens();
        var off = OnScreen(Lobby, ActionKind.MonitorOff, 0);
        var on = OnScreen(Lobby, ActionKind.MonitorOn, 1);
        var other = OnScreen(Ward, ActionKind.MonitorOn, 2);
        Assert.Null(Send(Operation.Save, [off, on, other]).Error);
        Assert.Null(Send(Operation.Resume).Error);
        Pulse();
        InterruptDisplayWrite(on);
        AdvanceWithoutTick(2000);
        DisplayBusyTick();
        AllowDisplayWrites();
        Step(1250);
        var job = Assert.Single(Pulse().Jobs!);
        Assert.Equal(other.Id, job.ScheduleId);
        Answer(job);
        Step(250);
        Assert.Empty(Pulse().Jobs!);
        Assert.Equal(3, Read().History.Length);
        Assert.True(Only(other).Sent);
        Assert.False(Only(on).Sent || Only(off).Sent);
        Assert.Equal(0, calls);
    }
}
