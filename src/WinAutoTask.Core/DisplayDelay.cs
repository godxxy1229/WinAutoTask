using System.Text.Json.Serialization;

namespace WinAutoTask.Core;

/// <summary>
/// Origin of a skip that the Home delay set. Until is the end time it applied and Previous a skip that was still running before.
/// Revision is the schedule revision that the save creates. Any later edit raises the revision, so the mark stops matching
/// and a cancel leaves that schedule alone.
/// </summary>
public sealed record DelayMark(DateTimeOffset Until, int Revision,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? Previous = null);

/// <summary>
/// Postpones only the display-off runs of enabled calendar schedules up to an end time within 24 hours.
/// Display-on, hotkey and every other action keep running, and nothing new runs at the end time.
/// The result is saved as ordinary temporary skips with a mark, so a cancel puts back only what the delay changed.
/// </summary>
public sealed record DisplayDelay(Schedule[] Rules, int Changed, Occurrence[] Skipped, Occurrence? Following)
{
    /// <summary>Distinct run times. Two schedules due at the same instant turn the displays off once.</summary>
    public DateTimeOffset[] Times => [.. Skipped.Select(o => o.Due).Distinct()];
    /// <summary>The same save as a list skip. Skipped is ordered, so its first run is the save deadline.</summary>
    public SkipPlan AsSkip() => new(Rules, Changed, Skipped);

    static bool Target(Schedule r) => r is { Enabled: true, Calendar: true, Action: ActionKind.MonitorOff };
    static bool Held(Schedule r, DateTimeOffset now) => Target(r) && r.SkipUntil > now;

    /// <summary>True while the running skip is exactly the one that the Home delay saved.</summary>
    public static bool Owned(Schedule r, DateTimeOffset now) =>
        Held(r, now) && r.Delay is { } mark && mark.Revision == r.Revision && mark.Until == r.SkipUntil;

    // The schedule as it was before the delay. A previous skip that has ended meanwhile is not restored.
    static Schedule Before(Schedule r, DateTimeOffset now) =>
        r with { SkipUntil = r.Delay is { Previous: { } previous } && previous > now ? previous : null, Delay = null };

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

    /// <summary>
    /// Display-off runs that would still happen before the next local midnight. A run at midnight belongs to the next day.
    /// </summary>
    public static Occurrence[] Today(State state, DateTimeOffset now, TimeZoneInfo zone)
    {
        if (From(state, now) is not { } from) return [];
        var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime).AddDays(1);
        var midnight = Planner.Resolve(day, TimeOnly.MinValue, zone) ?? Planner.Resolve(day, new TimeOnly(1, 0), zone) ?? now.AddDays(1);
        return [.. Planner.Range(state.Rules.Where(Target), from, midnight, zone, 4).Where(o => o.Due < midnight)];
    }

    /// <summary>Schedules that the Home delay still postpones and that nobody has edited since.</summary>
    public static Schedule[] Active(State state, DateTimeOffset now) => [.. state.Rules.Where(r => Owned(r, now))];

    /// <summary>Other running display-off skips. They were set per schedule, edited later or saved by a version without marks.</summary>
    public static Schedule[] Others(State state, DateTimeOffset now) =>
        [.. state.Rules.Where(r => Held(r, now) && !Owned(r, now))];

    /// <summary>
    /// Others that an earlier Home delay could have set, because a delay never lasts longer than 24 hours.
    /// Their origin is unknown, so the operator chooses which of them to cancel.
    /// </summary>
    public static Schedule[] Unknown(State state, DateTimeOffset now) =>
        [.. Others(state, now).Where(r => r.SkipUntil <= now.AddDays(1))];

    /// <summary>
    /// Skips every display-off run after now through <paramref name="through"/>. A longer skip that was set separately is kept.
    /// A second call replaces the end time of the running delay, so it can also be shortened.
    /// </summary>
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
            bool own = Owned(r, now);
            var start = own ? Before(r, now) : r;
            // The planner starts after an existing skip, so a later separate skip yields no run here and stays as it is.
            var runs = Planner.Next(start, from, zone, 8).TakeWhile(o => o.Due <= through).ToArray();
            if (runs.Length > 0)
            {
                skipped.AddRange(runs);
                if (own && r.SkipUntil == through) continue;
                rules[i] = start with { SkipUntil = through,
                    Delay = new(through, r.Revision + 1, start.SkipUntil > now ? start.SkipUntil : null) };
            }
            // An earlier end time gives back a run that the delay was holding.
            else if (own && Planner.Next(start, from, zone).Any(o => o.Due <= r.SkipUntil)) rules[i] = start;
            else continue;
            changed++;
        }
        // Nothing to postpone up to this time. Giving runs back without postponing any is a cancel, which is a separate choice.
        if (skipped.Count == 0) (rules, changed) = (state.Rules, 0);
        var after = through > from ? through : from;
        Occurrence? following = rules.Where(Target).Select(r => Planner.Next(r, after, zone).FirstOrDefault())
            .Where(o => o.Rule != null).OrderBy(o => o.Due).ThenBy(o => o.Rule.Id).Cast<Occurrence?>().FirstOrDefault();
        return new(rules, changed, [.. skipped.OrderBy(o => o.Due).ThenBy(o => o.Rule.Id)], following);
    }

    /// <summary>
    /// Puts back the skip that each unedited schedule had before the delay. Other skips stay unless their ID is in
    /// <paramref name="others"/>. Runs that already passed are not made up.
    /// </summary>
    public static SkipPlan Cancel(State state, DateTimeOffset now, IReadOnlyCollection<Guid>? others = null)
    {
        var rules = state.Rules.ToArray();
        int changed = 0;
        for (int i = 0; i < rules.Length; i++)
        {
            var r = rules[i];
            if (Owned(r, now)) rules[i] = Before(r, now);
            else if (others?.Contains(r.Id) == true && Held(r, now)) rules[i] = r with { SkipUntil = null, Delay = null };
            else continue;
            changed++;
        }
        return new(rules, changed, []);
    }

    /// <summary>True when an edit changed nothing but a temporary skip, so work already in progress stays valid.</summary>
    public static bool SameWork(Schedule before, Schedule after) => after == before || before.Calendar &&
        after == (before with { SkipUntil = after.SkipUntil, Delay = after.Delay, Revision = after.Revision });

    /// <summary>
    /// The record that an undo saves in place of <paramref name="current"/>. The save gives it a new revision, so a mark that
    /// was valid moves along with it and one that was not is dropped. Current is null for a deleted schedule.
    /// </summary>
    public static Schedule Revert(Schedule earlier, Schedule? current)
    {
        if (earlier == current || earlier.Delay is not { } mark) return earlier;
        return earlier with { Delay = mark.Revision == earlier.Revision
            ? mark with { Revision = current == null ? 1 : current.Revision + 1 } : null };
    }
}
