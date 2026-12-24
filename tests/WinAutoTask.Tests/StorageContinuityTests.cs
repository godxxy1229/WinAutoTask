using Microsoft.Data.Sqlite;
using WinAutoTask.Core;
using Xunit;

namespace WinAutoTask.Tests;

public sealed partial class EngineTests
{
    [Theory]
    [InlineData(Trigger.AfterBoot)]
    [InlineData(Trigger.Idle)]
    public void BusyClaimKeepsTheTriggerUntilItCanBeRecorded(Trigger trigger)
    {
        Open(false);
        var rule = r with { Action = ActionKind.MonitorOn, Trigger = trigger, Minutes = trigger == Trigger.AfterBoot ? 540 : 1 };
        Assert.Null(Send(Operation.Save, [rule]).Error);
        Assert.Null(Send(Operation.Resume).Error);
        Response SessionPulse() => engine.Handle(new(Operation.Pulse)
            { Session = new(1,false,60,"same",""), Version = db.Current.Generation }, console);
        SessionPulse();
        using (new BusyStore(folder))
        {
            clock.Now = clock.Now.AddSeconds(1);
            active += 1000;
            engine.SafeTick();
            Assert.Equal("Recovering", Read().Diagnostics!.Mode);
        }
        Step(300);
        var job = Assert.Single(SessionPulse().Jobs!);
        Assert.Null(engine.Handle(new(Operation.Report) { Token = job.Token, Result = Result.Unknown(AgentMessages.Panel) }, console).Error);
        Step(1000);
        Assert.Empty(SessionPulse().Jobs!);
        Assert.Equal(Outcome.Unconfirmed, Assert.Single(Read().History).Status);
        Assert.Equal("Normal", Read().Diagnostics!.Mode);
    }

    [Fact]
    public void BusyResultRetriesOnlyTheWriteWithOriginalTimeAndOutcome()
    {
        Open(false);
        Assert.Null(Send(Operation.Save, [r with { Action = ActionKind.MonitorOn }]).Error);
        Assert.Null(Send(Operation.Resume).Error);
        Pulse(); Step(1000);
        var job = Assert.Single(Pulse().Jobs!);
        var reported = clock.Now;
        var report = new Request(Operation.Report) { Token = job.Token, Result = Result.Unknown(AgentMessages.Panel) };
        using (new BusyStore(folder))
            engine.StorageError(Assert.Throws<SqliteException>(() => engine.Handle(report, console)));
        Step(1000);
        Assert.Empty(Pulse().Jobs!);
        var actual = Assert.Single(Read().History);
        Assert.Equal(reported, actual.At);
        Assert.Equal(AgentMessages.Panel, actual.Reason);
        Assert.True(actual.Sent);
        Assert.NotNull(engine.Handle(report, console).Error);
        Step(1000);
        Assert.Single(Read().History);
        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData(10, false)]
    [InlineData(14, false)]
    [InlineData(10, true)]
    public void TemporaryIoReopensOnlyTheExistingVerifiedProfile(int code, bool pause)
    {
        Ready();
        engine.StorageError(new SqliteException("transient",code));
        Assert.Equal("Recovering",Read().Diagnostics!.Mode);
        if (pause) Send(Operation.Pause);
        Step(1200);
        var view = Read();
        Assert.Equal("Normal",view.Diagnostics!.Mode);
        Assert.Equal(pause,view.Data.Paused);
        Assert.Single(view.Data.Rules);
        Assert.Equal(Outcome.Skipped, Assert.Single(view.History).Status);
        Assert.Equal(0,calls);
    }

    [Theory]
    [InlineData(11)]
    [InlineData(26)]
    public void CorruptionDoesNotTriggerAutomaticResume(int code)
    {
        Ready();
        engine.StorageError(new SqliteException("corrupt",code));
        Step(60000);
        Assert.Equal("Protected",Read().Diagnostics!.Mode);
        Assert.True(Read().Data.Paused);
    }

    [Fact]
    public void ChangedPauseMarkerPreventsIoRecovery()
    {
        Ready();
        engine.StorageError(new SqliteException("transient",10));
        db.MarkPaused();
        Step(1200);
        Assert.Equal("Protected",Read().Diagnostics!.Mode);
        Assert.True(Read().Data.Paused);
    }

    [Fact]
    public void SingleHotkeyDoesNotRequireContinuousFastPolling()
    {
        Open(false);
        Assert.Null(Send(Operation.Save,[HotkeyRule]).Error);
        Assert.Null(Send(Operation.Resume).Error);
        Assert.False(Pulse().FastPulse);
        Assert.Equal(1000,engine.DelayMilliseconds);
    }

    // Leaves a shutdown deferred by ten minutes and returns the time of its second warning.
    DateTimeOffset DeferPower(params Schedule[] others)
    {
        Open(false);
        Assert.Null(Send(Operation.Save, [r, .. others]).Error);
        Assert.Null(Send(Operation.Resume).Error);
        Pulse(); Step(1100);
        var prompt = Assert.Single(Pulse().Jobs!);
        Assert.True(prompt.Prompt);
        Assert.Null(engine.Handle(new(Operation.Confirm) { Token = prompt.Token, Defer = true }, console).Error);
        Step(500);
        return prompt.Expires.AddMinutes(9);
    }
    Dispatch[] JobsAt(DateTimeOffset due)
    {
        Step((int)(due - clock.Now).TotalMilliseconds - 1000); Pulse(); Step(1500);
        return Pulse().Jobs!;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StorageWaitAroundASleepNeverRevivesADeferredPowerWarning(bool waitingBeforeSleep)
    {
        // This one passes during the sleep, so the first write after the wake comes before the warnings are checked.
        var passed = r with { Id = Guid.NewGuid(), Action = ActionKind.Notice, Value = "A", Time = new(9, 1) };
        var due = DeferPower(passed);
        if (waitingBeforeSleep)
        {
            Contend();
            Step(120000, true);
        }
        else
            using (new BusyStore(folder))
            {
                clock.Now = clock.Now.AddSeconds(120);
                engine.SafeTick();
            }
        Assert.Equal("Recovering", Read().Diagnostics!.Mode);
        Step(1000);
        Assert.Equal("Normal", Read().Diagnostics!.Mode);
        Assert.True(clock.Now < due);
        Assert.Empty(JobsAt(due));
        Step(61000);
        Assert.Empty(Pulse().Jobs!);
        var history = Read().History;
        Assert.Equal(2, history.Length);
        Assert.All(history, e => Assert.Equal(Outcome.Skipped, e.Status));
        Assert.Equal("복귀 후 만료", Assert.Single(history, e => e.Id == r.Id).Reason);
        Assert.Equal(0, calls);
    }

    [Fact]
    public void ShortStorageWaitKeepsADeferredPowerWarning()
    {
        var due = DeferPower();
        Contend();
        Step(1000);
        Assert.Equal("Normal", Read().Diagnostics!.Mode);
        var prompt = Assert.Single(JobsAt(due));
        Assert.True(prompt.Prompt && prompt.Deferred);
        Assert.Equal(0, calls);
    }

    [Fact]
    public void KeyPressesDuringAStorageWaitAreRecordedOnceAndNeverRunLater()
    {
        Open(false);
        var other = HotkeyRule with { Id = Guid.NewGuid(), Hotkey = "Ctrl.Alt.F9", Action = ActionKind.MonitorOff };
        Assert.Null(Send(Operation.Save, [HotkeyRule, other]).Error);
        Assert.Null(Send(Operation.Resume).Error);
        var presses = Pulse().Hotkeys!.Select(k => new HotkeyPress(k.Id, k.Revision)).ToArray();
        Assert.Equal(2, presses.Length);
        var pressed = clock.Now;
        using (new BusyStore(folder))
        {
            engine.StorageError(Assert.Throws<SqliteException>(() => PressKeys(presses)));
            // The tray has not heard about the wait yet.
            Assert.Empty(PressKeys(presses[0]).Jobs!);
        }
        Step(1000);
        Assert.Equal("Normal", Read().Diagnostics!.Mode);
        for (int i = 0; i < 3; i++) { Assert.Empty(Pulse().Jobs!); Step(1000); }
        var history = Read().History;
        Assert.Equal(3, history.Length);
        Assert.All(history, e => { Assert.Equal(Outcome.Skipped, e.Status); Assert.False(e.Sent); Assert.Equal(pressed, e.At); });
        Assert.Equal(0, calls);
        // A new press works again.
        Assert.Single(PressKeys(presses[0]).Jobs!);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RepeatedKeyRequestNeverReplacesAnExistingRecord(bool finished)
    {
        Open(false);
        Assert.Null(Send(Operation.Save, [HotkeyRule]).Error);
        Assert.Null(Send(Operation.Resume).Error);
        var key = Assert.Single(Pulse().Hotkeys!);
        var request = new Request(Operation.Pulse)
        { Session = new(1, false, 0, "epoch", ""), Version = db.Current.Generation, Pressed = [new(key.Id, key.Revision)] };
        var job = Assert.Single(engine.Handle(request, console).Jobs!);
        var report = new Request(Operation.Report) { Token = job.Token, Result = Result.Unknown(AgentMessages.Panel) };
        if (finished) Assert.Null(engine.Handle(report, console).Error);
        using (new BusyStore(folder))
            engine.StorageError(Assert.Throws<SqliteException>(() => engine.Handle(request, console)));
        if (!finished) Assert.Null(engine.Handle(report, console).Error);
        Step(1000);
        Assert.Empty(Pulse().Jobs!);
        var actual = Assert.Single(Read().History);
        Assert.Equal(Outcome.Unconfirmed, actual.Status);
        Assert.Equal(AgentMessages.Panel, actual.Reason);
        Assert.True(actual.Sent);
    }

    [Fact]
    public void KeyPressDuringAnOperatorHoldIsStillIgnored()
    {
        Open(false);
        Assert.Null(Send(Operation.Save, [HotkeyRule]).Error);
        Assert.Null(Send(Operation.Resume).Error);
        var key = Assert.Single(Pulse().Hotkeys!);
        Contend();
        Send(Operation.Pause);
        Assert.Empty(PressKeys(new HotkeyPress(key.Id, key.Revision)).Jobs!);
        Step(1000);
        Assert.True(Read().Data.Paused);
        Assert.Empty(Read().History);
    }
}
