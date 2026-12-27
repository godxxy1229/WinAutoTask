using WinAutoTask.Core;
using Xunit;
using static WinAutoTask.Core.AgentMessages;

namespace WinAutoTask.Tests;

public sealed class ActionInputTests
{
    static Task Delay(int _, CancellationToken token) => token.IsCancellationRequested
        ? Task.FromCanceled(token) : Task.CompletedTask;

    [Theory]
    [InlineData("survey", "", Pause)]
    [InlineData("returned", "", Invalid)]
    [InlineData("move", "M", InputPartial)]
    [InlineData("window", "M", InputPartial)]
    [InlineData("cursor", "M", InputPartial)]
    [InlineData("down", "MDU", InputPartial)]
    [InlineData("denied", "MD", InputPartial)]
    [InlineData("release", "MDU", InputPartial)]
    [InlineData("normal", "MDU", Done)]
    public void ClickChecksEachBoundaryButAlwaysReleasesAnAcceptedButton(string stop, string expected, string reason)
    {
        using var pause = new CancellationTokenSource();
        string calls = "";
        bool same = true, idle = true;
        var guard = new ActionGuard(pause.Token, DateTimeOffset.MaxValue, () => true, () => idle);
        Assert.Null(guard.Check());
        if (stop == "survey") pause.Cancel();
        if (stop == "returned") idle = false;
        bool Move()
        {
            calls += "M";
            idle = false;
            if (stop == "move") pause.Cancel();
            if (stop == "window") same = false;
            return true;
        }
        bool Button(bool up)
        {
            calls += up ? "U" : "D";
            if (!up && stop == "down") pause.Cancel();
            return up ? stop != "release" : stop != "denied";
        }
        Result result;
        try { result = ActionSteps.Click(guard, () => same, Move, () => stop != "cursor", Button); }
        catch (OperationCanceledException) when (pause.IsCancellationRequested)
        { result = guard.Interrupted(Result.Skip(Pause)); }
        Assert.Equal(expected, calls);
        Assert.Equal(reason == Done ? Result.Ok(Done) : reason == InputPartial ? Result.Unknown(reason) : Result.Skip(reason), result);
    }

    [Theory]
    [InlineData("pause")]
    [InlineData("lock")]
    [InlineData("window")]
    [InlineData("expiry")]
    public async Task StopBetweenKeysReleasesOnlyTheHeldKeysInReverse(string stop)
    {
        using var pause = new CancellationTokenSource();
        var now = DateTimeOffset.UnixEpoch;
        var deadline = now.AddSeconds(10);
        bool available = true, same = true;
        var guard = new ActionGuard(pause.Token, deadline, () => available, clock: () => now);
        List<int> calls = [];
        bool Send(int key, bool up)
        {
            calls.Add(up ? -key : key);
            if (calls.Count == 2)
            {
                if (stop == "pause") pause.Cancel();
                if (stop == "lock") available = false;
                if (stop == "window") same = false;
                if (stop == "expiry") now = deadline;
            }
            return true;
        }
        Result result;
        try { result = await ActionSteps.Keys(guard, "Ctrl.Alt.A/2/1", () => same, Send, Delay); }
        catch (OperationCanceledException) when (pause.IsCancellationRequested)
        { result = guard.Interrupted(Result.Skip(Pause)); }
        Assert.Equal([17, 18, -18, -17], calls);
        Assert.Equal(Result.Unknown(InputPartial), result);
    }

    [Theory]
    [InlineData("first", "17", Permission)]
    [InlineData("second", "17 18 -17", InputPartial)]
    [InlineData("up", "17 18 65 -65 -18 -17", InputPartial)]
    [InlineData("throws", "17 18 65 -65 -18 -17", InputPartial)]
    [InlineData("normal", "17 18 65 -65 -18 -17 17 18 65 -65 -18 -17", Done)]
    public async Task ARejectedKeyOrReleaseIsNeverRetried(string fail, string events, string reason)
    {
        List<int> calls = [];
        var guard = new ActionGuard(default, DateTimeOffset.MaxValue, () => true, () => calls.Count == 0);
        bool Send(int key, bool up)
        {
            calls.Add(up ? -key : key);
            if (up && key == 65 && fail == "throws") throw new InvalidOperationException();
            if (up) return key != 65 || fail != "up";
            return !(key == 17 && fail == "first" || key == 18 && fail == "second");
        }
        var result = await ActionSteps.Keys(guard, "Ctrl.Alt.A/2/1", () => true, Send, Delay);
        Assert.Equal(events, string.Join(" ", calls));
        Assert.Equal(reason == Done ? Result.Ok(Done) : reason == InputPartial ? Result.Unknown(reason) : Result.Fail(reason), result);
    }

    [Theory]
    [InlineData(false, true, 0)]
    [InlineData(true, false, 0)]
    [InlineData(true, true, 1)]
    public async Task OnlyInputAlreadySentMakesAWindowChangePartial(bool idle, bool same, int sent)
    {
        int downs = 0;
        var guard = new ActionGuard(default, DateTimeOffset.MaxValue, () => true, () => idle);
        var result = await ActionSteps.Keys(guard, "Enter/3/1", () => same, (_, up) =>
        {
            if (!up) downs++;
            if (up) same = false;
            return true;
        }, Delay);
        Assert.Equal(sent, downs);
        Assert.Equal(sent == 0 ? Result.Skip(Invalid) : Result.Unknown(InputPartial), result);
    }
}
