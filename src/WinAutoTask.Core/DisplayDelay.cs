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
    static bool CanDelay(Schedule r, Snapshot? view) =>
        Target(r) && (view == null || Readiness.Of(r, view) != RunBlock.Screen);
    static bool Held(Schedule r, DateTimeOffset now) => Target(r) && r.SkipUntil > now;

    /// <summary>True while the running skip is exactly the one that the Home delay saved.</summary>
    public static bool Owned(Schedule r, DateTimeOffset now) =>
        Held(r, now) && r.Delay is { } mark && mark.Revision == r.Revision && mark.Until == r.SkipUntil;

    // The schedule as it was before the delay. A previous skip that has ended meanwhile is not restored.
    static Schedule Before(Schedule r, DateTimeOffset now) =>
        r with { SkipUntil = r.Delay is { Previous: { } previous } && previous > now ? previous : null, Delay = null };

    /// <summary>When runs can happen at all. Null while paused until a manual resume.</summary>
    static DateTimeOffset? From(State state, DateTimeOffset now, Snapshot? view)
    {
        if (state.Paused && state.Until == null) return null;
        return SkipPlan.After(view, state.Paused && state.Until > now ? state.Until.Value : now);
    }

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
    public static Occurrence[] Today(Snapshot snapshot, TimeZoneInfo zone) =>
        Today(snapshot.Data, snapshot.Now, zone, snapshot);

    public static Occurrence[] Today(State state, DateTimeOffset now, TimeZoneInfo zone) =>
        Today(state, now, zone, null);

    static Occurrence[] Today(State state, DateTimeOffset now, TimeZoneInfo zone, Snapshot? view)
    {
        if (From(state, now, view) is not { } from) return [];
        var today = TimeZoneInfo.ConvertTime(now, zone).Date;
        // Each rule has at most one slot per local date, even across a repeated hour.
        return [.. state.Rules.Where(r => CanDelay(r, view)).SelectMany(r => Planner.Available(view, r, from, zone))
            .Where(o => TimeZoneInfo.ConvertTime(o.Due, zone).Date == today).OrderBy(o => o.Due).ThenBy(o => o.Rule.Id)];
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
    public static DisplayDelay Create(Snapshot snapshot, DateTimeOffset through, TimeZoneInfo zone) =>
        Create(snapshot.Data, snapshot.Now, through, zone, snapshot);

    public static DisplayDelay Create(State state, DateTimeOffset now, DateTimeOffset through, TimeZoneInfo zone) =>
        Create(state, now, through, zone, null);

    static DisplayDelay Create(State state, DateTimeOffset now, DateTimeOffset through, TimeZoneInfo zone, Snapshot? view)
    {
        if (From(state, now, view) is not { } from || through <= now || through > now.AddDays(1))
            return new(state.Rules, 0, [], null);
        var rules = state.Rules.ToArray();
        List<Occurrence> skipped = [];
        int changed = 0;
        for (int i = 0; i < rules.Length; i++)
        {
            var r = rules[i];
            if (!CanDelay(r, view)) continue;
            bool own = Owned(r, now);
            var start = own ? Before(r, now) : r;
            // The planner starts after an existing skip, so a later separate skip yields no run here and stays as it is.
            var runs = Planner.Available(view, start, from, zone, 8).TakeWhile(o => o.Due <= through).ToArray();
            if (runs.Length > 0)
            {
                skipped.AddRange(runs);
                if (own && r.SkipUntil == through) continue;
                rules[i] = start with { SkipUntil = through,
                    Delay = new(through, r.Revision + 1, start.SkipUntil > now ? start.SkipUntil : null) };
            }
            // An earlier end time gives back a run that the delay was holding.
            else if (own && Planner.Available(view, start, from, zone).Any(o => o.Due <= r.SkipUntil)) rules[i] = start;
            else continue;
            changed++;
        }
        // Nothing to postpone up to this time. Giving runs back without postponing any is a cancel, which is a separate choice.
        if (skipped.Count == 0) (rules, changed) = (state.Rules, 0);
        var after = through > from ? through : from;
        Occurrence? following = rules.Where(r => CanDelay(r, view)).SelectMany(r => Planner.Available(view, r, after, zone))
            .OrderBy(o => o.Due).ThenBy(o => o.Rule.Id).Cast<Occurrence?>().FirstOrDefault();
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

    /// <summary>Keep the reviewed set intact. A late confirmation must never silently target only the remaining runs.</summary>
    public static Request? Confirm(Snapshot shown, Snapshot current, TimeZoneInfo zone,
        DateTimeOffset? through, IReadOnlyCollection<Guid>? cancel = null)
    {
        if (current.Data.Version != shown.Data.Version || current.Started != shown.Started || current.Now < shown.Now ||
            current.ClockHold || current.DataUnavailable || current.Diagnostics?.Mode is not (null or "Normal")) return null;

        SkipPlan plan, latest;
        if (through is { } end && cancel == null)
        {
            var delay = Create(shown, end, zone);
            var fresh = Create(current, end, zone);
            if (delay.Following != fresh.Following) return null;
            plan = delay.AsSkip();
            latest = fresh.AsSkip();
        }
        else if (through == null && cancel != null)
        {
            plan = Cancel(shown.Data, shown.Now, cancel);
            latest = Cancel(current.Data, current.Now, cancel);
        }
        else return null;
        if (plan.Changed == 0 || plan.Changed != latest.Changed || !plan.Rules.SequenceEqual(latest.Rules) ||
            !plan.Skipped.SequenceEqual(latest.Skipped)) return null;

        // Cancelling or shortening can give a run back. Cover that run and the old expiry with the
        // same inclusive service deadline as a new skip, even if the write waits for storage.
        DateTimeOffset? deadline = plan.Skipped.Length == 0 ? null : plan.Skipped[0].Due;
        for (int i = 0; i < plan.Rules.Length; i++)
        {
            var rule = plan.Rules[i];
            if (shown.Data.Rules[i].SkipUntil is not { } old || old <= shown.Now || rule.SkipUntil >= old) continue;
            var restored = SkipPlan.Next(shown, rule, zone);
            if (restored != SkipPlan.Next(current, rule, zone)) return null;
            var limit = restored is { } run && run.Due < old ? run.Due : old;
            if (deadline == null || limit < deadline) deadline = limit;
        }
        return deadline > current.Now
            ? new(Operation.Save) { Version = shown.Data.Version, Rules = plan.Rules, Until = deadline } : null;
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
