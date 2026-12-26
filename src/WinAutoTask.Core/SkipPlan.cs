namespace WinAutoTask.Core;

/// <summary>
/// A reversible local override. Endpoints include the selected slot.
/// A skip set or cleared here is the operator's own choice for that schedule, so it no longer belongs to a Home delay.
/// </summary>
public sealed record SkipPlan(Schedule[] Rules, int Changed, Occurrence[] Skipped)
{
    // The service excludes times strictly before the end of startup. The planner excludes its lower bound.
    internal static DateTimeOffset After(Snapshot? snapshot, DateTimeOffset now) =>
        ResumePreview.After(now, snapshot?.Started.AddSeconds(snapshot.Data.Settings.StartWait));

    public static Occurrence? Next(Snapshot snapshot, Schedule rule, TimeZoneInfo zone) =>
        Planner.Available(snapshot, rule, After(snapshot, snapshot.Now), zone).Cast<Occurrence?>().FirstOrDefault();

    public static SkipPlan Create(Snapshot snapshot, Guid id, TimeZoneInfo zone,
        DateTimeOffset? through = null, bool allDisplayOff = false, bool clear = false) =>
        Create(snapshot.Data, id, snapshot.Now, zone, through, allDisplayOff, clear, snapshot);

    public static SkipPlan Create(State state, Guid id, DateTimeOffset now, TimeZoneInfo zone,
        DateTimeOffset? through = null, bool allDisplayOff = false, bool clear = false) =>
        Create(state, id, now, zone, through, allDisplayOff, clear, null);

    static SkipPlan Create(State state, Guid id, DateTimeOffset now, TimeZoneInfo zone,
        DateTimeOffset? through, bool allDisplayOff, bool clear, Snapshot? snapshot)
    {
        var selected = state.Rules.FirstOrDefault(r => r.Id == id);
        if (selected is not { Calendar: true } || !clear && !selected.Enabled ||
            allDisplayOff && (selected.Action != ActionKind.MonitorOff || through == null || clear))
            return new(state.Rules, 0, []);
        var changed = state.Rules.ToArray();
        var after = After(snapshot, now);
        List<Occurrence> skipped = [];
        int count = 0;
        for (int i = 0; i < changed.Length; i++)
        {
            var r = changed[i];
            if (allDisplayOff ? !r.Calendar || !r.Enabled || r.Action != ActionKind.MonitorOff : r.Id != id) continue;
            if (clear)
            {
                if (r.SkipUntil == null || r.SkipUntil <= now) continue;
                changed[i] = r with { SkipUntil = null, Delay = null };
            }
            else
            {
                var next = Planner.Available(snapshot, r, after, zone).FirstOrDefault();
                if (next.Rule == null || next.Due > through) continue;
                var until = through ?? next.Due;
                changed[i] = r with { SkipUntil = until, Delay = null };
                skipped.Add(next);
            }
            count++;
        }
        return new(changed, count, [.. skipped.OrderBy(o => o.Due).ThenBy(o => o.Rule.Id)]);
    }

    /// <summary>Uses the same snapshot as Create for the examples, run count and first run after the skip.</summary>
    public SkipPreview Preview(Snapshot snapshot, TimeZoneInfo zone, DateTimeOffset? through = null)
    {
        var summary = SkipPreview.Create(this, snapshot.Now, zone, through);
        if (Skipped.Length == 0 || snapshot.ClaimedSlots is not { Length: > 0 } && After(snapshot, snapshot.Now) == snapshot.Now)
            return summary;

        var end = through ?? Skipped[^1].Due;
        int runs = summary.Runs;
        List<Occurrence> first = [], next = [];
        foreach (var (rule, due, _) in Skipped)
        {
            first.AddRange(Planner.Available(snapshot, rule, due.AddTicks(-1), zone, SkipPreview.Shown).TakeWhile(o => o.Due <= end));
            next.AddRange(Planner.Available(snapshot, rule, end, zone));
            // The arithmetic count already starts at the first available run. Subtract only later claims
            // still on this calendar, without walking every date of a multi-year skip.
            if (due == end || snapshot.ClaimedSlots?.FirstOrDefault(c => c.Id == rule.Id) is not { } claim) continue;
            var days = claim.Time == null || claim.Time == rule.Time ? claim.Days :
                (claim.Other ?? []).Where(s => s == CalendarClaims.Slot((int)(s / 86400), rule.Time)).Select(s => (int)(s / 86400));
            foreach (int day in days.Distinct())
                if (Planner.Resolve(DateOnly.FromDayNumber(day), rule.Time, zone) is { } at && at > due && at <= end &&
                    Planner.Next(rule, at.AddTicks(-1), zone).FirstOrDefault().Due == at) runs--;
        }
        static IOrderedEnumerable<Occurrence> Ordered(List<Occurrence> all) => all.OrderBy(o => o.Due).ThenBy(o => o.Rule.Id);
        return summary with { Runs = runs, First = [.. Ordered(first).Take(SkipPreview.Shown)],
            Next = Ordered(next).Cast<Occurrence?>().FirstOrDefault() };
    }
}
