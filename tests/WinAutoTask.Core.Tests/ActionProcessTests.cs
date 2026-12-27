using WinAutoTask.Core;
using Xunit;
using static WinAutoTask.Core.AgentMessages;

namespace WinAutoTask.Tests;

public sealed class ActionProcessTests
{
    sealed class Target(Func<bool> close, Func<bool> terminate) : ActionSteps.IAppTarget
    {
        public bool Exited { get; set; }
        public bool RequestClose() => close();
        public bool Terminate() => terminate();
    }

    [Theory]
    [InlineData("close", 1, 0)]
    [InlineData("terminate", 3, 1)]
    [InlineData("lock", 1, 0)]
    [InlineData("expiry", 3, 0)]
    [InlineData("return", 3, 0)]
    [InlineData("none", 3, 3)]
    public async Task EachCloseAndForceNeedsAFreshCheck(string stop, int requests, int forced)
    {
        using var pause = new CancellationTokenSource();
        int closes = 0, kills = 0;
        bool available = true, idle = true;
        var now = DateTimeOffset.UnixEpoch;
        var deadline = now.AddSeconds(20);
        var guard = new ActionGuard(pause.Token, deadline, () => available, () => idle, clock: () => now);
        bool Close()
        {
            closes++;
            if (stop == "close") pause.Cancel();
            if (stop == "lock") available = false;
            return true;
        }
        bool Terminate()
        {
            kills++;
            if (stop == "terminate") pause.Cancel();
            return true;
        }
        Task<bool> Wait(int ms, CancellationToken _)
        {
            if (stop == "expiry") now = deadline;
            if (stop == "return") idle = false;
            return Task.FromResult(ms == 2000);
        }
        Target[] batch = [new(Close, Terminate), new(Close, Terminate), new(Close, Terminate)];
        Result? result;
        try { result = await ActionSteps.CloseTargets(guard, batch, true, true, Wait); }
        catch (OperationCanceledException) when (pause.IsCancellationRequested)
        { result = guard.Interrupted(Result.Skip(Pause)); }
        Assert.Equal((requests, forced), (closes, kills));
        Assert.Equal(stop == "none" ? null : Result.Unknown(ClosePartial), result);
    }

    [Theory]
    [InlineData(false, "cancel", Cancel)]
    [InlineData(true, "cancel", RestartCanceled)]
    [InlineData(true, "busy", RestartIncomplete)]
    [InlineData(true, "missing", RestartIncomplete)]
    [InlineData(true, "locked", RestartIncomplete)]
    [InlineData(true, "expired", RestartIncomplete)]
    [InlineData(true, "returned", RestartIncomplete)]
    public async Task RestartRemembersConfirmedExitWhenLaunchCannotFinish(bool existing, string stop, string reason)
    {
        bool available = true, idle = true;
        int close = 0, launch = 0;
        var now = DateTimeOffset.UnixEpoch;
        var deadline = now.AddSeconds(15);
        var guard = new ActionGuard(default, deadline, () => available, () => idle, clock: () => now);
        Target[] targets = existing ? [new(() => ++close == 1, () => throw new InvalidOperationException())] : [];
        var result = await ActionSteps.CloseTargets(guard, targets, false, true, (_, _) => Task.FromResult(true));
        Assert.Null(result);
        if (stop == "locked") available = false;
        if (stop == "expired") now = deadline;
        if (stop == "returned") idle = false;
        result = stop == "busy" ? guard.Interrupted(Result.Skip(Busy)) : guard.Begin();
        if (result == null)
        {
            launch++;
            guard.Record(false, LaunchUnverified);
            result = guard.Interrupted(stop == "cancel" ? Result.Skip(Cancel) : Result.Fail(Missing));
        }
        Assert.Equal(existing ? 1 : 0, close);
        Assert.Equal(stop is "cancel" or "missing" ? 1 : 0, launch);
        Assert.Equal(existing ? Result.Unknown(reason) : Result.Skip(reason), result);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task NoRestartUntilAllTargetsHaveExited(bool closedOne, bool force)
    {
        var guard = new ActionGuard(default, DateTimeOffset.MaxValue, () => true);
        int attempts = 0;
        bool Force() { attempts++; return false; }
        Target[] batch = [new(() => closedOne, Force), new(() => false, Force)];
        var stopped = await ActionSteps.CloseTargets(guard, batch, force, true, (_, _) =>
        {
            batch[0].Exited = closedOne;
            return Task.FromResult(false);
        });
        Assert.Equal(force ? closedOne ? 1 : 2 : 0, attempts);
        Assert.Equal(closedOne ? Result.Unknown(ClosePartial) : Result.Fail(force ? Permission : AgentMessages.Timeout), stopped);
    }

    [Theory]
    [InlineData(true, Permission)]
    [InlineData(true, Invalid)]
    [InlineData(false, Permission)]
    public async Task IncompleteTargetListCannotConfirmAnExitOrLaunchAnotherInstance(bool restart, string unresolved)
    {
        var guard = new ActionGuard(default, DateTimeOffset.MaxValue, () => true);
        int closed = 0;
        var target = new Target(() => ++closed == 1, () => throw new InvalidOperationException());
        var stopped = await ActionSteps.CloseTargets(guard, [target], false, restart,
            (_, _) => Task.FromResult(true), unresolved);
        Assert.Equal(restart ? 0 : 1, closed);
        Assert.Equal(restart ? Result.Skip(unresolved) : Result.Unknown(ClosePartial), stopped);
    }
}
