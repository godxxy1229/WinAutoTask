namespace WinAutoTask.Core;

/// <summary>
/// Postpones only the display-off runs of enabled calendar schedules up to an end time within 24 hours.
/// Display-on, hotkey and every other action keep running, and nothing new runs at the end time.
/// The result is saved as ordinary temporary skips, so undo and the per-schedule skip cancel still apply.
/// </summary>
public sealed record DisplayDelay(Schedule[] Rules, int Changed, Occurrence[] Skipped, Occurrence? Following)
{
    /// <summary>Distinct run times. Two schedules due at the same instant turn the displays off once.</summary>
    public DateTimeOffset[] Times => [.. Skipped.Select(o => o.Due).Distinct()];
    /// <summary>The same save as a list skip. Skipped is ordered, so its first run is the save deadline.</summary>
    public SkipPlan AsSkip() => new(Rules, Changed, Skipped);

    static bool Target(Schedule r) => r is { Enabled: true, Calendar: true, Action: ActionKind.MonitorOff };

    /// <summary>When runs can happen at all. Null while paused until a manual resume.</summary>
    static DateTimeOffset? From(State state, DateTimeOffset now) =>
        !state.Paused ? now : state.Until is { } end ? end > now ? end : now : null;

    /// <summary>The next instant of a wall-clock time after now, within 24 hours. A time in a DST gap has none.</summary>
    public static DateTimeOffset? EndAt(TimeOnly end, DateTimeOffset now, TimeZoneInfo zone)
    {
        var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
        for (int i = 0; i < 3; i++)
            if (Planner.Resolve(day.AddDays(i), end, zone) is { } at && at > now && at <= now.AddDays(1)) return at;
        return null;
    }

    /// <summary>Display-off runs that would still happen before the next local midnight. Empty hides the Home shortcut.</summary>
    public static Occurrence[] Today(State state, DateTimeOffset now, TimeZoneInfo zone)
    {
        if (From(state, now) is not { } from) return [];
        var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime).AddDays(1);
        var midnight = Planner.Resolve(day, TimeOnly.MinValue, zone) ?? Planner.Resolve(day, new TimeOnly(1, 0), zone) ?? now.AddDays(1);
        return [.. Planner.Range(state.Rules.Where(Target), from, midnight, zone, 4)];
    }

    /// <summary>Display-off schedules whose temporary skip is still running. The Home shortcut offers to cancel them.</summary>
    public static Schedule[] Active(State state, DateTimeOffset now) =>
        [.. state.Rules.Where(r => Target(r) && r.SkipUntil > now)];

    /// <summary>Skips every display-off run after now through <paramref name="through"/>. A longer existing skip is kept.</summary>
    public static DisplayDelay Create(State state, DateTimeOffset now, DateTimeOffset through, TimeZoneInfo zone)
    {
        if (From(state, now) is not { } from || through <= now || through > now.AddDays(1))
            return new(state.Rules, 0, [], null);
        var rules = state.Rules.ToArray();
        List<Occurrence> skipped = [];
        int changed = 0;
        for (int i = 0; i < rules.Length; i++)
        {
            var r = rules[i];
            if (!Target(r)) continue;
            // The planner starts after an existing skip, so a later skip yields no run here and stays as it is.
            var runs = Planner.Next(r, from, zone, 8).TakeWhile(o => o.Due <= through).ToArray();
            if (runs.Length == 0) continue;
            rules[i] = r with { SkipUntil = through };
            skipped.AddRange(runs);
            changed++;
        }
        var after = through > from ? through : from;
        Occurrence? following = rules.Where(Target).Select(r => Planner.Next(r, after, zone).FirstOrDefault())
            .Where(o => o.Rule != null).OrderBy(o => o.Due).ThenBy(o => o.Rule.Id).Cast<Occurrence?>().FirstOrDefault();
        return new(rules, changed, [.. skipped.OrderBy(o => o.Due).ThenBy(o => o.Rule.Id)], following);
    }

    /// <summary>Clears the running display-off skips. Runs that already passed are not made up.</summary>
    public static SkipPlan Cancel(State state, DateTimeOffset now)
    {
        var rules = state.Rules.ToArray();
        int changed = 0;
        for (int i = 0; i < rules.Length; i++)
            if (Target(rules[i]) && rules[i].SkipUntil > now) { rules[i] = rules[i] with { SkipUntil = null }; changed++; }
        return new(rules, changed, []);
    }
}
