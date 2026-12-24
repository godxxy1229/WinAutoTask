namespace WinAutoTask.Core;

/// <summary>
/// What a direct resume would allow next. It reads the schedules only and never runs anything.
/// Exception dates, skips and slots that passed while paused are excluded, because resuming never runs missed slots.
/// Condition-based schedules have no predictable time, so they are only counted.
/// </summary>
public sealed record ResumePreview(Occurrence? First, Occurrence[] Power, int Conditional)
{
    /// <summary>Schedules for one screen that stay held after resuming because the screen is not approved on this PC.</summary>
    public Schedule[] Held { get; init; } = [];
    /// <summary>Schedules that are skipped if the PC is locked at their time. Held schedules are not repeated here.</summary>
    public Schedule[] SkippedWhileLocked { get; init; } = [];
    /// <summary>Schedules that turn screens off with no enabled schedule that turns the same target on afterwards.</summary>
    public Schedule[] NoWayOn { get; init; } = [];

    /// <summary>Power actions due this soon after resuming are listed separately from the first run.</summary>
    public static readonly TimeSpan PowerWindow = TimeSpan.FromMinutes(10);

    /// <param name="notBefore">Start of execution after a service start delay. Slots before it are skipped by the service.</param>
    public static ResumePreview Create(IEnumerable<Schedule> rules, DateTimeOffset now, TimeZoneInfo zone, DateTimeOffset? notBefore = null)
    {
        var active = rules.Where(r => r.Enabled).ToArray();
        var after = notBefore is { } ready && ready > now ? ready.AddTicks(-1) : now;
        var first = active.SelectMany(r => Planner.Next(r, after, zone)).OrderBy(o => o.Due).ThenBy(o => o.Rule.Id)
            .Cast<Occurrence?>().FirstOrDefault();
        var power = Planner.Range(active.Where(r => r.Power), after, now + PowerWindow, zone, 20).ToArray();
        return new(first, power, active.Count(r => !r.Calendar));
    }

    /// <summary>The same preview with what would still stop a run. Only enabled schedules that can run again are listed.</summary>
    public static ResumePreview Of(Snapshot view, TimeZoneInfo zone)
    {
        var ready = view.Started.AddSeconds(view.Data.Settings.StartWait);
        var after = ready > view.Now ? ready : view.Now;
        string[] approvals = view.Data.VerifiedDisplays;
        List<Schedule> held = [], locked = [], noWayOn = [];
        foreach (var rule in view.Data.Rules)
        {
            if (!rule.Enabled || rule.Calendar && !Planner.Next(rule, after, zone).Any()) continue;
            if (Readiness.Of(rule, view) == RunBlock.Screen) { held.Add(rule); continue; }
            // Simulation controls no device and is never locked. A read-only view hides the approvals.
            if (!view.Demo && view.CanEdit && DisplayReadiness.SkipsWhileLocked(rule, approvals, view.DisplayId)) locked.Add(rule);
            if (DisplayReadiness.Check(rule, view.Data.Rules, approvals, [], view.DisplayId, after, zone).NoWayOn) noWayOn.Add(rule);
        }
        return Create(view.Data.Rules, view.Now, zone, ready) with
            { Held = [.. held], SkippedWhileLocked = [.. locked], NoWayOn = [.. noWayOn] };
    }

    static (Guid, string, DateTimeOffset) Slot(Occurrence o) => (o.Rule.Id, o.Key, o.Due);
    static bool SameRules(Schedule[] a, Schedule[] b) => a.Select(r => r.Id).SequenceEqual(b.Select(r => r.Id));

    /// <summary>True when the next run and every list are unchanged. A change means the user must confirm again.</summary>
    public bool Same(ResumePreview other) =>
        Conditional == other.Conditional &&
        (First is { } a ? other.First is { } b && Slot(a) == Slot(b) && a.Rule == b.Rule : other.First == null) &&
        Power.Select(Slot).SequenceEqual(other.Power.Select(Slot)) &&
        SameRules(Held, other.Held) && SameRules(SkippedWhileLocked, other.SkippedWhileLocked) && SameRules(NoWayOn, other.NoWayOn);
}
