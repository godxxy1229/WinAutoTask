using WinAutoTask.Core;
using WinAutoTask.Service;
using Xunit;

namespace WinAutoTask.Tests;

public sealed partial class EngineTests
{
    void RestoreWallTime(DateTimeOffset now)
    {
        boot += now - clock.Now; // A correction does not advance simulated uptime.
        clock.Now = now;
    }

    void ReopenLedger(bool diagnostic = false)
    {
        db.Dispose();
        db = new Store(folder, true, clock.Now, Uptime(), diagnostic);
    }

    [Theory]
    [InlineData(400)]
    [InlineData(401)]
    public async Task RestoreLedgerClockCorrectionCannotAgeOutTheUnverifiedOriginal(int days)
    {
        var corrected = clock.Now;
        var slot = Assert.Single(Planner.Next(r, corrected, TimeZoneInfo.Utc));
        Assert.True(db.Save(db.Current with { Rules = [r] }));
        await db.BackupAsync(corrected);
        var name = Assert.Single(db.Snapshots());
        Assert.True(db.Claim(slot, slot.Due));
        db.Finish(slot, Result.Ok("done"), slot.Due);

        // Keep the uncheckpointed delivery. Diagnose an empty main file, then
        // supply the real pair without opening it again before the swap.
        var live = Path.Combine(folder, "state.db");
        static byte[] ReadShared(string file)
        {
            using var stream = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var data = new byte[stream.Length];
            stream.ReadExactly(data);
            return data;
        }
        var main = ReadShared(live);
        var wal = ReadShared(live + "-wal");
        Assert.NotEmpty(wal);
        db.Dispose();
        File.WriteAllBytes(live, []);
        RestoreWallTime(corrected.AddDays(-days));
        ReopenLedger(diagnostic: true);
        Assert.True(db.Unavailable);
        File.WriteAllBytes(live, main);
        File.WriteAllBytes(live + "-wal", wal);
        Assert.True(db.Restore(name, clock.Now, Uptime(), storageFault: true));
        var saved = Path.Combine(Assert.Single(Directory.GetDirectories(folder, "before-restore-*")), "state.db");

        RestoreWallTime(corrected);
        ReopenLedger();
        Assert.True(db.ClockReview);
        db.ResetClock(corrected);
        for (int i = 0; i < 2; i++)
        {
            ReopenLedger();
            Assert.False(db.ClockReview);
            Assert.True(db.Restore(name, clock.Now, Uptime()));
            Assert.True(db.Current.Paused && db.ClockReview);
            Assert.False(Assert.Single(db.Current.Rules).Enabled);
            db.ResetClock(clock.Now);
            Assert.Equal(main, File.ReadAllBytes(saved));
            Assert.Equal(wal, File.ReadAllBytes(saved + "-wal"));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RestoreLedgerOnlyFutureUnsentGapSkipsReopenInEitherOrder(bool acceptFirst)
    {
        var accepted = clock.Now;
        var slots = Enumerable.Range(0, 10).Select(i => accepted.AddSeconds(i - 1))
            .Select(due => new Occurrence(r, due, FormattableString.Invariant($"{due:yyyyMMdd/HHmmss}"))).ToArray();
        RestoreWallTime(accepted.AddMinutes(1));
        db.SkipBatch(slots[..3], clock.Now, Reasons.Decode("clock_gap"));
        db.SkipBatch([slots[3]], clock.Now, Reasons.Decode("service_gap"));
        db.SkipBatch([slots[4]], clock.Now, Reasons.Decode("storage_busy"));
        db.SkipBatch([slots[5]], clock.Now, Reasons.Decode("pause_all"));
        db.SkipBatch([slots[6]], clock.Now, Reasons.Decode("clock_gap_cancel"));
        Assert.True(db.Claim(slots[7], clock.Now));
        db.Finish(slots[7], new(Outcome.Skipped, Reasons.Decode("clock_gap"), Sent: true), clock.Now);
        Assert.True(db.Claim(slots[8], clock.Now));
        db.Finish(slots[8], Result.Ok("done"), clock.Now);
        Assert.True(db.Claim(slots[9], clock.Now)); // Interrupted before a result.
        db.Cursor(clock.Now);
        await db.BackupAsync(clock.Now);
        var name = Assert.Single(db.Snapshots());
        RestoreWallTime(accepted);
        if (acceptFirst) db.ResetClock(accepted);
        ReopenLedger();
        Assert.False(db.Restore(name, accepted, Uptime()));
        Assert.Equal(!acceptFirst, db.ClockReview);
        if (!acceptFirst) db.ResetClock(accepted);
        ReopenLedger();
        Assert.False(db.Restore(name, accepted, Uptime()));
        ReopenLedger();
        Assert.True(db.Current.Paused);
        Assert.False(db.ClockReview);
        for (int i = 0; i < slots.Length; i++)
        {
            Assert.Equal(i is 2 or 3 or 4, db.Claim(slots[i], slots[i].Due));
            Assert.False(db.Claim(slots[i], slots[i].Due));
        }
    }

    [Fact]
    public async Task RestoreLedgerClockAcceptanceRefreshesPreviewAndKeepsNonCalendarKeysConsumed()
    {
        Assert.True(db.Save(db.Current with { Rules = [r] }));
        var slot = Assert.Single(Planner.Next(r, clock.Now, TimeZoneInfo.Utc));
        var other = new[] { $"boot/{db.Boot}/540", $"idle/{db.Boot}/1/a/60", "display/1/1/test", "key/1" }
            .Select(key => slot with { Key = key }).ToArray();
        db.SkipBatch([slot, .. other], slot.Due, Reasons.Decode("storage_busy"));
        await db.BackupAsync(clock.Now);
        var name = Assert.Single(db.Snapshots());
        Assert.Single(db.FutureClaims(clock.Now, TimeZoneInfo.Utc)!);
        db.ResetClock(clock.Now);
        Assert.Empty(db.FutureClaims(clock.Now, TimeZoneInfo.Utc) ?? []);
        Assert.All(other, item => Assert.False(db.Claim(item, slot.Due)));
        Assert.False(db.Restore(name, clock.Now, Uptime()));
        ReopenLedger();
        Assert.True(db.Claim(slot, slot.Due));
        Assert.All(other, item => Assert.False(db.Claim(item, slot.Due)));
    }

    [Fact]
    public async Task RestoreLedgerRequiresAnAcceptanceAfterTheGapWasSaved()
    {
        var slot = Assert.Single(Planner.Next(r, clock.Now, TimeZoneInfo.Utc));
        db.ResetClock(clock.Now);
        db.SkipBatch([slot], slot.Due, Reasons.Decode("clock_gap"));
        await db.BackupAsync(clock.Now);
        var name = Assert.Single(db.Snapshots());
        Assert.False(db.Restore(name, clock.Now, Uptime()));
        Assert.False(db.Claim(slot, clock.Now));
        db.ResetClock(clock.Now); // Same wall instant, different operator decision.
        ReopenLedger();
        Assert.False(db.Restore(name, clock.Now, Uptime()));
        Assert.True(db.Claim(slot, slot.Due));
    }

    [Theory]
    [InlineData(400, false, true)]
    [InlineData(401, false, false)]
    [InlineData(401, true, true)]
    public async Task RestoreLedgerAgesOnlyFromAnAcceptedCheckpoint(int days, bool damage, bool review)
    {
        Assert.True(db.Save(db.Current with { Rules = [r] }));
        await db.BackupAsync(clock.Now);
        var name = Assert.Single(db.Snapshots());
        Assert.True(db.Restore(name, clock.Now, Uptime(), storageFault: true));
        db.ResetClock(clock.Now);
        if (damage) RecoverySql(Path.Combine(folder, "state.db"), "UPDATE meta SET v='?' WHERE k='restore-unverified'");
        clock.Now = clock.Now.AddDays(days); // Uptime advanced by exactly the same amount.
        db.Cursor(clock.Now);
        ReopenLedger();
        Assert.Equal(review, db.Restore(name, clock.Now, Uptime()));
        Assert.Equal(review, db.ClockReview);
        Assert.Equal(!review, Assert.Single(db.Current.Rules).Enabled);
    }

    [Theory]
    [InlineData("DROP TABLE archive")]
    [InlineData("UPDATE archive SET at=NULL")]
    [InlineData("UPDATE archive SET at='unknown'")]
    [InlineData("UPDATE archive SET at=9223372036854775807")]
    [InlineData("UPDATE archive SET id='broken'")]
    [InlineData("UPDATE archive SET slot=NULL")]
    [InlineData("UPDATE archive SET slot=''")]
    public async Task RestoreLedgerIncompleteLiveClaimsRequireReviewBeforeMigration(string damage)
    {
        Assert.True(db.Save(db.Current with { Rules = [r] }));
        await db.BackupAsync(clock.Now);
        var name = Assert.Single(db.Snapshots());
        var slot = Assert.Single(Planner.Next(r, clock.Now, TimeZoneInfo.Utc));
        Assert.True(db.Claim(slot, slot.Due));
        db.Finish(slot, Result.Ok("done"), slot.Due);
        Assert.False(db.Restore(name, slot.Due, Uptime()));
        Assert.False(db.Claim(slot, slot.Due));
        var original = Assert.Single(Directory.GetDirectories(folder, "before-restore-*"));
        db.Dispose();
        var live = Path.Combine(folder, "state.db");
        Assert.Equal("ok", RecoverySql(live, damage + "; PRAGMA integrity_check"));
        ReopenLedger(diagnostic: true);
        Assert.True(db.Unavailable);
        Assert.True(db.Restore(name, clock.Now, Uptime(), storageFault: true));
        ReopenLedger();
        Assert.True(db.Current.Paused && db.ClockReview);
        Assert.False(Assert.Single(db.Current.Rules).Enabled);
        Assert.True(File.Exists(Path.Combine(original, "state.db")));
    }

    [Theory]
    [InlineData("NULL,'slot',1")]
    [InlineData("'broken','slot',1")]
    [InlineData("'0123456789abcdef0123456789abcdef','slot',NULL")]
    public async Task RestoreLedgerInvalidSnapshotCannotReplaceLiveProfileOrAdvertiseItsCount(string row)
    {
        await db.BackupAsync(clock.Now);
        var name = Assert.Single(db.Snapshots());
        Assert.True(db.Save(db.Current with { Rules = [r] }));
        RecoverySql(Path.Combine(folder, name), $"INSERT INTO archive VALUES({row})");
        Assert.Null(db.SnapshotRuleCount(name));
        Assert.Throws<InvalidDataException>(() => db.Restore(name, clock.Now, Uptime()));
        Assert.Equal(r, Assert.Single(db.Current.Rules));
        Assert.Empty(Directory.GetDirectories(folder, "before-restore-*"));
    }

    [Fact]
    public async Task RestoreLedgerDoesNotInheritAProtectedSnapshotPublication()
    {
        await db.BackupAsync(clock.Now);
        var name = Assert.Single(db.Snapshots());
        RecoverySql(Path.Combine(folder, name), "INSERT OR REPLACE INTO meta VALUES('protected-snapshot','stale')");
        Assert.False(db.Restore(name, clock.Now, Uptime()));
        ReopenLedger();
        Assert.Null(RecoverySql(Path.Combine(folder, "state.db"), "SELECT v FROM meta WHERE k='protected-snapshot'"));
    }
}
