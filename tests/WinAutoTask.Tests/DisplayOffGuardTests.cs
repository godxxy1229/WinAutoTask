using WinAutoTask.Core;
using WinAutoTask.Windows;
using Xunit;

namespace WinAutoTask.Tests;

// Exercise the tray's final decision with synthetic input ticks and a paused read-only lookup.
public sealed class DisplayOffGuardTests
{
    const string A = "0123456789ABCDEF", B = "FEDCBA9876543210";
    readonly DisplayRequests displays = new();

    static Dispatch Job(string? target, ActionKind action = ActionKind.MonitorOff, Trigger trigger = Trigger.Idle,
        long? boundary = null)
    {
        var rule = new Schedule { Display = target, Action = action, Trigger = trigger, Minutes = 1 };
        return new(Guid.NewGuid(), rule.Id, 42, DateTimeOffset.MaxValue, rule, NoInputSince: boundary);
    }

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    public async Task SlowIdleOffRechecksBothInputAndNewerOn(bool input, bool on, bool allowed)
    {
        using var off = displays.Begin(Job(A), "1000")!;
        Assert.True(off.CanSend(61000, 1000));
        var finishedLookup = new TaskCompletionSource<uint>(TaskCreationOptions.RunContinuationsAsynchronously);
        var work = Task.Run(async () => off.CanSend(62000, await finishedLookup.Task));
        // ON can be delivered and reported before the older worker reaches its final decision.
        if (on) Assert.Null(displays.Begin(Job(A, ActionKind.MonitorOn, Trigger.Hotkey), "1000"));
        finishedLookup.SetResult(input ? 61500u : 1000u);
        Assert.Equal(allowed, await work);
    }

    [Theory]
    [InlineData(A, B, true)]
    [InlineData(A, A, false)]
    [InlineData(null, A, false)]
    [InlineData(B, null, false)]
    [InlineData(null, null, false)]
    public void OnKeyVetoesOnlyOlderOverlappingOffsEvenBeforeItsPulse(string? target, string? on, bool allowed)
    {
        using var prior = displays.Begin(Job(target, trigger: Trigger.Hotkey), "1000")!;
        displays.ObserveOn(on);
        // An explicit OFF has no idle requirement. Releasing a key can change the input tick.
        Assert.Equal(allowed, prior.CanSend(3000, 2500));
        using var next = displays.Begin(Job(target, trigger: Trigger.Weekly), "2500")!;
        Assert.True(next.CanSend(4000, null));
        Assert.Equal(allowed, prior.CanSend(4000, 2500));
    }

    [Fact]
    public void IdleOffRejectsChangedOrUnknownInputEvenBeforeStartingALookup()
    {
        using var off = displays.Begin(Job(null), "1000")!;
        Assert.False(off.CanSend(62000, 999)); // LASTINPUTINFO can move backwards.
        Assert.False(off.CanSend(62000, null));
        using var missing = displays.Begin(Job(A), "")!;
        Assert.False(missing.CanSend(62000, 1000));
    }

    [Fact]
    public void RecoveryKeepsItsOlderBoundaryAcrossTickWrapAndRequiresTheOriginalSample()
    {
        const long wrap = 1L << 32;
        var recovery = Job(A, trigger: Trigger.Weekly, boundary: wrap - 3000);
        const uint before = uint.MaxValue - 6000;
        using var off = displays.Begin(recovery, before.ToString())!;
        Assert.True(off.CanSend(wrap + 200, before));
        Assert.False(off.CanSend(wrap + 200, 0));
        Assert.False(off.CanSend(wrap + 200, before - 1));
        using var alreadyActive = displays.Begin(recovery, "0")!;
        Assert.False(alreadyActive.CanSend(wrap + 200, 0));
    }

    [Fact]
    public void LateWorkerCannotSendAfterRetirementAndOtherScreensRemainIndependent()
    {
        var first = displays.Begin(Job(A), "1000")!;
        using var other = displays.Begin(Job(B), "1000")!;
        first.Dispose();
        Assert.False(first.CanSend(63000, 1000));
        displays.Begin(Job(A, ActionKind.MonitorOn), "1000");
        Assert.True(other.CanSend(63000, 1000));
        displays.Begin(Job(null, ActionKind.MonitorOn), "1000");
        Assert.False(other.CanSend(63000, 1000));
    }
}
