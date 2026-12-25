using WinAutoTask.Core;
using WinAutoTask.Service;
using Xunit;

namespace WinAutoTask.Tests;

public sealed partial class EngineTests
{
    Response RestoreStorageSnapshot(string name) =>
        engine.Handle(new(Operation.Restore) { Version = db.Current.Version, BackupName = name }, op);

    // Enter diagnostics with a missing main file. Then supply a real uncheckpointed
    // pair without opening it in SQLite, which would consume the WAL before the test.
    async Task<string> PrepareStorageWal()
    {
        var rule = r with { Name = "checkpoint", Enabled = false };
        Assert.Null(Send(Operation.Save, [rule]).Error);
        await db.BackupAsync(clock.Now);
        var backup = Assert.Single(db.Snapshots());
        await engine.DisposeAsync();
        db.Dispose();
        var seed = Directory.CreateDirectory(Path.Combine(folder, "before-restore-seed")).FullName;
        File.Move(Path.Combine(folder, "state.db"), Path.Combine(seed, "state.db"));
        File.Copy(Marker, Path.Combine(seed, "paused"));
        db = new Store(folder, true, clock.Now, Uptime(), diagnostic: true);
        engine = new(db, true, new SandboxRegistrar(), clock, Uptime, (_, _) => throw new InvalidOperationException());
        Assert.True(db.Unavailable);
        Assert.True(Read().Diagnostics!.CanRestore);
        using var writer = new Store(seed, true, clock.Now, Uptime());
        Assert.True(writer.Save(writer.Current with { Rules = [rule with { Name = "latest" }] }));
        foreach (var name in new[] { "state.db", "state.db-wal" })
        {
            using var input = File.Open(Path.Combine(seed, name), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var output = File.Create(Path.Combine(folder, name));
            input.CopyTo(output);
        }
        Assert.True(new FileInfo(Path.Combine(folder, "state.db-wal")).Length > 0);
        return backup;
    }

    [Theory]
    [InlineData("state.db")]
    [InlineData("state.db-wal")]
    [InlineData("state.db-shm")]
    [InlineData("state.db-journal")]
    public async Task FailedRestoreMoveKeepsEveryOriginalFileAndTheLatestCommit(string locked)
    {
        var backup = await PrepareStorageWal();
        File.WriteAllBytes(Path.Combine(folder, "state.db-shm"), []);
        File.WriteAllBytes(Path.Combine(folder, "state.db-journal"), []);
        var originals = Directory.GetFiles(folder, "state.db*").ToDictionary(path => path, File.ReadAllBytes);
        // Read sharing lets the intent be recorded, but prevents the actual rename.
        using (File.Open(Path.Combine(folder, locked), FileMode.Open, FileAccess.Read,
                   locked == "state.db" ? FileShare.None : FileShare.Read))
        {
            var response = RestoreStorageSnapshot(backup);
            Assert.NotNull(response.Error);
            Assert.DoesNotContain("원본 보관", response.Error);
            Assert.NotNull(Send(Operation.Resume).Error);
        }
        foreach (var (path, bytes) in originals) Assert.Equal(bytes, File.ReadAllBytes(path));
        Assert.False(File.Exists(Path.Combine(folder, "restore.pending")));
        Assert.True(db.RetryOpen);
        Step(1000);
        Assert.False(db.Unavailable);
        Assert.Equal("latest", Assert.Single(Read().Data.Rules).Name);
        Assert.True(Read().Data.Paused);
    }

    [Fact]
    public async Task FailedRestoreOfTimedPauseNeverReleasesTheOldTimer()
    {
        Ready();
        Assert.Null(Send(Operation.Pause, until: clock.Now.AddMinutes(1)).Error);
        await db.BackupAsync(clock.Now);
        using (File.Open(Path.Combine(folder, "state.db"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            var response = RestoreStorageSnapshot(Assert.Single(db.Snapshots()));
            Assert.NotNull(response.Error);
            Assert.True(db.Unavailable);
            Assert.NotNull(Send(Operation.Resume).Error);
        }
        Open();
        Step(120000);
        Assert.True(Read().Data.Paused);
        Assert.Null(Read().Data.Until);
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task UnreadableOriginalRequiresClockApprovalAndRetainsItsWalWithTheMainFile()
    {
        var backup = await PrepareStorageWal();
        Assert.Null(RestoreStorageSnapshot(backup).Error);
        Assert.Equal("checkpoint", Assert.Single(Read().Data.Rules).Name);
        Assert.True(Read().ClockHold);
        Assert.NotNull(Send(Operation.Resume).Error);
        var saved = Assert.Single(Directory.GetDirectories(folder, "before-restore-*"),
            dir => File.Exists(Path.Combine(dir, "state.db-wal")));
        using var original = new Store(saved, true, clock.Now, Uptime());
        Assert.Equal("latest", Assert.Single(original.Current.Rules).Name);
        Open();
        Assert.True(Read().ClockHold);
        Assert.Null(Send(Operation.AcceptClock).Error);
    }

    async Task<string> InterruptStorageRestore(int moves)
    {
        var backup = await PrepareStorageWal();
        var id = Guid.NewGuid();
        var stage = Path.Combine(folder, $"restore-{id:N}.tmp");
        var saved = Path.Combine(folder, $"before-restore-{id:N}");
        File.Copy(Path.Combine(folder, backup), stage);
        File.WriteAllText(Marker, "restore");
        File.WriteAllBytes(Path.Combine(folder, "state.db-shm"), []);
        File.WriteAllBytes(Path.Combine(folder, "state.db-journal"), []);
        db.BeginRestore(id);
        string[] names = ["state.db", "state.db-wal", "state.db-shm", "state.db-journal"];
        foreach (var name in names.Take(moves))
            File.Move(Path.Combine(folder, name), Path.Combine(saved, name));
        if (moves > names.Length) File.Move(stage, Path.Combine(folder, "state.db"));
        return saved;
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public async Task InterruptedRestoreOpensOnlyTheOriginalSetOrThePublishedStage(int moves)
    {
        await InterruptStorageRestore(moves);
        Open();
        Assert.False(File.Exists(Path.Combine(folder, "restore.pending")));
        Assert.True(Read().Data.Paused);
        Assert.Equal(moves == 5 ? "checkpoint" : "latest", Assert.Single(Read().Data.Rules).Name);
        Open();
        Assert.Equal(moves == 5 ? "checkpoint" : "latest", Assert.Single(Read().Data.Rules).Name);
    }

    [Theory]
    [InlineData(FileShare.Read)]
    [InlineData(FileShare.None)]
    public async Task InterruptedRollbackRetriesTheSavedWalWithoutRestart(FileShare sharing)
    {
        var saved = await InterruptStorageRestore(4);
        await engine.DisposeAsync();
        db.Dispose();
        using (File.Open(Path.Combine(saved, "state.db-wal"), FileMode.Open, FileAccess.Read, sharing))
        {
            db = new Store(folder, true, clock.Now, Uptime(), diagnostic: true);
            engine = new(db, true, new SandboxRegistrar(), clock, Uptime, (_, _) => throw new InvalidOperationException(),
                null, () => active);
            Assert.True(db.RetryOpen);
            Step(1000);
            Assert.True(db.Unavailable);
            Assert.True(db.RetryOpen);
            Assert.False(Read().Diagnostics!.CanRestore);
            Assert.NotNull(Send(Operation.Resume).Error);
            Assert.True(File.Exists(Path.Combine(folder, "restore.pending")));
            Assert.False(File.Exists(Path.Combine(folder, "state.db")));
        }
        Step(5000);
        Assert.False(db.Unavailable);
        Assert.False(db.RetryOpen);
        Assert.False(File.Exists(Path.Combine(folder, "restore.pending")));
        Assert.Equal("latest", Assert.Single(Read().Data.Rules).Name);
        Assert.True(Read().Data.Paused);
        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LostRecoverySourceCannotInitializeAFreshProfileOnRetry(bool loseIntent)
    {
        var saved = await InterruptStorageRestore(4);
        File.Delete(Path.Combine(folder, Assert.Single(db.Snapshots())));
        using (File.Open(Path.Combine(saved, "state.db-wal"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            db.OpenOrDiagnose(clock.Now, Uptime());
            Assert.True(db.RetryOpen);
        }
        File.Delete(loseIntent ? Path.Combine(folder, "restore.pending") : Path.Combine(saved, "state.db"));
        db.OpenOrDiagnose(clock.Now, Uptime());
        Assert.True(db.Unavailable);
        Assert.False(db.RetryOpen);
        using var restart = new Store(folder, true, clock.Now, Uptime(), diagnostic: true);
        Assert.True(restart.Unavailable);
        Assert.False(File.Exists(Path.Combine(folder, "state.db")));
        Assert.True(File.Exists(Path.Combine(saved, "state.db-wal")));
    }

    [Theory]
    [InlineData(2, "state.db-wal")]
    [InlineData(5, "state.db")]
    public async Task AlteredRestoreComponentFailsClosed(int moves, string name)
    {
        var saved = await InterruptStorageRestore(moves);
        var file = Path.Combine(moves == 5 ? folder : saved, name);
        File.AppendAllText(file, "changed");
        using var failed = new Store(folder, true, clock.Now, Uptime(), diagnostic: true);
        Assert.True(failed.Unavailable);
        Assert.False(failed.Save(failed.Current with { Paused = false }));
        Assert.True(File.Exists(Path.Combine(folder, "restore.pending")));
        Assert.True(File.Exists(file));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(5)]
    public async Task AmbiguousWalBlocksOpeningAndNestedRestore(int moves)
    {
        var saved = await InterruptStorageRestore(moves);
        var wal = Path.Combine(folder, "state.db-wal");
        File.Copy(Path.Combine(saved, "state.db-wal"), wal);
        using var failed = new Store(folder, true, clock.Now, Uptime(), diagnostic: true);
        Assert.True(failed.Unavailable);
        Assert.False(failed.RetryOpen);
        Assert.Throws<InvalidDataException>(() => failed.Restore(Assert.Single(failed.Snapshots()), clock.Now, Uptime()));
        await Assert.ThrowsAsync<InvalidOperationException>(() => failed.BackupAsync(clock.Now));
        Assert.True(File.Exists(Path.Combine(folder, "restore.pending")));
        Assert.True(File.Exists(wal));
        Assert.True(File.Exists(Path.Combine(saved, "state.db-wal")));
    }
}
