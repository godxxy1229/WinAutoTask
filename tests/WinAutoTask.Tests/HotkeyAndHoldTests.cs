using WinAutoTask.Core;
using WinAutoTask.Service;
using Xunit;

namespace WinAutoTask.Tests;

public sealed partial class EngineTests
{
    const string HotkeyScreen = "0123456789ABCDEF";
    Schedule HotkeyRule => r with { Trigger = Trigger.Hotkey, Hotkey = "Ctrl.Alt.F8", Action = ActionKind.MonitorOn };
    Response PressKeys(params HotkeyPress[] presses) => engine.Handle(new(Operation.Pulse)
    { Session = new(1, false, 0, "epoch", ""), Version = db.Current.Generation, Pressed = presses }, console);

    [Fact]
    public void RemoveAndUndoBetweenPulsesCannotReviveQueuedKey()
    {
        Open(false);
        Assert.Null(Send(Operation.Save, [HotkeyRule]).Error);
        Assert.Null(Send(Operation.Resume).Error);
        var old = Assert.Single(Pulse().Hotkeys!);
        Assert.Null(Send(Operation.Save, []).Error);
        Assert.Null(Send(Operation.Save, [old]).Error);
        Assert.Empty(PressKeys(new HotkeyPress(old.Id, old.Revision)).Jobs!);
    }

    // The old key press used to run the edited action.
    [Theory]
    [InlineData("keys")]
    [InlineData("action")]
    [InlineData("screen")]
    [InlineData("disabled")]
    public void KeyPressFromBeforeAnEditNeverRunsTheEditedSchedule(string change)
    {
        Open(false);
        Assert.Null(Send(Operation.Save, [HotkeyRule]).Error);
        Assert.Null(engine.Handle(new(Operation.VerifyDisplay)
        { Version = db.Current.Version, DisplayId = DisplayTargets.Approval(HotkeyScreen) }, op).Error);
        Assert.Null(Send(Operation.Resume).Error);
        var prior = Assert.Single(Pulse().Hotkeys!);
        int generation = db.Current.Generation;
        Assert.Null(Send(Operation.Save, [change switch
        {
            "keys" => prior with { Hotkey = "Ctrl.Alt.F9", Action = ActionKind.MonitorOff },
            "action" => prior with { Action = ActionKind.MonitorOff },
            "screen" => prior with { Display = HotkeyScreen },
            _ => prior with { Enabled = false }
        }]).Error);
        // The generation alone cannot tell the two apart, because an idle edit keeps it.
        Assert.Equal(generation, db.Current.Generation);
        Assert.Empty(PressKeys(new HotkeyPress(prior.Id, prior.Revision)).Jobs!);
        Assert.Empty(Read().History);

        var current = Assert.Single(db.Current.Rules);
        Assert.Equal(prior.Revision + 1, current.Revision);
        var jobs = PressKeys(new(prior.Id, prior.Revision), new(current.Id, current.Revision)).Jobs!;
        if (change == "disabled") Assert.Empty(jobs);
        else Assert.Equal(current, Assert.Single(jobs).Rule);
        Assert.Equal(0, calls);
    }
    [Fact]
    public void KeyPressWithoutARevisionIsIgnored()
    {
        Open(false);
        Assert.Null(Send(Operation.Save, [HotkeyRule]).Error);
        Assert.Null(Send(Operation.Resume).Error);
        Assert.Null(Pulse().Error);
        // The message format of older trays stays readable.
        var old = Json.Read<Request>("{\"Op\":\"Pulse\",\"Keys\":[\"" + r.Id + "\"]}");
        Assert.Equal(r.Id, Assert.Single(old.Keys!));
        Assert.Null(old.Pressed);
        var reply = engine.Handle(old with { Session = new(1, false, 0, "epoch", ""), Version = db.Current.Generation }, console);
        Assert.Null(reply.Error);
        Assert.Empty(reply.Jobs!);
        var partial = Json.Read<HotkeyPress>("{\"Id\":\"" + r.Id + "\"}");
        Assert.Equal(0, partial.Revision);
        Assert.Empty(PressKeys(partial, null!, new(r.Id, 99), new(Guid.NewGuid(), 1)).Jobs!);
        Assert.Empty(Read().History);
        Assert.DoesNotContain(nameof(Request.Pressed), Json.Write(new Request(Operation.Pulse)));
        var current = new HotkeyPress(r.Id, Assert.Single(db.Current.Rules).Revision);
        var sent = Json.Read<Request>(Json.Write(new Request(Operation.Pulse) { Pressed = [current] }));
        Assert.Equal(current, Assert.Single(sent.Pressed!));
        Assert.Single(PressKeys(sent.Pressed!).Jobs!);
    }
    [Fact]
    public void DroppedKeyPressKeepsUnrelatedWorkRunning()
    {
        Open(false);
        var edited = HotkeyRule;
        var otherKey = HotkeyRule with { Id = Guid.NewGuid(), Hotkey = "Ctrl.Alt.F10" };
        Assert.Null(Send(Operation.Save, [edited, otherKey]).Error);
        Assert.Null(Send(Operation.Resume).Error);
        var keys = Pulse().Hotkeys!;
        var before = keys.Single(k => k.Id == edited.Id);
        var other = keys.Single(k => k.Id == otherKey.Id);
        int generation = db.Current.Generation;
        var job = Assert.Single(PressKeys(new HotkeyPress(other.Id, other.Revision)).Jobs!);
        Assert.Null(Send(Operation.Save, [before with { Action = ActionKind.MonitorOff }, other]).Error);
        Assert.Empty(PressKeys(new HotkeyPress(before.Id, before.Revision)).Jobs!);
        Assert.Equal(generation, db.Current.Generation);
        Assert.Null(engine.Handle(new(Operation.Report) { Token = job.Token, Result = Result.Ok(AgentMessages.Panel) }, console).Error);
        var entry = Assert.Single(Read().History);
        Assert.Equal((other.Id, Outcome.Success), (entry.Id, entry.Status));
    }

    sealed class SwitchableRegistrar : IRegistrar
    {
        public volatile bool Failing = true;
        public Registration Apply(State state) => Failing ? new(["Windows 예약 상태 확인 실패"], -1) : new([], 0);
    }
    [Fact]
    public async Task SchedulerFailureIsNamedAsTheHoldReasonUntilItRecovers()
    {
        await engine.DisposeAsync();
        db.Dispose();
        var registrar = new SwitchableRegistrar();
        db = new Store(folder, false, clock.Now, Uptime());
        engine = new(db, false, registrar, clock, Uptime, (_, _) => throw new InvalidOperationException(), null, () => active);
        Assert.Null(Send(Operation.Resume).Error);
        Assert.Null(Send(Operation.Pause, until: clock.Now.AddSeconds(10)).Error);
        // The end plus the 15-second grace period is still an ordinary pause.
        for (int i = 0; i < 25; i++)
        {
            Step(1000);
            Assert.Null(engine.ResumeHoldReason(clock.Now));
        }
        Step(1000);
        Assert.Equal("task-scheduler", engine.ResumeHoldReason(clock.Now));
        Assert.Equal(new StatusReport(OperatingState.ResumeHeld, "Normal", "task-scheduler"), engine.Status());
        var view = Read();
        Assert.Equal("task-scheduler", view.ResumeHoldReason);
        Assert.Null(view.ResumeWaitingSince);
        var (code, line) = StatusRules.Strict(view);
        Assert.Equal(5, code);
        Assert.EndsWith(" reason=task-scheduler", line);

        registrar.Failing = false;
        Assert.Null(Send(Operation.Reconcile).Error);
        for (int i = 0; i < 500 && db.Current.Paused; i++) { await Task.Delay(10); Step(10); }
        Assert.False(db.Current.Paused);
        Assert.Null(engine.ResumeHoldReason(clock.Now));
        Assert.Null(Read().ResumeHoldReason);
    }
    [Fact]
    public void TrayHoldReasonAppearsOnlyWhileTheResumeIsHeld()
    {
        Open(false);
        Assert.Null(Send(Operation.Resume).Error);
        Assert.Null(engine.ResumeHoldReason(clock.Now));
        Assert.Null(Pulse().Error);
        Assert.Null(Send(Operation.Pause, until: clock.Now.AddSeconds(10)).Error);
        for (int i = 1; i <= 40; i++)
        {
            Step(1000);
            Assert.Equal(i < 10 ? null : "tray-confirmation", engine.ResumeHoldReason(clock.Now));
            Assert.Equal(i >= 10, engine.Status().State == OperatingState.ResumeHeld);
        }
        Assert.Equal("tray-confirmation", Read().ResumeHoldReason);
        // A protective stop has its own cause and must not look like a held resume.
        engine.StopOnFault();
        Assert.Null(engine.ResumeHoldReason(clock.Now));
        Assert.Equal(OperatingState.Protected, engine.Status().State);
    }
    [Theory]
    [InlineData(true, true, true, "tray-confirmation")]
    [InlineData(false, true, true, "cancel-unconfirmed")]
    [InlineData(false, false, true, "task-scheduler")]
    [InlineData(false, false, false, "pending")]
    public void HoldReasonsKeepAFixedOrder(bool tray, bool cancel, bool scheduler, string expected) =>
        Assert.Equal(expected, StatusRules.HoldReason(tray, cancel, scheduler));
    [Fact]
    public void HoldReasonIsOptionalAndPrintedOnlyForAHeldResume()
    {
        var view = Read();
        Assert.DoesNotContain(nameof(Snapshot.ResumeHoldReason), Json.Write(view));
        var marked = view with { ResumeHoldReason = "pending" };
        Assert.Equal("pending", Json.Read<Snapshot>(Json.Write(marked)).ResumeHoldReason);
        // Paused without an end. A leftover reason must not change the line or the exit code.
        Assert.Equal(StatusRules.Strict(view), StatusRules.Strict(marked));
        Assert.Equal(4, StatusRules.Strict(marked).Code);
        var held = view with { Data = view.Data with { Until = view.Now.AddMinutes(-1) } };
        Assert.Equal(5, StatusRules.Strict(held).Code);
        Assert.DoesNotContain("reason=", StatusRules.Strict(held).Line);
    }
}
