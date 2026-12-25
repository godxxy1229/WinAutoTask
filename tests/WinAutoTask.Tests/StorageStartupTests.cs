using Microsoft.Data.Sqlite;
using WinAutoTask.Core;
using WinAutoTask.Service;
using Xunit;

namespace WinAutoTask.Tests;

public sealed partial class EngineTests
{
    [Theory]
    [InlineData("CREATE TABLE unrelated(value TEXT)")]
    [InlineData("CREATE TABLE meta(k TEXT PRIMARY KEY,v TEXT NOT NULL); PRAGMA user_version=1")]
    public async Task DelayedOpenRejectsSqliteWithoutAProfileBeforeMigration(string schema)
    {
        Ready();
        await StartBehindFileLock();
        Assert.Empty(db.Snapshots());
        var path = Path.Combine(folder, "state.db");
        File.Delete(path);
        using (var other = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
        {
            other.Open();
            using var cmd = other.CreateCommand();
            cmd.CommandText = schema;
            cmd.ExecuteNonQuery();
        }
        var original = File.ReadAllBytes(path);
        Step(60_000);
        Assert.True(db.Unavailable);
        Assert.False(db.RetryOpen);
        Assert.Equal("NeedsOperator", Read().Diagnostics!.Mode);
        Assert.NotNull(Send(Operation.Resume).Error);
        Assert.NotNull(Send(Operation.Backup).Error);
        using var restart = new Store(folder, true, clock.Now, Uptime(), diagnostic: true);
        Assert.True(restart.Unavailable);
        Assert.Equal(original, File.ReadAllBytes(path));
        Assert.Empty(restart.Snapshots());
    }
}
