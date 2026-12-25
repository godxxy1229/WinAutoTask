using WinAutoTask.Core;
using Xunit;

namespace WinAutoTask.Tests;

public sealed partial class EngineTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EditDuringStorageWaitSuppressesWakeBeforeValidation(bool stale)
    {
        Open(false);
        ConfigureDisplay(Display);
        SleepWhileContended();
        engine.ValidateRules = (_, _) => throw new InvalidOperationException("Do not wait for validation during recovery");
        var edit = new Request(Operation.Save) { Rules = [], Version = db.Current.Version - (stale ? 1 : 0) };
        Assert.NotNull(engine.Handle(edit, op).Error);
        Assert.Empty(JobsAfterWait());
        Assert.Empty(Recovered());
        Assert.Single(db.Current.Rules);
    }

    [Fact]
    public async Task ExpiredDeletionCannotDisplaceVerifiedBackup()
    {
        Assert.Null(Send(Operation.Save, [r, r with { Id = Guid.NewGuid(), Enabled = false }]).Error);
        await db.BackupAsync(clock.Now);
        var name = Assert.Single(db.Snapshots());
        var copy = File.ReadAllBytes(Path.Combine(folder, name));
        Step(1000);
        Assert.NotNull(Send(Operation.Save, [], clock.Now).Error);
        Assert.Equal(name, Assert.Single(db.Snapshots()));
        Assert.Equal(copy, File.ReadAllBytes(Path.Combine(folder, name)));
        Assert.Equal(2, db.Current.Rules.Length);
    }

    [Fact]
    public async Task ConcurrentReplayDoesNotRepeatTheEdit()
    {
        var before = db.Current;
        var edit = new Request(Operation.Save) { Version = before.Version, Rules = [r] };
        using var release = new ManualResetEventSlim();
        var validating = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int checks = 0;
        engine.ValidateRules = (list, prefs) =>
        {
            if (Interlocked.Increment(ref checks) == 1)
            {
                validating.TrySetResult();
                if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
            }
            return Validation.All(list, prefs);
        };
        var first = Task.Run(() => engine.Handle(edit, op));
        try
        {
            await validating.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Null(engine.Handle(edit, op).Error);
        }
        finally { release.Set(); }
        Assert.Null((await first).Error);
        Assert.Equal(before.Version + 1, db.Current.Version);
        Assert.Single(db.Current.Rules);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TickAndPauseCanWinWhileLargeSaveIsValidating(bool pause)
    {
        Ready();
        var before = db.Current;
        var rules = new[] { before.Rules.Single() }.Concat(Enumerable.Range(0, 255)
            .Select(i => new Schedule { Name = $"Lobby {i}", Action = ActionKind.MonitorOn, Enabled = false })).ToArray();
        using var release = new ManualResetEventSlim();
        var validating = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.ValidateRules = (list, prefs) =>
        {
            validating.TrySetResult();
            if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("Edit blocked the scheduler");
            return Validation.All(list, prefs);
        };
        var save = Task.Run(() => engine.Handle(new(Operation.Save) { Version = before.Version, Rules = rules }, op));
        try
        {
            await validating.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (pause) Assert.Null(Send(Operation.Pause).Error);
            Step(1000);
            Step(250);
            var entry = Assert.Single(Read().History);
            Assert.Equal(pause ? Outcome.Skipped : Outcome.Success, entry.Status);
            Assert.False(save.IsCompleted);
        }
        finally { release.Set(); }
        var result = await save;
        if (pause) Assert.NotNull(result.Error);
        else Assert.Null(result.Error);
        Assert.Equal(pause, db.Current.Paused);
        Assert.Equal(pause ? 1 : 256, db.Current.Rules.Length);
        Step(250);
        Assert.Single(Read().History);
    }
}
