using WinAutoTask.Core;
using WinAutoTask.Service;
using Xunit;

namespace WinAutoTask.Tests;

public sealed partial class EngineTests
{
    static Task<T> OnTestThread<T>(Func<T> call) =>
        Task.Factory.StartNew(call, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    // A stopped timer lets the test choose whether expiry or completion wins.
    // The schedule, uptime and awake clocks still move only through Step.
    sealed class ConsoleTime : TimeProvider
    {
        public Func<long> Sample { get; init; } = () => 0;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Sample();
        public readonly TaskCompletionSource<Action> TimerReady = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            TimerReady.TrySetResult(() => callback(state));
            return new Timer(callback, state, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
    }

    public static TheoryData<string, int> ConsoleBoundaries()
    {
        TheoryData<string, int> cases = [];
        foreach (string stage in new[] { "warning", "confirm", "logoff", "worker" })
            foreach (int ms in new[] { 499, 500, 501 }) cases.Add(stage, ms);
        return cases;
    }

    [Theory]
    [MemberData(nameof(ConsoleBoundaries))]
    public async Task ConsoleLimitIsExclusiveEvenWhenTheTimeoutCallbackIsLate(string stage, int ms)
    {
        int probe = stage switch { "warning" => 1, "confirm" => 2, _ => 3 };
        bool timely = ms < 500, worker = stage == "worker";
        long elapsed = 0;
        clock.Monotonic = new ConsoleTime { Sample = () => Volatile.Read(ref elapsed) };
        Run(r with { Action = worker ? ActionKind.Shutdown : ActionKind.LogOff });
        engine.ReadPowerConsole = _ =>
        {
            if (Interlocked.Increment(ref powerChecks) == probe) Interlocked.Add(ref elapsed, ms);
            return powerConsole;
        };
        PowerPulse(PowerTray);
        Step(1000);
        var warnings = PowerPulse(PowerTray).Jobs!;
        Assert.Equal(timely || probe > 1 ? 1 : 0, warnings.Length);
        if (warnings.Length != 0)
        {
            var warning = Assert.Single(warnings);
            Assert.True(warning.Prompt);
            Step(58_000);
            Assert.Empty(PowerPulse(PowerTray).Jobs!);
            Step(2000);
            var confirm = new Request(Operation.Confirm) { Token = warning.Token };
            Assert.Equal(timely || probe > 2, engine.Handle(confirm, PowerTray).Error == null);
            Assert.NotNull(engine.Handle(confirm, PowerTray).Error);
            if (worker) Step(10);
            else
            {
                var jobs = PowerPulse(PowerTray).Jobs!;
                Assert.Equal(timely ? 1 : 0, jobs.Length);
                if (timely)
                {
                    var logoff = Assert.Single(jobs);
                    Assert.False(logoff.Prompt);
                    Assert.Null(engine.Handle(new(Operation.Report)
                        { Token = logoff.Token, Result = Result.Ok(AgentMessages.Done) }, PowerTray).Error);
                }
            }
        }
        var result = await PowerResultAsync();
        Assert.Equal(timely ? Outcome.Success : Outcome.Skipped, result.Status);
        Assert.Equal(timely, result.Sent);
        if (!timely) Assert.Equal("응답 가능한 콘솔 세션 없음", result.Reason);
        Assert.Empty(PowerPulse(PowerTray).Jobs!);
        Assert.Equal(timely ? 3 : probe, powerChecks);
        Assert.Equal(timely && worker ? 1 : 0, calls);
    }

    [Theory]
    [InlineData(1999, true)]
    [InlineData(2000, false)]
    public void ConsoleDeadlineExpiredConfirmationCannotCollectLogoff(int age, bool inTime)
    {
        clock.Monotonic = new ConsoleTime();
        var request = EndPowerWarning(ActionKind.LogOff);
        AdvanceWithoutTick(age - 100); // EndPowerWarning finishes 100 ms after the target.
        Assert.Equal(inTime, engine.Handle(request, PowerTray).Error == null);
        Assert.Equal(inTime ? 1 : 0, PowerPulse(PowerTray).Jobs!.Length);
        Assert.NotNull(engine.Handle(request, PowerTray).Error);
        Assert.Empty(PowerPulse(PowerTray).Jobs!);
        Assert.Equal(inTime ? 3 : 1, powerChecks);
        if (inTime) Assert.Empty(Read().History);
        else AssertPowerSkipped();
        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData(400, 99, true)]
    [InlineData(400, 100, false)]
    [InlineData(500, 0, false)]
    public async Task ConsoleDeadlineStartsBeforeThePowerWorkerIsQueued(int queueMs, int readMs, bool timely)
    {
        ConfirmPower(ActionKind.Restart);
        long elapsed = queueMs;
        int stamps = 0;
        clock.Monotonic = new ConsoleTime
        {
            Sample = () => Interlocked.Increment(ref stamps) == 1 ? 0 : Volatile.Read(ref elapsed)
        };
        engine.ReadPowerConsole = _ =>
        {
            Interlocked.Increment(ref powerChecks);
            Interlocked.Add(ref elapsed, readMs);
            return powerConsole;
        };
        Step(100);
        var row = await PowerResultAsync();
        Assert.Equal(queueMs < 500 ? 3 : 2, powerChecks);
        Assert.Equal(timely ? Outcome.Success : Outcome.Skipped, row.Status);
        if (!timely) Assert.Equal("응답 가능한 콘솔 세션 없음", row.Reason);
        Assert.Equal(timely, row.Sent);
        Assert.Equal(timely ? 1 : 0, calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConsoleCaptureBeforeExpirySurvivesADelayedCaller(bool worker)
    {
        if (worker) ConfirmPower(ActionKind.Restart);
        else { Run(r); Step(1000); }
        long elapsed = 0;
        int reader = -1;
        clock.Monotonic = new ConsoleTime
        {
            Sample = () => Environment.CurrentManagedThreadId == Volatile.Read(ref reader)
                ? Interlocked.CompareExchange(ref elapsed, 750, 499) : Volatile.Read(ref elapsed)
        };
        engine.ReadPowerConsole = _ =>
        {
            Volatile.Write(ref reader, Environment.CurrentManagedThreadId);
            Volatile.Write(ref elapsed, 499);
            return powerConsole;
        };
        if (worker)
        {
            Step(50);
            Assert.Equal(Outcome.Success, (await PowerResultAsync()).Status);
        }
        else
        {
            Assert.True(Assert.Single(Pulse().Jobs!).Prompt);
            Assert.Empty(Read().History);
        }
        Assert.Equal(750, elapsed);
        Assert.Empty(Pulse().Jobs!);
        Assert.Equal(worker ? 1 : 0, calls);
    }

    [Fact]
    public async Task ConsoleTimeoutWinsBeforeTheReadReturnsAndTheNextSlotIsIndependent()
    {
        Run(r, r with { Id = Guid.NewGuid(), Time = new(9, 0, 1) }, r with { Id = Guid.NewGuid(), Time = new(9, 0, 2) });
        long elapsed = 0;
        var time = new ConsoleTime { Sample = () => Volatile.Read(ref elapsed) };
        clock.Monotonic = time;
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource<Thread>(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.ReadPowerConsole = _ =>
        {
            if (Interlocked.Increment(ref powerChecks) == 1)
            {
                entered.TrySetResult(Thread.CurrentThread);
                release.Wait(TimeSpan.FromSeconds(5));
            }
            return powerConsole;
        };
        Step(1000);
        var request = OnTestThread(() => Pulse());
        var guard = TimeSpan.FromSeconds(5);
        Thread reader;
        try
        {
            reader = await entered.Task.WaitAsync(guard);
            var expire = await time.TimerReady.Task.WaitAsync(guard);
            Volatile.Write(ref elapsed, 500);
            expire();
            Assert.Empty((await request.WaitAsync(guard)).Jobs!);
            Step(1000);
            Assert.Empty(Pulse().Jobs!);
            Assert.Equal(1, powerChecks);
        }
        finally { release.Set(); }
        Assert.True(reader.Join(guard));
        Step(1000);
        var fresh = Assert.Single(Pulse().Jobs!);
        Assert.True(fresh.Prompt);
        Assert.Equal(Nine.AddSeconds(62), fresh.Expires);
        Assert.Empty(Pulse().Jobs!);
        Assert.Equal(2, powerChecks);
        var rows = Read().History;
        Assert.Equal(2, rows.Length);
        Assert.All(rows, row => Assert.Equal((Outcome.Skipped, false, "응답 가능한 콘솔 세션 없음"),
            (row.Status, row.Sent, row.Reason)));
        Assert.Equal(0, calls);
    }
}
