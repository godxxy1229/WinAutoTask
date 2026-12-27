using WinAutoTask.Core;
using WinAutoTask.Service;
using Xunit;

namespace WinAutoTask.Tests;

// A single synthetic tray collects the replies in order. No device calls.
public sealed partial class EngineTests
{
    void DelayConsole(int milliseconds)
    {
        long elapsed = 0;
        clock.Monotonic = new ConsoleTime { Sample = () => Volatile.Read(ref elapsed) };
        engine.ReadPowerConsole = _ =>
        {
            Interlocked.Increment(ref powerChecks);
            AdvanceWithoutTick(milliseconds);
            Interlocked.Add(ref elapsed, milliseconds);
            return powerConsole;
        };
    }

    [Theory]
    [InlineData(ActionKind.MonitorOn, "")]
    [InlineData(ActionKind.MonitorOff, "")]
    [InlineData(ActionKind.Click, "10.20")]
    [InlineData(ActionKind.Keys, "Enter")]
    [InlineData(ActionKind.Notice, "notice")]
    public void TrayDeadlineReturnsEarlierWorkBeforeReadingTheConsole(ActionKind action, string value)
    {
        var early = r with { Id = Guid.NewGuid(), Action = action, Value = value };
        Run(r with { Action = ActionKind.LogOff, Time = new(9, 0, 1) }, early);
        DelayConsole(499);
        Step(1000);
        Step(1000);
        AdvanceWithoutTick(999);
        var first = Pulse();
        var job = Assert.Single(first.Jobs!);
        Assert.Equal(early.Id, job.ScheduleId);
        Assert.True(first.FastPulse);
        Assert.Equal(0, powerChecks);
        Step(500);
        var warning = Assert.Single(Pulse().Jobs!);
        Assert.True(warning.Prompt);
        Assert.Equal(r.Id, warning.ScheduleId);
        Assert.Equal(Nine.AddMilliseconds(2998), clock.Now);
        Assert.Empty(Pulse().Jobs!);
        Assert.Equal(1, powerChecks);
        Assert.Empty(Read().History);
        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData(0, 1500, true)]
    [InlineData(0, 1501, false)]
    [InlineData(1, 500, true)]
    [InlineData(1, 501, false)]
    public void TrayDeadlineNeverDefersAnEqualOrEarlierWarning(int screenSecond, int arrival, bool inTime)
    {
        var screen = OnScreen(null, ActionKind.MonitorOn, screenSecond);
        Run(screen, r);
        DelayConsole(499);
        Step(1000);
        if (screenSecond != 0) Step(1000);
        AdvanceWithoutTick(arrival);
        var first = Pulse().Jobs!;
        Assert.Equal(1, powerChecks);
        Assert.Equal(inTime ? 1 : 0, first.Count(j => j.Prompt));
        Assert.Equal(inTime || screenSecond == 1 ? 1 : 0, first.Count(j => j.ScheduleId == screen.Id));
        Step(1);
        Assert.Empty(Pulse().Jobs!);
        var rows = Read().History;
        Assert.Equal(inTime ? 0 : 2 - screenSecond, rows.Length);
        Assert.All(rows, row => Assert.Equal((Outcome.Skipped, false, "실행 시각 경과"),
            (row.Status, row.Sent, row.Reason)));
        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData("unapproved")]
    [InlineData("expired")]
    [InlineData("already sent")]
    [InlineData("superseded")]
    public void TrayDeadlineIneligibleScreenDoesNotCostAWarning(string reason)
    {
        var screen = OnScreen(reason == "unapproved" ? Lobby : null, ActionKind.MonitorOff, 0);
        var warning = r with { Time = new(9, 0, 1) };
        var key = HotkeyRule with { Id = Guid.NewGuid() };
        Run(screen, warning, key);
        DelayConsole(100);
        var binding = Assert.Single(Pulse().Hotkeys!);
        Step(1000);
        if (reason == "already sent") Assert.Equal(screen.Id, Assert.Single(Pulse().Jobs!).ScheduleId);
        Step(1000);
        AdvanceWithoutTick(reason == "expired" ? 1000 : 900);
        var jobs = (reason == "superseded" ? PressKeys(new HotkeyPress(binding.Id, binding.Revision)) : Pulse()).Jobs!;
        Assert.Single(jobs, j => j.Prompt);
        Assert.DoesNotContain(jobs, j => j.ScheduleId == screen.Id);
        Assert.Equal(reason == "superseded" ? 1 : 0, jobs.Count(j => j.ScheduleId == key.Id));
        Assert.Equal(1, powerChecks);
        Step(10);
        Assert.Empty(Pulse().Jobs!);
        if (reason != "already sent") Assert.Equal(Outcome.Skipped, Only(screen).Status);
        Assert.Equal(0, calls);
    }

    [Fact]
    public void TrayDeadlineAlsoAppliesToConfirmedLogoff()
    {
        var screen = OnScreen(null, ActionKind.MonitorOn, 59);
        Run(r with { Action = ActionKind.LogOff }, screen);
        DelayConsole(0);
        Step(1000);
        var prompt = Assert.Single(Pulse().Jobs!);
        Step(58_000);
        Pulse();
        Step(1000);
        Step(1000);
        Assert.Null(engine.Handle(new(Operation.Confirm) { Token = prompt.Token }, console).Error);
        DelayConsole(499);
        AdvanceWithoutTick(999);
        Assert.Equal(screen.Id, Assert.Single(Pulse().Jobs!).ScheduleId);
        Assert.Equal(2, powerChecks);
        Step(500);
        var handoff = Assert.Single(Pulse().Jobs!);
        Assert.Equal(r.Id, handoff.ScheduleId);
        Assert.False(handoff.Prompt);
        Assert.NotEqual(prompt.Token, handoff.Token);
        Assert.Equal(3, powerChecks);
        Assert.Empty(Pulse().Jobs!);
        Assert.Empty(Read().History);
        Assert.Equal(0, calls);
    }
}
