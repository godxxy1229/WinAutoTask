using WinAutoTask.Core;
using Xunit;

namespace WinAutoTask.Tests;

// Virtual clocks, the fixture's temporary database and its counting executor only.
public sealed partial class EngineTests
{
    void AdvanceWithoutTick(int ms)
    {
        clock.Now = clock.Now.AddMilliseconds(ms);
        active += ms;
    }

    void SaveAndTick(bool saveFirst)
    {
        var prefs = db.Current.Settings;
        if (!saveFirst) engine.Tick();
        Assert.Null(engine.Handle(new(Operation.Settings)
        {
            Version = db.Current.Version, Settings = prefs with { DoubleClick = !prefs.DoubleClick }
        }, op).Error);
        if (saveFirst) engine.Tick();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void NeitherSaveNorTickCanPreserveAWarningAcrossAGap(bool sleep, bool saveFirst)
    {
        var first = Prompt(ActionKind.LogOff);
        Assert.Null(engine.Handle(new(Operation.Confirm) { Token = first.Token, Defer = true }, console).Error);
        Step(598000);
        Pulse();
        Step(2000);
        var warning = Assert.Single(Pulse().Jobs!);
        Assert.True(warning.Prompt && warning.Deferred);
        Step(10000);
        Pulse();
        clock.Now = clock.Now.AddSeconds(30);
        if (!sleep) boot = boot.AddSeconds(30);
        SaveAndTick(saveFirst);
        Pulse();
        Step(18000);
        Pulse();
        Step(2000);
        Assert.NotNull(engine.Handle(new(Operation.Confirm) { Token = warning.Token }, console).Error);
        Assert.Empty(Pulse().Jobs!);
        Assert.Equal("복귀 후 만료", Assert.Single(Read().History).Reason);
        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ConfirmedLogoffCannotCrossAShortSleepBeforeTheNextTick(bool save)
    {
        var warning = Prompt(ActionKind.LogOff);
        Step(58000);
        Pulse();
        Step(2000);
        Assert.Null(engine.Handle(new(Operation.Confirm) { Token = warning.Token }, console).Error);
        // Still online and within the two-second delivery window. The tray can poll first.
        clock.Now = clock.Now.AddMilliseconds(1500);
        if (save) Assert.Null(Send(Operation.Settings).Error);
        Assert.Empty(Pulse().Jobs!);
        engine.Tick();
        Assert.Equal("복귀 후 만료", Assert.Single(Read().History).Reason);
        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SleepWhileWorkerChecksConsoleRevokesApprovalPastTheClockReset(bool saveFirst)
    {
        var warning = Prompt();
        Step(58000);
        Pulse();
        Step(2000);
        Assert.Null(engine.Handle(new(Operation.Confirm) { Token = warning.Token }, console).Error);
        clock.Monotonic = new ConsoleTime();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        engine.ReadPowerConsole = _ =>
        {
            entered.TrySetResult();
            return release.Wait(TimeSpan.FromSeconds(5)) ? new(0, 0, 0) : null;
        };
        Step(50);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            clock.Now = clock.Now.AddMilliseconds(1500);
            SaveAndTick(saveFirst);
        }
        finally { release.Set(); }
        await WaitForSlotResults(1);
        var skipped = Only(r);
        Assert.Equal((Outcome.Skipped, "복귀 후 만료", false), (skipped.Status, skipped.Reason, skipped.Sent));
        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void ShortGapSkipsTheSlotAndOnlyASleepAllowsOptedInRecovery(bool sleep, bool saveFirst)
    {
        Open(false);
        ConfigureDisplay(Display);
        Pulse();
        clock.Now = clock.Now.AddMilliseconds(1500);
        if (!sleep) boot = boot.AddMilliseconds(1500);
        SaveAndTick(saveFirst);
        Assert.Empty(Pulse().Jobs!);
        Assert.Equal("서비스 또는 시계 공백", Only(Display).Reason);
        Step(3100);
        var jobs = Pulse().Jobs!;
        if (sleep) Answer(Assert.Single(jobs)); else Assert.Empty(jobs);
        Assert.Equal(sleep ? 1 : 0, Recovered().Length);
        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData(false, Trigger.AfterBoot)]
    [InlineData(true, Trigger.AfterBoot)]
    [InlineData(false, Trigger.Idle)]
    [InlineData(true, Trigger.Idle)]
    public void CalendarAndConditionPowerSlotsCollideInTheSameBatch(bool saveFirst, Trigger trigger)
    {
        var restart = r with
        {
            Id = Guid.NewGuid(), Trigger = trigger, Action = ActionKind.Restart,
            Minutes = trigger == Trigger.AfterBoot ? 540 : 1
        };
        Run(r, restart);
        AdvanceWithoutTick(1000);
        long input = Uptime() - 60000;
        Assert.Empty(PulseWithInput(input).Jobs!);
        SaveAndTick(saveFirst);
        Assert.Empty(PulseWithInput(input).Jobs!);
        var history = Read().History;
        Assert.Equal(2, history.Length);
        Assert.All(history, e => Assert.Equal((Outcome.Skipped, Collision, false), (e.Status, e.Reason, e.Sent)));
        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData(false, Trigger.Weekly)]
    [InlineData(true, Trigger.Weekly)]
    [InlineData(false, Trigger.AfterBoot)]
    [InlineData(true, Trigger.AfterBoot)]
    public async Task DeferredShutdownReservesPowerAcrossASave(bool saveFirst, Trigger trigger)
    {
        var restart = r with
        {
            Id = Guid.NewGuid(), Action = ActionKind.Restart, Time = new(9, 10), Trigger = trigger, Minutes = 550
        };
        var due = DeferPower(restart);
        Step((int)(due - clock.Now).TotalMilliseconds - 100);
        Pulse();
        AdvanceWithoutTick(150); // 09:10:00.050
        SaveAndTick(saveFirst);
        var prompt = Assert.Single(Pulse().Jobs!);
        Assert.True(prompt.Prompt && prompt.Deferred);
        Assert.Equal((r.Id, due.AddMinutes(1)), (prompt.ScheduleId, prompt.Expires));
        var skipped = Only(restart);
        Assert.Equal((Collision, false), (skipped.Reason, skipped.Sent));
        Step(58000);
        Pulse();
        Step(2000);
        Assert.Null(engine.Handle(new(Operation.Confirm) { Token = prompt.Token }, console).Error);
        Step(50);
        await WaitForSlotResults(2);
        Assert.True(Only(r).Sent);
        Assert.Equal(1, calls);
    }

    async Task WaitForSlotResults(int expected)
    {
        // Let the fake worker complete without moving any of the three clocks.
        for (int n = 0; n < 200 && Read().History.Length < expected; n++)
        {
            await Task.Delay(10);
            engine.Tick();
        }
        Assert.Equal(expected, Read().History.Length);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AReportedLogoffStillExcludesARestartDueBeforeTheNextTick(bool saveFirst)
    {
        var restart = r with { Id = Guid.NewGuid(), Action = ActionKind.Restart, Time = new(9, 11), Warn = false };
        Run(r with { Action = ActionKind.LogOff }, restart);
        Step(1000);
        var first = Assert.Single(Pulse().Jobs!);
        Assert.Null(engine.Handle(new(Operation.Confirm) { Token = first.Token, Defer = true }, console).Error);
        Step(598000);
        Pulse();
        Step(2000);
        var second = Assert.Single(Pulse().Jobs!);
        Assert.True(second.Deferred);
        Step(59900);
        Pulse();
        AdvanceWithoutTick(100);
        Assert.Null(engine.Handle(new(Operation.Confirm) { Token = second.Token }, console).Error);
        var action = Assert.Single(Pulse().Jobs!);
        Assert.False(action.Prompt);
        Assert.Equal(ActionKind.LogOff, action.Rule.Action);
        Assert.Null(engine.Handle(new(Operation.Report) { Token = action.Token, Result = Result.Ok("fake") }, console).Error);
        SaveAndTick(saveFirst);
        Assert.Equal(Collision, Only(restart).Reason);
        Assert.True(Only(r).Sent);
        Assert.Empty(Pulse().Jobs!);
        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData("noPickup", false)]
    [InlineData("noPickup", true)]
    [InlineData("noReport", false)]
    [InlineData("noReport", true)]
    [InlineData("lateBatch", false)]
    [InlineData("lateBatch", true)]
    [InlineData("answered", false)]
    [InlineData("answered", true)]
    public void ExpiredDisplayOffCannotSuppressTheNextOn(string mode, bool saveFirst)
    {
        int seconds = mode == "noReport" ? 20 : 2;
        var off = OnScreen(null, ActionKind.MonitorOff, 0);
        var on = OnScreen(null, ActionKind.MonitorOn, seconds);
        Run(off, on);
        if (mode == "lateBatch") AdvanceWithoutTick(3100);
        else
        {
            Step(1000);
            if (mode != "noPickup")
            {
                var earlier = Assert.Single(Pulse().Jobs!);
                Assert.Equal(off.Id, earlier.ScheduleId);
                if (mode == "answered") Answer(earlier);
            }
            Step(seconds * 1000 - 100);
            if (mode == "noReport") Assert.Empty(Pulse().Jobs!);
            AdvanceWithoutTick(200);
        }
        SaveAndTick(saveFirst);
        var next = Assert.Single(Pulse().Jobs!);
        Assert.Equal(on.Id, next.ScheduleId);
        var prior = Only(off);
        if (mode == "noReport") Assert.Equal((Outcome.Unconfirmed, "트레이 응답 없음", true), (prior.Status, prior.Reason, prior.Sent));
        if (mode is "noPickup" or "lateBatch") Assert.Equal((Outcome.Skipped, "실행 시각 경과", false), (prior.Status, prior.Reason, prior.Sent));
        Answer(next);
        Step(250);
        Assert.Empty(Pulse().Jobs!);
        Assert.Equal(2, Read().History.Length);
        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData(500, true)]
    [InlineData(940, true)]
    [InlineData(1000, true)]
    [InlineData(1001, false)]
    public void OrdinaryDisplayReservationEndsAtTheReplyDeadline(int pickupMs, bool deliver)
    {
        var off = OnScreen(null, ActionKind.MonitorOff, 0);
        var on = OnScreen(null, ActionKind.MonitorOn, 21);
        Run(off, on);
        Step(1000);
        for (int i = 250; i <= pickupMs; i += 250) Step(250);
        AdvanceWithoutTick(pickupMs % 250);
        var first = Assert.Single(Pulse().Jobs!);
        Assert.Equal(off.Id, first.ScheduleId);
        Assert.Equal(Nine.AddMilliseconds(pickupMs + 20000), first.Expires);
        Step(250 - pickupMs % 250);
        while (clock.Now < Nine.AddSeconds(21))
        {
            if ((clock.Now - Nine).Ticks % TimeSpan.FromMilliseconds(500).Ticks == 0)
                Assert.Empty(Pulse().Jobs!);
            Step(250);
        }
        var jobs = Pulse().Jobs!;
        if (deliver)
        {
            var next = Assert.Single(jobs);
            Assert.Equal(on.Id, next.ScheduleId);
            Assert.NotNull(engine.Handle(new(Operation.Report) { Token = first.Token, Result = Result.Ok("late") }, console).Error);
            Answer(next);
        }
        else
        {
            Assert.Empty(jobs);
            Assert.Equal(Collision, Only(on).Reason);
        }
        Step(250);
        Assert.Equal(Outcome.Unconfirmed, Only(off).Status);
        Assert.Empty(Pulse().Jobs!);
        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OnlyTheScreenWithALiveDeliveryRemainsReserved(bool saveFirst)
    {
        Open(false);
        ApproveBothScreens();
        var expired = OnScreen(Lobby, ActionKind.MonitorOff, 0);
        var live = OnScreen(Ward, ActionKind.MonitorOff, 1);
        var lobby = OnScreen(Lobby, ActionKind.MonitorOn, 20);
        var ward = OnScreen(Ward, ActionKind.MonitorOn, 20);
        Assert.Null(Send(Operation.Save, [expired, live, lobby, ward]).Error);
        Assert.Null(Send(Operation.Resume).Error);
        Pulse();
        Step(1000);
        Assert.Equal(expired.Id, Assert.Single(Pulse().Jobs!).ScheduleId);
        Step(1000);
        var silent = Assert.Single(Pulse().Jobs!);
        Assert.Equal(live.Id, silent.ScheduleId);
        Step(18900);
        Pulse();
        AdvanceWithoutTick(100);
        SaveAndTick(saveFirst);
        var job = Assert.Single(Pulse().Jobs!);
        Assert.Equal(lobby.Id, job.ScheduleId);
        Assert.Equal(Collision, Only(ward).Reason);
        Assert.Equal(Outcome.Unconfirmed, Only(expired).Status);
        Answer(silent);
        Answer(job);
        Assert.Empty(Pulse().Jobs!);
        Assert.Equal(0, calls);
    }
}
