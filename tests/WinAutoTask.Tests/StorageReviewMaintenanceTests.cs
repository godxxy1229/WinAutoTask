using WinAutoTask.Core;
using WinAutoTask.Service;
using Xunit;

namespace WinAutoTask.Tests;

public sealed partial class EngineTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StorageReviewDailyRetentionContinuesBehindBlockedPublication(bool damaged)
    {
        var (name, pending) = await CommitForReview();
        if (damaged) File.WriteAllText(pending, "broken");
        var before = File.ReadAllBytes(Path.Combine(folder, name));
        var draft = File.ReadAllBytes(pending);
        using var deny = damaged ? null : File.Open(pending, FileMode.Open, FileAccess.Read, FileShare.Read);
        Open();
        var now = clock.Now;
        var rule = Assert.Single(db.Current.Rules);
        var claims = Enumerable.Range(0, 502).Select(i => new Occurrence(rule, now, $"event/{i}")).ToArray();
        db.SkipBatch(claims, now, "skip");
        RecoverySql(Path.Combine(folder, "state.db"), $"""
            INSERT INTO archive VALUES('{rule.Id:N}','event/0',{now.AddDays(-399).ToUnixTimeMilliseconds()});
            INSERT INTO archive VALUES('{rule.Id:N}','expired',{now.AddDays(-399).ToUnixTimeMilliseconds()});
            """);
        Step(2 * 86400000);
        await engine.DisposeAsync();
        Assert.Equal(500, CountIn("runs"));
        Assert.Equal(2, CountIn("archive"));
        Assert.False(db.Claim(claims[0], clock.Now));
        Assert.True(db.PublicationFailed);
        Open();
        var activeClaim = new Occurrence(rule, now, "inflight");
        Assert.True(db.Claim(activeClaim, now));
        Step(7 * 86400000);
        await engine.DisposeAsync();
        Assert.Equal(1, CountIn("runs"));
        Assert.Equal(502, CountIn("archive"));
        Assert.Equal(0, CountIn("edits"));
        Assert.Empty(db.History(0, null, clock.Now));
        Assert.False(db.Claim(claims[^1], clock.Now));
        Assert.False(db.Claim(activeClaim, clock.Now));
        Assert.True(db.PublicationFailed);
        Assert.Equal(before, File.ReadAllBytes(Path.Combine(folder, name)));
        Assert.Equal(draft, File.ReadAllBytes(pending));
        deny?.Dispose();
        if (!damaged)
        {
            await db.RetryPublicationAsync();
            Assert.Equal(3, db.SnapshotRuleCount(Assert.Single(db.Snapshots())));
            Assert.False(db.PublicationFailed);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StorageReviewCapacityStopsNewDraftsWithoutEvictionOrBlockingPauseAndRetention(bool bytes)
    {
        await engine.DisposeAsync();
        db.Dispose();
        db = new Store(folder, true, clock.Now, Uptime()) { RecoveryByteLimit = 2 * 1024 * 1024 };
        engine = new(db, true, new SandboxRegistrar(), clock, Uptime,
            (_, _) => throw new InvalidOperationException(), null, () => active);
        var rules = Enumerable.Range(1, 3).Select(i => r with
            { Name = $"Item {i}", Id = Guid.NewGuid(), Enabled = false }).ToArray();
        Assert.Null(Send(Operation.Save, rules).Error);
        var old = new Occurrence(rules[0], clock.Now.AddDays(-8), "old");
        db.SkipBatch([old], old.Due, "skip");
        await db.BackupAsync(clock.Now);
        var published = Assert.Single(db.Snapshots());
        using (var draft = await db.StageAsync(clock.Now, null)) Assert.NotNull(draft.Pending);
        var count = bytes ? 1 : Store.RecoveryFileLimit;
        var copies = Enumerable.Range(0, count).Select(_ =>
            Path.Combine(folder, $"{published}.{Guid.NewGuid():N}.pending.held")).ToArray();
        foreach (var copy in copies) File.WriteAllText(copy, "unresolved");
        if (bytes)
        {
            using var large = File.OpenWrite(copies[0]);
            large.SetLength(db.RecoveryByteLimit);
        }
        var before = db.Current;
        await Assert.ThrowsAsync<Store.RecoveryReviewException>(() => db.StageAsync(clock.Now, null));
        Assert.True(db.RecoveryReviewRequired);
        Assert.NotNull(Send(Operation.Save, rules[..1]).Error);
        Assert.Equal(before, db.Current);
        Assert.Empty(Directory.GetFiles(folder, "*.tmp"));
        Assert.Empty(Directory.GetFiles(folder, "*.pending"));
        Assert.Equal(published, Assert.Single(db.Snapshots()));
        Assert.Null(Send(Operation.Pause).Error);
        Assert.Null(Send(Operation.Save, rules[..2]).Error);
        await db.BackupAsync(clock.Now.AddSeconds(1), maintenance: true);
        Assert.Equal(0, CountIn("runs"));
        Assert.False(db.Claim(old, clock.Now));
        Assert.Equal(2, db.SnapshotRuleCount(Assert.Single(db.Snapshots())));
        Assert.All(copies, p => Assert.Equal(bytes ? db.RecoveryByteLimit : 10, new FileInfo(p).Length));
    }

    [Fact]
    public async Task StorageReviewRepeatedPrecommitInterruptionsNeverEvictTheFirstCommittedCopy()
    {
        var (name, pending) = await CommitForReview();
        var first = File.ReadAllBytes(pending);
        Assert.False(db.Restore(name, clock.Now, Uptime()));
        var saved = Assert.Single(Directory.GetDirectories(folder, "before-restore-*"));
        var record = File.ReadAllText(Path.Combine(saved, "recovery.json"));
        Assert.Contains($"\"Committed\":\"{Path.GetFileName(pending)}\"", record);
        int denied = 0;
        for (int i = 0; i < 64; i++)
        {
            try
            {
                using var draft = await db.StageAsync(clock.Now, null);
                Open(); // Completed file, no corresponding SQLite commit.
            }
            catch (Store.RecoveryReviewException)
            {
                denied++;
            }
        }
        Assert.InRange(denied, 1, 63);
        Assert.True(db.RecoveryReviewRequired);
        Assert.Equal(first, File.ReadAllBytes(pending + ".held"));
        Assert.Equal(record, File.ReadAllText(Path.Combine(saved, "recovery.json")));
        Assert.Empty(Directory.GetFiles(folder, "*.pending"));
        Assert.Equal(name, Assert.Single(db.Snapshots()));
        var files = Directory.GetFiles(folder, "*.held").Concat(Directory.GetFiles(saved)).ToArray();
        Assert.True(files.Length <= Store.RecoveryFileLimit);
        Assert.True(files.Sum(p => new FileInfo(p).Length) <= db.RecoveryByteLimit);
    }

    [Fact]
    public async Task StorageReviewDeniedRestoreKeepsOriginalAndCommittedKeyUntilCapacityIsAvailable()
    {
        var (name, pending) = await CommitForReview();
        var before = db.Current;
        var live = Path.Combine(folder, "state.db");
        var bytes = File.ReadAllBytes(pending);
        for (int i = 0; i < Store.RecoveryFileLimit - 1; i++)
            File.WriteAllText(Path.Combine(folder, $"{name}.{Guid.NewGuid():N}.pending.held"), "held");
        Assert.Throws<Store.RecoveryReviewException>(() => db.Restore(name, clock.Now, Uptime()));
        Assert.Equal(before, db.Current);
        Assert.True(db.Probe());
        Assert.Equal(bytes, File.ReadAllBytes(pending));
        Assert.Equal(Path.GetFileName(pending), RecoverySql(live, "SELECT v FROM meta WHERE k='protected-snapshot'"));
        Assert.Empty(Directory.GetDirectories(folder, "before-restore-*"));
        Assert.False(File.Exists(Path.Combine(folder, "restore.pending")));
        Open();
        Assert.Equal(3, db.SnapshotRuleCount(Assert.Single(db.Snapshots())));
        Assert.Equal(Store.RecoveryFileLimit - 1, Directory.GetFiles(folder, "*.held").Length);
    }
}
