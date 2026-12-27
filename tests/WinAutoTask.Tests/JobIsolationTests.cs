using WinAutoTask.Core;
using WinAutoTask.Service;
using Xunit;

namespace WinAutoTask.Tests;

// Synthetic peers, virtual clocks, temporary store and the fixture's counting executor.
// Inspect dispatches only. No Agent, WTS, input, power or display commands.
public sealed partial class EngineTests
{
    [Theory]
    [InlineData("same", 1750)]
    [InlineData("late", 2000)]
    [InlineData("handshake", 600)]
    [InlineData("returning", 1750)]
    [InlineData("logon", 600)]
    [InlineData("process", 600)]
    [InlineData("locked", 600)]
    [InlineData("asleep", 1500)]
    [InlineData("lockedAtClaim", 600)]
    [InlineData("unidentified", 600)]
    public void Jobs29InputStaysWithTheSignInAtClaim(string change, int pickupMs)
    {
        Run(r with { Action = ActionKind.Keys, Value = "Enter" },
            r with { Id = Guid.NewGuid(), Action = ActionKind.Click, PhysicalClick = true, Value = "10.20" });
        engine.ReadPowerConsole = _ => powerConsole;
        var original = change == "unidentified" ? PowerTray with { LogonId = 0 } : PowerTray;
        var other = new Peer(false, true, 2, 32, 52);
        int known = PowerPulse(other, -1).Generation;
        PowerPulse(original, locked: change == "lockedAtClaim");
        Step(1000);
        AdvanceWithoutTick(40);
        if (change == "locked") Assert.Empty(PowerPulse(original, locked: true).Jobs!);
        if (change == "handshake") Assert.Empty(PowerPulse(other, -1).Jobs!);
        if (change == "asleep") clock.Now = clock.Now.AddMilliseconds(pickupMs - 40);
        else AdvanceWithoutTick(pickupMs - 40);
        var pickup = change switch
        {
            "handshake" or "returning" => other,
            "logon" => original with { LogonId = 52 },
            "process" => original with { ProcessId = 32 },
            _ => original with { Operator = false }
        };
        var jobs = PowerPulse(pickup, known).Jobs!;
        Assert.Equal(change == "same" ? 2 : 0, jobs.Length);
        Assert.Empty(PowerPulse(original).Jobs!);
        foreach (var job in jobs)
        {
            var report = new Request(Operation.Report) { Token = job.Token, Result = Result.Ok(AgentMessages.Done) };
            Assert.NotNull(engine.Handle(report, original with { LogonId = 52 }).Error);
            Assert.Null(engine.Handle(report, original).Error);
        }
        engine.Tick();
        var history = db.History(0, null, clock.Now);
        Assert.Equal(2, history.Length);
        Assert.All(history, e => Assert.Equal(change == "same" ? Outcome.Success : Outcome.Skipped, e.Status));
        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Jobs29LogoffCannotMoveToAnotherSignInBeforePickup(bool warn)
    {
        Run(r with { Action = ActionKind.LogOff, Warn = warn });
        engine.ReadPowerConsole = _ => { Interlocked.Increment(ref powerChecks); return powerConsole; };
        PowerPulse(PowerTray);
        Step(1000);
        Assert.Empty(PowerPulse(PowerTray with { LogonId = 52 }).Jobs!);
        Assert.Empty(PowerPulse(PowerTray).Jobs!);
        Assert.Equal(Outcome.Skipped, Assert.Single(db.History(0, null, clock.Now)).Status);
        Assert.Equal(0, powerChecks);
        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData(ActionKind.Shutdown)]
    [InlineData(ActionKind.LogOff)]
    public void Jobs29NewIdleMinuteRequiresItsOwnWarning(ActionKind kind)
    {
        Run(r with { Action = kind, Trigger = Trigger.Idle, Minutes = 1 });
        engine.ReadPowerConsole = _ => powerConsole;
        long first = Uptime() - 60_000;
        PulseWithInput(first);
        Step(250);
        var warning = Assert.Single(PulseWithInput(first).Jobs!);
        Assert.True(warning.Prompt);
        long second = Uptime() + 100;
        // One input 100 ms after the prompt. The new minute will be complete
        // inside the original warning's two-second confirmation window.
        for (int i = 0; i < 120; i++)
        {
            Step(500);
            Assert.Empty(PulseWithInput(second).Jobs!);
        }
        var stale = new Request(Operation.Confirm) { Token = warning.Token };
        Assert.NotNull(engine.Handle(stale, console).Error);
        AdvanceWithoutTick(200);
        Assert.Empty(PulseWithInput(second).Jobs!);
        engine.Tick();
        var fresh = Assert.Single(PulseWithInput(second).Jobs!);
        Assert.True(fresh.Prompt);
        Assert.NotEqual(warning.Token, fresh.Token);
        Assert.Equal(clock.Now.AddMinutes(1), fresh.Expires);
        Assert.NotNull(engine.Handle(stale, console).Error);
        Assert.False(Assert.Single(db.History(0, null, clock.Now)).Sent);
        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Jobs29IdleOffCarriesOriginalInputAcrossTickWrap(bool wrap)
    {
        if (wrap) boot = clock.Now.AddMilliseconds(-((1L << 32) - 100));
        Run(r with { Trigger = Trigger.Idle, Minutes = 1, Action = ActionKind.MonitorOff });
        long input = Uptime() - 60_000;
        PulseWithInput(input);
        Step(250);
        var off = Assert.Single(PulseWithInput(input).Jobs!);
        Assert.Equal(input, off.NoInputSince);
        var delayed = Uptime() + 1000;
        Assert.True(AgentMessages.IdleSince(delayed, off.NoInputSince!.Value, (uint)input));
        Assert.False(AgentMessages.IdleSince(delayed, off.NoInputSince.Value, (uint)(Uptime() + 500)));
        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData(Lobby, Ward, true)]
    [InlineData(Lobby, Lobby, false)]
    [InlineData(Lobby, null, false)]
    [InlineData(null, Ward, false)]
    public void Jobs29NewOnPreemptsOnlyAnOverlappingUnsentOff(string? target, string? request, bool deliverOff)
    {
        Open(false);
        ApproveBothScreens();
        var off = OnScreen(target, ActionKind.MonitorOff, 0) with { Trigger = Trigger.Idle, Minutes = 1 };
        Assert.Null(Send(Operation.Save, [off, HotkeyRule with { Display = request }]).Error);
        Assert.Null(Send(Operation.Resume).Error);
        long input = Uptime() - 60_000;
        var key = Assert.Single(PulseWithInput(input).Hotkeys!);
        Step(250);
        // Keep the input sample constant to isolate the later ON from the idle guard.
        var reply = engine.Handle(new(Operation.Pulse)
        {
            Session = new(1, false, 60, input.ToString(), ""), Version = db.Current.Generation,
            Pressed = [new(key.Id, key.Revision)]
        }, console);
        var jobs = reply.Jobs!;
        Assert.Single(jobs, d => d.ScheduleId == key.Id);
        Assert.Equal(deliverOff, jobs.Any(d => d.ScheduleId == off.Id));
        foreach (var job in jobs) Answer(job);
        Step(250);
        Assert.Empty(PulseWithInput(input).Jobs!);
        Assert.Equal(deliverOff, Assert.Single(db.History(0, null, clock.Now), e => e.Id == off.Id).Sent);
        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData("edit", false)]
    [InlineData("edit", true)]
    [InlineData("expired", true)]
    [InlineData("sent", true)]
    [InlineData("changed", true)]
    [InlineData("pause", true)]
    [InlineData("revoke", true)]
    public void Jobs29OnlyUntouchedUnsentNoticeSurvivesEdit(string scenario, bool tickFirst)
    {
        var note = r with { Id = Guid.NewGuid(), Action = ActionKind.Notice, Value = "A", Time = new(9, 0, 1) };
        DeferPower(note);
        AdvanceWithoutTick(400); // 09:00:01. The save itself may admit the notice.
        if (tickFirst) engine.Tick();
        if (scenario == "sent") Assert.Equal(note.Id, Assert.Single(Pulse().Jobs!).ScheduleId);
        var before = db.Current;
        var action = scenario switch
        {
            "pause" => Send(Operation.Pause),
            "revoke" => Send(Operation.RevokeDisplay),
            _ => Send(Operation.Save, before.Rules.Select(s => s.Id == r.Id ? s with { Enabled = false } :
                scenario == "changed" ? s with { Value = "B" } : s).ToArray())
        };
        Assert.Null(action.Error);
        Assert.NotEqual(before.Generation, db.Current.Generation);
        Assert.Empty(PowerPulse(console, before.Generation).Jobs!);
        AdvanceWithoutTick(scenario == "expired" ? 2000 : 1999);
        var jobs = Pulse().Jobs!;
        if (scenario == "edit")
        {
            var dispatch = Assert.Single(jobs);
            Assert.Equal(note.Id, dispatch.ScheduleId);
            Assert.Equal(db.Current.Generation, dispatch.Generation);
            Assert.Null(engine.Handle(new(Operation.Report)
                { Token = dispatch.Token, Result = Result.Ok(AgentMessages.NoticeShown) }, console).Error);
        }
        else Assert.Empty(jobs);
        Step(250);
        Assert.Empty(Pulse().Jobs!);
        var actual = Assert.Single(db.History(0, null, clock.Now), e => e.Id == note.Id);
        Assert.Equal(scenario == "edit" ? Outcome.Success :
            scenario == "sent" ? Outcome.Unconfirmed : Outcome.Skipped, actual.Status);
        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData("busy")]
    [InlineData("disk")]
    [InlineData("fault")]
    public void Jobs29HeldDeferralNeverRequestsFastPulses(string hold)
    {
        DeferPower();
        if (hold == "busy") Contend();
        else if (hold == "disk") engine.DiskStatus(0);
        else engine.StopOnFault();
        foreach (int delay in new[] { 0, 120_000, 480_000, 1_200_000 })
        {
            AdvanceWithoutTick(delay);
            if (hold != "busy") engine.Tick();
            var reply = Pulse();
            Assert.True(reply.Paused);
            Assert.False(reply.FastPulse);
            Assert.Empty(reply.Jobs!);
        }
        Assert.Equal(0, calls);
    }

    [Fact]
    public void Jobs29SentCancellationNeedsFastPulsesOnlyUntilReplyExpires()
    {
        var warning = Prompt();
        engine.StopOnFault();
        Assert.True(Pulse().FastPulse);
        AdvanceWithoutTick((int)(warning.Expires - clock.Now).TotalMilliseconds + 2000);
        Assert.False(Pulse().FastPulse);
        Assert.Empty(Pulse().Jobs!);
        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData(1)] // Warning
    [InlineData(2)] // Confirmation
    [InlineData(3)] // Logoff handoff
    public async Task Jobs29BlockedConsoleReadAllowsDisplayAndCannotUndoSwitch(int stage)
    {
        var display = OnScreen(null, ActionKind.MonitorOn, 1, stage == 1 ? 0 : 1);
        Run(r with { Action = ActionKind.LogOff }, display);
        engine.ReadPowerConsole = _ => powerConsole;
        Step(1000);
        var confirm = new Request(Operation.Confirm);
        if (stage > 1)
        {
            var warning = Assert.Single(Pulse().Jobs!);
            confirm = confirm with { Token = warning.Token };
            Step(58_000);
            Pulse();
            Step(2000);
            if (stage == 3) Assert.Null(engine.Handle(confirm, console).Error);
        }

        clock.Monotonic = new ConsoleTime();
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.ReadPowerConsole = _ =>
        {
            entered.TrySetResult();
            return release.Wait(TimeSpan.FromSeconds(5)) ? powerConsole : null;
        };
        var waiting = OnTestThread(() => stage == 2 ? engine.Handle(confirm, console) : Pulse());
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Step(1000);
            var other = new Peer(false, true, 2, 32, 52);
            var job = Assert.Single(PowerPulse(other).Jobs!);
            Assert.Equal(display.Id, job.ScheduleId);
            Assert.False(waiting.IsCompleted);
            Assert.Null(engine.Handle(new(Operation.Report)
                { Token = job.Token, Result = Result.Unknown(AgentMessages.Panel) }, other).Error);
        }
        finally { release.Set(); }
        var stale = await waiting.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(stale.Jobs ?? []);
        Assert.Empty(Pulse().Jobs!);
        Assert.Equal(Outcome.Skipped, Assert.Single(db.History(0, null, clock.Now), e => e.Id == r.Id).Status);
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task Jobs29HungConsoleReadTimesOutWithoutStartingAnotherRead()
    {
        Run(r, r with { Id = Guid.NewGuid(), Time = new(9, 0, 1) });
        using var release = new ManualResetEventSlim();
        var returned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.ReadPowerConsole = _ =>
        {
            Interlocked.Increment(ref powerChecks);
            release.Wait(TimeSpan.FromSeconds(5));
            returned.TrySetResult();
            return powerConsole;
        };
        try
        {
            Step(1000);
            // Exercise the real timer, without first queuing the caller on the pool.
            var timedOut = await OnTestThread(() => Pulse()).WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Empty(timedOut.Jobs!);
            Step(1000);
            Assert.Empty(Pulse().Jobs!);
            Assert.Equal(1, Volatile.Read(ref powerChecks));
        }
        finally { release.Set(); }
        await returned.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(Pulse().Jobs!);
        var history = db.History(0, null, clock.Now);
        Assert.Equal(2, history.Length);
        Assert.All(history, e => Assert.Equal(Outcome.Skipped, e.Status));
        Assert.Equal(0, calls);
    }
}
