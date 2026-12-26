using WinAutoTask.Core;
using Xunit;

namespace WinAutoTask.Tests;

// The fixture owns the SQLite file and substitutes all three clocks, the tray,
// the registrar and the power executor. No system session or device is used.
public sealed partial class EngineTests
{
    Response IdleBoundaryPulse(long since, int delay = 0, long? input = null, HotkeyCache? cache = null, bool legacy = false)
    {
        long sampled = Uptime() - delay;
        var session = new Session(1, false, (sampled - since) / 1000, ((uint)(input ?? since)).ToString(), "")
            { IdleSinceTick = legacy ? null : since };
        var pulse = new Request(Operation.Pulse)
        {
            Session = cache?.ForPulse(session) ?? session, Version = db.Current.Generation, Token = cache?.Version
        };
        string wire = Json.Write(pulse);
        Assert.Equal(pulse.Session.IdleSinceTick.HasValue, wire.Contains(nameof(Session.IdleSinceTick)));
        return engine.Handle(Json.Read<Request>(wire), console);
    }

    [Theory]
    [InlineData(-150)]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(250)]
    public async Task IdleBoundaryUsesTheObservedOriginDespiteRoundingAndTransit(int relative)
    {
        Run(TimedCondition(Trigger.Idle));
        engine.ReadPowerConsole = _ => powerConsole;
        await ArmPause(1000);
        long since = Uptime() - 59_000 + relative;
        // The tray reset idle after a gap. Last input predates that reset.
        long input = since - 90_000;
        AdvanceWithoutTick(300);
        Assert.True(IdleBoundaryPulse(since, 100, input).Paused);
        Step(700);
        Assert.False(db.Current.Paused);
        Step(400);
        Assert.Empty(db.History(0, null, clock.Now)); // No positive sample yet.
        AdvanceWithoutTick(500);
        IdleBoundaryPulse(since, 500, input);
        engine.Tick();
        await WaitForSlotResults(1);
        IdleBoundaryPulse(since, input: input);
        Step(100);
        Assert.Equal(Nine.AddMilliseconds(relative), Only(r).Due);
        if (relative <= 0) AssertRetired(1, true);
        else Assert.Equal((Outcome.Success, 1), (Only(r).Status, calls));
    }

    [Theory]
    [InlineData(-150, false)]
    [InlineData(0, true)]
    [InlineData(250, true)]
    public async Task IdleBoundaryLegacyMinuteAcrossPauseUsesTheInputTick(int relative, bool wrap)
    {
        if (wrap) boot = clock.Now.AddMilliseconds(-((1L << 32) - 500));
        Run(TimedCondition(Trigger.Idle));
        engine.ReadPowerConsole = _ => powerConsole;
        await ArmPause(60_000);
        long since = Uptime() + relative;
        for (int ms = 100; ms <= 60_800; ms += 100)
        {
            Step(100);
            if (ms >= 800 && (ms - 800) % 1500 == 0) IdleBoundaryPulse(since, 200, legacy: true);
        }
        engine.Tick();
        await WaitForSlotResults(1);
        Assert.False(db.Current.Paused);
        Assert.Equal(clock.Now.AddMilliseconds(relative - 800), Only(r).Due);
        if (relative <= 0) AssertRetired(1, true);
        else Assert.Equal((Outcome.Success, 1), (Only(r).Status, calls));
    }

    [Theory]
    [InlineData(500, false)]
    [InlineData(1499, false)]
    [InlineData(500, true)]
    [InlineData(1499, true)]
    public async Task IdleBoundaryFailedClaimCannotEscapeOnADelayedFirstPulse(int delay, bool legacy)
    {
        Run(TimedCondition(Trigger.Idle));
        engine.ReadPowerConsole = _ => powerConsole;
        long since = Uptime() - 59_000;
        IdleBoundaryPulse(since);
        AdvanceWithoutTick(1000);
        IdleBoundaryPulse(since);
        using (new BusyStore(folder)) engine.SafeTick();
        Assert.Equal("Recovering", engine.Status().Mode);
        Assert.Empty(db.History(0, null, clock.Now));
        await engine.DisposeAsync();
        AdvanceWithoutTick(250);
        Open(false);
        engine.ReadPowerConsole = _ => powerConsole;
        AdvanceWithoutTick(delay);
        IdleBoundaryPulse(since, delay, legacy: legacy);
        Step(100);
        await WaitForSlotResults(1);
        AssertRetired(1, false);
        Assert.Equal(Nine, Only(r).Due);
    }

    [Theory]
    [InlineData(-150, 400)]
    [InlineData(1, -400)]
    public async Task IdleBoundaryRestartUsesBootTimeAcrossASmallClockCorrection(int relative, int correction)
    {
        Run(TimedCondition(Trigger.Idle));
        long since = Uptime() - 59_000 + relative;
        IdleBoundaryPulse(since);
        await engine.DisposeAsync();
        AdvanceWithoutTick(1000);
        Open(false);
        engine.ReadPowerConsole = _ => powerConsole;
        AdvanceWithoutTick(500);
        // Move only wall time. The fixture computes uptime relative to boot.
        clock.Now = clock.Now.AddMilliseconds(correction);
        boot = boot.AddMilliseconds(correction);
        IdleBoundaryPulse(since, 200);
        engine.Tick();
        await WaitForSlotResults(1);
        if (relative <= 0) AssertRetired(1, false);
        else Assert.Equal((Outcome.Success, 1), (Only(r).Status, calls));
    }

    [Theory]
    [InlineData(-150)]
    [InlineData(250)]
    public async Task IdleBoundaryNegotiationWaitsForTheEffectiveOriginEvenWithNoHotkeys(int relative)
    {
        Run(TimedCondition(Trigger.Idle));
        engine.ReadPowerConsole = _ => powerConsole;
        await ArmPause(1000);
        long since = Uptime() - 59_000 + relative, input = since - 1000;
        Step(1000);
        AdvanceWithoutTick(500);
        var cache = new HotkeyCache();
        var hello = IdleBoundaryPulse(since, 100, input, cache);
        Assert.True(hello.FastPulse);
        engine.Tick();
        Assert.Empty(db.History(0, null, clock.Now));
        Assert.Equal(0, calls);
        Assert.Empty(cache.Resolve(hello, false));
        Assert.True(cache.SupportsTicks);
        AdvanceWithoutTick(250);
        IdleBoundaryPulse(since, 100, input, cache);
        engine.Tick();
        await WaitForSlotResults(1);
        if (relative <= 0) AssertRetired(1, true);
        else Assert.Equal((Outcome.Success, 1), (Only(r).Status, calls));
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, null)]
    [InlineData(true, 60L)]
    public async Task IdleBoundaryMissingOrLockedSampleStillAllowsAfterBoot(bool locked, long? idle)
    {
        var bootRule = TimedCondition(Trigger.AfterBoot);
        Run(bootRule, TimedCondition(Trigger.Idle) with { Id = Guid.NewGuid() });
        engine.ReadPowerConsole = _ => powerConsole;
        AdvanceWithoutTick(1000);
        var reply = engine.Handle(new(Operation.Pulse)
        {
            Version = db.Current.Generation, Session = new(1, locked, idle, "", "")
        }, console);
        Assert.False(reply.FastPulse);
        engine.Tick();
        await WaitForSlotResults(1);
        Assert.Equal((Outcome.Success, Nine, 1), (Only(bootRule).Status, Only(bootRule).Due, calls));
    }

    [Theory]
    [InlineData(-150)]
    [InlineData(250)]
    public async Task IdleBoundaryFirstThresholdAfterStorageWaitUsesTheRecoveryTick(int relative)
    {
        Run(TimedCondition(Trigger.Idle));
        engine.ReadPowerConsole = _ => powerConsole;
        long since = Uptime() - 59_000 + relative;
        IdleBoundaryPulse(since);
        Contend();
        Step(1000);
        Assert.Equal("Normal", engine.Status().Mode);
        AdvanceWithoutTick(800);
        IdleBoundaryPulse(since, 500);
        engine.Tick();
        await WaitForSlotResults(1);
        Assert.Equal(Nine.AddMilliseconds(relative), Only(r).Due);
        if (relative <= 0) AssertRetired(1, false);
        else Assert.Equal((Outcome.Success, 1), (Only(r).Status, calls));
    }

    [Theory]
    [InlineData(1999, true)]
    [InlineData(2000, false)]
    public void IdleBoundaryDisplayOnRetryExpiresFromTheThreshold(int late, bool expected)
    {
        Run(TimedCondition(Trigger.Idle, ActionKind.MonitorOn));
        long since = Uptime() - 59_000;
        AdvanceWithoutTick(1350);
        IdleBoundaryPulse(since, 350);
        using (new BusyStore(folder)) engine.SafeTick();
        Assert.Equal("Recovering", engine.Status().Mode);
        AdvanceWithoutTick(late - 350);
        IdleBoundaryPulse(since);
        engine.Tick();
        var jobs = IdleBoundaryPulse(since).Jobs!;
        if (expected) Answer(Assert.Single(jobs)); else Assert.Empty(jobs);
        Step(100);
        var row = Assert.Single(db.History(0, null, clock.Now));
        Assert.Equal((expected, Nine), (row.Sent, row.Due));
        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData(250)]
    [InlineData(2400)]
    public async Task IdleBoundaryAmbiguousLegacyReportCannotAuthorizeShutdown(int receivedAfterRelease)
    {
        Run(TimedCondition(Trigger.Idle));
        engine.ReadPowerConsole = _ => powerConsole;
        await ArmPause(1000);
        Step(1000);
        AdvanceWithoutTick(receivedAfterRelease);
        // With only whole seconds and no usable input tick, this pulse can
        // describe a threshold before release plus rounding and transit time.
        TimingPulse(60, "opaque");
        engine.Tick();
        await WaitForSlotResults(1);
        AssertRetired(1, true);
    }

    [Fact]
    public async Task IdleBoundaryInconsistentOriginRequiresAnotherPositiveReport()
    {
        Run(TimedCondition(Trigger.Idle));
        engine.ReadPowerConsole = _ => powerConsole;
        long since = Uptime() - 59_000;
        engine.Handle(new(Operation.Pulse)
        {
            Version = db.Current.Generation,
            Session = new(1, false, 60, since.ToString(), "") { IdleSinceTick = since }
        }, console);
        Step(1000);
        Assert.Empty(db.History(0, null, clock.Now));
        Assert.Equal(0, calls);
        IdleBoundaryPulse(since);
        engine.Tick();
        await WaitForSlotResults(1);
        Assert.Equal((Outcome.Success, Nine, 1), (Only(r).Status, Only(r).Due, calls));
    }
}
