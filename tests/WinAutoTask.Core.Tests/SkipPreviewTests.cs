using WinAutoTask.Core;
using Xunit;

namespace WinAutoTask.Tests;

public sealed class SkipPreviewTests
{
    static readonly TimeZoneInfo Utc = TimeZoneInfo.Utc;
    // Monday 2027-01-04, one second before a 09:00 run.
    static readonly DateTimeOffset Now = new(2027, 1, 4, 8, 59, 59, TimeSpan.Zero);
    static Schedule Rule(int hour, int minute = 0) => new()
    {
        Name = "Rule", Enabled = true, Start = new(2027, 1, 1), Time = new(hour, minute), Action = ActionKind.MonitorOff
    };
    static SkipPreview Preview(DateTimeOffset now, DateTimeOffset? through, TimeZoneInfo zone, bool group, params Schedule[] rules) =>
        SkipPreview.Create(SkipPlan.Create(new State { Rules = rules }, rules[0].Id, now, zone, through, group), now, zone, through);

    [Fact]
    public void AWrongYearShowsEveryRunTheNextOneAndAWarning()
    {
        var view = Preview(Now, new(2028, 1, 4, 9, 59, 59, TimeSpan.Zero), Utc, false, Rule(9));
        Assert.Equal(366, view.Runs);
        Assert.Equal([4, 5, 6, 7], view.First.Select(o => o.Due.Day).ToArray());
        Assert.Equal(new DateTimeOffset(2028, 1, 5, 9, 0, 0, TimeSpan.Zero), view.Next!.Value.Due);
        Assert.Equal(366, view.Days); // Includes a final partial day.
        Assert.True(view.Long);

        // The year that was meant.
        view = Preview(Now, new(2027, 1, 4, 9, 59, 59, TimeSpan.Zero), Utc, false, Rule(9));
        Assert.Equal((1, 5, false), (view.Runs, view.Next!.Value.Due.Day, view.Long));
        Assert.False(Preview(Now, Now.AddDays(7), Utc, false, Rule(9)).Long);
        Assert.True(Preview(Now, Now.AddDays(7).AddSeconds(1), Utc, false, Rule(9)).Long);
    }

    [Fact]
    public void OneRunIsNeverALongPeriodAndAnExpiredScheduleHasNoNextRun()
    {
        var rare = Rule(9) with { Trigger = Trigger.EveryNDays, Interval = 400 };
        var view = Preview(Now, null, Utc, false, rare);
        Assert.Equal((1, 0, false), (view.Runs, view.Days, view.Long));
        Assert.Equal(rare.Start.AddDays(800), DateOnly.FromDateTime(view.Next!.Value.Due.Date));

        view = Preview(Now, null, Utc, false, Rule(9) with { Trigger = Trigger.Once, Start = new(2027, 1, 4) });
        Assert.Equal(1, view.Runs);
        Assert.Null(view.Next);
        Assert.Equal(0, SkipPreview.Create(SkipPlan.Create(new State { Rules = [rare] }, rare.Id, Now, Utc, Now), Now, Utc, Now).Runs);
    }

    [Fact]
    public void AGroupCountsEveryRunOfEachScheduleOnce()
    {
        // Tuesday is excluded for the first one. The second is already skipped through Wednesday noon.
        var a = Rule(9) with { Dates = "2027-01-05" };
        var b = Rule(10) with { Id = Guid.NewGuid(), SkipUntil = new(2027, 1, 6, 12, 0, 0, TimeSpan.Zero) };
        var on = Rule(9, 30) with { Id = Guid.NewGuid(), Action = ActionKind.MonitorOn };
        var view = Preview(Now, new(2027, 1, 8, 9, 0, 0, TimeSpan.Zero), Utc, true, a, b, on);
        Assert.Equal(5, view.Runs);
        Assert.Equal([(4, 9), (6, 9), (7, 9), (7, 10)], view.First.Select(o => (o.Due.Day, o.Due.Hour)).ToArray());
        Assert.Equal((8, 10), (view.Next!.Value.Due.Day, view.Next.Value.Due.Hour));
    }

    [Fact]
    public void TheCountMatchesThePlannerAcrossClockChanges()
    {
        static TimeZoneInfo.TransitionTime Sunday(int hour, int month, int week) =>
            TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new(1, 1, 1, hour, 0, 0), month, week, DayOfWeek.Sunday);
        // Clocks change at 02:00 in one zone and at midnight in the other, where the seasons are reversed.
        TimeZoneInfo Zone(string id, int offset, TimeZoneInfo.TransitionTime start, TimeZoneInfo.TransitionTime end) =>
            TimeZoneInfo.CreateCustomTimeZone(id, TimeSpan.FromHours(offset), id, id, id,
                [TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(DateTime.MinValue.Date, DateTime.MaxValue.Date, TimeSpan.FromHours(1), start, end)]);
        TimeZoneInfo[] zones = [Utc, Zone("North", -8, Sunday(2, 3, 2), Sunday(2, 11, 1)), Zone("South", 13, Sunday(0, 10, 1), Sunday(0, 4, 1))];
        Assert.True(DateRules.TryParse("2027-03-10~2027-03-20,2028-02-29,2028-03-12,2028-10-01", out var dates));
        foreach (var zone in zones)
            foreach (var time in new TimeOnly[] { new(0, 0), new(0, 30), new(2, 30), new(9, 0), new(23, 59, 59) })
            {
                var daily = new Schedule { Name = "Rule", Enabled = true, Start = new(2027, 2, 1), Time = time };
                Schedule[] rules = [daily, daily with { Days = 0b1000001 }, daily with { Dates = dates }, daily with { Dates = dates, OnlyDates = true },
                    daily with { Trigger = Trigger.EveryNDays, Interval = 3, Dates = dates }, daily with { Trigger = Trigger.EveryNDays, Interval = 45 },
                    daily with { Trigger = Trigger.Once, Start = new(2028, 3, 12) }, daily with { SkipUntil = new(2027, 6, 1, 0, 0, 0, TimeSpan.Zero) }];
                foreach (var rule in rules)
                    foreach (int days in new[] { 1, 6, 7, 45, 300, 430, 1200 })
                        foreach (int hours in new[] { 0, 7, 18 })
                        {
                            var now = new DateTimeOffset(2027, 1, 20, hours, 0, 0, TimeSpan.Zero);
                            // The planner includes a run at the exact end.
                            var end = now.AddDays(days).AddMinutes(hours * 7);
                            var expected = Planner.Next(rule, now, zone, 1300).TakeWhile(o => o.Due <= end).ToArray();
                            var view = Preview(now, end, zone, false, rule);
                            Assert.True(expected.Length == view.Runs, $"{zone.Id} {rule.When} {rule.Dates} {now:u}~{end:u}: {expected.Length} / {view.Runs}");
                            Assert.Equal(expected.Take(SkipPreview.Shown), view.First);
                            if (expected.Length == 0) continue;
                            Assert.Equal(Planner.Next(rule, end, zone).Cast<Occurrence?>().FirstOrDefault(), view.Next);
                            Assert.Equal(expected.Length, Preview(now, expected[^1].Due, zone, false, rule).Runs);
                        }
            }
    }

    [Fact]
    public void AFullProfileUpTo2099IsCountedWithoutListingEveryRun()
    {
        var rules = Enumerable.Range(0, 256).Select(i => Rule(9 + i / 60, i % 60) with { Id = Guid.NewGuid() }).ToArray();
        var view = Preview(Now, new(2099, 12, 31, 23, 59, 0, TimeSpan.Zero), Utc, true, rules);
        Assert.Equal(256 * (new DateOnly(2099, 12, 31).DayNumber - new DateOnly(2027, 1, 4).DayNumber + 1), view.Runs);
        Assert.Equal(SkipPreview.Shown, view.First.Length);
        Assert.Equal(new DateTimeOffset(2100, 1, 1, 9, 0, 0, TimeSpan.Zero), view.Next!.Value.Due);
    }
}
