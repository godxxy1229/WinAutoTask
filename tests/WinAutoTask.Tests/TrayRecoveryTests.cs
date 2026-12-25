using WinAutoTask.Core;
using WinAutoTask.Service;
using WinAutoTask.Windows;
using Xunit;

namespace WinAutoTask.Tests;

public sealed partial class EngineTests
{
    [Fact]
    public async Task TrayJoiningDuringPauseMustAcknowledgeEvenAfterServiceRestart()
    {
        Open(false);
        Assert.Null(Send(Operation.Resume).Error);
        Assert.Null(Send(Operation.Pause, until: clock.Now.AddMinutes(1)).Error);
        Assert.False(db.PendingTrayAck);
        Assert.True(engine.Handle(new(Operation.Pulse)
        {
            Version = -1, Session = new(1, false, 0, "fresh", "")
        }, console).Paused);
        Assert.True(db.PendingTrayAck);
        await engine.DisposeAsync();
        Open(false);
        WaitForPauseRegistration();
        Step(61000);
        Assert.Equal("tray-confirmation", Read().ResumeHoldReason);
        Assert.True(Pulse().Paused);
        Step(500);
        Assert.False(db.Current.Paused);
    }

    [Theory]
    [InlineData(Operation.Replace)]
    [InlineData(Operation.Save)]
    public void ImportCannotCommitAfterReviewedDeadline(Operation operation)
    {
        var original = db.Current.Version;
        var request = new Request(operation)
        {
            Version = original, Rules = [r with { Action = ActionKind.MonitorOn }],
            Until = clock.Now.AddSeconds(1)
        };
        Step(1100);
        Assert.Contains("예정 시각", engine.Handle(request, op).Error);
        Assert.Equal(original, db.Current.Version);
        Assert.Empty(db.Snapshots());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OnlyAcknowledgedTimedPauseCanResumeAcrossRestart(bool ackBeforeRestart)
    {
        Open(false);
        Assert.Null(Send(Operation.Resume).Error);
        Assert.Null(Pulse().Error);
        Assert.Null(Send(Operation.Pause, until: clock.Now.AddSeconds(10)).Error);
        WaitForPauseRegistration();
        var version = db.Current.Version;
        var generation = db.Current.Generation;
        if (ackBeforeRestart) Assert.True(Pulse().Paused);
        Assert.Equal(version, db.Current.Version);
        await engine.DisposeAsync();
        Open(false);
        WaitForPauseRegistration();
        Step(30000);
        Assert.Equal(!ackBeforeRestart, db.Current.Paused);
        if (!ackBeforeRestart)
        {
            Assert.Equal("tray-confirmation", Read().ResumeHoldReason);
            var other = new Peer(false, true, 2);
            Response Fresh(long v) => engine.Handle(new(Operation.Pulse)
            {
                Version = v, Session = new(2, false, 0, "fresh", "")
            }, other);
            foreach (var v in new long[] { -1, generation - 1, -1 })
            {
                Assert.True(Fresh(v).Paused);
                Step(250);
                Assert.True(db.Current.Paused);
                Assert.Equal("tray-confirmation", Read().ResumeHoldReason);
            }
            Assert.True(Fresh(generation).Paused);
            Step(250);
            Assert.False(db.Current.Paused);
        }
        Assert.Equal(generation + 1, db.Current.Generation);
        Assert.Equal(0, calls);
    }

    sealed class TrayRetryRegistrar : IRegistrar
    {
        int calls;
        public Registration Apply(State state) => Interlocked.Increment(ref calls) == 1
            ? new(["retry-fixture"], -1) : new([], 0);
    }

    [Fact]
    public async Task SchedulerRepairDoesNotAcknowledgePausedTray()
    {
        Open(false);
        Assert.Null(Send(Operation.Resume).Error);
        Assert.Null(Pulse().Error);
        Assert.Null(Send(Operation.Pause, until: clock.Now.AddSeconds(10)).Error);
        WaitForPauseRegistration();
        Step(30000);
        Assert.Equal("tray-confirmation", Read().ResumeHoldReason);
        await engine.DisposeAsync();
        db.Dispose();
        db = new Store(folder, false, clock.Now, Uptime());
        engine = new(db, false, new TrayRetryRegistrar(), clock, Uptime,
            (_, _) => throw new InvalidOperationException(), null, () => active);
        Assert.True(SpinWait.SpinUntil(() => { Step(0); return Read().Issues.Contains("retry-fixture"); }, 5000));
        Step(60000);
        WaitForPauseRegistration();
        Assert.Equal("tray-confirmation", Read().ResumeHoldReason);
        Assert.True(db.Current.Paused);
        Assert.Null(Send(Operation.Resume).Error);
        Assert.False(db.PendingTrayAck);
        Assert.False(db.Current.Paused);
    }

    [Fact]
    public async Task WatchChangeSurvivesOnePulseTimeoutWithinDeliveryBudget()
    {
        Open(false);
        Assert.Null(Send(Operation.Save, [r with { Action = ActionKind.Notice, Value = "demo" }]).Error);
        Assert.Null(Send(Operation.Resume).Error);
        Step(900);
        var watch = engine.Watch(Pulse().Signal, console, CancellationToken.None);
        var pending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Response? retry = null;
        int attempts = 0;
        var serial = new SerialRequests(() =>
        {
            if (++attempts == 1)
            {
                Assert.Empty(Pulse().Jobs!);
                return pending.Task;
            }
            retry = Pulse();
            return Task.FromResult(true);
        }, () => true);
        var sending = serial.Request(false);
        Step(100);
        Assert.Null((await watch).Error);
        await serial.Request(true, watchSignal: true);
        Step(1900);
        pending.SetResult(false);
        await sending;
        Assert.Equal(2, attempts);
        Assert.Equal(r.Id, Assert.Single(retry!.Jobs!).ScheduleId);
        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData(true, true, 2)]
    [InlineData(false, true, 1)]
    [InlineData(true, false, 1)]
    public async Task WatchRetryIsBoundedAndNeverTriggeredByHotkeyAlone(bool watch, bool eligible, int expected)
    {
        int count = 0;
        SerialRequests? serial = null;
        serial = new(async () =>
        {
            Assert.True(++count <= 2);
            await serial!.Request(true, watch);
            return false;
        }, () => eligible);
        await serial.Request(false);
        Assert.Equal(expected, count);
    }
}
