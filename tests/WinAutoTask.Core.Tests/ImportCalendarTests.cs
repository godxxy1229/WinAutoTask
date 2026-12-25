using System.Diagnostics;
using System.Globalization;
using WinAutoTask.Core;
using Xunit;
using Xunit.Abstractions;

namespace WinAutoTask.Tests;

public sealed class ImportCalendarTests(ITestOutputHelper output)
{
    static readonly DateOnly Start = new(2027, 1, 1);
    static readonly DateTimeOffset Now = new(2027, 1, 1, 0, 0, 0, TimeSpan.Zero);
    static string Day(int offset) => Start.AddDays(offset).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    [Fact]
    public void DisjointDatesAtTheSameTimeHaveTheSameDecisionsAndNoPerPairAllocationSpike()
    {
        var rules = Enumerable.Range(0, 256).Select(i => new Schedule
        {
            Name = "Lobby", Action = ActionKind.MonitorOn, Enabled = true, Start = Start,
            OnlyDates = true, Dates = string.Join(",", Enumerable.Range(i * 64, 64).Select(Day))
        }).ToArray();
        long Measure(bool sameTime)
        {
            var input = sameTime ? rules : rules.Select((r, i) => r with { Time = TimeOnly.MinValue.AddMinutes(i + 1) }).ToArray();
            var file = ScheduleChanges.FromJson(Json.Write(new Configuration(1, new(), input)));
            ImportPreview Preview() => ScheduleChanges.Preview(new(), file, true, ImportMode.Preserve, false, Now, TimeZoneInfo.Utc);
            Assert.Null(Preview().Error);
            var timings = new double[3];
            var allocations = new long[3];
            for (int i = 0; i < timings.Length; i++)
            {
                long start = Stopwatch.GetTimestamp(), bytes = GC.GetAllocatedBytesForCurrentThread();
                var preview = Preview();
                allocations[i] = GC.GetAllocatedBytesForCurrentThread() - bytes;
                timings[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                Assert.Null(preview.Error);
                Assert.Equal(256, preview.Added.Length);
                Assert.All(preview.Rows, row => Assert.Equal(ImportDisposition.Enabled, row.Status));
                Assert.Equal(input, preview.Added.Select((r, k) => r with { Id = input[k].Id }));
                Assert.Null(Validation.All(preview.Added, new()));
            }
            Array.Sort(timings);
            Array.Sort(allocations);
            output.WriteLine($"sameTime={sameTime}, median {timings[1]:F1} ms, {allocations[1]} bytes");
            return allocations[1];
        }
        // Compare allocations, not machine speed. The release timing target is 250 ms on the review machine.
        long spread = Measure(false), common = Measure(true);
        Assert.True(common <= spread + 1024 * 1024, $"Spread {spread}, common {common}");
        var interleaved = rules.Select((r, i) => r with
            { Dates = string.Join(",", Enumerable.Range(0, 64).Select(day => Day(i + day * 256))) }).ToArray();
        Assert.Null(Validation.All(interleaved, new()));
        var disabled = new State { Rules = interleaved.Select(r => r with { Enabled = false }).ToArray() };
        var enabled = ScheduleChanges.Enable(disabled, disabled.Rules.Select(r => r.Id), Now, TimeZoneInfo.Utc);
        Assert.Equal(interleaved, enabled.Rules);
        interleaved[^1] = interleaved[^1] with { Dates = interleaved[^1].Dates[..^10] + Day(63 * 256) };
        Assert.NotNull(Validation.All(interleaved, new()));
    }

    [Fact]
    public void ListedIntersectionsAgreeWithEnumeratingEachCalendar()
    {
        // Every pair includes a finite inclusion list inside this 35-day window.
        // The independent occurrence enumerator applies starts, intervals and holidays.
        var random = new Random(2516);
        Schedule RandomRule(bool include)
        {
            var dates = Enumerable.Range(0, 35).Where(_ => random.Next(4) == 0).Append(34).Distinct();
            return new Schedule
            {
                Name = "Display", Enabled = true, Start = Start.AddDays(random.Next(10)),
                Trigger = (Trigger)random.Next(3), Interval = random.Next(1, 8), Days = random.Next(1, 128),
                Dates = string.Join(",", dates.Select(Day)), OnlyDates = include
            };
        }
        IEnumerable<DateTimeOffset> Slots(Schedule rule) =>
            Planner.Next(rule, Now, TimeZoneInfo.Utc, 36).Select(o => o.Due);
        for (int i = 0; i < 256; i++)
        {
            var a = RandomRule(true);
            var b = RandomRule(i % 2 == 0);
            bool expected = Slots(a).Intersect(Slots(b)).Any();
            Assert.Equal(expected, Planner.Overlap(a, b));
            Assert.Equal(expected, Planner.Overlap(b, a));
            Assert.Equal(expected, Validation.All([a, b], new()) != null);
            Assert.Equal(expected, Validation.All([b, a], new()) != null);
        }
    }

    [Fact]
    public void OverlappingTargetsTimesAndHotkeyAliasesKeepTheirPrecedence()
    {
        const string left = "0123456789ABCDEF", right = "FEDCBA9876543210";
        var a = new Schedule { Name = "A", Start = Start, Enabled = true, OnlyDates = true,
            Dates = Day(0) + "," + Day(1), Display = left };
        var b = a with { Id = Guid.NewGuid(), Action = ActionKind.MonitorOn, Trigger = Trigger.Once, Start = Start.AddDays(1),
            Display = right, OnlyDates = false, Dates = "" };
        Assert.Null(Validation.All([a, b], new()));
        Assert.NotNull(Validation.All([a, b with { Display = null }], new()));
        Assert.NotNull(Validation.All([a with { Display = null }, b], new()));
        Assert.Null(Validation.All([a, b with { Display = left, Time = b.Time.AddMinutes(1) }], new()));
        Assert.Null(Validation.All([a, b with { Display = null, Dates = Day(1) }], new()));
        var key = b with { Trigger = Trigger.Hotkey, Hotkey = "Ctrl+Alt+M" };
        Assert.NotNull(Validation.All([key, key with { Id = a.Id, Display = left, Hotkey = "Alt.Control.M" }], new()));
        var boot = b with { Trigger = Trigger.AfterBoot };
        Assert.Null(Validation.All([boot, boot with { Id = a.Id, Trigger = Trigger.Idle }], new()));
        Assert.NotNull(Validation.All([boot, boot with { Id = a.Id, Time = new(11, 0) }], new()));
    }
}
