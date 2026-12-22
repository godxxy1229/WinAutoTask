using System.Numerics;

namespace WinAutoTask.Core;

/// <summary>
/// What a planned skip leaves out. Runs counts every newly skipped run of every changed schedule, First lists the earliest
/// ones and Next is the first run of those schedules afterwards. Days rounds up partial days and stays 0 for a
/// single run. Whole days are counted by calculation, so an end in 2099 costs about as much as one next week.
/// </summary>
public sealed record SkipPreview(int Runs, Occurrence[] First, Occurrence? Next, int Days)
{
    public const int Shown = 4;
    /// <summary>Warn for pauses longer than a week so a wrong month or year is easier to spot.</summary>
    public bool Long => Days > 7;

    /// <param name="plan">A plan from <see cref="SkipPlan.Create"/>, which holds the first skipped run of each changed schedule.</param>
    public static SkipPreview Create(SkipPlan plan, DateTimeOffset now, TimeZoneInfo zone, DateTimeOffset? through = null)
    {
        if (plan.Skipped.Length == 0) return new(0, [], null, 0);
        var end = through ?? plan.Skipped[^1].Due;
        var changes = ClockChanges(plan.Skipped[0].Due, end, zone);
        int runs = 0;
        List<Occurrence> first = [], next = [];
        foreach (var (rule, due, _) in plan.Skipped)
        {
            runs += Count(rule, due, end, zone, changes);
            first.AddRange(Planner.Next(rule, now, zone, Shown).TakeWhile(o => o.Due <= end));
            next.AddRange(Planner.Next(rule, end, zone));
        }
        static IEnumerable<Occurrence> Ordered(List<Occurrence> all) => all.OrderBy(o => o.Due).ThenBy(o => o.Rule.Id);
        return new(runs, [.. Ordered(first).Take(Shown)], Ordered(next).Cast<Occurrence?>().FirstOrDefault(),
            through == null ? 0 : (int)Math.Ceiling((end - now).TotalDays));
    }

    static DateOnly Day(DateTimeOffset at, TimeZoneInfo zone) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(at, zone).DateTime);

    /// <summary>Runs from <paramref name="due"/>, a real run of the schedule, through <paramref name="end"/>.</summary>
    static int Count(Schedule r, DateTimeOffset due, DateTimeOffset end, TimeZoneInfo zone, HashSet<DateOnly> changes)
    {
        DateOnly from = Day(due, zone), last = Day(end, zone), to = last.AddDays(1);
        int span = to.DayNumber - from.DayNumber;
        bool Planned(DateOnly d) => r.Trigger switch
        {
            Trigger.Weekly => (Planner.Bit(d.DayOfWeek) & r.Days) != 0,
            Trigger.EveryNDays => (d.DayNumber - from.DayNumber) % r.Interval == 0,
            _ => d == from
        };
        bool Runs(DateOnly d) => DateRules.Eligible(r, d) &&
            Planner.Resolve(d, r.Time, zone) is { } at && at >= due && at <= end;
        var listed = DateRules.Listed(r.Dates).Where(d => d >= from && d <= to && Planned(d));
        if (r.OnlyDates) return listed.Count(Runs);
        int all = r.Trigger switch
        {
            Trigger.Weekly => (span + 1) / 7 * BitOperations.PopCount((uint)r.Days) +
                Enumerable.Range(0, (span + 1) % 7).Count(i => Planned(from.AddDays(i))),
            Trigger.EveryNDays => span / r.Interval + 1,
            _ => 1
        };
        // Only these days can differ from the calculation: the end, excluded dates and a time that a clock change removes.
        return all - changes.Append(last).Append(to).Where(d => d >= from && d <= to && Planned(d))
            .Concat(listed).Distinct().Count(d => !Runs(d));
    }

    /// <summary>Local days on which the clocks go forward. Most time zones have none and need no scan.</summary>
    static HashSet<DateOnly> ClockChanges(DateTimeOffset from, DateTimeOffset to, TimeZoneInfo zone)
    {
        HashSet<DateOnly> days = [];
        if (zone.GetAdjustmentRules().Length == 0) return days;
        var before = zone.GetUtcOffset(from);
        for (var at = from; at < to; at = at.AddDays(1))
        {
            var end = at.AddDays(1);
            var after = zone.GetUtcOffset(end);
            if (after > before)
                for (var d = Day(at, zone); d <= Day(end, zone); d = d.AddDays(1)) days.Add(d);
            before = after;
        }
        return days;
    }
}
