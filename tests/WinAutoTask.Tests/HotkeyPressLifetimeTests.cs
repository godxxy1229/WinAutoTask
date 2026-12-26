using Microsoft.Data.Sqlite;
using WinAutoTask.Core;
using WinAutoTask.Service;
using Xunit;

namespace WinAutoTask.Tests;

public sealed partial class EngineTests
{
    Request KeyBatch29(Guid? version, params HotkeyPress[] pressed) => new(Operation.Pulse)
    {
        Session = new(1, false, 0, Uptime().ToString(), ""), Version = db.Current.Generation,
        Token = version, Pressed = pressed
    };

    [Fact]
    public void Hotkey29CollectedOffCannotClaimAfterSleepOrBlockScheduledOn()
    {
        var on = Display with { Id = Guid.NewGuid(), Time = new(9, 1, 31) };
        Run(HotkeyRule with { Action = ActionKind.MonitorOff }, on);
        var keys = new HotkeyBindings((_, _, _) => true, _ => { });
        var cache = new HotkeyCache();
        keys.Update(cache.Resolve(SynchronizeKeys(cache.Version), false), Uptime());
        Assert.NotNull(keys.Press(1, Uptime(), (uint)Uptime()));
        var batch = KeyBatch29(cache.Version, keys.Take(Uptime(), false));
        Assert.Equal(Uptime(), Assert.Single(batch.Pressed!).PressedAtTick);
        Step(90_000, asleep: true);
        keys.Discard(Uptime());
        var late = engine.Handle(batch, console);
        Assert.Empty(late.Jobs!);
        Assert.NotEqual(cache.Version, late.HotkeyVersion);
        for (int i = 0; i < 3; i++) { Step(500); Assert.Empty(Pulse().Jobs!); }
        Step(500);
        Assert.Equal(on.Id, Assert.Single(Pulse().Jobs!).ScheduleId);
        Assert.Empty(Read().History);
        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData(3000, true)]
    [InlineData(3099, true)]
    [InlineData(3100, false)]
    [InlineData(3500, false)]
    public void Hotkey29CountsWindowsQueueAndTransportAgeAtClaim(int queueMs, bool allow)
    {
        Run(HotkeyRule);
        var keys = new HotkeyBindings((_, _, _) => true, _ => { });
        var reply = SynchronizeKeys(Guid.Empty);
        keys.Update(reply.Hotkeys!, Uptime());
        long when = Uptime();
        Step(queueMs);
        Assert.NotNull(keys.Press(1, Uptime(), (uint)when));
        var batch = KeyBatch29(reply.HotkeyVersion, keys.Take(Uptime(), false));
        Assert.Equal(when, Assert.Single(batch.Pressed!).PressedAtTick);
        AdvanceWithoutTick(900);
        var result = engine.Handle(batch, console);
        Assert.Null(result.Error);
        Assert.Null(result.Hotkeys);
        if (allow) Answer(Assert.Single(result.Jobs!));
        else
        {
            Assert.Empty(result.Jobs!);
            Assert.False(result.FastPulse);
            Assert.Empty(Read().History);
        }
        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData("wake")]
    [InlineData("lock")]
    [InlineData("process")]
    [InlineData("logon")]
    [InlineData("handshake")]
    public void Hotkey29OldBindingCannotReturnEvenWithinFourSeconds(string change)
    {
        Run(HotkeyRule);
        var tray = console with { ProcessId = 22, LogonId = 33 };
        var start = engine.Handle(KeyBatch29(Guid.Empty), tray);
        var rule = Assert.Single(start.Hotkeys!);
        var old = KeyBatch29(start.HotkeyVersion, new HotkeyPress(rule.Id, rule.Revision) { PressedAtTick = Uptime() });
        var observe = KeyBatch29(start.HotkeyVersion);
        Step(600, asleep: change == "wake");
        var transition = change switch
        {
            "process" => engine.Handle(observe, tray with { ProcessId = 23 }),
            "logon" => engine.Handle(observe, tray with { LogonId = 34 }),
            "lock" => engine.Handle(observe with { Session = observe.Session! with { Locked = true } }, tray),
            "handshake" => engine.Handle(observe with { Version = -1 }, tray),
            _ => engine.Handle(observe, tray)
        };
        Assert.Empty(transition.Jobs!);
        var refreshed = engine.Handle(old, tray);
        Assert.Empty(refreshed.Jobs!);
        Assert.NotEqual(start.HotkeyVersion, refreshed.HotkeyVersion);
        Assert.Single(refreshed.Hotkeys!);
        // Even a refreshed token cannot retime a pre-transition press.
        Assert.Empty(engine.Handle(old with { Token = refreshed.HotkeyVersion }, tray).Jobs!);
        Assert.Empty(Read().History);
        AdvanceWithoutTick(20);
        var fresh = new HotkeyPress(rule.Id, rule.Revision) { PressedAtTick = Uptime() };
        Assert.Single(engine.Handle(KeyBatch29(refreshed.HotkeyVersion, fresh), tray).Jobs!);
    }

    [Fact]
    public void Hotkey29TimestampRequiresAValidSampleAndNeverChangesDeduplication()
    {
        Run(HotkeyRule);
        var reply = SynchronizeKeys(Guid.Empty);
        var rule = Assert.Single(reply.Hotkeys!);
        var key = new HotkeyPress(rule.Id, rule.Revision);
        foreach (var bad in new long?[] { null, long.MinValue, Uptime() + 1, long.MaxValue })
            Assert.Empty(engine.Handle(KeyBatch29(reply.HotkeyVersion, key with { PressedAtTick = bad }), console).Jobs!);
        Assert.Empty(Read().History);
        var first = key with { PressedAtTick = Uptime() };
        Step(20);
        var batch = KeyBatch29(reply.HotkeyVersion, first, first with { PressedAtTick = Uptime() });
        Answer(Assert.Single(engine.Handle(batch, console).Jobs!));
        Assert.Single(PressKeys(key).Jobs!); // Unversioned, revision-only legacy agent.
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Hotkey29ConsoleReadCannotCarryAPressAcrossExpiryOrAnotherTray(bool switched)
    {
        Run(r, HotkeyRule with { Id = Guid.NewGuid() });
        var reply = SynchronizeKeys(Guid.Empty);
        var key = Assert.Single(reply.Hotkeys!);
        var batch = KeyBatch29(reply.HotkeyVersion, new HotkeyPress(key.Id, key.Revision) { PressedAtTick = Uptime() });
        Step(1000); // A power warning makes this pulse release the gate for the console read.
        bool sampled = false;
        engine.ReadPowerConsole = _ =>
        {
            if (switched) engine.Handle(KeyBatch29(Guid.Empty), console with { ProcessId = 81, LogonId = 73 });
            else AdvanceWithoutTick(3000);
            sampled = true;
            return powerConsole;
        };
        var late = engine.Handle(batch, console);
        Assert.True(sampled);
        Assert.Empty(late.Jobs ?? []);
        if (switched) Assert.Empty(engine.Handle(batch, console).Jobs!);
        Assert.DoesNotContain(Read().History, e => e.Id == key.Id);
        Assert.Equal(0, calls);
    }

    [Fact]
    public void Hotkey29IdleOnlyTrayCanNegotiateTicksWithoutLegacyWireChanges()
    {
        Run(Display with { Trigger = Trigger.Idle, Minutes = 1 });
        var cache = new HotkeyCache();
        var reply = SynchronizeKeys(cache.Version);
        Assert.NotNull(reply.HotkeyVersion);
        Assert.Empty(cache.Resolve(reply, false));
        Assert.True(cache.SupportsTicks);
        Assert.DoesNotContain(nameof(Response.HotkeyVersion), Json.Write(Pulse()));
    }

    [Theory]
    [InlineData(3999, true)]
    [InlineData(4000, false)]
    public void Hotkey29OnlyAFreshOffCancelsPlannedOnWhenTheWriteIsBlocked(int age, bool fresh)
    {
        Open(false);
        ConfigureDisplay(Display, HotkeyRule with { Id = Guid.NewGuid(), Action = ActionKind.MonitorOff });
        Step(90_000, asleep: true);
        var reply = SynchronizeKeys(Guid.Empty);
        var off = Assert.Single(reply.Hotkeys!);
        var batch = KeyBatch29(reply.HotkeyVersion, new HotkeyPress(off.Id, off.Revision) { PressedAtTick = Uptime() });
        AdvanceWithoutTick(age);
        using (new BusyStore(folder))
        {
            if (fresh) engine.StorageError(Assert.Throws<SqliteException>(() => engine.Handle(batch, console)));
            else Assert.Empty(engine.Handle(batch, console).Jobs!);
        }
        List<Dispatch> collected = [];
        for (int i = 0; i < 8; i++) { Step(500); collected.AddRange(Pulse().Jobs!); }
        if (fresh) Assert.Empty(collected);
        else Assert.Equal(Display.Id, Assert.Single(collected).ScheduleId);
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task Hotkey29SlowFirstWriteExpiresBatchBeforeSecondClaim()
    {
        Run(HotkeyRule, HotkeyRule with { Id = Guid.NewGuid(), Hotkey = "Ctrl.Alt.F9", Action = ActionKind.MonitorOff });
        await engine.DisposeAsync();
        // Advance virtual time exactly when the first write becomes visible.
        using var reader = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(folder, "state.db"), Pooling = false, Mode = SqliteOpenMode.ReadOnly }.ToString());
        reader.Open();
        using var count = reader.CreateCommand();
        count.CommandText = "SELECT COUNT(*) FROM runs WHERE slot LIKE 'key/%'";
        bool advanced = false;
        long Sample()
        {
            if (!advanced && (long)count.ExecuteScalar()! > 0)
            {
                advanced = true;
                AdvanceWithoutTick(100);
            }
            return Uptime();
        }
        engine = new(db, false, new SandboxRegistrar(), clock, Sample,
            (_, _) => throw new InvalidOperationException(), null, () => active);
        var reply = SynchronizeKeys(Guid.Empty);
        var batch = KeyBatch29(reply.HotkeyVersion, reply.Hotkeys!.Select(k =>
            new HotkeyPress(k.Id, k.Revision) { PressedAtTick = Uptime() }).ToArray());
        Assert.Equal(2, batch.Pressed!.Length);
        AdvanceWithoutTick(3900);
        Assert.Empty(engine.Handle(batch, console).Jobs!);
        Assert.True(advanced);
        Assert.Equal(1L, (long)count.ExecuteScalar()!);
        Assert.Equal(Outcome.Skipped, Assert.Single(Read().History).Status);
    }
}
