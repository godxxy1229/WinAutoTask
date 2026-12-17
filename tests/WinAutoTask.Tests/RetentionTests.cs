using Microsoft.Data.Sqlite;
using WinAutoTask.Core;
using WinAutoTask.Service;
using WinAutoTask.Setup;
using Xunit;

namespace WinAutoTask.Tests;

public sealed partial class EngineTests
{
    long CountIn(string table)
    {
        using var check = new SqliteConnection($"Data Source={Path.Combine(folder,"state.db")};Pooling=False");
        check.Open();
        using var cmd = check.CreateCommand();
        cmd.CommandText = "SELECT count(*) FROM " + table;
        return (long)cmd.ExecuteScalar()!;
    }

    [Fact]
    public async Task HistoryCapsAllResultsBeforeFilteringAndRetainsPendingAndDedupeRecords()
    {
        var now = clock.Now;
        var old = new Occurrence(r, now.AddDays(-8), "old");
        var expired = new Occurrence(r, now.AddDays(-401), "expired");
        var pending = new Occurrence(r, now.AddDays(-9), "pending");
        var first = new Occurrence(r, now, "first");
        Assert.True(db.Claim(pending, pending.Due));
        db.SkipBatch([expired], expired.Due, "skip");
        db.SkipBatch([old], old.Due, "skip");
        Assert.Empty(db.History(0, null, now));
        Assert.True(db.Claim(first, now));
        db.Finish(first, Result.Fail("example"), now);
        db.SkipBatch(Enumerable.Range(0, 1750).Select(i => new Occurrence(r, now, "slot-" + i)), now, "skip");

        void VerifyWindow()
        {
            var visible = Enumerable.Range(0, 11).SelectMany(p => db.History(p,null,now)).ToArray();
            Assert.Equal(500, visible.Length);
            Assert.Empty(db.History(0, Outcome.Failed, now));
            Assert.Empty(db.History(10, null, now));
            Assert.Empty(db.History(0, null, now.AddDays(7).AddSeconds(1)));
            Assert.Equal(50, db.History(0, null, now.AddDays(7)).Length);
        }
        VerifyWindow();
        await db.BackupAsync(now,true);
        VerifyWindow();
        Assert.Equal(501,CountIn("runs"));
        Assert.Equal(1252,CountIn("archive"));
        Assert.False(db.Claim(first,now));
        Assert.False(db.Claim(old,now));
        Assert.True(db.Claim(expired,now));
        var finished = now.AddSeconds(1);
        db.Finish(pending,Result.Ok("done"),finished);
        Assert.Single(db.History(0, Outcome.Success, finished));
    }

    [Fact]
    public async Task FourHundredDaysOfMonitorSlotsAreDeduplicatedAcrossDailyMaintenance()
    {
        var start = clock.Now;
        var rules = Enumerable.Range(0,9).Select(i => r with { Id = Guid.NewGuid(),
            Action = i == 0 ? ActionKind.MonitorOn : ActionKind.MonitorOff, Time = new TimeOnly(10+i,0) }).ToArray();
        for (int day=0; day<402; ++day)
        {
            var end = start.AddDays(day+1);
            var slots = Planner.Range(rules, end.AddDays(-1), end, TimeZoneInfo.Utc).ToArray();
            Assert.Equal(9, slots.Length);
            db.SkipBatch(slots, end, "skip");
            if (day % 30 == 0 || day == 401)
            {
                await db.BackupAsync(end, true);
                Assert.Single(db.Snapshots());
                Assert.True(CountIn("runs") <= 8 * rules.Length);
            }
        }
        var when = start.AddDays(402);
        var past = Planner.Range(rules, start, start.AddDays(3), TimeZoneInfo.Utc).ToArray();
        Assert.True(db.Claim(past[0], when));
        Assert.False(db.Claim(past[^1], when));
        Assert.Equal(401 * 9, CountIn("archive") + CountIn("runs") - 1);
        Assert.Equal(0,calls);
    }

    [Fact]
    public async Task ManualSnapshotBeforeMaintenanceStillHasBoundedHistory()
    {
        var now = clock.Now;
        db.SkipBatch(Enumerable.Range(0,700).Select(i => new Occurrence(r,now,"slot-" + i)), now, "skip");
        await db.BackupAsync(now);
        Assert.Equal(700, CountIn("runs"));
        db.Restore(Assert.Single(db.Snapshots()),now,Uptime());
        Assert.Equal(500,CountIn("runs"));
        Assert.Equal(200,CountIn("archive"));
    }

    [Fact]
    public async Task ManualAndDailyBackupsShareOneVerifiedSlotEvenIfClockRollsBack()
    {
        Ready();
        for (int i = 0; i < 4; i++)
        {
            await db.BackupAsync(clock.Now.AddMinutes(-i), i % 2 == 0);
            Assert.Single(Directory.GetFiles(folder, "snapshot-*.bak"));
        }
        var name = Assert.Single(db.Snapshots());
        for (int i = 0; i < 3; i++)
        {
            db.Restore(name,clock.Now,Uptime());
            Assert.True(db.Current.Paused);
            Assert.Single(db.Current.Rules);
            Assert.Single(Directory.GetDirectories(folder,"before-restore-*"));
        }
    }

    [Fact]
    public async Task FailedDailyBackupRetriesAfterFiveMinutesWithoutLosingLastGoodCopy()
    {
        await db.BackupAsync(clock.Now);
        string original = Assert.Single(db.Snapshots());
        var day = clock.Now.AddMinutes(5);
        string stage = Path.Combine(folder, "snapshot-" + day.ToString("yyyyMMdd-HHmmss-fff",
            System.Globalization.CultureInfo.InvariantCulture) + ".bak.tmp");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        using (var file = File.Open(stage, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            Step(300000);
            while (!Read().Issues.Any(i => i.Contains("백업 실패")))
            {
                await Task.Delay(25,timeout.Token);
                Step(0);
            }
            Assert.Equal(original,Assert.Single(db.Snapshots()));
        }
        Step(300001);
        while (Read().Issues.Any(i => i.Contains("백업 실패")))
        {
            await Task.Delay(25,timeout.Token);
            Step(0);
        }
        Assert.NotEqual(original,Assert.Single(db.Snapshots()));
        Assert.True(db.Current.Paused);
    }

    [Fact]
    public async Task FailedReplacementPreservesVerifiedBackup()
    {
        await db.BackupAsync(clock.Now);
        string name = Assert.Single(db.Snapshots());
        var bytes = File.ReadAllBytes(Path.Combine(folder,name));
        var stage = Path.Combine(folder, name + ".tmp");
        using (var locked = File.Open(stage,FileMode.Create,FileAccess.ReadWrite,FileShare.None))
            await Assert.ThrowsAnyAsync<Exception>(() => db.BackupAsync(clock.Now));
        db.CleanTemporary();
        Assert.Equal(bytes,File.ReadAllBytes(Path.Combine(folder,name)));
        db.Restore(name,clock.Now,Uptime());
        Assert.True(db.Current.Paused);
    }

    [Fact]
    public async Task OnlyTheApplicationsOwnRecoveryCopiesArePruned()
    {
        string other = Path.Combine(folder,"before-restore-manual");
        Directory.CreateDirectory(other);
        File.WriteAllText(Path.Combine(other,"state.db"),"external");
        string alien = Path.Combine(folder,"snapshot-other.bak");
        File.WriteAllText(alien,"external");
        await db.BackupAsync(clock.Now);
        var name = Assert.Single(db.Snapshots());
        db.Restore(name,clock.Now,Uptime());
        db.Restore(name,clock.Now,Uptime());
        Assert.Equal("external", File.ReadAllText(Path.Combine(other,"state.db")));
        Assert.Equal("external", File.ReadAllText(alien));
    }
}

public sealed class SetupRetentionTests : IDisposable
{
    readonly DirectoryInfo root = Directory.CreateTempSubdirectory("wat-retention-");
    public void Dispose() => root.Delete(true);

    [Fact]
    public void PruneOnlyAfterCommitAndKeepTheActualRollbackCopy()
    {
        var layout = new SetupLayout(Path.Combine(root.FullName,"app"),Path.Combine(root.FullName,"data"));
        var first = SetupBackup.Create(layout,false,DateTime.UtcNow);
        File.Delete(layout.PendingFile);
        var second = SetupBackup.Create(layout,false,DateTime.UtcNow.AddDays(-1));
        SetupBackup.Prune(layout,SetupLayout.KeptBackups,second.Directory);
        Assert.True(Directory.Exists(first.Directory));
        File.Delete(layout.PendingFile);
        SetupBackup.Prune(layout,SetupLayout.KeptBackups,second.Directory);
        Assert.Equal(second.Directory, Assert.Single(Directory.GetDirectories(layout.BackupRoot)));
    }

    [Fact]
    public void SetupLogRotatesAt256KiB()
    {
        var layout = new SetupLayout("unused", root.FullName);
        var log = new SetupLog(layout) { FileReady = true };
        for (int i=0; i<3; i++)
        {
            File.WriteAllBytes(layout.LogFile, new byte[256 * 1024]);
            log.Write("test");
            log.Flush();
        }
        Assert.Equal(2, root.GetFiles("setup.log*").Length);
        Assert.All(root.GetFiles("setup.log*"), f => Assert.True(f.Length <= 256*1024));
    }
}
