using Xunit;

namespace WinAutoTask.Tests;

public sealed partial class EngineTests
{
    void DamageArchiveOwner(string path)
    {
        Assert.Equal("ok", RecoverySql(path, $"""
            INSERT INTO archive VALUES('invalid','20270101/090100',{clock.Now.ToUnixTimeMilliseconds()});
            PRAGMA integrity_check;
            """));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ArchivePublicationRejectsDamagedLiveOwnerBeforeRotation(bool maintenance)
    {
        var previous = ProtectDeletion();
        var bytes = File.ReadAllBytes(Path.Combine(folder, previous));
        DamageArchiveOwner(Path.Combine(folder, "state.db"));
        await Assert.ThrowsAsync<InvalidDataException>(() => db.BackupAsync(clock.Now, maintenance));
        await Assert.ThrowsAsync<InvalidDataException>(() => db.StageAsync(clock.Now, null));
        Assert.Equal(previous, Assert.Single(db.Snapshots()));
        Assert.Equal(bytes, File.ReadAllBytes(Path.Combine(folder, previous)));
        Assert.Equal(4, db.SnapshotRuleCount(previous));
        Assert.Empty(Directory.GetFiles(folder, "snapshot-*.tmp"));
        Assert.Empty(Directory.GetFiles(folder, "snapshot-*.pending"));
    }

    [Fact]
    public async Task ArchivePublicationRequiresRestorableOwnersToReuseAProtectedCopy()
    {
        var previous = ProtectDeletion();
        DamageArchiveOwner(Path.Combine(folder, previous));
        Assert.Null(db.SnapshotRuleCount(previous));
        await Assert.ThrowsAsync<InvalidDataException>(() => db.StageAsync(clock.Now, db.Current.Rules));
        Assert.Equal(previous, Assert.Single(db.Snapshots()));
        Assert.Empty(Directory.GetFiles(folder, "snapshot-*.pending"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ArchivePublicationRechecksADamagedCommittedDraftAndPreservesBothFiles(bool restart)
    {
        var previous = ProtectDeletion();
        using var draft = await db.StageAsync(clock.Now, null);
        Assert.True(db.CommitEdit(db.Current with { Rules = [Display] }, clock.Now, false, draft, null));
        var pending = Assert.IsType<string>(draft.Pending);
        DamageArchiveOwner(pending);
        if (restart)
        {
            await engine.DisposeAsync();
            Open();
        }
        else db.PublishCommitted(draft);
        Assert.True(db.PublicationFailed);
        await Assert.ThrowsAsync<InvalidDataException>(db.RetryPublicationAsync);
        Assert.Equal(previous, Assert.Single(db.Snapshots()));
        Assert.Equal(4, db.SnapshotRuleCount(previous));
        Assert.True(File.Exists(pending));
        Assert.Single(db.Current.Rules);

        RecoverySql(pending, "DELETE FROM archive WHERE id='invalid'");
        await db.RetryPublicationAsync();
        Assert.False(db.PublicationFailed);
        Assert.Equal(2, db.SnapshotRuleCount(Assert.Single(db.Snapshots())));
        Assert.False(File.Exists(pending));
    }
}
