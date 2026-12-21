using System.Globalization;

namespace WinAutoTask.Core;

/// <summary>How one selected schedule takes a set of days off.</summary>
public enum DayOffStatus
{
    /// <summary>Adds at least one new skipped date.</summary>
    Change,
    /// <summary>Every day is already skipped or outside the schedule.</summary>
    Unchanged,
    /// <summary>Applied only after an explicit review. Removes run dates or the last future run.</summary>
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
    public int Count(DayOffStatus status) => Items.Count(i => i.Status == status);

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
    /// Plans <paramref name="days"/> as days off for the selected schedules. Past days count as outside.
    /// Review items are saved only with <paramref name="includeReview"/>.
    /// </summary>
    public static DayOffPlan Create(State state, IEnumerable<Guid> ids, IEnumerable<DateOnly> days,
        DateTimeOffset now, TimeZoneInfo zone, bool includeReview = false)
    {
        var picked = ids.ToHashSet();
        var wanted = days.Distinct().Order().ToArray();
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
        var rules = state.Rules.ToArray();
        List<DayOffItem> items = [];
        int applied = 0;
        for (int i = 0; i < rules.Length; i++)
        {
            var r = rules[i];
            if (!picked.Contains(r.Id)) continue;
            var item = Plan(r, wanted, today, now, zone);
            items.Add(item);
            if (item.Status == DayOffStatus.Change || item.Status == DayOffStatus.Review && includeReview)
            {
                rules[i] = item.After;
                applied++;
            }
        }
        string? error = wanted.Length == 0 ? I18n.T("날짜를 확인하세요.") : applied > 0 ? Validation.All(rules, state.Settings) : null;
        return new([.. items], error == null ? rules : state.Rules, error == null ? applied : 0, error);
    }

    static DayOffItem Plan(Schedule r, DateOnly[] wanted, DateOnly today, DateTimeOffset now, TimeZoneInfo zone)
    {
        if (!r.Calendar)
            return new(r, r, DayOffStatus.Blocked, [], [], [], [], I18n.T("날짜와 시각으로 실행하는 예약만 휴무일을 지정할 수 있습니다."));
        var listed = DateRules.Listed(r.Dates).ToHashSet();
        List<DateOnly> added = [], already = [], outside = [], removed = [];
        foreach (var day in wanted)
        {
            bool runs = day >= today && Runs(r, day);
            if (r.OnlyDates)
            {
                if (runs && listed.Contains(day)) removed.Add(day);
                else outside.Add(day);
            }
            else if (!runs) outside.Add(day);
            else if (listed.Contains(day)) already.Add(day);
            else added.Add(day);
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
        // Removing a run day or the last future run is a decision the operator makes explicitly.
        string? reason = r.OnlyDates ? I18n.T("지정한 날에만 실행하는 예약에서 {0}일을 뺍니다.", removed.Count)
            : r.Enabled && Planner.Next(r, now, zone).Any() && !Planner.Next(after, now, zone).Any()
                ? I18n.T("남은 실행이 없어집니다.") : null;
        return new(r, after, reason == null ? DayOffStatus.Change : DayOffStatus.Review,
            [.. added], [.. already], [.. outside], [.. removed], reason);
    }
}
