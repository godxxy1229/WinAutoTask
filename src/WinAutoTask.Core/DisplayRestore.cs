namespace WinAutoTask.Core;

/// <summary>Chooses the display commands that rebuild the scheduled state after a suspend or a restart.</summary>
public static class DisplayRestore
{
    /// <summary>
    /// Returns the last all-screen slot first, followed by the later slot of each single screen.
    /// An intentional skip or a one-time schedule is never replayed. It also holds back every older command that
    /// would reach the same screen, so a skipped slot for one screen holds the all-screen command before it.
    /// </summary>
    public static Occurrence[] Plan(IEnumerable<Schedule> rules, DateTimeOffset since, DateTimeOffset now, TimeZoneInfo zone)
    {
        var slots = Planner.Range(rules.Where(r => r.Monitor && r.Calendar), since, now, zone, maxPerRule: 3, includeSkips: true);
        List<Occurrence> plan = [];
        HashSet<string> decided = new(StringComparer.Ordinal);
        bool held = false;
        foreach (var instant in slots.GroupBy(o => o.Due).OrderByDescending(g => g.Key))
        {
            // At the same instant a holiday substitute takes priority over a skipped schedule.
            var planned = instant.Where(o => DateRules.Exclusion(o.Rule, o.Due, zone) == null).ToArray();
            var all = planned.LastOrDefault(o => o.Rule.Display == null);
            if (all.Rule != null)
            {
                if (!held && all.Rule.Trigger != Trigger.Once) plan.Insert(0, all);
                break;
            }
            foreach (var o in planned)
            {
                if (!decided.Add(o.Rule.Display!)) continue;
                if (o.Rule.Trigger == Trigger.Once) held = true;
                else plan.Add(o);
            }
            foreach (var o in instant)
                if (o.Rule.Display is { } screen && decided.Add(screen)) held = true;
            // A skipped all-screen slot holds everything before it.
            if (instant.Any(o => o.Rule.Display == null)) break;
        }
        return [.. plan];
    }
}
