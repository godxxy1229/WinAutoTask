using WinAutoTask.Core;
using Xunit;

namespace WinAutoTask.Tests;

public sealed partial class EngineTests
{
    [Fact]
    public void RepeatedIdlePulseReusesTheSamePeriodAcrossAllRules()
    {
        var rules = Enumerable.Range(1, 256).Select(minutes => r with
        {
            Id = Guid.NewGuid(), Name = $"Idle {minutes}", Trigger = Trigger.Idle,
            Minutes = minutes, Action = ActionKind.Notice, Value = "Test"
        }).ToArray();
        Run(rules);
        const int idle = 6 * 3600;
        long since = Uptime() - idle * 1000;
        Request Sample() => new(Operation.Pulse)
        {
            Session = new(1, false, idle, since.ToString(System.Globalization.CultureInfo.InvariantCulture), "")
                { IdleSinceTick = since },
            Version = db.Current.Generation
        };
        var first = Sample();
        var second = Sample();
        Assert.NotSame(first.Session!.InputEpoch, second.Session!.InputEpoch);
        Assert.Null(engine.Handle(first, console).Error);
        engine.Tick();
        var rows = Enumerable.Range(0, 6).SelectMany(i => db.History(i, null, clock.Now)).ToList();
        Assert.Equal(rules.Length, rows.Count);
        Assert.All(rows, row => Assert.True(row.Status == Outcome.Skipped && !row.Sent));

        int Observe(int iterations)
        {
            int failures = 0;
            for (int i = 0; i < iterations; i++)
            {
                var reply = engine.Handle(i % 2 == 0 ? first : second, console);
                engine.Tick();
                if (reply.Error != null || reply.Jobs is not { Length: 0 } || engine.DelayMilliseconds != 1000)
                    failures++;
            }
            return failures;
        }

        Assert.Equal(0, Observe(8));
        const int samples = 64;
        long start = GC.GetAllocatedBytesForCurrentThread();
        int failures = Observe(samples);
        long bytes = GC.GetAllocatedBytesForCurrentThread() - start;
        Assert.Equal(0, failures);
        // Allow protocol envelopes, never one new string per rule per pass.
        Assert.InRange(bytes / samples, 0, 4096);
        Assert.Equal(0, calls);
    }
}
