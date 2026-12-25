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
    /// <summary>What can turn each target back on after its next display-off run.</summary>
    public (Schedule Rule, DisplayOnPlan Plan)[] DisplayOns { get; init; } = [];
    public Schedule[] NoWayOn => DisplayOns.Where(d => d.Plan.Automatic == null).Select(d => d.Rule).ToArray();

    /// <summary>Power actions due this soon after resuming are listed separately from the first run.</summary>
    public static readonly TimeSpan PowerWindow = TimeSpan.FromMinutes(10);

    // Planner.Next excludes its lower bound. Resume skips the current instant, but a future start boundary is inclusive.
    public static DateTimeOffset After(DateTimeOffset now, DateTimeOffset? notBefore) =>
        notBefore is { } ready && ready > now ? ready.AddTicks(-1) : now;

    /// <param name="notBefore">Start of execution after a service start delay. Slots before it are skipped by the service.</param>
    public static ResumePreview Create(IEnumerable<Schedule> rules, DateTimeOffset now, TimeZoneInfo zone, DateTimeOffset? notBefore = null)
    {
        var active = rules.Where(r => r.Enabled).ToArray();
        var after = After(now, notBefore);
        var first = active.SelectMany(r => Planner.Next(r, after, zone)).OrderBy(o => o.Due).ThenBy(o => o.Rule.Id)
            .Cast<Occurrence?>().FirstOrDefault();
        var power = Planner.Range(active.Where(r => r.Power), after, now + PowerWindow, zone, 20).ToArray();
        return new(first, power, active.Count(r => !r.Calendar));
    }

    /// <summary>The same preview with what would still stop a run. Only enabled schedules that can run again are listed.</summary>
    public static ResumePreview Of(Snapshot view, TimeZoneInfo zone)
    {
        var ready = view.Started.AddSeconds(view.Data.Settings.StartWait);
        var after = After(view.Now, ready);
        string[] approvals = view.Data.VerifiedDisplays;
        List<Schedule> held = [], locked = [];
        List<(Schedule, DisplayOnPlan)> displayOns = [];
        foreach (var rule in view.Data.Rules)
        {
            if (!rule.Enabled) continue;
            var next = rule.Calendar ? Planner.Next(rule, after, zone).Cast<Occurrence?>().FirstOrDefault() : null;
            if (rule.Calendar && next == null) continue;
            if (Readiness.Of(rule, view) == RunBlock.Screen) { held.Add(rule); continue; }
            // Simulation controls no device and is never locked. A read-only view hides the approvals.
            if (!view.Demo && view.CanEdit && DisplayReadiness.SkipsWhileLocked(rule, approvals, view.DisplayId)) locked.Add(rule);
            if (rule.Action == ActionKind.MonitorOff)
                displayOns.Add((rule, DisplayOnPlan.After(rule, next?.Due ?? after, view.Data.Rules, zone)));
        }
        return Create(view.Data.Rules, view.Now, zone, ready) with
            { Held = [.. held], SkippedWhileLocked = [.. locked], DisplayOns = [.. displayOns] };
    }

    static (Guid, string, DateTimeOffset) Slot(Occurrence o) => (o.Rule.Id, o.Key, o.Due);
    static bool SameRules(Schedule[] a, Schedule[] b) => a.Select(r => r.Id).SequenceEqual(b.Select(r => r.Id));

    /// <summary>True when the next run and every list are unchanged. A change means the user must confirm again.</summary>
    public bool Same(ResumePreview other) =>
        Conditional == other.Conditional &&
        (First is { } a ? other.First is { } b && Slot(a) == Slot(b) && a.Rule == b.Rule : other.First == null) &&
        Power.Select(Slot).SequenceEqual(other.Power.Select(Slot)) &&
        SameRules(Held, other.Held) && SameRules(SkippedWhileLocked, other.SkippedWhileLocked) && DisplayOns.SequenceEqual(other.DisplayOns);
}
