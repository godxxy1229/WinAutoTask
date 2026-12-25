using Microsoft.Data.Sqlite;
using WinAutoTask.Core;
using WinAutoTask.Service;
using Xunit;

namespace WinAutoTask.Tests;

public sealed partial class EngineTests
{
    static object? RecoverySql(string path, string sql)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = path, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    [Theory]
    [InlineData("ALTER TABLE runs RENAME COLUMN sent TO sant")]
    [InlineData("ALTER TABLE archive RENAME COLUMN slot TO lost")]
    [InlineData("ALTER TABLE edits RENAME COLUMN kind TO lost")]
    [InlineData("DROP TABLE archive; CREATE TABLE archive(id TEXT,slot TEXT,at INTEGER)")]
    [InlineData("UPDATE edits SET at=9223372036854775807")]
    public async Task IncompatibleRestoreRetriesLeaveTheLiveProfileOpenAndUntouched(string damage)
    {
        var rule = r with { Enabled = false, Name = "snapshot" };
        Assert.Null(Send(Operation.Save, [rule]).Error);
        await db.BackupAsync(clock.Now);
        var name = Assert.Single(db.Snapshots());
        Assert.Null(Send(Operation.Save, [rule with { Name = "live-only" }]).Error);
        var version = db.Current.Version;
        Assert.Equal("ok", RecoverySql(Path.Combine(folder, name), damage + "; PRAGMA integrity_check"));
        Assert.Null(db.SnapshotRuleCount(name));
        for (int pass = 0; pass < 2; pass++)
        {
            Assert.True(Read().Diagnostics!.CanRestore);
            Assert.NotNull(RestoreStorageSnapshot(name).Error);
            Assert.False(db.Unavailable);
            Assert.True(db.Probe());
            Assert.Equal(version, db.Current.Version);
            Assert.Equal("live-only", Assert.Single(Read().Data.Rules).Name);
            Assert.Empty(Directory.GetDirectories(folder, "before-restore-*"));
            Assert.Empty(Directory.GetFiles(folder, "restore-*"));
            Assert.False(File.Exists(Path.Combine(folder, "restore.pending")));
        }
        Open();
        Assert.Equal("live-only", Assert.Single(Read().Data.Rules).Name);
    }

    [Fact]
    public async Task PublishedButUnopenableStageCannotRetireGoodCopiesOnRestartRetryOrBackup()
    {
        var rule = r with { Enabled = false, Name = "snapshot" };
        Assert.Null(Send(Operation.Save, [rule]).Error);
        await db.BackupAsync(clock.Now);
        string name = Assert.Single(db.Snapshots());
        Assert.Null(Send(Operation.Save, [rule with { Name = "first original" }]).Error);
        Assert.Null(RestoreStorageSnapshot(name).Error);
        var first = Assert.Single(Directory.GetDirectories(folder, "before-restore-*"));
        Assert.Null(Send(Operation.Save, [rule with { Name = "second original" }]).Error);
        await engine.DisposeAsync();
        db.Dispose();

        // Model an older publisher killed after the last rename. The digest
        // matches, but the startup UPDATE of interrupted runs cannot execute.
        var id = Guid.NewGuid();
        var stage = Path.Combine(folder, $"restore-{id:N}.tmp");
        var second = Path.Combine(folder, $"before-restore-{id:N}");
        File.Copy(Path.Combine(folder, name), stage);
        Assert.Equal("ok", RecoverySql(stage, "ALTER TABLE runs RENAME COLUMN sent TO sant; PRAGMA integrity_check"));
        File.WriteAllText(Marker, "restore");
        db.BeginRestore(id);
        foreach (var file in Directory.GetFiles(folder, "state.db*"))
            File.Move(file, Path.Combine(second, Path.GetFileName(file)));
        File.Move(stage, Path.Combine(folder, "state.db"));
        using var retry = new Store(folder, true, clock.Now, Uptime(), diagnostic: true);
        Assert.True(retry.Unavailable);
        Assert.False(File.Exists(Path.Combine(folder, "restore.pending")));
        static string SavedName(string dir) => Assert.Single(Json.Read<State>(Assert.IsType<string>(
            RecoverySql(Path.Combine(dir, "state.db"), "SELECT v FROM meta WHERE k='state'"))).Rules).Name;
        Assert.Equal("first original", SavedName(first));
        Assert.Equal("second original", SavedName(second));
        retry.Restore(name, clock.Now, Uptime());
        Assert.False(retry.Unavailable);
        Assert.True(retry.Current.Paused);
        retry.ResetClock(clock.Now);
        await retry.BackupAsync(clock.Now.AddMinutes(1));
        Assert.Equal("first original", SavedName(first));
        Assert.Equal("second original", SavedName(second));
    }

    [Fact]
    public async Task RestoringBeforeACompletedSlotCannotReplayItAfterClockAcceptanceAndRestart()
    {
        Ready();
        var slot = Assert.Single(Planner.Next(Assert.Single(db.Current.Rules), clock.Now, clock.LocalTimeZone));
        await db.BackupAsync(clock.Now);
        var name = Assert.Single(db.Snapshots());
        Step(1000);
        Step(20);
        var first = Assert.Single(Read().History);
        Assert.Equal(Outcome.Success, first.Status);
        Assert.Equal(slot.Due, first.Due);
        Assert.Null(Send(Operation.Pause).Error);
        boot = boot.AddMilliseconds(-60_020);
        Step(-60_020, true);
        Assert.True(Read().ClockHold);
        Assert.Null(RestoreStorageSnapshot(name).Error);
        Assert.True(db.Current.Paused);
        Assert.NotNull(Send(Operation.Resume).Error);
        Open();
        Assert.True(Read().ClockHold);
        Assert.Null(Send(Operation.AcceptClock).Error);
        Assert.Null(Send(Operation.Resume).Error);
        var rule = Assert.Single(db.Current.Rules);
        Assert.True(rule.Enabled);
        Assert.Equal(slot.Key, Assert.Single(Planner.Next(rule, clock.Now, clock.LocalTimeZone)).Key);
        for (int i = 0; i < 60; ++i) Step(1000);
        Step(20);
        Assert.Empty(Read().History);
        Assert.False(db.Claim(slot, clock.Now));
        Assert.True(db.Claim(Assert.Single(Planner.Next(rule, clock.Now, clock.LocalTimeZone)), clock.Now));
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task RestoreMergesRetainedKeysAcrossRetriesWithoutRevivingResultsOrFreezingGapSkips()
    {
        var now = clock.Now;
        var slots = Planner.Next(r, now, TimeZoneInfo.Utc, 7).ToArray();
        // The backup has a reversible gap skip for a slot delivered later.
        db.SkipBatch([slots[0]], now, "서비스 또는 시계 공백");
        await db.BackupAsync(now);
        var name = Assert.Single(db.Snapshots());
        db.ResetClock(now);
        Assert.True(db.Claim(slots[0], now));
        db.Finish(slots[0], Result.Ok("done"), now);
        Assert.True(db.Claim(slots[1], now));
        db.Finish(slots[1], Result.Unknown("timeout"), now);
        Assert.True(db.Claim(slots[2], now)); // Durable claim, final result lost.
        db.SkipBatch([slots[3]], now, "전체 일시 중지");
        db.SkipBatch([slots[4]], now, "서비스 또는 시계 공백");
        RecoverySql(Path.Combine(folder, "state.db"), $"""
            INSERT INTO archive VALUES('{r.Id:N}','{slots[5].Key}',{now.AddDays(-400).ToUnixTimeMilliseconds()});
            INSERT INTO archive VALUES('{r.Id:N}','{slots[6].Key}',{now.AddDays(-401).ToUnixTimeMilliseconds()});
            """);
        for (int pass = 0; pass < 2; pass++)
        {
            db.Restore(name, now, Uptime());
            Open();
            db.ResetClock(now);
            Assert.Empty(Read().History);
            foreach (int i in new[] { 0, 1, 2, 3, 5 }) Assert.False(db.Claim(slots[i], now));
            Assert.Equal(5, CountIn("archive"));
        }
        Assert.True(db.Claim(slots[4], now));
        Assert.True(db.Claim(slots[6], now));
        Assert.True(db.Claim(slots[0] with { Rule = r with { Id = Guid.NewGuid() } }, now));
    }

    [Fact]
    public async Task RestoreKeepsTheLiveBootIdentityAndItsClaimAcrossMaintenance()
    {
        string liveBoot = db.Boot;
        var rule = r with { Trigger = Trigger.AfterBoot, Minutes = 540 };
        var slot = new Occurrence(rule, clock.Now, $"boot/{liveBoot}/{rule.Minutes}");
        await db.BackupAsync(clock.Now);
        var name = Assert.Single(db.Snapshots());
        // Close enough for startup to consider it the same boot, but using
        // the backup's value would generate a different occurrence key.
        RecoverySql(Path.Combine(folder, name), "UPDATE meta SET v=CAST(v AS INTEGER)+60 WHERE k='boot'");
        Assert.True(db.Claim(slot, clock.Now));
        db.Finish(slot, Result.Unknown("timeout"), clock.Now);
        db.Restore(name, clock.Now, Uptime());
        await db.BackupAsync(clock.Now.AddDays(8), maintenance: true);
        Open();
        Assert.Equal(liveBoot, db.Boot);
        Assert.False(db.Claim(slot, clock.Now));
        Assert.Empty(Read().History);
    }

    [Fact]
    public async Task MissingLiveHistoryRequiresExplicitRuleReviewEvenAfterASecondRestore()
    {
        Ready();
        await db.BackupAsync(clock.Now);
        var name = Assert.Single(db.Snapshots());
        await engine.DisposeAsync();
        db.Dispose();
        File.WriteAllText(Path.Combine(folder, "state.db"), "damaged");
        db = new Store(folder, true, clock.Now, Uptime(), diagnostic: true);
        engine = new(db, true, new SandboxRegistrar(), clock, Uptime, (_, _) => throw new InvalidOperationException());
        Assert.True(db.Unavailable);
        for (int pass = 0; pass < 2; pass++)
        {
            var restored = RestoreStorageSnapshot(name);
            Assert.Null(restored.Error);
            Assert.NotNull(restored.Alert);
            Open();
            Assert.True(Read().ClockHold);
            Assert.True(db.Current.Paused);
            Assert.Null(db.Current.Until);
            Assert.False(Assert.Single(db.Current.Rules).Enabled);
            Assert.NotNull(Send(Operation.Resume).Error);
            Assert.Null(Send(Operation.AcceptClock).Error);
        }
        Assert.Null(Send(Operation.Resume).Error);
        Step(1000);
        Assert.Empty(Read().History);
    }

    [Fact]
    public async Task RestoreDropsTimedPauseAcknowledgmentFromTheSnapshot()
    {
        Assert.True(db.Save(db.Current with { Until = clock.Now.AddMinutes(2) }, waitForTray: true));
        await db.BackupAsync(clock.Now);
        var name = Assert.Single(db.Snapshots());
        const string query = "SELECT v FROM meta WHERE k='tray-ack'";
        Assert.NotNull(RecoverySql(Path.Combine(folder, name), query));
        db.Restore(name, clock.Now, Uptime());
        Open();
        Assert.True(db.Current.Paused);
        Assert.Null(db.Current.Until);
        Assert.False(db.PendingTrayAck);
        Assert.Null(RecoverySql(Path.Combine(folder, "state.db"), query));
    }

    [Fact]
    public void LockedPreviousBackupDoesNotHideANewerPublicationAfterClockRollback()
    {
        Assert.Null(Send(Operation.Backup).Error);
        var oldName = Assert.Single(db.Snapshots());
        var old = Path.Combine(folder, oldName);
        Assert.Equal(0, db.SnapshotRuleCount(oldName));
        boot = boot.AddMinutes(-1);
        Step(-60_000, true);
        Assert.Null(Send(Operation.AcceptClock).Error);
        Assert.Null(Send(Operation.Save, [r with { Enabled = false }]).Error);
        string fresh;
        using (File.Open(old, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Assert.Null(Send(Operation.Backup).Error);
            Assert.Equal(2, Directory.GetFiles(folder, "snapshot-*.bak").Length);
            fresh = Assert.Single(db.Snapshots());
            Assert.NotEqual(oldName, fresh);
            Assert.Equal(1, db.SnapshotRuleCount(fresh));
            Assert.Equal(fresh, Assert.Single(Read().Diagnostics!.Backups));
        }
        File.SetLastWriteTimeUtc(old, File.GetLastWriteTimeUtc(Path.Combine(folder, fresh)).AddDays(1));
        using (File.Open(old, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.Equal(fresh, Assert.Single(db.Snapshots()));
        Open();
        Assert.Equal(fresh, Assert.Single(Read().Diagnostics!.Backups));
        Assert.Null(RestoreStorageSnapshot(fresh).Error);
        Assert.Equal(r.Id, Assert.Single(db.Current.Rules).Id);
        Step(1000);
        Assert.Null(Send(Operation.Backup).Error);
        Assert.Single(Directory.GetFiles(folder, "snapshot-*.bak"));
    }
}
