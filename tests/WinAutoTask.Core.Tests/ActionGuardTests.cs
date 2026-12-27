using WinAutoTask.Core;
using Xunit;
using static WinAutoTask.Core.AgentMessages;

namespace WinAutoTask.Tests;

public sealed class ActionGuardTests
{
    static readonly DateTimeOffset Start = DateTimeOffset.UnixEpoch;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PausingDuringLookupOrCallReportsOnlyPossibleEffects(bool inCall)
    {
        using var pause = new CancellationTokenSource();
        var guard = new ActionGuard(pause.Token, Start.AddSeconds(1), () => true, clock: () => Start);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int sent = 0;
        async Task Worker()
        {
            Assert.Null(guard.Check());
            if (!inCall) await resume.Task;
            Assert.Null(guard.Begin());
            sent++;
            if (inCall) await resume.Task;
        }
        var work = Worker();
        var waiting = work.WaitAsync(pause.Token);
        pause.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        var reported = guard.Interrupted(Result.Skip(Pause));
        Assert.False(work.IsCompleted);
        resume.SetResult();
        if (inCall) await work;
        else await Assert.ThrowsAnyAsync<OperationCanceledException>(() => work);
        Assert.Equal(inCall ? 1 : 0, sent);
        Assert.Equal(inCall ? Result.Unknown(DeliveryUnknown) : Result.Skip(Pause), reported);
    }

    [Fact]
    public void CancellationDuringTheLastReadBlocksTheCall()
    {
        using var pause = new CancellationTokenSource();
        var guard = new ActionGuard(pause.Token, DateTimeOffset.MaxValue, () => true);
        Assert.ThrowsAny<OperationCanceledException>(() => guard.Begin(() => { pause.Cancel(); return true; }));
        Assert.Equal(Result.Skip(Pause), guard.Interrupted(Result.Skip(Pause)));
    }

    [Theory]
    [InlineData("locked", Pause)]
    [InlineData("idle", Invalid)]
    [InlineData("wake", Pause)]
    [InlineData("expired", AgentMessages.Timeout)]
    public void LateLogoffOrAudioRequestNeedsAFreshConsoleAndTime(string change, string reason)
    {
        var now = Start;
        var pulse = new HotkeyClock(60000, 55000);
        var clock = pulse;
        bool available = true, idle = true;
        var guard = new ActionGuard(default, Start.AddSeconds(2),
            () => available && !clock.CrossedWake(pulse), () => idle, clock: () => now);
        Assert.Null(guard.Check());
        switch (change)
        {
            case "locked": available = false; break;
            case "idle": idle = false; break;
            case "wake": clock = new(61000, 55100); break;
            case "expired": now = now.AddSeconds(2); break;
        }
        Assert.Equal(Result.Skip(reason), guard.Begin());
    }

    [Fact]
    public void AnUnlockedReplacementCannotReviveAnOldReply()
    {
        using var original = new CancellationTokenSource();
        var captured = original.Token;
        original.Cancel();
        original.Dispose();
        using var late = CancellationTokenSource.CreateLinkedTokenSource(captured);
        var old = new ActionGuard(late.Token, DateTimeOffset.MaxValue, () => true);
        Assert.ThrowsAny<OperationCanceledException>(() => old.Begin());
        var fresh = new ActionGuard(default, DateTimeOffset.MaxValue, () => true);
        Assert.Null(fresh.Begin());
    }

    [Theory]
    [InlineData(3999, false, false, null)]
    [InlineData(4000, false, false, Invalid)]
    [InlineData(10, true, false, Invalid)]
    [InlineData(10, false, true, KeepDisplay)]
    public void ReceiptIsRecheckedAfterPanelLookup(int elapsed, bool discard, bool newerOn, string? held)
    {
        var key = new Schedule { Hotkey = "Ctrl.Alt.F9", Trigger = Trigger.Hotkey, Action = ActionKind.MonitorOff };
        var bindings = new HotkeyBindings((_, _, _) => true, _ => { });
        const long start = (1L << 32) - 100;
        bindings.Update([key], start);
        bindings.Press(1);
        Assert.Single(bindings.Take(start, false));
        var now = new HotkeyClock(start, start);
        var press = Assert.IsType<HotkeyBindings.Delivery>(bindings.Collect(key, now));
        var guard = new ActionGuard(default, DateTimeOffset.MaxValue, () => true, currentKey: () => press.Current(now));
        Assert.Null(guard.Check());
        now = new(start + elapsed, start + elapsed);
        if (discard) bindings.Discard(now.Uptime);
        var stopped = guard.Begin(() => !newerOn, KeepDisplay);
        Assert.Equal(held == null ? null : Result.Skip(held), stopped);
    }

    [Theory]
    [InlineData("input_partial", InputPartial)]
    [InlineData("close_partial", ClosePartial)]
    [InlineData("delivery_unknown", DeliveryUnknown)]
    [InlineData("restart_canceled", RestartCanceled)]
    [InlineData("restart_incomplete", RestartIncomplete)]
    public void InterruptedReportsHaveStableCodes(string code, string reason)
    {
        Assert.Contains(reason, AgentMessages.All.AsEnumerable());
        Assert.Equal(code, Reasons.Encode(reason));
        Assert.Equal(reason, Reasons.Decode(code));
    }
}
