using System.Collections.Concurrent;
using WinAutoTask.Core;
using WinAutoTask.Service;
using WinAutoTask.Windows;
using Xunit;

namespace WinAutoTask.Tests;

// Re-reading the connected screens. The reads are completed by the test and no screen is enumerated or controlled.
public sealed class DisplayWatchTests
{
    long awake = 5000, uptime = 9000;
    readonly List<TaskCompletionSource<string?>> reads = [];
    readonly List<string?> applied = [];
    DisplayWatch Watch(string? found = "A") => new(() =>
    {
        reads.Add(new());
        return reads[^1].Task;
    }, found, applied.Add, () => awake, () => uptime);
    void Pass(DisplayWatch watch, long ms, long asleep = 0)
    {
        awake += ms;
        uptime += ms + asleep;
        watch.Poll();
    }

    [Fact]
    public void ScreensThatAppearAfterTheStartAreFound()
    {
        var watch = Watch(null);
        Pass(watch, 1000);
        Assert.Empty(reads);
        Pass(watch, 1000);
        Assert.Single(reads).SetResult(null);
        Pass(watch, 2000);
        Assert.Empty(applied);
        reads[1].SetResult("A");
        Pass(watch, 250);
        Assert.Equal(["A"], applied);
    }

    [Fact]
    public void AnUnchangedLayoutIsReadOnceAMinuteAndNeverReported()
    {
        var watch = Watch();
        void Run(int seconds)
        {
            for (int i = 0; i < seconds; i++)
            {
                Pass(watch, 1000);
                if (reads.Count > 0) reads[^1].TrySetResult("A");
            }
        }
        Run(DisplayWatch.SettleMs / 1000 + 60);
        int settled = reads.Count;
        Run(600);
        Assert.InRange(reads.Count - settled, 9, 10);
        Assert.Empty(applied);
        // A change is followed closely until it settles again.
        while (reads[^1].Task.IsCompleted) Pass(watch, 1000);
        reads[^1].SetResult("B");
        Pass(watch, 250);
        Assert.Equal(["B"], applied);
        int changed = reads.Count;
        Pass(watch, DisplayWatch.SettlingMs);
        Assert.Equal(changed + 1, reads.Count);
    }

    [Fact]
    public void ABlockedReadIsNeitherRepeatedNorTakenAsAChange()
    {
        var watch = Watch();
        for (int i = 0; i < 300; i++) Pass(watch, 1000);
        Assert.Single(reads);
        Assert.Empty(applied);
        reads[0].SetResult("B");
        Pass(watch, 1000);
        Assert.Equal(["B"], applied);
    }

    [Fact]
    public void AReadFromBeforeASuspendIsDiscarded()
    {
        var watch = Watch();
        Pass(watch, 2000);
        Pass(watch, 500, asleep: 3600000);
        Assert.Single(reads).SetResult("OLD");
        Pass(watch, 500);
        Assert.Empty(applied);
        // The screens are read again at once.
        Assert.Equal(2, reads.Count);
        reads[1].SetResult("B");
        Pass(watch, 500);
        Assert.Equal(["B"], applied);
    }

    [Fact]
    public void AWakeReadsTheScreensWithoutWaitingForTheInterval()
    {
        var watch = Watch();
        for (int i = 0; i < 200; i++) { Pass(watch, 1000); if (reads.Count > 0) reads[^1].TrySetResult("A"); }
        Pass(watch, 1000);
        int before = reads.Count;
        Pass(watch, 1000, asleep: 60000);
        Assert.Equal(before + 1, reads.Count);
    }

    [Fact]
    public void AFailedReadHoldsUnattendedControl()
    {
        var watch = Watch();
        Pass(watch, 2000);
        reads[0].SetException(new InvalidOperationException());
        Pass(watch, 1000);
        Assert.Equal([null], applied);
    }

    [Theory]
    [InlineData(0, false, Outcome.Unconfirmed, AgentMessages.Panel)]
    [InlineData(2, false, Outcome.Failed, AgentMessages.ScreensNoReply)]
    [InlineData(2, true, Outcome.Failed, AgentMessages.ScreenNoReply)]
    [InlineData(4, true, Outcome.Skipped, AgentMessages.ScreenMissing)]
    [InlineData(5, false, Outcome.Skipped, AgentMessages.LayoutChanged)]
    [InlineData(6, false, Outcome.Unconfirmed, AgentMessages.PanelPartial)]
    [InlineData(3, false, Outcome.Failed, "시스템 도구 오류 3")]
    [InlineData(-1073741819, false, Outcome.Failed, "시스템 도구 오류 -1073741819")]
    public void HelperExitCodesKeepFailuresApartFromAnUnknownPanel(int code, bool oneScreen, Outcome status, string reason)
    {
        var result = SystemActions.DisplayResult(code, oneScreen);
        Assert.Equal((status, reason), (result.Status, result.Reason));
        Assert.Equal(reason, Reasons.Decode(Reasons.Encode(reason)));
    }

    [Theory]
    [InlineData(ActionKind.MonitorOn, null)]
    [InlineData(ActionKind.MonitorOff, "0123456789ABCDEF")]
    public async Task WithoutAnApprovedLayoutNoHelperStarts(ActionKind action, string? screen)
    {
        var result = await SystemActions.Run(new Schedule { Action = action, Display = screen }, null, CancellationToken.None);
        Assert.Equal(Result.Skip(AgentMessages.LayoutChanged), result);
    }

    [Theory]
    [InlineData("sent", 0, 999, null)]
    [InlineData("sent", 0, 12805, "display-all:sent:0:12.8s")]
    [InlineData("timeout", 1460, 500, "display-all:timeout:1460:0.5s")]
    [InlineData("failed", 5, 3, "display-all:failed:5:0.0s")]
    public void OnlySlowOrFailedRequestsAreNoted(string outcome, int error, double ms, string? expected) =>
        Assert.Equal(expected, Screens.Describe("all", outcome, error, ms));
}

public sealed partial class EngineTests
{
    readonly ConcurrentQueue<string?> controlled = new();
    // An engine without a tray session. The executor records the approved layout that the display helper would receive.
    async Task OpenUnattended(string? found)
    {
        Open(false);
        await engine.DisposeAsync();
        engine = new(db, false, new SandboxRegistrar(), clock, Uptime, (_, _) =>
        {
            controlled.Enqueue(engine.ApprovedDisplays());
            return Task.FromResult(Result.Unknown(AgentMessages.Panel));
        }, found, () => active);
    }
    Response ApproveLayout(string id) => engine.Handle(new(Operation.VerifyDisplay) { Version = db.Current.Version, DisplayId = id }, op);
    async Task<Entry> Recorded(Guid id)
    {
        for (int i = 0; i < 300 && Read().History.All(e => e.Id != id); i++) { await Task.Delay(10); engine.Tick(); }
        return Assert.Single(Read().History, e => e.Id == id);
    }

    [Fact]
    public async Task ANewLayoutNeverInheritsTheApproval()
    {
        await OpenUnattended("A");
        Assert.Null(ApproveLayout("A").Error);
        var first = OnScreen(null, ActionKind.MonitorOff, 0);
        var changed = OnScreen(null, ActionKind.MonitorOn, 10);
        var unplugged = OnScreen(null, ActionKind.MonitorOff, 20);
        var returned = OnScreen(null, ActionKind.MonitorOn, 30);
        Assert.Null(Send(Operation.Save, [first, changed, unplugged, returned]).Error);
        Assert.Null(Send(Operation.Resume).Error);
        Step(1000);
        Assert.Equal(AgentMessages.Panel, (await Recorded(first.Id)).Reason);

        engine.DisplaysFound("B");
        Assert.Equal("B", Read().DisplayId);
        Assert.Null(engine.ApprovedDisplays());
        Step(10000);
        Assert.Equal("무인 모니터 제어 미검증", (await Recorded(changed.Id)).Reason);
        // A dialog opened for the previous screens cannot approve the new ones.
        Assert.NotNull(ApproveLayout("A").Error);

        engine.DisplaysFound(null);
        Assert.Null(engine.ApprovedDisplays());
        Step(10000);
        Assert.Equal(Outcome.Skipped, (await Recorded(unplugged.Id)).Status);
        Assert.Equal(["A"], db.Current.VerifiedDisplays);

        // The approval still belongs to the exact screens that the operator tested.
        engine.DisplaysFound("A");
        Step(10000);
        Assert.Equal(AgentMessages.Panel, (await Recorded(returned.Id)).Reason);
        Assert.Equal(["A", "A"], controlled);
    }

    [Fact]
    public async Task RecoveryAfterAWakeWaitsForTheApprovedScreens()
    {
        await OpenUnattended("A");
        Assert.Null(ApproveLayout("A").Error);
        ConfigureDisplay(Display);
        Step(90000, true);
        engine.DisplaysFound(null);
        for (int i = 0; i < 20; i++) Step(1000);
        Assert.Empty(controlled);
        Assert.Empty(Recovered());
        engine.DisplaysFound("A");
        Step(1000);
        for (int i = 0; i < 300 && Recovered().Length == 0; i++) { await Task.Delay(10); engine.Tick(); }
        Assert.Equal(AgentMessages.Panel, Assert.Single(Recovered()).Reason);
        Assert.Equal(["A"], controlled);
    }

    [Fact]
    public void ASlowDisplayCommandShowsWhereTheTimeWentWithoutNames()
    {
        Open(false);
        List<string> lines = [];
        engine.SlowDisplay = lines.Add;
        var quick = OnScreen(null, ActionKind.MonitorOff, 0);
        var slow = OnScreen(null, ActionKind.MonitorOn, 10);
        Assert.Null(Send(Operation.Save, [quick, slow]).Error);
        Assert.Null(Send(Operation.Resume).Error);
        Pulse(); Step(1000);
        var job = Assert.Single(Pulse().Jobs!);
        Step(500);
        Answer(job);
        Assert.Empty(lines);
        Step(8500); Pulse(); Step(1300);
        job = Assert.Single(Pulse().Jobs!);
        for (int i = 0; i < 13; i++) { Step(1000); Pulse(); }
        Answer(job);
        Assert.Equal("Display command slow wait=300ms reply=13000ms lock=0ms save=0ms", Assert.Single(lines));
        Assert.Equal(AgentMessages.Panel, Assert.Single(Read().History, e => e.Id == slow.Id).Reason);
    }
}
