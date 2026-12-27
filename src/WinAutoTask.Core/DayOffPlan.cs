using System.Globalization;

namespace WinAutoTask.Core;

/// <summary>How one selected schedule takes a set of days off.</summary>
public enum DayOffStatus
{
    /// <summary>Adds at least one new skipped date.</summary>
    Change,
    /// <summary>Every day is already skipped or outside the schedule.</summary>
    Unchanged,
    /// <summary>Needs consent to remove run dates, the last run or the remaining side of a display pair.</summary>
    Review,
    /// <summary>Not a calendar schedule or the date list would pass the limit.</summary>
    Blocked
}

/// <summary>
/// One selected schedule. Added are new skipped days, Already days skipped before, Outside days the schedule does not run on
/// and Removed run days taken out of an only-on-dates list.
/// </summary>
public sealed record DayOffItem(Schedule Before, Schedule After, DayOffStatus Status,
    DateOnly[] Added, DateOnly[] Already, DateOnly[] Outside, DateOnly[] Removed, string? Reason);

/// <summary>
/// Days off for several schedules at once. Pure and local. Rules is the complete list to save in one request
/// with the previewed version, so the service applies all of it or none of it. On state and unselected schedules stay as they are.
/// </summary>
public sealed record DayOffPlan(DayOffItem[] Items, Schedule[] Rules, int Applied, string? Error)
{
    /// <summary>First run this save would suppress. At that instant the preview must be reviewed again.</summary>
    public DateTimeOffset? Deadline { get; init; }
    public DisplayImpact[] Recovery { get; init; } = [];
    public bool NeedsDelayReview { get; init; }

    // A live preview checks the actual claim ledger. Consent to removing individual
    // dates does not imply consent to a longer overnight gap.
    public static DayOffPlan Create(Snapshot view, IEnumerable<Guid> ids, IEnumerable<DateOnly> days,
        TimeZoneInfo zone, bool includeReview = false, bool acceptDelay = false)
    {
        var plan = Create(view.Data, ids, days, view.Now, zone, includeReview, view);
        return plan.NeedsDelayReview && !acceptDelay ? plan with
        {
            Rules = view.Data.Rules, Applied = 0, Deadline = null,
            Error = I18n.T("휴무일을 적용하면 다음 켜기가 늦어집니다. 변경 전후를 확인하세요.")
        } : plan;
    }

    public int Count(DayOffStatus status) => Items.Count(i => i.Status == status);

    /// <summary>Consent covers the same schedules, run dates and requested range, even on days with no run.</summary>
    public bool SameReview(DayOffPlan? other)
    {
        if (other == null) return false;
        // In a review item the four date lists partition the requested days. Comparing just the
        // resulting schedule would miss a range extended over a weekend or an existing holiday.
        using var previous = other.Items.Where(i => i.Status == DayOffStatus.Review).GetEnumerator();
        bool any = false;
        foreach (var item in Items)
        {
            if (item.Status != DayOffStatus.Review) continue;
            if (!previous.MoveNext()) return false;
            var prior = previous.Current;
            if (item.Before != prior.Before || item.After != prior.After ||
                !item.Added.AsSpan().SequenceEqual(prior.Added) || !item.Removed.AsSpan().SequenceEqual(prior.Removed) ||
                !item.Already.AsSpan().SequenceEqual(prior.Already) || !item.Outside.AsSpan().SequenceEqual(prior.Outside)) return false;
            any = true;
        }
        return any && !previous.MoveNext();
    }

    static bool Runs(Schedule r, DateOnly d) => d >= r.Start && r.Trigger switch
    {
        Trigger.Once => r.Start == d,
        Trigger.Weekly => (Planner.Bit(d.DayOfWeek) & r.Days) != 0,
        Trigger.EveryNDays => r.Interval > 0 && (d.DayNumber - r.Start.DayNumber) % r.Interval == 0,
        _ => false
    };

    static string Join(IEnumerable<DateOnly> days) =>
        string.Join(",", days.Order().Select(d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)));

    /// <summary>
    /// Plans <paramref name="days"/> as days off for the selected schedules. Elapsed times count as outside.
    /// Review items are saved only with <paramref name="includeReview"/>.
    /// </summary>
    public static DayOffPlan Create(State state, IEnumerable<Guid> ids, IEnumerable<DateOnly> days,
        DateTimeOffset now, TimeZoneInfo zone, bool includeReview = false, Snapshot? basis = null)
    {
        var picked = ids.ToHashSet();
        var wanted = days.Distinct().Order().ToArray();
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
        // Once one side of a selected display pair is due, excluding the other can leave
        // the screen in the opposite state. Keep the remaining run unless explicitly reviewed.
        Schedule[] elapsed = !wanted.Contains(today) ? [] : [.. state.Rules.Where(r =>
            picked.Contains(r.Id) && r.Enabled && r.Monitor && Runs(r, today) && DateRules.Eligible(r, today) &&
            Planner.Resolve(today, r.Time, zone) is { } at && at <= now && !(r.SkipUntil >= at))];
        var rules = state.Rules.ToArray();
        List<DayOffItem> items = [];
        int applied = 0;
        DateTimeOffset? deadline = null;
        for (int i = 0; i < rules.Length; i++)
        {
            var r = rules[i];
            if (!picked.Contains(r.Id)) continue;
            var item = Plan(r, wanted, today, now, zone, out var first);
            if (elapsed.Length > 0 && item.Status == DayOffStatus.Change && r.Monitor && first is { } run &&
                DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(run, zone).Date) == today &&
                elapsed.FirstOrDefault(other => other.Action != r.Action && Planner.SameTarget(other, r)) is { } prior)
                item = item with { Status = DayOffStatus.Review,
                    Reason = I18n.T("오늘 {0} 시각은 이미 지났습니다. 이 실행도 건너뛸지 확인하세요.", prior.Label) };
            items.Add(item);
            if (item.Status == DayOffStatus.Change || item.Status == DayOffStatus.Review && includeReview)
            {
                rules[i] = item.After;
                applied++;
                if (first != null && (deadline == null || first < deadline)) deadline = first;
            }
        }
        string? error = wanted.Length == 0 ? I18n.T("날짜를 확인하세요.") :
            applied > 0 ? Validation.PreviewError(rules, state.Settings, state) : null;
        if (error != null) return new([.. items], state.Rules, 0, error);
        var plan = new DayOffPlan([.. items], rules, applied, null) { Deadline = deadline };
        if (applied == 0) return plan;
        var changes = DisplayRecovery.Compare(state, rules, now, zone, basis);
        if (changes.Length == 0) return plan;
        plan = plan with { Recovery = changes };
        bool closure = false;
        foreach (var impact in changes)
        {
            if (!impact.Loss && !impact.Unverified) continue;
            if (impact.Kind == DisplayImpactKind.Delayed && PairedClosure(impact, items, rules, zone))
            {
                closure = true;
                continue;
            }
            return plan with { Applied = 0, Rules = state.Rules, Deadline = null,
                Error = impact.Describe(zone) + "\n" + I18n.T("휴무일을 적용하지 않았습니다. 켜기 예약을 선택에서 빼거나 끄기 예약도 함께 검토하세요.") };
        }
        return plan with { NeedsDelayReview = closure };
    }

    // A closed business day may deliberately extend the preceding night. Never
    // allow the extra confirmation to excuse an OFF left running on that morning.
    static bool PairedClosure(DisplayImpact change, List<DayOffItem> items, Schedule[] rules, TimeZoneInfo zone)
    {
        var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(change.Before!.Value, zone).Date);
        if (DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(change.Off!.Value, zone).Date) >= day) return false;
        return items.Any(i => i.Before is { Enabled: true, Action: ActionKind.MonitorOff } &&
            i.Before.Display == change.Display && i.After != i.Before && rules.Contains(i.After) &&
            (i.Added.Contains(day) || i.Removed.Contains(day)));
    }

    static DayOffItem Plan(Schedule r, DateOnly[] wanted, DateOnly today, DateTimeOffset now, TimeZoneInfo zone,
        out DateTimeOffset? first)
    {
        first = null;
        if (!r.Calendar)
            return new(r, r, DayOffStatus.Blocked, [], [], [], [], I18n.T("날짜와 시각으로 실행하는 예약만 휴무일을 지정할 수 있습니다."));
        var listed = DateRules.Listed(r.Dates).ToHashSet();
        List<DateOnly> added = [], already = [], outside = [], removed = [];
        foreach (var day in wanted)
        {
            if (day < today || !Runs(r, day) || Planner.Resolve(day, r.Time, zone) is not { } due || due <= now)
                outside.Add(day);
            else if (listed.Contains(day) != r.OnlyDates)
                (r.OnlyDates ? outside : already).Add(day);
            else
            {
                (r.OnlyDates ? removed : added).Add(day);
                if (r.Enabled && !(r.SkipUntil >= due)) first ??= due;
            }
        }
        if (added.Count == 0 && removed.Count == 0)
            return new(r, r, DayOffStatus.Unchanged, [], [.. already], [.. outside], [], null);
        var next = new HashSet<DateOnly>(listed);
        if (r.OnlyDates) next.ExceptWith(removed); else next.UnionWith(added);
        if (next.Count > DateRules.Limit)
            return new(r, r, DayOffStatus.Blocked, [.. added], [.. already], [.. outside], [],
                I18n.T("날짜는 최대 {0}일까지 지정할 수 있습니다.", DateRules.Limit));
        if (r.OnlyDates && next.Count == 0)
            return new(r, r, DayOffStatus.Blocked, [], [.. already], [.. outside], [.. removed],
                I18n.T("실행할 날짜가 남지 않습니다. 개별 편집에서 확인하세요."));
        var after = r with { Dates = Join(next) };
        // A finite set of holidays cannot exhaust a recurring schedule. The only other
        // finite calendar is Once, whose sole affected occurrence was resolved above.
        string? reason = r.OnlyDates ? I18n.T("지정한 날에만 실행하는 예약에서 {0}일을 뺍니다.", removed.Count)
            : r.Trigger == Trigger.Once && first != null
                ? I18n.T("남은 실행이 없어집니다.") : null;
        return new(r, after, reason == null ? DayOffStatus.Change : DayOffStatus.Review,
            [.. added], [.. already], [.. outside], [.. removed], reason);
    }
}
