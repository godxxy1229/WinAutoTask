using WinAutoTask.Core;
using Xunit;

namespace WinAutoTask.Tests;

// Only fake registration callbacks and boot/awake clocks.
public sealed class HotkeyDeliveryTests
{
    readonly Schedule off = new()
    {
        Trigger = Trigger.Hotkey, Hotkey = "Ctrl.Alt.F9", Action = ActionKind.MonitorOff, Revision = 3
    };
    readonly HotkeyBindings keys = new((_, _, _) => true, _ => { });

    public HotkeyDeliveryTests()
    {
        keys.Update([off], 1000);
        keys.Observe(new(1000, 500));
        Assert.Same(off, keys.Press(1, 1000, 900));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LegacyWireOmitsBothTicksUntilAnOptedInReply(bool hasKeys)
    {
        var cache = new HotkeyCache();
        var session = new Session(1, false, 0, "900", "") { IdleSinceTick = 900 };
        Request Pulse() => new(Operation.Pulse)
        {
            Token = cache.Version, Session = cache.ForPulse(session),
            Pressed = keys.Take(1100, false, cache.SupportsTicks)
        };
        var legacy = new Response(Hotkeys: hasKeys ? [off] : [], Paused: false);
        foreach (var reply in new[] { legacy, legacy })
        {
            var wire = Json.Write(Pulse());
            Assert.DoesNotContain(nameof(Session.IdleSinceTick), wire);
            Assert.DoesNotContain(nameof(HotkeyPress.PressedAtTick), wire);
            keys.RetryUndelivered();
            cache.Resolve(reply, false);
        }
        cache.Resolve(legacy with { HotkeyVersion = hasKeys ? Guid.NewGuid() : Guid.Empty }, false);
        Assert.Same(session, cache.ForPulse(session));
        var decoded = Json.Read<Request>(Json.Write(Pulse()));
        Assert.Equal(900, decoded.Session!.IdleSinceTick);
        Assert.Equal(900, Assert.Single(decoded.Pressed!).PressedAtTick);
        cache.Clear();
        Assert.Null(cache.ForPulse(session).IdleSinceTick);
        Assert.Equal(900, session.IdleSinceTick);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LateReplyNeverBorrowsAFreshRepeatOrResetsAgeOnRetry(bool timed)
    {
        Assert.Single(keys.Take(1100, false, timed));
        keys.RetryUndelivered();
        Assert.Single(keys.Take(2100, false, timed));
        Assert.Same(off, keys.Press(1, 4800, 4750));
        Assert.Null(keys.Collect(off, new(4900, 4400)));
        Assert.Equal(4750, Assert.Single(keys.Take(4910, false)).PressedAtTick);
        Assert.Null(keys.Collect(off with { Revision = 4 }, new(4920, 4420)));
        var delivery = Assert.IsType<HotkeyBindings.Delivery>(keys.Collect(off, new(4920, 4420)));
        Assert.Null(keys.Collect(off, new(4930, 4430)));
        Assert.True(delivery.Current(new(8749, 8249)));
        Assert.False(delivery.Current(new(8750, 8250)));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public void SessionChangeOrMissedWakeRevokesReplyAndQueuedWorker(bool notified, bool beforeReply)
    {
        Assert.Single(keys.Take(1010, false));
        var worker = beforeReply ? null : keys.Collect(off, new(1020, 520));
        if (notified) keys.Discard(1050);
        var later = new HotkeyClock(1650, notified ? 1150 : 550);
        if (beforeReply) Assert.Null(keys.Collect(off, later));
        else Assert.False(Assert.IsType<HotkeyBindings.Delivery>(worker).Current(later));
        keys.Observe(later);
        Assert.Null(keys.Press(1, 1700, 950));
        Assert.Same(off, keys.Press(1, 1700, 1700));
        Assert.Equal(1700, Assert.Single(keys.Take(1710, false)).PressedAtTick);
    }

    [Fact]
    public void WindowsMessageBeforeWrapKeepsIts64BitTickAcrossRetry()
    {
        const long wrap = 1L << 32;
        Assert.Same(off, keys.Press(1, wrap + 50, uint.MaxValue - 99));
        Assert.Equal(wrap - 100, Assert.Single(keys.Take(wrap + 60, false)).PressedAtTick);
        keys.RetryUndelivered();
        Assert.Equal(wrap - 100, Assert.Single(keys.Take(wrap + 900, false)).PressedAtTick);
    }
}
