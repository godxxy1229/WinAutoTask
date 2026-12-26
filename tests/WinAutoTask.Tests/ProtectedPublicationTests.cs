using WinAutoTask.Core;
using WinAutoTask.Service;
using Xunit;

namespace WinAutoTask.Tests;

public sealed partial class EngineTests
{
    string ProtectDeletion()
    {
        var rules = Enumerable.Range(1, 4)
            .Select(i => Display with { Id = Guid.NewGuid(), Name = $"Panel {i}", Time = new(9, i) }).ToArray();
        Assert.Null(Send(Operation.Save, rules).Error);
        Assert.Null(Send(Operation.Save, rules[..2]).Error);
        var name = Assert.Single(db.Snapshots());
        Assert.Equal(4, db.SnapshotRuleCount(name));
        Step(100);
        return name;
    }

    [Fact]
    public void LegacySettingsOnlyReplacementDoesNotRotateOrReorder()
    {
        var name = ProtectDeletion();
        var before = db.Current;
        var original = File.ReadAllBytes(Path.Combine(folder, name));
        var settings = before.Settings with { DoubleClick = !before.Settings.DoubleClick };
        var reply = engine.Handle(new(Operation.Replace)
        {
            Version = before.Version, Rules = before.Rules.Reverse().ToArray(), Settings = settings
        }, op);
        Assert.Null(reply.Error);
        Assert.Equal(settings, db.Current.Settings);
        Assert.Equal(before.Rules, db.Current.Rules);
        Assert.Equal(name, Assert.Single(db.Snapshots()));
        Assert.Equal(original, File.ReadAllBytes(Path.Combine(folder, name)));
        Assert.Empty(Directory.GetFiles(folder, "*.pending"));
    }

    [Fact]
    public async Task ReplacementExpiresAfterCopyBeforeConfirmation()
    {
        var name = ProtectDeletion();
        var before = db.Current;
        await engine.DisposeAsync();
        bool expire = false;
        long Awake()
        {
            if (expire)
            {
                expire = false;
                active += 900;
                clock.Now = clock.Now.AddMilliseconds(900);
            }
            return active;
        }
        engine = new Coordinator(db, true, new SandboxRegistrar(), clock, Uptime,
            (_, _) => throw new InvalidOperationException(), null, Awake);
        expire = true;
        var reply = Send(Operation.Replace, [Display], clock.Now.AddMilliseconds(900));
        Assert.Contains("예정 시각", reply.Error);
        Assert.Equal(before, db.Current);
        Assert.Equal(name, Assert.Single(db.Snapshots()));
        Assert.Equal(4, db.SnapshotRuleCount(name));
        Assert.Empty(Directory.GetFiles(folder, "*.pending"));
    }

    [Fact]
    public async Task ExpirationRollsBackTheEditAndMarkerInTheSameTransaction()
    {
        var name = ProtectDeletion();
        var before = db.Current;
        using (var stage = await db.StageAsync(clock.Now, null))
        {
            Assert.Throws<Store.ExpiredEdit>(() => db.CommitEdit(before with { Rules = [Display] },
                clock.Now, false, stage, () => true));
            db.PublishCommitted(stage);
            Assert.False(stage.Committed);
        }
        Assert.Empty(Directory.GetFiles(folder, "*.pending"));
        await engine.DisposeAsync();
        Open();
        Assert.Equal(before.Version, db.Current.Version);
        Assert.Equal(before.Rules, db.Current.Rules);
        Assert.Equal(name, Assert.Single(db.Snapshots()));
        Assert.Equal(4, db.SnapshotRuleCount(name));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task OnlyACommittedEditRecoversItsOwnSnapshotAcrossTwoRestarts(bool commit, bool blocked)
    {
        var name = ProtectDeletion();
        using var stage = await db.StageAsync(clock.Now, null);
        Assert.True(File.Exists(stage.Pending));
        if (commit)
        {
            Assert.True(db.CommitEdit(db.Current with { Rules = [Display] }, clock.Now, false, stage, null));
            if (blocked)
            {
                using var denied = File.Open(stage.Pending!, FileMode.Open, FileAccess.Read, FileShare.Read);
                db.PublishCommitted(stage);
                Assert.True(db.PublicationFailed);
                Assert.True(File.Exists(stage.Pending));
            }
        }
        Assert.Equal(name, Assert.Single(db.Snapshots()));
        Assert.Equal(4, db.SnapshotRuleCount(name));
        for (int i = 0; i < 2; i++)
        {
            await engine.DisposeAsync();
            Open();
            Assert.False(db.PublicationFailed);
            Assert.Equal(commit ? 1 : 2, db.Current.Rules.Length);
            var chosen = Assert.Single(Directory.GetFiles(folder, "snapshot-*.bak"));
            Assert.Equal(commit ? 2 : 4, db.SnapshotRuleCount(Path.GetFileName(chosen)));
            Assert.Empty(Directory.GetFiles(folder, "*.pending"));
        }
    }

    [Fact]
    public async Task PublicationSharingViolationRecoversWithoutRestartOrRotatingAgain()
    {
        var old = ProtectDeletion();
        using var stage = await db.StageAsync(clock.Now, null);
        Assert.True(db.CommitEdit(db.Current with { Rules = [Display] }, clock.Now, false, stage, null));
        using (var denyRename = File.Open(stage.Pending!, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            db.PublishCommitted(stage);
            Assert.True(db.PublicationFailed);
            Assert.False(Read().Diagnostics!.CanRestore);
            Assert.Equal(4, db.SnapshotRuleCount(old));
            Assert.NotNull(engine.Handle(new(Operation.Restore) { Version = db.Current.Version, BackupName = old }, op).Error);
        }
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        do
        {
            Step(20);
            await Task.Delay(10, deadline.Token);
        } while (db.PublicationFailed || !Read().Diagnostics!.CanRestore);
        var latest = Assert.Single(db.Snapshots());
        Assert.NotEqual(old, latest);
        Assert.Equal(2, db.SnapshotRuleCount(latest));
        Assert.False(File.Exists(stage.Pending));
        Assert.False(File.Exists(Path.Combine(folder, old)));
    }
}
