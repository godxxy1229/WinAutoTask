using Microsoft.Data.Sqlite;
using WinAutoTask.Core;
using WinAutoTask.Service;
using Xunit;

namespace WinAutoTask.Tests;

public sealed partial class EngineTests
{
    [Theory]
    [InlineData("ordinary")]
    [InlineData("startup-lock")]
    [InlineData("after-clock-reset")]
    [InlineData("no-interruption")]
    public async Task OldTimerCannotReturnAfterFlushedCancellation(string cut)
    {
        var end = clock.Now.AddMinutes(2);
        Assert.Null(Send(Operation.Pause, until: end).Error);
        await engine.DisposeAsync();
        Open();
        Assert.Equal(end, db.Current.Until);
        if (cut == "startup-lock")
        {
            db.Dispose();
            using var held = File.Open(Path.Combine(folder, "state.db"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            db = new Store(folder, true, clock.Now, Uptime(), diagnostic: true);
            Assert.True(db.Unavailable);
            db.MarkPaused();
        }
        else if (cut == "no-interruption")
        {
            Assert.Null(Send(Operation.Pause, until: end.AddMinutes(1)).Error);
        }
        else
        {
            if (cut == "after-clock-reset") db.RequireClockReview();
            db.MarkPaused();
            if (cut == "after-clock-reset") db.ResetClock(clock.Now);
        }
        clock.Now = end.AddSeconds(1);
        for (int i = 0; i < 2; i++)
        {
            await engine.DisposeAsync();
            Open();
            Assert.True(db.Current.Paused);
            Assert.Equal(cut == "no-interruption" ? end.AddMinutes(1) : null, db.Current.Until);
            Assert.False(Read().PauseSavePending);
            Assert.False(db.Uncertain);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellationBusyShowsOldDeadlineUntilDurableOrRestarted(bool retry)
    {
        var until = clock.Now.AddMinutes(2);
        Assert.Null(Send(Operation.Pause, until: until).Error);
        using (var writer = new SqliteConnection($"Data Source={Path.Combine(folder, "state.db")};Pooling=False"))
        {
            writer.Open();
            using var tx = writer.BeginTransaction();
            var busy = Assert.Throws<SqliteException>(() => Send(Operation.Pause));
            Assert.Equal(5, busy.SqliteErrorCode);
            engine.StorageError(busy);
            var view = Read();
            Assert.True(view.PauseSavePending);
            Assert.Equal(until, view.PendingResumeAt);
            Assert.False(view.AutoMonitorOnRecovery);
        }
        if (retry) { Step(6000); Assert.False(Read().PauseSavePending); }
        await engine.DisposeAsync();
        Open();
        Step(121_000);
        Assert.True(db.Current.Paused);
        Assert.Null(db.Current.Until);
    }

    [Fact]
    public async Task OnlyARealNextHistoryPageIsOfferedAndSummaryRemembersEviction()
    {
        var now = clock.Now;
        void Events(int first, int count) => db.SkipBatch(Enumerable.Range(first, count)
            .Select(i => new Occurrence(r, now, $"item-{i}")), now, "skip");

        Events(0, 50);
        Assert.False(Read().HasMoreHistory);
        Events(50, 1);
        Assert.True(Read().HasMoreHistory);
        var page = engine.Handle(new(Operation.Read) { Page = 1 }, op).View!;
        Assert.Single(page.History);
        Assert.False(page.HasMoreHistory);
        Assert.False(engine.Handle(new(Operation.Read) { Filter = Outcome.Failed }, op).View!.HasMoreHistory);
        Events(51, 449);
        Assert.False(Read().HistoryTruncated);
        Events(500, 1);
        Assert.True(Read().HistoryTruncated);
        await db.BackupAsync(now, maintenance: true);
        Assert.Equal(500, CountIn("runs"));
        Assert.True(Read().HistoryTruncated);
        var report = Read().Storage!;
        Assert.True(report.DatabaseBytes > 0);
        Assert.True(report.BackupBytes > 0);
        Assert.True(report.BackupMilliseconds >= 0);
        Assert.Null(engine.Handle(new(Operation.Read), new(false)).View!.Storage);
        await engine.DisposeAsync();
        Open();
        Assert.True(Read().HistoryTruncated);
        Assert.False(db.AttentionTruncated(now.AddHours(24).AddSeconds(1)));
    }

    [Fact]
    public async Task AConsumedWakeDoesNotReappearAfterRestoreAndClockAcceptance()
    {
        var off = r with { Action = ActionKind.MonitorOff, Time = new(8, 59, 30) };
        var on = Display with { Id = Guid.NewGuid(), Trigger = Trigger.Once };
        Assert.Null(Send(Operation.Save, [off, on]).Error);
        Assert.Null(Send(Operation.Resume).Error);
        await db.BackupAsync(clock.Now);
        var name = Assert.Single(db.Snapshots());
        Step(1000);
        Assert.Equal(Outcome.Success, Assert.Single(Read().History).Status);
        Assert.Null(Send(Operation.Pause).Error);
        boot = boot.AddMinutes(-1);
        Step(-60_000, true);
        Assert.True(Read().ClockHold);
        Assert.Null(engine.Handle(new(Operation.Restore) { BackupName = name, Version = db.Current.Version }, op).Error);
        Assert.Null(Send(Operation.AcceptClock).Error);
        var view = Read();
        Assert.Empty(view.History);
        Assert.Equal(on.Id, Assert.Single(view.ClaimedSlots!).Id);
        var forecast = ResumePreview.Of(view, TimeZoneInfo.Utc);
        Assert.Equal(off.Id, forecast.First?.Rule.Id);
        Assert.Equal(off.Id, Assert.Single(forecast.NoWayOn).Id);
        Assert.Empty(Planner.Available(view, on, clock.Now, TimeZoneInfo.Utc));
        Assert.Single(Planner.Available(view, on with { Time = new(9, 1) }, clock.Now, TimeZoneInfo.Utc));
        var later = on with { Time = new(9, 1) };
        Assert.Null(Send(Operation.Save, [off, later]).Error);
        var changed = Read();
        Assert.NotEmpty(Assert.Single(changed.ClaimedSlots!).Other!);
        Assert.Empty(Planner.Available(changed, on, clock.Now, TimeZoneInfo.Utc));
        Assert.Single(Planner.Available(changed, later, clock.Now, TimeZoneInfo.Utc));
        Assert.Null(Send(Operation.Save, [off, on]).Error);
        Assert.Null(Send(Operation.Resume).Error);
        Step(30_000);
        Step(30_000);
        Assert.Equal(off.Id, Assert.Single(Read().History).Id);
    }

    [Fact]
    public void LegacyCombinedSettingsAndSchedulesProtectBulkRemovals()
    {
        var other = r with { Id = Guid.NewGuid(), Time = r.Time.AddMinutes(1) };
        Assert.Null(Send(Operation.Save, [r, other]).Error);
        var version = db.Current.Version;
        Assert.Null(engine.Handle(new(Operation.Settings) { Version = version, Rules = [], RecoverMonitor = true }, op).Error);
        Assert.Empty(db.Current.Rules);
        Assert.True(db.Current.RecoverMonitor);
        Assert.Single(db.Snapshots());
        Assert.NotNull(db.ReplacedAt);
    }

    [Fact]
    public void TimedPauseExposesBothDeadlinesWhileSaving()
    {
        var earlier = clock.Now.AddMinutes(10);
        var later = clock.Now.AddHours(1);
        Assert.Null(engine.Handle(new(Operation.Pause) { Version = db.Current.Version, Until = later }, op).Error);
        engine.StorageError(new SqliteException("busy", 5));
        var reply = engine.Handle(new(Operation.Pause) { Version = db.Current.Version, Until = earlier }, op);
        Assert.NotNull(reply.Error);
        var view = Read();
        Assert.True(view.PauseSavePending);
        Assert.Equal(later, view.PendingResumeAt);
        Assert.Equal(earlier, view.RequestedResumeAt);
        Assert.True(view.CanOverridePending);
        Assert.False(engine.Handle(new(Operation.Read), new(false)).View!.CanOverridePending);
        Assert.NotNull(Send(Operation.Pause).Error);
        Assert.Null(Read().RequestedResumeAt);
        Assert.False(Read().CanOverridePending);
        Step(7000);
        Assert.True(db.Current.Paused);
        Assert.Null(db.Current.Until);
    }

    [Fact]
    public void ResumeDoesNotOutliveTheReviewedPowerWindow()
    {
        Assert.Null(Send(Operation.Pause).Error);
        var version = db.Current.Version;
        Assert.NotNull(engine.Handle(new(Operation.Resume) { Until = clock.Now, Version = version }, op).Error);
        Assert.True(db.Current.Paused);
        Assert.Null(engine.Handle(new(Operation.Resume) { Until = clock.Now.AddSeconds(1), Version = version }, op).Error);
        Assert.False(db.Current.Paused);
    }

    [Fact]
    public void LegacySnapshotOmitsAllOptionalFieldsFromTheNewProtocol()
    {
        var view = Read() with { PauseSavePending = true, PendingResumeAt = clock.Now, HistoryTruncated = true,
            HasMoreHistory = false, AutoMonitorOnRecovery = true, MonitorOnlyAfterResume = true,
            RequestedResumeAt = clock.Now, CanOverridePending = true,
            ClaimedSlots = [new(r.Id, [1])], Storage = new(123, 456, 1) };
        var old = Json.Write(view.Legacy());
        foreach (var name in new[] { nameof(Snapshot.PauseSavePending), nameof(Snapshot.PendingResumeAt),
            nameof(Snapshot.RequestedResumeAt), nameof(Snapshot.CanOverridePending),
            nameof(Snapshot.HistoryTruncated), nameof(Snapshot.HasMoreHistory), nameof(Snapshot.AutoMonitorOnRecovery),
            nameof(Snapshot.MonitorOnlyAfterResume), nameof(Snapshot.ClaimedSlots), nameof(Snapshot.Storage) })
            Assert.DoesNotContain($"\"{name}\"", old);
        var prior = Json.Read<Snapshot>(old);
        Assert.Null(prior.HasMoreHistory);
        Assert.Equal(view.Data.Version, prior.Data.Version);
    }
}
