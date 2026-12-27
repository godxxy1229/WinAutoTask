using System.Runtime.CompilerServices;
using Microsoft.Data.Sqlite;
using WinAutoTask.Core;
using WinAutoTask.Service;
using Xunit;

namespace WinAutoTask.Tests;

public sealed partial class EngineTests
{
    // The connection is owned by the isolated test fixture. Count SQLite
    // transactions, not elapsed milliseconds or scheduler callback counts.
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "db")]
    static extern ref SqliteConnection StoreConnection(Store store);

    [Theory]
    [InlineData(1)]
    [InlineData(9)]
    [InlineData(31)]
    [InlineData(32)]
    [InlineData(256)]
    public async Task PausedBatchUsesBoundedCommitsAndAdvancesOnlyAfterRecording(int count)
    {
        var rules = Enumerable.Range(0, count).Select(i => r with
        {
            Id = Guid.NewGuid(), Action = ActionKind.Notice, Value = "Test", Name = $"Notice {i}"
        }).ToArray();
        Assert.Null(Send(Operation.Save, rules).Error);
        Assert.True(db.Current.Paused);
        int commits = 0;
        var handle = StoreConnection(db).Handle!;
        SQLitePCL.raw.sqlite3_commit_hook(handle, _ => { commits++; return 0; }, null);
        try
        {
            Step(1000);
            Assert.InRange(commits, 1, 2);
            Assert.Equal(clock.Now, db.Checkpoint);
            int initial = commits;
            engine.Tick();
            Assert.Equal(initial, commits);
        }
        finally { SQLitePCL.raw.sqlite3_commit_hook(handle, null, null); }

        void CheckHistory()
        {
            var rows = Enumerable.Range(0, 6).SelectMany(i => db.History(i, null, clock.Now)).ToList();
            Assert.Equal(count, rows.Count);
            Assert.Equal(rules.Select(rule => rule.Id).Order(), rows.Select(row => row.Id).Order());
            Assert.All(rows, row =>
            {
                Assert.Equal(Outcome.Skipped, row.Status);
                Assert.Equal("전체 일시 중지", row.Reason);
                Assert.Equal(clock.Now, row.Due);
                Assert.False(row.Sent);
            });
            Assert.Equal(0, calls);
        }
        CheckHistory();
        await engine.DisposeAsync();
        Open();
        Assert.True(Read().Data.Paused);
        Assert.Null(Send(Operation.Resume).Error);
        engine.Tick();
        CheckHistory();
    }
}
