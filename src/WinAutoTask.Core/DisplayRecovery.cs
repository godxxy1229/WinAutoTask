namespace WinAutoTask.Core;

public enum DisplayImpactKind { Scheduled, NoOn, Delayed, Missing, FirstMoved, History, Limit, Conditional }

/// <summary>Calendar predictions only. A null Off means the first ON moved independently of any future OFF.</summary>
public sealed record DisplayImpact(string? Display, DateTimeOffset? Off, DateTimeOffset? Before,
    DateTimeOffset? After, DisplayImpactKind Kind)
{
    public bool Unverified => Kind is DisplayImpactKind.Limit or DisplayImpactKind.History;
    public bool Loss => Kind is DisplayImpactKind.Delayed or DisplayImpactKind.Missing;
    public DateTimeOffset? PreviousOff { get; init; }
    public TimeSpan? PreviousGap => Before - (PreviousOff ?? Off);
    public TimeSpan? Gap => After - Off;
}

/// <summary>One bounded comparison per preview. Never keep this object on a timer or across reviews.</summary>
public sealed class DisplayRecovery
{
    public const int OffLimit = 128, WorkLimit = 4096;
    readonly DateTimeOffset from;
    readonly TimeZoneInfo zone;
    readonly Snapshot? view;
    readonly bool fixedOffset;
    readonly ILookup<string?, Schedule> active;
    readonly Dictionary<(Schedule, TimeOnly), DateTimeOffset?> joins = [];
    int remaining = WorkLimit;

    internal DisplayRecovery(IEnumerable<Schedule> proposed, DateTimeOffset from, TimeZoneInfo zone, Snapshot? view)
    {
        this.from = from;
        this.zone = zone;
        this.view = view;
        fixedOffset = !zone.SupportsDaylightSavingTime ||
            !zone.GetAdjustmentRules().Any(r => r.DateEnd >= TimeZoneInfo.ConvertTime(from, zone).Date);
        active = proposed.Where(Automatic).ToLookup(r => r.Display);
    }

    static bool Automatic(Schedule r) => r is { Enabled: true, Calendar: true, Action: ActionKind.MonitorOn };
    DateTimeOffset? Next(Schedule rule, DateTimeOffset after) =>
        Planner.Available(view, rule, after, zone).Select(o => (DateTimeOffset?)o.Due).FirstOrDefault();

    // An identical wall time and a superset of the days cover the tail, even across a clock change.
    // Do not join across a later exception, temporary skip or claimed slot.
    DateTimeOffset? Join(Schedule lost, TimeOnly offTime)
    {
        if (joins.TryGetValue((lost, offTime), out var cached)) return cached;
        DateTimeOffset? best = null;
        var candidates = active[lost.Display];
        if ((remaining -= candidates.Count()) < 0) return null;
        foreach (var on in candidates)
        {
            // An earlier replacement can cover the same dates unless an OFF can
            // fall between the two times, or the earlier wall time can disappear.
            if (on.Time > lost.Time || on.Time < lost.Time && (!fixedOffset ||
                    offTime >= on.Time && offTime < lost.Time) ||
                on.Trigger != lost.Trigger || on.OnlyDates != lost.OnlyDates ||
                on.OnlyDates && on.Dates != lost.Dates ||
                on.Trigger == Trigger.Once && on.Start != lost.Start ||
                on.Trigger == Trigger.Weekly && (lost.Days & on.Days) != lost.Days ||
                on.Trigger == Trigger.EveryNDays && (lost.Interval % on.Interval != 0 ||
                    (lost.Start.DayNumber - on.Start.DayNumber) % on.Interval != 0)) continue;
            var after = from;
            if (!on.OnlyDates && on.Dates != lost.Dates)
                foreach (var day in DateRules.Listed(on.Dates))
                    if (!DateRules.Contains(lost.Dates, day) && Planner.Resolve(day, on.Time, zone) is { } at && at > after)
                        after = at;
            if ((on.Id != lost.Id || on.Time != lost.Time) &&
                view?.ClaimedSlots?.FirstOrDefault(c => c.Id == on.Id) is { } claims)
            {
                bool sameTime = (claims.Time ?? view.Data.Rules.FirstOrDefault(r => r.Id == on.Id)?.Time) == on.Time;
                int last = sameTime ? claims.Days.LastOrDefault() : (int)((claims.Other?.LastOrDefault() ?? 0) / 86400);
                if (last > 0)
                {
                    if (last > DateOnly.MaxValue.DayNumber || Planner.Resolve(DateOnly.FromDayNumber(last), on.Time, zone) is not { } at) continue;
                    if (at > after) after = at;
                }
            }
            if (Next(on, after) is { } join && (best == null || join < best)) best = join;
        }
        return joins[(lost, offTime)] = best;
    }

    // A lost ON matters only if no ON remains on exactly this target in (OFF, lost ON].
    // Probe all losses together, so the first failure is independent of file order.
    internal DisplayImpact? Inspect(Schedule off, Schedule[] lost)
    {
        if (lost.Length == 0) return null;
        var ons = active[off.Display].ToArray();
        if (Planner.Incomplete(view, off) || lost.Any(r => Planner.Incomplete(view, r)) ||
            ons.Any(r => Planner.Incomplete(view, r)))
            return new(off.Display, null, null, null, DisplayImpactKind.History);
        if (!off.Calendar) return new(off.Display, null, null, null, DisplayImpactKind.Conditional);
        int count = 0;
        foreach (var slot in Planner.Available(view, off, from, zone, OffLimit + 1))
        {
            var due = slot.Due;
            if ((remaining -= 1 + lost.Length) < 0) return new(off.Display, due, null, null, DisplayImpactKind.Limit);
            DateTimeOffset? expected = null;
            foreach (var prior in lost)
            {
                var join = Join(prior, off.Time);
                if (remaining < 0) return new(off.Display, due, null, null, DisplayImpactKind.Limit);
                if (due >= join) continue;
                if (Next(prior, due) is not { } at || at >= join) continue;
                if (expected == null || at < expected) expected = at;
            }
            if (expected == null) break;
            if (++count > OffLimit || (remaining -= ons.Length) < 0)
                return new(off.Display, due, expected, null, DisplayImpactKind.Limit);
            var actual = ons.Select(on => Next(on, due)).Min();
            if (actual > expected || actual == null)
                return new(off.Display, due, expected, actual, actual == null ? DisplayImpactKind.Missing : DisplayImpactKind.Delayed);
        }
        return null;
    }

    // Moving an OFF later can cross an ON on only some weekdays. Compare the
    // two real slots on the same local date, ignoring skipped and claimed slots.
    DisplayImpact? CrossedOpening(Schedule prior, Schedule draft)
    {
        if (draft.Time <= prior.Time || prior.Display != draft.Display) return null;
        var between = active[draft.Display].Where(r => r.Time > prior.Time && r.Time <= draft.Time &&
            Planner.Overlap(r, draft with { Time = r.Time }) && Planner.Overlap(r, prior with { Time = r.Time })).ToArray();
        if (between.Length == 0) return null;
        int count = 0;
        foreach (var slot in Planner.Available(view, draft, from, zone, OffLimit + 1))
        {
            var due = slot.Due;
            var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(due, zone).Date);
            if (++count > OffLimit || (remaining -= 2 + between.Length) < 0)
                return new(draft.Display, due, null, null, DisplayImpactKind.Limit);
            if (Planner.Resolve(day, prior.Time, zone) is not { } old || old <= from) continue;
            var expected = between.Select(r => Next(r, old)).Min();
            if (expected == null) break;
            if (expected > due || Next(prior, old.AddTicks(-1)) != old) continue;
            var actual = active[draft.Display].Select(r => Next(r, due)).Min();
            return new(draft.Display, due, expected, actual,
                actual == null ? DisplayImpactKind.Missing : DisplayImpactKind.Delayed) { PreviousOff = old };
        }
        return null;
    }

    /// <summary>Compare the actual draft, including an OFF moved past its old wake-up time.</summary>
    public static DisplayImpact[] ForEdit(State state, Schedule draft, DateTimeOffset now, TimeZoneInfo zone,
        Snapshot? basis = null, DateTimeOffset? notBefore = null)
    {
        var prior = state.Rules.FirstOrDefault(r => r.Id == draft.Id);
        if (prior?.Monitor != true && !draft.Monitor) return [];
        Schedule[] proposed = [.. state.Rules.Where(r => r.Id != draft.Id), draft];
        Guid? focus = draft is { Enabled: true, Action: ActionKind.MonitorOff } ? draft.Id : null;
        var changes = Compare(state, proposed, now, zone, basis, notBefore, focus);
        if (prior is not { Enabled: true, Calendar: true, Action: ActionKind.MonitorOff } ||
            draft is not { Enabled: true, Calendar: true, Action: ActionKind.MonitorOff } ||
            prior.Time == draft.Time && prior.Display == draft.Display || changes.Any(c => c.Unverified)) return changes;
        var from = ResumePreview.CalendarAfter(state, now, notBefore ?? basis?.Started.AddSeconds(state.Settings.StartWait));
        var before = Planner.Available(basis, prior, from, zone).FirstOrDefault();
        var after = Planner.Available(basis, draft, from, zone).FirstOrDefault();
        if (before.Rule == null || after.Rule == null) return changes;
        var oldPlan = DisplayOnPlan.After(prior, before.Due, state.Rules, zone, basis);
        var plan = DisplayOnPlan.After(draft, after.Due, proposed, zone, basis);
        var kind = oldPlan.Incomplete || plan.Incomplete ? DisplayImpactKind.History :
            plan.Automatic == null ? oldPlan.Automatic != null ? DisplayImpactKind.Missing : DisplayImpactKind.NoOn :
            plan.Automatic > oldPlan.Automatic ? DisplayImpactKind.Delayed : DisplayImpactKind.Scheduled;
        if (kind == DisplayImpactKind.Scheduled)
        {
            var review = new DisplayRecovery(proposed, from, zone, basis);
            if (review.CrossedOpening(prior, draft) is { } crossed) return [crossed];
            if (draft.Display != prior.Display && draft.Time == prior.Time)
            {
                // Old times are expectations only. All actual candidates use the new display.
                var expected = state.Rules.Where(r => Automatic(r) && r.Display == prior.Display)
                    .Select(r => r with { Display = draft.Display }).ToArray();
                if (review.Inspect(draft, expected) is { } risk) return [risk];
            }
        }
        return [new(draft.Display, after.Due, oldPlan.Automatic, plan.Automatic, kind) { PreviousOff = before.Due }];
    }

    /// <summary>Compare an edit or a day off against the same snapshot and resume boundary.</summary>
    public static DisplayImpact[] Compare(State state, Schedule[] proposed, DateTimeOffset now, TimeZoneInfo zone,
        Snapshot? basis = null, DateTimeOffset? notBefore = null, Guid? focusOff = null)
    {
        var from = ResumePreview.CalendarAfter(state, now, notBefore ?? basis?.Started.AddSeconds(state.Settings.StartWait));
        var check = new DisplayRecovery(proposed, from, zone, basis);
        var changed = state.Rules.Except(proposed).Where(Automatic).ToLookup(r => r.Display);
        var edits = proposed.Except(state.Rules).Where(r => r.Enabled && r.Monitor).ToArray();
        var affected = changed.Select(g => g.Key).Concat(edits.Select(r => r.Display)).ToHashSet();
        var focus = focusOff != null ? proposed.FirstOrDefault(r => r.Id == focusOff) :
            edits is [{ Action: ActionKind.MonitorOff } single] ? single : null;
        if (focus != null) affected.Add(focus.Display);
        List<DisplayImpact> result = [];
        foreach (var target in affected)
        {
            var old = state.Rules.Where(r => Automatic(r) && r.Display == target).ToArray();
            var ons = check.active[target].ToArray();
            var lost = changed[target].ToArray();
            if (old.Concat(ons).Any(r => Planner.Incomplete(basis, r)))
            {
                result.Add(new(target, null, null, null, DisplayImpactKind.History));
                continue;
            }
            DateTimeOffset? First(Schedule[] rules, DateTimeOffset after) => rules.Select(r => check.Next(r, after)).Min();
            var before = First(old, from);
            var after = First(ons, from);
            DisplayImpact? example = null;
            int start = result.Count;
            foreach (var off in proposed.Where(r => r is { Enabled: true, Action: ActionKind.MonitorOff } && r.Display == target))
            {
                // Changes to an ON still affect every surviving OFF. A draft OFF
                // needs its own example even when another OFF happens sooner.
                bool other = focus != null && focus.Display == target && focus.Id != off.Id;
                if (other && lost.Length == 0) continue;
                if (check.Inspect(off, lost) is { } risk)
                {
                    result.Add(risk);
                    continue;
                }
                if (other || !off.Calendar) continue;
                if (Planner.Incomplete(basis, off))
                {
                    result.Add(new(target, null, null, null, DisplayImpactKind.History));
                    continue;
                }
                if (check.Next(off, from) is not { } at || at >= example?.Off) continue;
                var next = First(ons, at);
                example = new(target, at, First(old, at), next, next == null ? DisplayImpactKind.NoOn : DisplayImpactKind.Scheduled);
            }
            // A preceding OFF can already have passed. Do not infer the physical state from it.
            if (before != null && (after == null || after > before) &&
                !result.Skip(start).Any(r => r.Before == before && r.Loss))
                result.Add(new(target, null, before, after, DisplayImpactKind.FirstMoved));
            if (result.Count == start && example != null) result.Add(example);
        }
        return [.. result.Distinct().OrderByDescending(r => r.Loss).ThenByDescending(r => r.Unverified)
            .ThenBy(r => r.Off ?? r.Before).ThenBy(r => r.Display, StringComparer.Ordinal)];
    }
}
