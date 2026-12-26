using WinAutoTask.Core;
using Xunit;

namespace WinAutoTask.Tests;

public sealed class DisplayHotkeyQueueTests
{
    readonly Schedule rule = new()
    {
        Trigger = Trigger.Hotkey, Hotkey = "Ctrl.Alt.F9", Action = ActionKind.MonitorOff, Revision = 7
    };
    readonly HotkeyBindings bindings;
    int id;
    public DisplayHotkeyQueueTests()
    {
        bindings = new((next, _, _) => { id = next; return true; }, _ => { });
        bindings.Update([rule], 1000);
    }

    [Theory]
    [InlineData(true, 91000L)]
    [InlineData(false, null)]
    public void UnchangedReplyAfterSleepDropsPendingPressAndKeepsRegistration(bool includeTime, long? expectedTick)
    {
        int before = id;
        bindings.Press(id);
        bindings.Update([rule], 91000);
        Assert.Empty(bindings.Pressed);
        Assert.Equal(before, id);
        bindings.Press(id);
        Assert.Equal(new HotkeyPress(rule.Id, 7) { PressedAtTick = expectedTick },
            Assert.Single(bindings.Take(91010, false, includeTime)));
    }

    [Fact]
    public void WindowsMessageAgeIncludesTimeBeforeDeliveryAndWrapsAt32Bits()
    {
        const long wrap = 1L << 32;
        Assert.Null(bindings.Press(id, wrap + 10, unchecked((uint)(wrap - 90000))));
        Assert.Null(bindings.Press(id, wrap + 10, 11)); // Inconsistent sample.
        Assert.Same(rule, bindings.Press(id, wrap + 10, uint.MaxValue - 99));
        Assert.Single(bindings.Take(wrap + 20, false));
        bindings.RetryUndelivered();
        Assert.Empty(bindings.Take(wrap - 100 + HotkeyBindings.MaxPressAgeMs, false));
    }

    [Fact]
    public void ShortSessionChangeDiscardsBothBatchesAndLateWindowsMessages()
    {
        bindings.Press(id);
        Assert.Single(bindings.Take(1010, false));
        bindings.Press(id, 1020, 1020);
        bindings.Discard(1030);
        bindings.RetryUndelivered();
        Assert.Null(bindings.Press(id, 1040, 1020));
        Assert.Empty(bindings.Take(1050, false));
        Assert.Same(rule, bindings.Press(id, 1060, 1060));
        Assert.Single(bindings.Take(1070, false));
    }

    [Fact]
    public void LockedPulseCannotSendOrRestoreAnUndeliveredPress()
    {
        bindings.Press(id);
        Assert.Single(bindings.Take(1010, false));
        bindings.RetryUndelivered();
        Assert.Empty(bindings.Take(1100, true));
        Assert.Empty(bindings.Take(1200, false));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FreshPressDuringARequestSurvivesEvenIfTheOriginalExpires(bool undelivered)
    {
        bindings.Press(id);
        Assert.Single(bindings.Take(1100, false));
        bindings.Press(id, 2900, 2900);
        bindings.Press(id, 2910, 990); // Older keyboard message delivered out of order.
        if (undelivered) bindings.RetryUndelivered();
        Assert.Single(bindings.Take(1000 + HotkeyBindings.MaxPressAgeMs, false));
        Assert.Empty(bindings.Take(6000, false));
    }

    [Theory]
    [InlineData(true, 2900L)]
    [InlineData(false, null)]
    public void RetryExpiresOnlyTheOldOffAndKeepsTheFreshOn(bool includeTime, long? expectedTick)
    {
        int older = id;
        var on = rule with { Id = Guid.NewGuid(), Hotkey = "Ctrl.Alt.F8", Action = ActionKind.MonitorOn };
        bindings.Update([rule, on], 1000);
        bindings.Press(older, 1010, 1000);
        Assert.Same(on, bindings.Press(id, 2900, 2900));
        Assert.Equal(2, bindings.Take(2950, false, includeTime).Length);
        bindings.RetryUndelivered();
        var sent = bindings.Take(1000 + HotkeyBindings.MaxPressAgeMs, false, includeTime);
        Assert.Equal(new HotkeyPress(on.Id, on.Revision) { PressedAtTick = expectedTick }, Assert.Single(sent));
    }

    [Fact]
    public void EarlyRetryStillWorksButAReleasedBindingCannotReturnOnFailure()
    {
        bindings.Press(id);
        Assert.Single(bindings.Take(1000, false));
        bindings.RetryUndelivered();
        Assert.Single(bindings.Take(2850, false));
        bindings.Update([], 2860);
        bindings.Update([rule], 2870);
        bindings.RetryUndelivered();
        Assert.Empty(bindings.Take(2880, false));
    }
}
