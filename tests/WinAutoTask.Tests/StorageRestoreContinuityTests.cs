using System.Text.Json.Nodes;
using WinAutoTask.Core;
using Xunit;

namespace WinAutoTask.Tests;

public sealed partial class EngineTests
{
    [Fact]
    public async Task UnacceptedForwardLeapCannotExpireClaimsOnRepeatedRestore()
    {
        var trusted = clock.Now;
        Assert.Null(Send(Operation.Save, [r]).Error);
        await db.BackupAsync(trusted);
        string name = Assert.Single(db.Snapshots());
        var slot = Assert.Single(Planner.Next(r, trusted, TimeZoneInfo.Utc));
        Assert.True(db.Claim(slot, trusted));
        db.Finish(slot, Result.Ok("done"), trusted);
        clock.Now = clock.Now.AddDays(405);
        boot = boot.AddDays(405); // Wall time jumps without elapsed uptime.
        for (int i = 0; i < 3; i++)
        {
            Assert.Null(RestoreStorageSnapshot(name).Error);
            Open();
            Assert.True(Read().ClockHold);
            Assert.True(Assert.Single(db.Current.Rules).Enabled);
            Assert.False(db.Claim(slot, clock.Now));
        }
        clock.Now = trusted;
        boot = boot.AddDays(-405);
        Assert.Null(Send(Operation.AcceptClock).Error);
        Open();
        Assert.Null(RecoverySql(Path.Combine(folder, "state.db"), "SELECT v FROM meta WHERE k='restore-as-of'"));
        Assert.False(db.Claim(slot, trusted));
        Assert.Null(Send(Operation.Resume).Error);
        Step(1000);
        Assert.Empty(Read().History);
    }

    [Fact]
    public async Task UnverifiedRestoreRetriesKeepOriginalWalAndOnlyTheLatestRetry()
    {
        string name = await PrepareStorageWal();
        var main = File.ReadAllBytes(Path.Combine(folder, "state.db"));
        var wal = File.ReadAllBytes(Path.Combine(folder, "state.db-wal"));
        Assert.Null(RestoreStorageSnapshot(name).Error);
        var saved = Assert.Single(Directory.GetDirectories(folder, "before-restore-*"),
            dir => File.Exists(Path.Combine(dir, "state.db-wal")));
        for (int i = 0; i < 4; i++)
        {
            Open();
            Assert.Null(Send(Operation.AcceptClock).Error);
            var result = RestoreStorageSnapshot(name);
            Assert.Null(result.Error);
            Assert.NotNull(result.Alert);
            Assert.Equal(main, File.ReadAllBytes(Path.Combine(saved, "state.db")));
            Assert.Equal(wal, File.ReadAllBytes(Path.Combine(saved, "state.db-wal")));
            Assert.Equal(2, Directory.GetDirectories(folder, "before-restore-*")
                .Count(dir => Guid.TryParseExact(Path.GetFileName(dir)["before-restore-".Length..], "N", out _)));
        }
        Assert.Null(Send(Operation.AcceptClock).Error);
        await db.BackupAsync(clock.Now.AddMinutes(1));
        Open();
        Assert.Equal(wal, File.ReadAllBytes(Path.Combine(saved, "state.db-wal")));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task LegacyIntentProtectsPublishedRulesButLeavesRollbackClaimsIntact(bool published, bool handedOff)
    {
        Ready();
        await db.BackupAsync(clock.Now);
        string name = Assert.Single(db.Snapshots());
        var slot = Assert.Single(Planner.Next(r, clock.Now, TimeZoneInfo.Utc));
        Assert.True(db.Claim(slot, clock.Now));
        db.Finish(slot, Result.Ok("done"), clock.Now);
        Assert.Null(Send(Operation.Pause).Error);
        await engine.DisposeAsync();
        db.Dispose();
        var id = Guid.NewGuid();
        var stage = Path.Combine(folder, $"restore-{id:N}.tmp");
        var saved = Path.Combine(folder, $"before-restore-{id:N}");
        var pending = Path.Combine(folder, "restore.pending");
        var review = Path.Combine(folder, "restore.review");
        File.Copy(Path.Combine(folder, name), stage);
        File.WriteAllText(Marker, "restore");
        db.BeginRestore(id);
        var intent = JsonNode.Parse(File.ReadAllText(pending))!.AsObject();
        Assert.Equal(1, intent["Version"]!.GetValue<int>());
        Assert.True(intent.Remove("Version")); // beta.23 on-disk format
        File.WriteAllText(pending, intent.ToJsonString());
        foreach (var file in Directory.GetFiles(folder, "state.db*"))
            File.Move(file, Path.Combine(saved, Path.GetFileName(file)));
        if (published) File.Move(stage, Path.Combine(folder, "state.db"));
        if (handedOff) File.Move(pending, review); // Another crash before SQLite opens.
        Open();
        Assert.False(File.Exists(pending));
        Assert.False(File.Exists(review));
        Open();
        Assert.True(db.Current.Paused);
        Assert.Equal(published, Read().ClockHold);
        Assert.Equal(!published, Assert.Single(db.Current.Rules).Enabled);
        if (!published)
        {
            Assert.False(db.Claim(slot, clock.Now));
            return;
        }
        Assert.True(File.Exists(Path.Combine(saved, "state.db")));
        Assert.NotNull(Send(Operation.Resume).Error);
        Assert.Null(Send(Operation.AcceptClock).Error);
        Assert.Null(Send(Operation.Resume).Error);
        Step(1000);
        Assert.Empty(Read().History);
    }
}
