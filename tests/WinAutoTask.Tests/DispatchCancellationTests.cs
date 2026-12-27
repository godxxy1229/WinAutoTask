using WinAutoTask.Core;
using WinAutoTask.Service;
using Xunit;

namespace WinAutoTask.Tests;

public sealed partial class EngineTests
{
    [Theory]
    [InlineData("warning")]
    [InlineData("confirm")]
    [InlineData("logoff")]
    [InlineData("worker")]
    public async Task DispatchCancellationWhileReadingNeverDelivers(string stage)
    {
        clock.Monotonic = new ConsoleTime();
        Request? confirm = null;
        if (stage == "warning")
        {
            Run(r);
            PowerPulse(PowerTray);
            Step(1000);
        }
        else if (stage == "confirm") confirm = EndPowerWarning(ActionKind.LogOff);
        else ConfirmPower(stage == "worker" ? ActionKind.Restart : ActionKind.LogOff);

        var paused = new TaskCompletionSource<Response>(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.ReadPowerConsole = _ =>
        {
            paused.TrySetResult(Send(Operation.Pause));
            return powerConsole;
        };
        if (stage == "worker") Step(50);
        else if (confirm != null) Assert.NotNull(engine.Handle(confirm, PowerTray).Error);
        else Assert.Empty(PowerPulse(PowerTray).Jobs!);
        Assert.Null((await paused.Task.WaitAsync(TimeSpan.FromSeconds(5))).Error);
        Assert.True(PowerPulse(PowerTray).Paused);
        Step(100);
        await PowerResultAsync();
        if (confirm != null) Assert.NotNull(engine.Handle(confirm, PowerTray).Error);
        Assert.Empty(PowerPulse(PowerTray).Jobs!);
        AssertPowerSkipped();
    }

    [Theory]
    [InlineData(ActionKind.Keys, AgentMessages.InputPartial)]
    [InlineData(ActionKind.Click, AgentMessages.DeliveryUnknown)]
    [InlineData(ActionKind.CloseApp, AgentMessages.ClosePartial)]
    [InlineData(ActionKind.RestartApp, AgentMessages.RestartIncomplete)]
    [InlineData(ActionKind.RestartApp, AgentMessages.RestartCanceled)]
    [InlineData(ActionKind.MonitorOff, AgentMessages.PanelPartial)]
    public void DispatchCancellationPreservesTheOriginalTraysPartialReport(ActionKind action, string reason)
    {
        string value = action switch
        {
            ActionKind.Keys => "Enter/3/1",
            ActionKind.Click => "10.20",
            ActionKind.MonitorOff => "",
            _ => @"C:\Synthetic\Mock.exe"
        };
        Run(r with { Action = action, Value = value });
        PowerPulse(PowerTray);
        Step(1000);
        var job = Assert.Single(PowerPulse(PowerTray).Jobs!);
        Assert.Null(Send(Operation.Pause).Error);
        var report = new Request(Operation.Report) { Token = job.Token, Result = Result.Unknown(reason) };
        Assert.NotNull(engine.Handle(report, PowerTray with { ProcessId = 32 }).Error);
        Assert.NotNull(engine.Handle(report, PowerTray with { LogonId = 52 }).Error);
        Assert.Null(engine.Handle(report, PowerTray with { Operator = false }).Error);
        Assert.NotNull(engine.Handle(report, PowerTray).Error);
        Assert.Empty(PowerPulse(PowerTray).Jobs!);
        Step(100);
        var row = Assert.Single(Read().History);
        Assert.Equal((Outcome.Unconfirmed, reason, true), (row.Status, row.Reason, row.Sent));
        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData(AgentMessages.InputPartial, false, Outcome.Unconfirmed)]
    [InlineData(AgentMessages.Pause, true, Outcome.Unconfirmed)]
    [InlineData(AgentMessages.Pause, false, Outcome.Skipped)]
    public void DispatchCancellationCannotHideAlreadySentInput(string reason, bool sent, Outcome expected)
    {
        Run(r with { Action = ActionKind.Keys, Value = "Enter" });
        Step(1000);
        var job = Assert.Single(Pulse().Jobs!);
        var report = new Request(Operation.Report) { Token = job.Token, Result = new(Outcome.Skipped, reason, sent) };
        Assert.Null(engine.Handle(report, console).Error);
        var row = Assert.Single(Read().History);
        Assert.Equal((expected, reason, expected == Outcome.Unconfirmed), (row.Status, row.Reason, row.Sent));
        Assert.Equal(0, calls);
    }

    [Fact]
    public void DispatchCancellationOfAPromptIsNotAPowerHandoff()
    {
        var confirm = EndPowerWarning(ActionKind.LogOff);
        Assert.NotNull(engine.Handle(confirm with { Result = Result.Ok(AgentMessages.Done) }, PowerTray).Error);
        var report = new Request(Operation.Report) { Token = confirm.Token, Result = Result.Ok(AgentMessages.Done) };
        Assert.NotNull(engine.Handle(report, PowerTray).Error);
        Assert.Null(engine.Handle(report with { Result = Result.Skip(AgentMessages.Cancel) }, PowerTray).Error);
        Assert.NotNull(engine.Handle(confirm, PowerTray).Error);
        Assert.Empty(PowerPulse(PowerTray).Jobs!);
        Assert.Equal(1, powerChecks);
        AssertPowerSkipped();
        Assert.Equal(AgentMessages.Cancel, Only(r).Reason);
    }

    [Fact]
    public async Task DispatchCancellationAfterWorkerHandoffKeepsDeliveryUncertain()
    {
        Open(false);
        await engine.DisposeAsync();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        engine = new(db, false, new SandboxRegistrar(), clock, Uptime, async (_, token) =>
        {
            Interlocked.Increment(ref calls);
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
            return Result.Ok("fake");
        }, null, () => active);
        Assert.Null(Send(Operation.Save, [r with { Action = ActionKind.SyncTime }]).Error);
        Assert.Null(Send(Operation.Resume).Error);
        Step(1000);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null(Send(Operation.Pause).Error);
        var row = await PowerResultAsync();
        Assert.Equal((Outcome.Unconfirmed, AgentMessages.DeliveryUnknown, true), (row.Status, row.Reason, row.Sent));
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData(1999, false, true)]
    [InlineData(2000, false, false)]
    [InlineData(10, true, false)]
    public async Task DispatchCancellationRechecksAnUnattendedScreenAtWorkerStart(int delay, bool changed, bool sent)
    {
        await OpenUnattended("A");
        Assert.Null(ApproveLayout("A").Error);
        var screen = OnScreen(null, ActionKind.MonitorOn, 0);
        Assert.Null(Send(Operation.Save, [screen]).Error);
        Assert.Null(Send(Operation.Resume).Error);
        // Move the clocks at submission, after admission and before the worker starts.
        clock.Monotonic = new ConsoleTime
        {
            Sample = () =>
            {
                AdvanceWithoutTick(delay);
                if (changed) engine.DisplaysFound("B");
                return 0;
            }
        };
        Step(1000);
        var result = await Recorded(screen.Id);
        Assert.Equal(sent ? Outcome.Unconfirmed : Outcome.Skipped, result.Status);
        Assert.Equal(sent, result.Sent);
        Assert.Equal(sent ? 1 : 0, controlled.Count);
        Assert.Equal(sent ? AgentMessages.Panel : changed ? AgentMessages.LayoutChanged : "실행 시각 경과", result.Reason);
    }
}
