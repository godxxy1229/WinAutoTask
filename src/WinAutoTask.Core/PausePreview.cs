namespace WinAutoTask.Core;

/// <summary>
/// Runs a pause would leave out. A run at the exact end is included because the service resumes after it.
/// Excluded dates, skipped runs and runs inside the start delay are left out because they would not run anyway.
/// Condition-based schedules have no predictable time, so they are only counted.
/// </summary>
public sealed record PausePreview(Occurrence[] Runs, int Conditional)
{
    /// <summary>A pause without an end lists this much ahead.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromHours(24);

    public static PausePreview Create(Snapshot view, DateTimeOffset now, DateTimeOffset? until, TimeZoneInfo zone)
    {
        var rules = view.Data.Rules.Where(r => r.Enabled && Readiness.Eligible(r, view)).ToArray();
        var ready = view.Started.AddSeconds(view.Data.Settings.StartWait);
        var after = ready > now ? ready.AddTicks(-1) : now;
        var through = until ?? now + Window;
        var times = rules.SelectMany(r => Planner.Available(view, r, after, zone, 400).TakeWhile(o => o.Due <= through))
            .OrderBy(o => o.Due).ThenBy(o => o.Rule.Id);
        return new([.. times], rules.Count(r => !r.Calendar));
    }
}

/// <summary>What turning the same schedules on again would not restore after they are turned off together.</summary>
/// <param name="AlreadyOff">Schedules that are off now and would be turned on with the others.</param>
/// <param name="Review">Schedules that are on now and would stay off until each one is confirmed in the editor.</param>
public sealed record TurnOffImpact(int AlreadyOff, int Review)
{
    public bool Lossy => AlreadyOff > 0 || Review > 0;
    public static TurnOffImpact Create(IEnumerable<Schedule> scope)
    {
        int off = 0, review = 0;
        foreach (var rule in scope)
        {
            bool quick = ScheduleChanges.CanQuickEnable(rule);
            if (!rule.Enabled && quick) off++;
            else if (rule.Enabled && !quick) review++;
        }
        return new(off, review);
    }
}
