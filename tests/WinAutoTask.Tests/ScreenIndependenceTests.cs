using System.Collections.Concurrent;
using WinAutoTask.Core;
using WinAutoTask.Service;
using Xunit;

namespace WinAutoTask.Tests;

// Schedules for two screens in one engine. The clock, the tray session and the executor are fakes.
public sealed partial class EngineTests
{
    const string Ward = "FEDCBA9876543210", Collision = "동시 예약 충돌";
    Schedule OnScreen(string? screen, ActionKind action, int second, int minute = 0) => r with
    { Id = Guid.NewGuid(), Name = "화면", Action = action, Display = screen, Time = new(9, minute, second) };
    void ApproveBothScreens()
    {
        Assert.Null(Approve(Lobby).Error);
        Assert.Null(Approve(Ward).Error);
    }
    Response PulseWithInput(long tick) => engine.Handle(new(Operation.Pulse)
    {
        Session = new(1, false, (Uptime() - tick) / 1000, tick.ToString(), ""), Version = db.Current.Generation
    }, console);
    void Answer(Dispatch job) => Assert.Null(engine.Handle(new(Operation.Report)
    { Token = job.Token, Result = Result.Unknown(AgentMessages.Panel) }, console).Error);
    // Sleeps through the slots just after 09:00 and returns the jobs of the first pulse after the recovery delay.
    (long Input, Dispatch[] Jobs) WakeAfterSlots()
    {
        Step(90000, true);
        long input = Uptime() - 30000;
        Assert.Empty(PulseWithInput(input).Jobs!);
        Step(3100);
        return (input, PulseWithInput(input).Jobs!);
    }

    [Fact]
    public void ScreensRunTogetherAndASilentScreenHoldsOnlyWhatReachesIt()
    {
        Open(false);
        ApproveBothScreens();
        var silent = OnScreen(Lobby, ActionKind.MonitorOff, 0);
        var other = OnScreen(Ward, ActionKind.MonitorOn, 0);
        var otherLater = OnScreen(Ward, ActionKind.MonitorOff, 4);
        var sameLater = OnScreen(Lobby, ActionKind.MonitorOn, 6);
        var every = OnScreen(null, ActionKind.MonitorOn, 8);
        Assert.Null(Send(Operation.Save, [silent, other, otherLater, sameLater, every]).Error);
        Assert.Null(Send(Operation.Resume).Error);
        Pulse();
        List<Guid> sent = [];
        for (int i = 0; i < 22; i++)
        {
            Step(1000);
            foreach (var job in Pulse().Jobs!)
            {
                sent.Add(job.ScheduleId);
                if (job.ScheduleId != silent.Id) Answer(job);
            }
            if (i == 0) Assert.Equal(2, sent.Count);
        }
        Assert.Equal(new[] { silent.Id, other.Id, otherLater.Id }.Order(), sent.Order());
        var log = Read().History;
        Assert.Equal(Collision, Assert.Single(log, e => e.Id == sameLater.Id).Reason);
        Assert.Equal(Collision, Assert.Single(log, e => e.Id == every.Id).Reason);
        Assert.Equal(Outcome.Unconfirmed, Assert.Single(log, e => e.Id == silent.Id).Status);
        Assert.Equal(0, calls);
    }

    [Fact]
    public void ApprovingOneScreenDoesNotRunAnother()
    {
        Open(false);
        Assert.Null(Approve(Lobby).Error);
        var approved = OnScreen(Lobby, ActionKind.MonitorOff, 0);
        var held = OnScreen(Ward, ActionKind.MonitorOff, 0);
        Assert.Null(Send(Operation.Save, [approved, held]).Error);
        Assert.Null(Send(Operation.Resume).Error);
        Pulse(); Step(1000);
        var job = Assert.Single(Pulse().Jobs!);
        Assert.Equal((approved.Id, Lobby), (job.ScheduleId, job.Rule.Display));
        var skipped = Assert.Single(Read().History);
        Assert.Equal((held.Id, AgentMessages.ScreenApproval), (skipped.Id, skipped.Reason));
        Assert.False(DisplayTargets.Approved(db.Current.VerifiedDisplays, Ward));
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task UnattendedScreensDoNotShareADeadline()
    {
        Open(false);
        await engine.DisposeAsync();
        var ran = new ConcurrentQueue<string?>();
        engine = new(db, false, new SandboxRegistrar(), clock, Uptime, async (rule, ct) =>
        {
            ran.Enqueue(rule.Display);
            if (rule.Display == Lobby) await Task.Delay(Timeout.Infinite, ct);
            return Result.Unknown(AgentMessages.Panel);
        }, "TOPOLOGY", () => active);
        ApproveBothScreens();
        Assert.Null(engine.Handle(new(Operation.VerifyDisplay) { Version = db.Current.Version, DisplayId = "TOPOLOGY" }, op).Error);
        var silent = OnScreen(Lobby, ActionKind.MonitorOff, 0);
        var other = OnScreen(Ward, ActionKind.MonitorOff, 0);
        var later = OnScreen(Ward, ActionKind.MonitorOn, 3);
        Assert.Null(Send(Operation.Save, [silent, other, later]).Error);
        Assert.Null(Send(Operation.Resume).Error);
        async Task Finished(Schedule rule)
        {
            for (int i = 0; i < 300 && Read().History.All(e => e.Id != rule.Id); i++) { await Task.Delay(10); engine.Tick(); }
            Assert.Equal(AgentMessages.Panel, Assert.Single(Read().History, e => e.Id == rule.Id).Reason);
        }
        Step(1000);
        await Finished(other);
        Step(3000);
        await Finished(later);
        Assert.DoesNotContain(Read().History, e => e.Id == silent.Id);
        Step(6000);
        Assert.Equal(Outcome.Unconfirmed, Assert.Single(Read().History, e => e.Id == silent.Id).Status);
        Assert.Equal(3, ran.Count);
    }

    [Fact]
    public void EachScreenRecoversItsOwnStateAfterSuspend()
    {
        Open(false);
        ApproveBothScreens();
        var on = OnScreen(Lobby, ActionKind.MonitorOn, 0);
        var off = OnScreen(Ward, ActionKind.MonitorOff, 10);
        ConfigureDisplay(on, off);
        var (_, jobs) = WakeAfterSlots();
        Assert.Equal(2, jobs.Length);
        Assert.Null(Assert.Single(jobs, j => j.ScheduleId == on.Id).NoInputSince);
        var second = Assert.Single(jobs, j => j.ScheduleId == off.Id);
        Assert.NotNull(second.NoInputSince);
        // The first screen never answers. The second one is still recorded.
        Answer(second);
        Assert.Equal(off.Id, Assert.Single(Read().History, e => e.DisplayRecovery).Id);
        Assert.Equal(0, calls);
    }

    [Fact]
    public void ADayOffForOneScreenLeavesTheOtherRecovery()
    {
        Open(false);
        ApproveBothScreens();
        var on = OnScreen(Lobby, ActionKind.MonitorOn, 0);
        var resting = OnScreen(Ward, ActionKind.MonitorOn, 10) with { Dates = "2027-01-01" };
        ConfigureDisplay(on, resting);
        Assert.Equal(on.Id, Assert.Single(WakeAfterSlots().Jobs).ScheduleId);
    }

    [Fact]
    public void ALaterScreenCommandWaitsForTheAllScreenRecovery()
    {
        Open(false);
        ApproveBothScreens();
        var every = OnScreen(null, ActionKind.MonitorOn, 0);
        var off = OnScreen(Ward, ActionKind.MonitorOff, 10);
        ConfigureDisplay(every, off);
        var (input, jobs) = WakeAfterSlots();
        var first = Assert.Single(jobs);
        Assert.Equal(every.Id, first.ScheduleId);
        Step(1000);
        Assert.Empty(PulseWithInput(input).Jobs!);
        Answer(first);
        Step(500);
        var second = Assert.Single(PulseWithInput(input).Jobs!);
        Assert.Equal(off.Id, second.ScheduleId);
        Assert.NotNull(second.NoInputSince);
        Answer(second);
        Step(3000);
        Assert.Empty(PulseWithInput(input).Jobs!);
        Assert.Equal(2, Read().History.Count(e => e.DisplayRecovery));
    }

    [Fact]
    public void InputAfterWakeStillKeepsATargetedScreenOn()
    {
        Open(false);
        ApproveBothScreens();
        var on = OnScreen(Lobby, ActionKind.MonitorOn, 0);
        var off = OnScreen(Ward, ActionKind.MonitorOff, 0);
        ConfigureDisplay(on, off);
        Step(90000, true);
        PulseWithInput(Uptime());
        Step(3100);
        Assert.Equal(on.Id, Assert.Single(PulseWithInput(Uptime() - 3000).Jobs!).ScheduleId);
        var kept = Assert.Single(Read().History, e => e.DisplayRecovery);
        Assert.Equal((off.Id, AgentMessages.KeepDisplay), (kept.Id, kept.Reason));
    }

    [Theory]
    [InlineData(Ward, true)]
    [InlineData(Lobby, false)]
    [InlineData(null, false)]
    public void ANewSlotReplacesOnlyTheRecoveryItReaches(string? screen, bool recovers)
    {
        Open(false);
        ApproveBothScreens();
        var on = OnScreen(Lobby, ActionKind.MonitorOn, 0);
        // Due two seconds after the PC wakes at 09:01:29 and before the recovery delay ends.
        var next = OnScreen(screen, ActionKind.MonitorOn, 31, minute: 1);
        ConfigureDisplay(on, next);
        var jobs = WakeAfterSlots().Jobs;
        Assert.Contains(jobs, j => j.ScheduleId == next.Id);
        Assert.Equal(recovers, jobs.Any(j => j.ScheduleId == on.Id));
    }
}
