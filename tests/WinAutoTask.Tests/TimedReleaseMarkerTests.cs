using Microsoft.Data.Sqlite;
using WinAutoTask.Core;
using WinAutoTask.Service;
using Xunit;

namespace WinAutoTask.Tests;

public sealed partial class EngineTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TimedReleaseBusySurvivesRestartUnlessOperatorCancels(bool cancel)
    {
        Run(HotkeyRule);
        var until = clock.Now.AddSeconds(1);
        await ArmPause(1000);
        Assert.False(db.PendingTrayAck);
        using (new BusyStore(folder))
        {
            AdvanceWithoutTick(1000);
            engine.SafeTick();
            Assert.Equal("Recovering", engine.Status().Mode);
            Assert.Equal(until, db.Current.Until);
            Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(Marker));
            if (cancel)
            {
                Assert.NotNull(Send(Operation.Pause).Error);
                Assert.Equal(new byte[] { 2 }, File.ReadAllBytes(Marker));
            }
        }
        await engine.DisposeAsync();
        Open(false);
        Assert.Equal(cancel ? null : until, db.Current.Until);
        Assert.False(db.Uncertain);
        WaitForPauseRegistration();
        Step(200);
        Assert.Equal(cancel, db.Current.Paused);
        Assert.Equal(cancel, File.Exists(Marker));
        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TimedReleaseManualResumeRollbackRetainsDeadlineAndTrayHold(bool busyAfterWrite)
    {
        var until = clock.Now.AddMinutes(1);
        Assert.Null(Send(Operation.Pause, until: until).Error);
        db.ObserveTray(-1);
        var before = db.Current;
        var resume = before with { Paused = false, Until = null };
        // Inject contention or let the manual Resume preview expire after both
        // the state and tray writes, while the transaction can still roll back.
        void Resume() => db.CommitEdit(resume, clock.Now, false, null, () =>
        {
            Assert.False(File.Exists(Marker));
            if (busyAfterWrite) throw new SqliteException("fixture", 5);
            return true;
        });
        if (busyAfterWrite) Assert.Equal(5, Assert.Throws<SqliteException>(Resume).SqliteErrorCode);
        else Assert.Throws<Store.ExpiredEdit>(Resume);
        Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(Marker));
        Assert.Equal(before, db.Current);
        await engine.DisposeAsync();
        Open(false);
        Assert.Equal(before.Version, db.Current.Version);
        Assert.Equal(until, db.Current.Until);
        Assert.True(db.PendingTrayAck);
        WaitForPauseRegistration();
        Step(60_000);
        Assert.True(db.Current.Paused);
        Assert.True(Pulse().Paused);
        Step(200);
        Assert.False(db.Current.Paused);
        Assert.False(File.Exists(Marker));
    }

    [Theory]
    [InlineData(6)] // SQLITE_LOCKED
    [InlineData(10)] // SQLITE_IOERR
    public async Task TimedReleaseOtherErrorsKeepConservativeStop(int code)
    {
        Assert.Null(Send(Operation.Pause, until: clock.Now.AddMinutes(1)).Error);
        var resume = db.Current with { Paused = false, Until = null };
        var error = Assert.Throws<SqliteException>(() => db.CommitEdit(resume, clock.Now, false, null,
            () => throw new SqliteException("fixture", code)));
        Assert.Equal(code, error.SqliteErrorCode);
        Assert.Equal(new byte[] { 2 }, File.ReadAllBytes(Marker));
        await engine.DisposeAsync();
        Open();
        Step(61_000);
        Assert.True(db.Current.Paused);
        Assert.Null(db.Current.Until);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TimedReleaseExpiryCannotOverwriteCancellation(bool duringRelease)
    {
        Assert.Null(Send(Operation.Pause, until: clock.Now.AddMinutes(1)).Error);
        if (!duringRelease) File.WriteAllBytes(Marker, [2]);
        var resume = db.Current with { Paused = false, Until = null };
        Assert.Throws<Store.ExpiredEdit>(() => db.CommitEdit(resume, clock.Now, false, null, () =>
        {
            if (duringRelease) File.WriteAllBytes(Marker, [2]);
            return true;
        }));
        Assert.Equal(new byte[] { 2 }, File.ReadAllBytes(Marker));
        await engine.DisposeAsync();
        Open();
        Assert.True(db.Current.Paused);
        Assert.Null(db.Current.Until);
    }
}
