using Microsoft.Data.Sqlite;
using WinAutoTask.Core;
using Xunit;

namespace WinAutoTask.Tests;

public sealed partial class EngineTests
{
    string PauseFile => Path.Combine(folder, "pause-slots");
    string ClockDatabase => Path.Combine(folder, "state.db");

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(8)]
    [InlineData(16)]
    public async Task SchedulerClockRestartRetiresEntireInterruptedPauseBatch(int inserted)
    {
        int count = Math.Max(3, inserted + 1);
        var notices = Enumerable.Range(0, count).Select(i => r with
        {
            Id = Guid.NewGuid(), Action = ActionKind.Notice, Value = "fixture",
            SkipUntil = i == 1 ? Nine : null, Dates = i == 2 ? "2027-01-01" : ""
        }).ToArray();
        Assert.Null(Send(Operation.Save, notices).Error);
        Assert.Null(Send(Operation.Pause, until: Nine.AddSeconds(30)).Error);
        var original = db.Checkpoint;
        RecoverySql(ClockDatabase, $"""
            CREATE TRIGGER cut_batch BEFORE INSERT ON runs WHEN (SELECT COUNT(*) FROM runs)={inserted}
            BEGIN SELECT RAISE(ABORT,'interrupted batch'); END;
            """);
        AdvanceWithoutTick(1000);
        Assert.Throws<SqliteException>(engine.Tick);
        Assert.Equal(0, CountIn("runs"));
        Assert.Equal(original, db.Checkpoint);
        Assert.True(File.Exists(PauseFile));
        RecoverySql(ClockDatabase, "DROP TRIGGER cut_batch");
        await engine.DisposeAsync();
        db.Dispose();
        RestoreWallTime(Nine.AddMilliseconds(-300));
        Open();
        Assert.Equal(count, CountIn("runs"));
        Assert.Equal("전체 일시 중지", Only(notices[0]).Reason);
        Assert.Equal(DateRules.Temporary, Only(notices[1]).Reason);
        Assert.Equal(DateRules.Holiday, Only(notices[2]).Reason);
        Assert.False(File.Exists(PauseFile));
        Assert.Null(Send(Operation.Resume).Error);
        Step(300);
        Assert.All(Read().History, row => Assert.True(row.Intentional && !row.Sent));
        Assert.Equal(count, CountIn("runs"));
        Step(86400000);
        Assert.Equal(count, Read().History.Count(row => row.Status == Outcome.Success));
    }

    [Theory]
    [InlineData("replacement")]
    [InlineData("restore")]
    [InlineData("edit")]
    [InlineData("generation")]
    [InlineData("clock")]
    [InlineData("install")]
    public async Task SchedulerClockOldJournalCannotCrossProfileBoundaries(string operation)
    {
        await StartPausedClock();
        await PausedClockBehindWriter(1300, 1300);
        var previous = db.Current;
        Assert.True(File.Exists(PauseFile));
        switch (operation)
        {
            case "replacement":
                // A new file with identical bytes, even the same checkpoint.
                File.Copy(ClockDatabase, ClockDatabase + ".copy");
                File.Move(ClockDatabase + ".copy", ClockDatabase, true);
                break;
            case "restore":
                RecoverySql(ClockDatabase, $"INSERT INTO meta VALUES('restore-copy','{Guid.NewGuid():N}')");
                break;
            case "edit":
            case "generation":
                var changed = operation == "edit"
                    ? previous with { Rules = [previous.Rules[0] with { Name = "changed" }, previous.Rules[1]] }
                    : previous with { Generation = previous.Generation + 1 };
                RecoverySql(ClockDatabase, $"UPDATE meta SET v='{Json.Write(changed)}' WHERE k='state'");
                break;
            case "clock":
                RecoverySql(ClockDatabase, $"INSERT INTO meta VALUES('clock-accepted','{Guid.NewGuid():N}')");
                break;
            case "install":
                File.WriteAllText(Path.Combine(folder, "paused"), "install");
                break;
        }
        RestoreWallTime(Nine.AddMilliseconds(-300));
        Open();
        if (operation != "install") Assert.Equal(previous.Version, db.Current.Version);
        Assert.True(Read().ClockHold);
        Assert.Empty(Read().History);
        Assert.NotNull(Send(Operation.Resume).Error);
        Step(500);
        Assert.True(db.Current.Paused);
        Assert.Empty(Read().History);
    }

    [Theory]
    [InlineData("flushed")]
    [InlineData("torn")]
    [InlineData("ackLost")]
    public async Task SchedulerClockJournalRenameAndCommitCutsRemainIdempotent(string cut)
    {
        await StartPausedClock();
        await PausedClockBehindWriter(1300, 1300);
        if (cut == "flushed") File.Move(PauseFile, PauseFile + ".new");
        if (cut == "torn") File.WriteAllText(PauseFile + ".new", "{");
        RestoreWallTime(Nine.AddMilliseconds(-300));
        if (cut == "ackLost")
        {
            var evidence = File.ReadAllBytes(PauseFile);
            using var first = new WinAutoTask.Service.Store(folder, true, clock.Now, Uptime());
            first.ReadPausedSlots();
            first.FlushPausedSlots(clock.Now);
            File.WriteAllBytes(PauseFile, evidence);
        }
        Open();
        Assert.Equal(cut == "torn", Read().ClockHold);
        Assert.Equal("전체 일시 중지", Only(r).Reason);
        Assert.False(File.Exists(PauseFile) || File.Exists(PauseFile + ".new"));
        if (cut == "torn") Assert.Null(Send(Operation.AcceptClock).Error);
        Assert.Null(Send(Operation.Resume).Error);
        Step(300);
        Assert.True(Assert.Single(Read().History).Intentional);
    }

    [Fact]
    public async Task SchedulerClockFirstJournalWriteFailureCannotReleaseTimer()
    {
        Ready();
        Assert.Null(Send(Operation.Pause, until: Nine.AddSeconds(1)).Error);
        using (File.Open(PauseFile + ".new", FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
        {
            AdvanceWithoutTick(1000);
            engine.SafeTick();
            Assert.True(db.Current.Paused);
            Assert.Equal(0, CountIn("runs"));
        }
        await engine.DisposeAsync();
        RestoreWallTime(Nine.AddMilliseconds(-300));
        Open();
        Step(1500);
        Assert.True(db.Current.Paused && db.ClockReview);
        Assert.Empty(Read().History);
    }
}
