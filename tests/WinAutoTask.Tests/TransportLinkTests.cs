using System.IO.Pipes;
using WinAutoTask.Core;
using WinAutoTask.Windows;
using Xunit;

namespace WinAutoTask.Tests;

// Connection rules used by the tray. No service, control pipe, device or real clock is involved.
public sealed class TransportLinkTests
{
    static (NamedPipeServerStream Server, NamedPipeClientStream Client) Pair()
    {
        string name = "WinAutoTask.Tests." + Guid.NewGuid().ToString("N");
        // The same buffer sizes as the control pipe, so a small request is accepted before the server reads it.
        return (new(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, 8192, 8192),
            new(".", name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly));
    }
    static async Task<Exception> Fails(Func<Task> call) => (await Record.ExceptionAsync(call))!;

    [Fact]
    public async Task DroppedReplyIsReportedAsAReadTimeoutThatMayHaveBeenDelivered()
    {
        var (server, client) = Pair();
        using (server) using (client)
        {
            await Task.WhenAll(server.WaitForConnectionAsync(), client.ConnectAsync(5000));
            using var deadline = new CancellationTokenSource(300);
            var error = await Fails(() => Transport.Exchange(client, new(Operation.Pulse), deadline.Token));
            Assert.IsAssignableFrom<OperationCanceledException>(error);
            Assert.Equal(CallStage.Read, CallFault.Stage(error));
            Assert.True(CallFault.TimedOut(error));
            Assert.False(CallFault.Undelivered(error));
            Assert.Equal("read-timeout", CallFault.Describe(error));
        }
    }

    [Fact]
    public async Task ClosedServerAndCallerCancellationAreNotTimeouts()
    {
        var (server, client) = Pair();
        using (client)
        {
            using (server)
            {
                await Task.WhenAll(server.WaitForConnectionAsync(), client.ConnectAsync(5000));
                var pending = Transport.Exchange(client, new(Operation.Pulse), CancellationToken.None);
                await Transport.ReadAsync<Request>(server, CancellationToken.None);
                server.Disconnect();
                var closed = await Fails(() => pending);
                Assert.Equal(CallStage.Read, CallFault.Stage(closed));
                Assert.False(CallFault.TimedOut(closed));
            }
        }
        using var caller = new CancellationTokenSource();
        caller.Cancel();
        var canceled = await Fails(() => Transport.Exchange(new MemoryStream(), new(Operation.Watch), caller.Token, caller.Token));
        Assert.IsAssignableFrom<OperationCanceledException>(canceled);
        Assert.Equal(CallStage.Write, CallFault.Stage(canceled));
        Assert.False(CallFault.TimedOut(canceled));
        Assert.Equal("local-IOException", CallFault.Describe(new IOException()));
    }

    [Fact]
    public void RepeatedFailuresShareOneLogLineAndRecoveryIsLoggedOnce()
    {
        var link = new LinkMonitor("pulse");
        Assert.Equal("pulse-failed:read-timeout:streak-1:worst-1:hidden-0", link.Fail("read-timeout", 1000));
        for (int i = 1; i <= 4; i++) Assert.Null(link.Fail("connect-timeout", 1000 + i * 1000));
        Assert.Equal("pulse-recovered:streak-5:down-9s", link.Recover(10000, out bool announce));
        Assert.False(announce);
        Assert.Null(link.Recover(11000, out _));
        // A short failure inside the same five minutes stays out of the log, and so does its recovery.
        Assert.Null(link.Fail("read-timeout", 20000));
        Assert.Null(link.Recover(21000, out _));
        Assert.Equal("pulse-failed:read-timeout:streak-1:worst-5:hidden-5", link.Fail("read-timeout", 1000 + LinkMonitor.LogInterval));
    }

    [Fact]
    public void OneSlowReplyIsRetriedEarlyAndTheNormalPaceReturns()
    {
        var link = new LinkMonitor("pulse");
        Assert.Equal(1500, link.Interval(0, 1500));
        link.Fail("read-timeout", 0);
        // 1.5 seconds of waiting, a 2 second timeout and the retry fit in the service's 4 second limit.
        Assert.True(1500 + 2000 + link.Interval(0, 1500) < 4000);
        link.Fail("read-timeout", 2500);
        Assert.Equal(1500, link.Interval(2500, 250));
        Assert.Equal(3000, link.Interval(LinkMonitor.SlowAfter, 1500));
        link.Recover(LinkMonitor.SlowAfter, out _);
        Assert.Equal(1500, link.Interval(LinkMonitor.SlowAfter, 1500));
    }

    [Fact]
    public void OnlyAnUnresponsiveServiceIsContactedLessOften()
    {
        var link = new LinkMonitor("pulse");
        int Attempts(long from, long to)
        {
            int count = 0;
            for (long now = from; now < to; now += 1000)
                if (link.Due(40, now)) { count++; link.Fail("connect-timeout", now); }
            return count;
        }
        link.Fail("connect-timeout", 0);
        Assert.Equal(30, Attempts(0, 30000));
        Assert.InRange(Attempts(30000, 300000), 50, 55);
        Assert.InRange(Attempts(300000, 900000), 38, 42);
        link.Hurry();
        Assert.True(link.Due(40, 900000));
    }

    [Fact]
    public void RestartedServiceIsContactedAtOnceAfterALongStop()
    {
        var link = new LinkMonitor("pulse");
        for (long now = 0; now <= 3600000; now += 3000)
        {
            Assert.False(link.Due(-1, now));
            link.Fail("service-stopped", now);
        }
        // The process exists before its pipe does, so attempts right after the start are not delayed either.
        Assert.True(link.Due(41, 3601000));
        link.Fail("connect-timeout", 3602600);
        Assert.True(link.Due(41, 3604000));
    }

    [Fact]
    public void OutageAlertsAreLimitedToOnePerOutageAndOnePerHour()
    {
        var link = new LinkMonitor("pulse");
        Assert.False(link.Alert(0));
        link.Fail("service-stopped", 0);
        Assert.False(link.Alert(LinkMonitor.AlertAfter - 1));
        Assert.True(link.Alert(LinkMonitor.AlertAfter));
        Assert.False(link.Alert(LinkMonitor.AlertAfter + LinkMonitor.AlertInterval));
        link.Recover(200000, out bool announce);
        Assert.True(announce);
        link.Fail("service-stopped", 300000);
        Assert.False(link.Alert(400000));
        link.Recover(500000, out announce);
        Assert.False(announce);
        link.Fail("service-stopped", 4000000);
        Assert.True(link.Alert(4000000 + LinkMonitor.AlertAfter));
    }

    [Fact]
    public async Task RequestsDuringARunShareExactlyOneFollowUp()
    {
        List<TaskCompletionSource<bool>> runs = [];
        var serial = new SerialRequests(() => { runs.Add(new()); return runs[^1].Task; });
        var first = serial.Request(false);
        await serial.Request(false);
        await serial.Request(true);
        await serial.Request(true);
        Assert.Single(runs);
        runs[0].SetResult(true);
        Assert.Equal(2, runs.Count);
        Assert.False(first.IsCompleted);
        runs[1].SetResult(true);
        await first;
        Assert.Equal(2, runs.Count);
        // A timer tick during a run adds nothing. A failure leaves the follow-up to the next timer tick.
        var failed = serial.Request(true);
        await serial.Request(true);
        runs[2].SetResult(false);
        await failed;
        Assert.Equal(3, runs.Count);
        var next = serial.Request(false);
        runs[3].SetResult(true);
        await next;
        Assert.Equal(4, runs.Count);
    }

    [Fact]
    public async Task KeyPressedAgainDuringARequestIsSentInTheNextOne()
    {
        var rule = new Schedule { Id = Guid.NewGuid(), Revision = 3, Trigger = Trigger.Hotkey, Hotkey = "Ctrl.Alt.F9" };
        int registered = 0;
        var bindings = new HotkeyBindings((id, _, _) => { registered = id; return true; }, _ => { });
        bindings.Update([rule], 0);
        List<HotkeyPress[]> sent = [];
        List<TaskCompletionSource<bool>> runs = [];
        // The same order as the tray, which empties the list before it sends the request.
        var serial = new SerialRequests(() =>
        {
            var pressed = bindings.Pressed;
            bindings.Sent(pressed);
            sent.Add(pressed);
            runs.Add(new());
            return runs[^1].Task;
        });
        bindings.Press(registered);
        var sending = serial.Request(true);
        bindings.Press(registered);
        await serial.Request(true);
        runs[0].SetResult(true);
        runs[1].SetResult(true);
        await sending;
        Assert.Equal(2, sent.Count);
        Assert.All(sent, pressed => Assert.Equal([new HotkeyPress(rule.Id, 3)], pressed));
        Assert.Empty(bindings.Pressed);
    }

    [Theory]
    [InlineData(false, false, "--pause")]
    [InlineData(true, false, "--resume")]
    [InlineData(true, true, "--diagnostics")]
    public void PauseAndResumeAreSeparateCommands(bool paused, bool held, string expected) =>
        Assert.Equal(expected, DesktopCommand.Toggle(paused, held));

    [Theory]
    [InlineData("--home", null, "--home", null)]
    [InlineData("--home", null, "--add", "--add")]
    [InlineData("--home", "--add", "--history", "--history")]
    [InlineData("--home", "--pause", "--history", "--pause")]
    [InlineData("--home", "--history", "--pause", "--pause")]
    [InlineData("--home", "--pause", "--resume", "--resume")]
    [InlineData("--pause", "--resume", "--pause", null)]
    [InlineData("--pause", null, "--pause", null)]
    public void AWaitingPauseIsNotReplacedByOpeningAPage(string current, string? queued, string next, string? expected) =>
        Assert.Equal(expected, DesktopCommand.Queue(current, queued, next));
}
