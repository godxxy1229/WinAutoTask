using System.Text.Json.Nodes;
using WinAutoTask.Core;
using WinAutoTask.Service;
using Xunit;

namespace WinAutoTask.Tests;

public sealed partial class EngineTests
{
    [Theory]
    [InlineData("-wal")]
    [InlineData("-shm")]
    [InlineData("-journal")]
    public async Task StorageReviewOrphanSidecarCannotReplaceTheLastGoodBackup(string suffix)
    {
        await db.BackupAsync(clock.Now);
        var good = Assert.Single(db.Snapshots());
        var bytes = File.ReadAllBytes(Path.Combine(folder, good));
        var next = clock.Now.AddSeconds(1);
        var name = "snapshot-" + next.ToString("yyyyMMdd-HHmmss-fff", System.Globalization.CultureInfo.InvariantCulture) + ".bak";
        var stale = Path.Combine(folder, name + suffix);
        File.WriteAllText(stale, "unpaired");
        await Assert.ThrowsAsync<Store.RecoveryReviewException>(() => db.BackupAsync(next));
        Assert.True(db.RecoveryReviewRequired);
        Assert.Equal(good, Assert.Single(db.Snapshots()));
        Assert.Equal(bytes, File.ReadAllBytes(Path.Combine(folder, good)));
        Assert.False(File.Exists(Path.Combine(folder, name)));
        Assert.Equal("unpaired", File.ReadAllText(stale));
        Assert.False(db.Restore(good, next, Uptime() + 1000));
    }

    [Theory]
    [InlineData("-wal")]
    [InlineData("-shm")]
    [InlineData("-journal")]
    public async Task StorageReviewCannotReuseBackupWithUnverifiedSidecarForProtectedEdit(string suffix)
    {
        Assert.True(db.Save(db.Current with { Rules = [r] }, clock.Now));
        await db.BackupAsync(clock.Now);
        var file = Assert.Single(db.Snapshots());
        var bytes = File.ReadAllBytes(Path.Combine(folder, file));
        var stale = Path.Combine(folder, file + suffix);
        File.WriteAllText(stale, "unpaired");
        await Assert.ThrowsAsync<Store.RecoveryReviewException>(() => db.StageAsync(clock.Now.AddSeconds(1), [r]));
        Assert.True(db.RecoveryReviewRequired);
        Assert.Empty(db.Snapshots());
        Assert.Null(db.SnapshotRuleCount(file));
        Assert.Equal(bytes, File.ReadAllBytes(Path.Combine(folder, file)));
        Assert.Equal("unpaired", File.ReadAllText(stale));
        File.Delete(stale);
        Assert.Equal(file, Assert.Single(db.Snapshots()));
        Assert.Equal(1, db.SnapshotRuleCount(file));
    }

    async Task<(string Backup, string Pending)> CommitForReview()
    {
        var a = r with { Name = "A", Enabled = false };
        Assert.True(db.Save(db.Current with { Rules = [a] }, clock.Now));
        await db.BackupAsync(clock.Now.AddSeconds(-1));
        var backup = Assert.Single(db.Snapshots());
        Assert.True(db.Save(db.Current with
        {
            Rules = [a, a with { Id = Guid.NewGuid(), Name = "B" }, a with { Id = Guid.NewGuid(), Name = "C" }]
        }, clock.Now));
        using var draft = await db.StageAsync(clock.Now, null);
        Assert.True(db.CommitEdit(db.Current with { Rules = [a] }, clock.Now, false, draft, null));
        using (File.Open(draft.Pending!, FileMode.Open, FileAccess.Read, FileShare.Read))
            db.PublishCommitted(draft);
        Assert.True(db.PublicationFailed);
        Assert.True(db.Save(db.Current with { Rules = [a with { Name = "A2" }] }, clock.Now));
        return (backup, draft.Pending!);
    }

    [Theory]
    [InlineData("-wal", false)]
    [InlineData("-shm", true)]
    public async Task StorageReviewKeepsCommittedCopyAndItsOriginalWalAcrossRestoreAndExpiry(string suffix, bool locked)
    {
        var (name, pending) = await CommitForReview();
        var bytes = File.ReadAllBytes(pending);
        var backup = File.ReadAllBytes(Path.Combine(folder, name));
        var live = Path.Combine(folder, "state.db");
        static byte[] ReadShared(string path)
        {
            using var source = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var data = new byte[source.Length];
            source.ReadExactly(data);
            return data;
        }
        var main = ReadShared(live);
        var wal = ReadShared(live + "-wal");
        Assert.NotEmpty(wal);
        await engine.DisposeAsync();
        db.Dispose();
        File.WriteAllBytes(live, main);
        File.WriteAllBytes(live + "-wal", wal);
        using var hold = locked ? File.Open(pending, FileMode.Open, FileAccess.Read, FileShare.None) : null;
        using (File.Open(live + suffix, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            db = new Store(folder, true, clock.Now, Uptime(), diagnostic: true);
            Assert.True(db.Unavailable);
            engine = new(db, true, new SandboxRegistrar(), clock, Uptime,
                (_, _) => throw new InvalidOperationException(), null, () => active);
            for (int i = 0; i < 4; i++) Step(6000);
            Assert.True(Read().Diagnostics!.CanRestore);
        }
        var response = RestoreStorageSnapshot(name);
        Assert.Null(response.Error);
        Assert.Contains(Store.RecoveryReviewMessage, response.Alert);
        Assert.True(db.Current.Paused && db.ClockReview && db.RecoveryReviewRequired);
        Assert.Equal("A", Assert.Single(db.Current.Rules).Name);
        Assert.False(db.PublicationFailed);
        var saved = Assert.Single(Directory.GetDirectories(folder, "before-restore-*"));
        var original = Path.Combine(saved, "state.db");
        Assert.Equal(main, File.ReadAllBytes(original));
        Assert.Equal(wal, File.ReadAllBytes(original + "-wal"));
        var manifest = JsonNode.Parse(File.ReadAllText(Path.Combine(saved, "recovery.json")))!;
        var entry = manifest["Inventory"]!["Drafts"]![0]!;
        Assert.Equal(Path.GetFileName(pending), entry["Name"]!.GetValue<string>());
        Assert.Equal(bytes.LongLength, entry["Bytes"]!.GetValue<long>());
        Assert.Equal(locked, entry["Digest"] == null);
        hold?.Dispose();
        Assert.Equal(bytes, File.ReadAllBytes(locked ? pending : pending + ".held"));
        for (int i = 0; i < 2; ++i)
        {
            Open();
            db.CleanTemporary();
            Assert.Equal(name, Assert.Single(db.Snapshots()));
            Assert.Equal(backup, File.ReadAllBytes(Path.Combine(folder, name)));
            Assert.Equal(bytes, File.ReadAllBytes(pending + ".held"));
            Assert.True(db.RecoveryReviewRequired);
        }
        db.ResetClock(clock.Now);
        clock.Now = clock.Now.AddDays(401);
        db.Cursor(clock.Now);
        Assert.False(db.Restore(name, clock.Now, Uptime()));
        await db.BackupAsync(clock.Now, maintenance: true);
        Open();
        Assert.Equal(bytes, File.ReadAllBytes(pending + ".held"));
        Assert.Equal(wal, File.ReadAllBytes(original + "-wal"));
        Assert.Equal(Path.GetFileName(pending), RecoverySql(original, "SELECT v FROM meta WHERE k='protected-snapshot'"));
        Assert.Equal("A2", Assert.Single(Json.Read<State>(Assert.IsType<string>(
            RecoverySql(original, "SELECT v FROM meta WHERE k='state'"))).Rules).Name);
        Assert.Equal(1, db.SnapshotRuleCount(Assert.Single(db.Snapshots())));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task StorageReviewInterruptionUsesOnlyTheWinningDatabaseForPublication(bool published, bool legacy)
    {
        var (name, pending) = await CommitForReview();
        var data = File.ReadAllBytes(pending);
        await engine.DisposeAsync();
        db.Dispose();
        var id = Guid.NewGuid();
        var stage = Path.Combine(folder, $"restore-{id:N}.tmp");
        var saved = Path.Combine(folder, $"before-restore-{id:N}");
        var intent = Path.Combine(folder, "restore.pending");
        File.Copy(Path.Combine(folder, name), stage);
        File.WriteAllText(Marker, "restore");
        db.BeginRestore(id);
        var manifest = JsonNode.Parse(File.ReadAllText(intent))!.AsObject();
        Assert.Equal(2, manifest["Version"]!.GetValue<int>());
        if (legacy)
        {
            manifest.Remove("Inventory");
            manifest["Version"] = 1;
            File.WriteAllText(intent, manifest.ToJsonString());
        }
        foreach (var file in Directory.GetFiles(folder, "state.db*"))
            File.Move(file, Path.Combine(saved, Path.GetFileName(file)));
        if (published) File.Move(stage, Path.Combine(folder, "state.db"));
        for (int pass = 0; pass < 2; ++pass)
        {
            Open();
            Assert.False(File.Exists(intent));
            Assert.True(db.Current.Paused);
            Assert.Equal(published ? "A" : "A2", Assert.Single(db.Current.Rules).Name);
            Assert.Equal(published ? 1 : 3, db.SnapshotRuleCount(Assert.Single(db.Snapshots())));
            Assert.Equal(published, File.Exists(Path.Combine(saved, "recovery.json")));
            Assert.Equal(data, File.ReadAllBytes(published ? pending + ".held" :
                Path.Combine(folder, Assert.Single(db.Snapshots()))));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StorageReviewSecondaryBackupMoveIsRestartableAfterTheMainSwap(bool moved)
    {
        await db.BackupAsync(clock.Now.AddSeconds(-1));
        var old = Assert.Single(db.Snapshots());
        var previous = Path.Combine(folder, old);
        var bytes = File.ReadAllBytes(previous);
        Assert.True(db.Save(db.Current with { Rules = [r] }));
        using (File.Open(previous, FileMode.Open, FileAccess.Read, FileShare.Read))
            await db.BackupAsync(clock.Now);
        var selected = Assert.Single(db.Snapshots());
        await engine.DisposeAsync();
        db.Dispose();
        var id = Guid.NewGuid();
        var stage = Path.Combine(folder, $"restore-{id:N}.tmp");
        var saved = Path.Combine(folder, $"before-restore-{id:N}");
        File.Copy(Path.Combine(folder, selected), stage);
        File.WriteAllText(Marker, "restore");
        db.BeginRestore(id, selected);
        File.Move(Path.Combine(folder, "state.db"), Path.Combine(saved, "state.db"));
        File.Move(stage, Path.Combine(folder, "state.db"));
        if (moved) File.Move(previous, Path.Combine(saved, old));
        for (int i = 0; i < 2; i++)
        {
            Open();
            Assert.Equal(selected, Assert.Single(db.Snapshots()));
            Assert.Equal(bytes, File.ReadAllBytes(Path.Combine(saved, old)));
            Assert.True(File.Exists(Path.Combine(saved, "recovery.json")));
            Assert.False(File.Exists(Path.Combine(folder, "restore.pending")));
            Assert.True(db.Current.Paused);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StorageReviewMissingProfileCannotInitializeOverItsOnlyCandidate(bool held)
    {
        var (backup, pending) = await CommitForReview();
        var bytes = File.ReadAllBytes(pending);
        await engine.DisposeAsync();
        db.Dispose();
        File.Delete(Path.Combine(folder, backup));
        File.Delete(Path.Combine(folder, "state.db"));
        if (held) File.Move(pending, pending + ".held");
        for (int pass = 0; pass < 2; pass++)
        {
            using var reopen = new Store(folder, true, clock.Now, Uptime(), diagnostic: true);
            Assert.True(reopen.Unavailable && reopen.RecoveryReviewRequired);
            Assert.False(File.Exists(Path.Combine(folder, "state.db")));
            Assert.Empty(reopen.Snapshots());
            Assert.Equal(bytes, File.ReadAllBytes(held ? pending + ".held" : pending));
        }
    }

    [Fact]
    public async Task StorageReviewNoPromotionOrOverwriteWhenAnUnknownDraftCollides()
    {
        await db.BackupAsync(clock.Now.AddSeconds(-1));
        var name = Assert.Single(db.Snapshots());
        using var draft = await db.StageAsync(clock.Now, null);
        var pending = draft.Pending!;
        var data = File.ReadAllBytes(pending);
        File.WriteAllText(pending + ".held", "other");
        for (int i = 0; i < 2; ++i)
        {
            Open();
            Assert.True(db.RecoveryReviewRequired);
            Assert.False(db.PublicationFailed);
            Assert.Equal(name, Assert.Single(db.Snapshots()));
            Assert.Equal(data, File.ReadAllBytes(pending));
            Assert.Equal("other", File.ReadAllText(pending + ".held"));
        }
    }

    [Fact]
    public async Task StorageReviewCommittedNameCannotAuthorizeAnUnrelatedValidDatabase()
    {
        var (backup, pending) = await CommitForReview();
        var published = Path.Combine(folder, backup);
        var priorBytes = File.ReadAllBytes(published);
        var committedBytes = File.ReadAllBytes(pending);
        File.Copy(published, pending, overwrite: true);
        await Assert.ThrowsAsync<Store.RecoveryReviewException>(db.RetryPublicationAsync);
        Open();
        Assert.True(db.PublicationFailed && db.RecoveryReviewRequired);
        Assert.Equal(priorBytes, File.ReadAllBytes(published));
        Assert.Equal(priorBytes, File.ReadAllBytes(pending));
        File.WriteAllBytes(pending, committedBytes);
        Open();
        Assert.False(db.PublicationFailed);
        Assert.Equal(3, db.SnapshotRuleCount(Assert.Single(db.Snapshots())));
    }

    [Fact]
    public async Task StorageReviewLegacyCommittedDraftWithoutAnEmbeddedTagStillPublishes()
    {
        var (_, pending) = await CommitForReview();
        const string legacy = "DELETE FROM meta WHERE k='snapshot-draft'";
        RecoverySql(pending, legacy);
        RecoverySql(Path.Combine(folder, "state.db"), legacy);
        Open();
        Assert.False(db.PublicationFailed);
        Assert.False(File.Exists(pending));
        Assert.Equal(3, db.SnapshotRuleCount(Assert.Single(db.Snapshots())));
    }

    [Fact]
    public async Task StorageReviewMissingDraftCannotCommitAProtectedEdit()
    {
        var before = db.Current;
        using var draft = await db.StageAsync(clock.Now, null);
        File.Delete(draft.Pending!);
        Assert.Throws<FileNotFoundException>(() =>
            db.CommitEdit(before with { Rules = [r] }, clock.Now, false, draft, null));
        Assert.False(draft.Committed);
        Assert.Equal(before, db.Current);
        Open();
        Assert.Equal(before.Version, db.Current.Version);
        Assert.Empty(db.Current.Rules);
        Assert.Empty(db.Snapshots());
    }

    [Fact]
    public async Task StorageReviewLockedLatestNeverMakesAnOlderCopyAuthoritative()
    {
        await db.BackupAsync(clock.Now.AddSeconds(-1));
        var old = Assert.Single(db.Snapshots());
        var previous = Path.Combine(folder, old);
        var bytes = File.ReadAllBytes(previous);
        Assert.True(db.Save(db.Current with { Rules = [r] }));
        using (File.Open(previous, FileMode.Open, FileAccess.Read, FileShare.Read))
            await db.BackupAsync(clock.Now);
        var latest = Assert.Single(db.Snapshots());
        var current = Path.Combine(folder, latest);
        Assert.NotEqual(old, latest);
        Open();
        using (File.Open(current, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.Empty(db.Snapshots());
            Assert.Equal(Store.RecoveryReviewMessage, RestoreStorageSnapshot(old).Error);
            Assert.Empty(Directory.GetDirectories(folder, "before-restore-*"));
        }
        Assert.Equal(Store.RecoveryReviewMessage, RestoreStorageSnapshot(old).Error);
        Assert.Null(RestoreStorageSnapshot(latest).Error);
        var saved = Assert.Single(Directory.GetDirectories(folder, "before-restore-*"));
        Assert.Equal(bytes, File.ReadAllBytes(Path.Combine(saved, old)));
        await db.BackupAsync(clock.Now.AddDays(1), maintenance: true);
        Open();
        Assert.Equal(bytes, File.ReadAllBytes(Path.Combine(saved, old)));
        Assert.Single(Directory.GetFiles(folder, "snapshot-*.bak"));
        Assert.Single(db.Current.Rules);
    }
}
