using WinAutoTask.Core;
using WinAutoTask.Service;
using Xunit;

namespace WinAutoTask.Tests;

public sealed partial class EngineTests
{
    // Synthetic pipe identity and an independent view of the console. No process,
    // WTS, Agent or system executor is used, even on the worker thread.
    static readonly Peer PowerTray = new(true, true, 1, ProcessId: 31, LogonId: 51);
    PowerConsole? powerConsole = new(100, 200, 300);
    int powerChecks;

    Response PowerPulse(Peer peer, long? version = null, bool locked = false) => engine.Handle(new(Operation.Pulse)
    {
        Session = new(peer.SessionId, locked, 0, "input", ""), Version = version ?? db.Current.Generation
    }, peer);

    Response StartPowerWarning(ActionKind kind)
    {
        Open(false);
        engine.ReadPowerConsole = _ => { Interlocked.Increment(ref powerChecks); return powerConsole; };
        Assert.Null(Send(Operation.Save, [r with { Action = kind }]).Error);
        Assert.Null(Send(Operation.Resume).Error);
        Assert.Null(PowerPulse(PowerTray).Error);
        Step(1100);
        return PowerPulse(PowerTray);
    }

    Request EndPowerWarning(ActionKind kind)
    {
        var warning = Assert.Single(StartPowerWarning(kind).Jobs!);
        Assert.True(warning.Prompt);
        Step(58_000);
        Assert.Empty(PowerPulse(PowerTray).Jobs!);
        Step(2000);
        Assert.Equal(1, powerChecks);
        return new(Operation.Confirm) { Token = warning.Token };
    }

    void ConfirmPower(ActionKind kind)
    {
        var request = EndPowerWarning(kind);
        // Unlike Pulse, production Confirm never carries operator access.
        var confirmer = PowerTray with { Operator = false };
        Assert.Null(engine.Handle(request, confirmer).Error);
        Assert.NotNull(engine.Handle(request, confirmer).Error);
        Assert.Equal(2, powerChecks);
        Assert.Equal(0, calls);
    }

    async Task<Entry> PowerResultAsync()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (Read().History.Length == 0)
        {
            await Task.Delay(5, limit.Token);
            engine.Tick();
        }
        return Assert.Single(Read().History);
    }

    void AssertPowerSkipped()
    {
        var entry = Assert.Single(Read().History);
        Assert.Equal(Outcome.Skipped, entry.Status);
        Assert.False(entry.Sent);
        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData("console")]
    [InlineData("sign-in")]
    [InlineData("tray")]
    [InlineData("reconnect")]
    public void ConfirmedLogoffCannotFollowAReplacementTray(string change)
    {
        ConfirmPower(ActionKind.LogOff);
        var other = change switch
        {
            "console" => PowerTray with { SessionId = 2 },
            "sign-in" => PowerTray with { LogonId = 52 },
            "tray" => PowerTray with { ProcessId = 32 },
            _ => PowerTray
        };
        var first = PowerPulse(other, change is "console" or "reconnect" ? -1 : db.Current.Generation);
        Assert.Null(first.Error);
        Assert.Empty(first.Jobs!);
        Step(500);
        Assert.Empty(PowerPulse(other, first.Generation).Jobs!);
        Assert.Empty(PowerPulse(PowerTray).Jobs!);
        AssertPowerSkipped();
        Assert.Equal(AgentMessages.Pause, Assert.Single(Read().History).Reason);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LockAfterConfirmationPermanentlyRevokesShutdown(bool unlockBeforeTick)
    {
        ConfirmPower(ActionKind.Shutdown);
        Assert.Null(PowerPulse(PowerTray, locked: true).Error);
        Assert.True(Read().AgentLocked);
        if (unlockBeforeTick) Assert.Null(PowerPulse(PowerTray).Error);
        Step(100);
        AssertPowerSkipped();
        Assert.Equal("PC 잠금으로 건너뜀", Assert.Single(Read().History).Reason);
    }

    [Theory]
    [InlineData("credentials")]
    [InlineData("console")]
    [InlineData("sign-in")]
    [InlineData("unavailable")]
    [InlineData("lock")]
    public void PowerConfirmationMustMatchTheOriginalWarning(string change)
    {
        var request = EndPowerWarning(ActionKind.LogOff);
        if (change == "sign-in") powerConsole = new(101, 200, 300);
        if (change == "unavailable") powerConsole = null;
        if (change == "lock")
        {
            PowerPulse(PowerTray, locked: true);
            PowerPulse(PowerTray);
        }
        var peer = change switch
        {
            "credentials" => PowerTray with { LogonId = 52 },
            "console" => PowerTray with { SessionId = 2 },
            _ => PowerTray
        };
        Assert.NotNull(engine.Handle(request, peer).Error);
        Assert.NotNull(engine.Handle(request, PowerTray).Error);
        Assert.Empty(PowerPulse(PowerTray).Jobs!);
        AssertPowerSkipped();
    }

    [Theory]
    [InlineData(ActionKind.Shutdown)]
    [InlineData(ActionKind.LogOff)]
    public void ExpiredHeartbeatCannotBeRefreshedIntoAnApproval(ActionKind kind)
    {
        var warning = Assert.Single(StartPowerWarning(kind).Jobs!);
        Step(56_100);
        PowerPulse(PowerTray);
        Step(3900);
        Assert.Null(engine.Handle(new(Operation.Confirm) { Token = warning.Token }, PowerTray).Error);
        // At the four-second offline boundary the action is still within its two-second deadline.
        clock.Now = clock.Now.AddMilliseconds(100);
        active += 100;
        if (kind == ActionKind.LogOff) Assert.Empty(PowerPulse(PowerTray).Jobs!);
        engine.Tick();
        AssertPowerSkipped();
    }

    [Theory]
    [InlineData(ActionKind.LogOff, "sign-in")]
    [InlineData(ActionKind.LogOff, "reconnect")]
    [InlineData(ActionKind.LogOff, "unknown")]
    [InlineData(ActionKind.Shutdown, "sign-in")]
    [InlineData(ActionKind.Restart, "reused-pid")]
    [InlineData(ActionKind.Sleep, "unknown")]
    public async Task FinalCheckRejectsConsoleChangesWithoutANewTrayIdentity(ActionKind kind, string change)
    {
        ConfirmPower(kind);
        powerConsole = change switch
        {
            "sign-in" => new(101, 200, 300),
            "reconnect" => new(100, 201, 300),
            "reused-pid" => new(100, 200, 301),
            _ => null
        };
        Step(100);
        if (kind == ActionKind.LogOff) Assert.Empty(PowerPulse(PowerTray).Jobs!);
        await PowerResultAsync();
        Assert.Equal(3, powerChecks);
        AssertPowerSkipped();
    }

    [Fact]
    public async Task LockAndUnlockWhileWorkerChecksConsoleCannotReviveApproval()
    {
        ConfirmPower(ActionKind.Restart);
        clock.Monotonic = new ConsoleTime();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        engine.ReadPowerConsole = _ =>
        {
            entered.TrySetResult();
            return release.Wait(TimeSpan.FromSeconds(5)) ? powerConsole : null;
        };
        Step(100);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            PowerPulse(PowerTray, locked: true);
            PowerPulse(PowerTray);
        }
        finally { release.Set(); }
        Assert.Equal("PC 잠금으로 건너뜀", (await PowerResultAsync()).Reason);
        AssertPowerSkipped();
    }

    [Fact]
    public async Task NewInputWhileThePowerWorkerChecksTheConsoleCancelsIdleShutdown()
    {
        Open(false);
        engine.ReadPowerConsole = _ => powerConsole;
        Response Idle(long seconds) => engine.Handle(new(Operation.Pulse)
        {
            Version = db.Current.Generation, Session = new(PowerTray.SessionId, false, seconds, "same", "")
        }, PowerTray);
        Assert.Null(Send(Operation.Save, [r with { Trigger = Trigger.Idle, Minutes = 1 }]).Error);
        Assert.Null(Send(Operation.Resume).Error);
        Assert.Null(Idle(60).Error);
        Step(100);
        var warning = Assert.Single(Idle(60).Jobs!);
        Step(58000);
        Idle(118);
        Step(2000);
        Assert.Null(engine.Handle(new(Operation.Confirm) { Token = warning.Token }, PowerTray).Error);
        clock.Monotonic = new ConsoleTime();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        engine.ReadPowerConsole = _ =>
        {
            entered.TrySetResult();
            return release.Wait(TimeSpan.FromSeconds(5)) ? powerConsole : null;
        };
        Step(100);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Idle(0);
        }
        finally { release.Set(); }
        Assert.Equal("중지 또는 유휴 조건 변경", (await PowerResultAsync()).Reason);
        AssertPowerSkipped();
    }

    [Fact]
    public void WarningRequiresAVerifiableConsole()
    {
        powerConsole = null;
        Assert.Empty(StartPowerWarning(ActionKind.Shutdown).Jobs!);
        AssertPowerSkipped();
    }

    [Fact]
    public void MissingPipeLogonAndUnknownOrLockedWtsStateFailClosed()
    {
        // Missing authenticated identity must return before consulting Windows.
        Assert.Null(PowerConsole.Read(PowerTray with { LogonId = 0 }));
        var info = new PowerConsole.Info
        {
            Level = 1, SessionId = 1, State = 0, Flags = 1, FirstUserChar = 'A', LogonTime = 100
        };
        Assert.True(info.Unlocked(1));
        Assert.False(info.Unlocked(2));
        Assert.False((info with { Flags = 0 }).Unlocked(1));
        Assert.False((info with { Flags = -1 }).Unlocked(1));
        Assert.False((info with { State = 4 }).Unlocked(1));
        Assert.False((info with { LogonTime = 0 }).Unlocked(1));
        Assert.False((info with { FirstUserChar = 0 }).Unlocked(1));
    }

    [Fact]
    public void SameConsoleCanCollectConfirmedLogoffOnlyOnce()
    {
        ConfirmPower(ActionKind.LogOff);
        var action = Assert.Single(PowerPulse(PowerTray).Jobs!);
        Assert.Equal(ActionKind.LogOff, action.Rule.Action);
        Assert.False(action.Prompt);
        Assert.Empty(PowerPulse(PowerTray).Jobs!);
        var report = new Request(Operation.Report) { Token = action.Token, Result = Result.Ok(AgentMessages.Done) };
        Assert.NotNull(engine.Handle(report, PowerTray with { LogonId = 52 }).Error);
        Assert.Null(engine.Handle(report, PowerTray with { Operator = false }).Error);
        Assert.Equal(Outcome.Success, Assert.Single(Read().History).Status);
        Assert.Equal(3, powerChecks);
        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConfirmedShutdownRunsOnceAndUnwarnedShutdownStillWorksWithoutATray(bool warn)
    {
        if (warn)
        {
            ConfirmPower(ActionKind.Shutdown);
            Step(100);
        }
        else
        {
            Open(false);
            engine.ReadPowerConsole = _ => throw new InvalidOperationException("Unexpected console query");
            Assert.Null(Send(Operation.Save, [r with { Warn = false }]).Error);
            Assert.Null(Send(Operation.Resume).Error);
            Step(1100);
        }
        Assert.Equal(Outcome.Success, (await PowerResultAsync()).Status);
        Step(500);
        Assert.Empty(PowerPulse(PowerTray).Jobs!);
        Assert.Equal(warn ? 3 : 0, powerChecks);
        Assert.Equal(1, calls);
    }
}
