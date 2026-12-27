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

    // Earliest instant when the displayed first run or a power warning can change.
    // The service checks this again inside the same transaction as the resume.
    public DateTimeOffset? ValidUntil { get; init; }

    // Planner.Next excludes its lower bound. Resume skips the current instant, but a future start boundary is inclusive.
    public static DateTimeOffset After(DateTimeOffset now, DateTimeOffset? notBefore) =>
        notBefore is { } ready && ready > now ? ready.AddTicks(-1) : now;

    // Use this for calendar comparisons. During an open-ended pause this is only a
    // projection for resuming now. Of() below always previews an explicit resume.
    public static DateTimeOffset CalendarAfter(State state, DateTimeOffset now, DateTimeOffset? notBefore) =>
        After(state.Paused && state.Until > now ? state.Until.Value : now, notBefore);

    public static DateTimeOffset CalendarAfter(Snapshot view) =>
        CalendarAfter(view.Data, view.Now, view.Started.AddSeconds(view.Data.Settings.StartWait));

    public static bool BackupAdvisory(string issue) =>
        issue == I18n.T("백업 실패 · 저장소 확인") || issue == I18n.T("복구 사본 확인 필요");

    public static bool Uncertain(State state, DateTimeOffset now, Snapshot? view = null) =>
        state.Paused && !(state.Until > now) || view is { ClockHold: true } or { PauseSavePending: true }
            or { DataUnavailable: true } or { Diagnostics.Mode: "Protected" or "Recovering" or "NeedsOperator" } ||
        state.Paused && view?.Issues.Any(i => i != I18n.T("Windows 예약 대조 중") && !BackupAdvisory(i)) == true;

    /// <param name="notBefore">Start of execution after a service start delay. Slots before it are skipped by the service.</param>
    public static ResumePreview Create(IEnumerable<Schedule> rules, DateTimeOffset now, TimeZoneInfo zone,
        DateTimeOffset? notBefore = null, Snapshot? view = null)
    {
        var active = rules.Where(r => r.Enabled).ToArray();
        var after = After(now, notBefore);
        // Each rule has at most one occurrence per local date. Look at the first
        // available one for both the run list and the next warning boundary.
        var upcoming = active.Where(r => r.Calendar).SelectMany(r => Planner.Available(view, r, after, zone))
            .OrderBy(o => o.Due).ThenBy(o => o.Rule.Id).ToArray();
        var power = upcoming.Where(o => o.Rule.Power && o.Due <= now + PowerWindow).ToArray();
        return new(upcoming.Length == 0 ? null : upcoming[0], power, active.Count(r => !r.Calendar))
        {
            ValidUntil = upcoming.Select(o => (DateTimeOffset?)ReviewBoundary(o, now)).Min(),
            Incomplete = view?.ClaimedSlots?.Any(c => c.Incomplete && active.Any(r => r.Id == c.Id && r.Calendar)) == true
        };
    }

    static DateTimeOffset ReviewBoundary(Occurrence next, DateTimeOffset now) =>
        next.Rule.Power && next.Due > now + PowerWindow ? next.Due - PowerWindow : next.Due;

    /// <summary>The same preview with what would still stop a run. Only enabled schedules that can run again are listed.</summary>
    public static ResumePreview Of(Snapshot view, TimeZoneInfo zone)
    {
        var ready = view.Started.AddSeconds(view.Data.Settings.StartWait);
        var after = After(view.Now, ready);
        string[] approvals = view.Data.VerifiedDisplays;
        var candidates = new Dictionary<string, OnTimes>(StringComparer.Ordinal);
        OnTimes Target(Schedule rule)
        {
            string key = rule.Display ?? "";
            if (!candidates.TryGetValue(key, out var target)) candidates.Add(key, target = new());
            return target;
        }

        List<Schedule> held = [], locked = [];
        List<(Schedule Rule, DateTimeOffset After)> offs = [];
        List<Occurrence> power = [];
        Occurrence? first = null;
        DateTimeOffset? deadline = null;
        int conditional = 0;
        foreach (var rule in view.Data.Rules)
        {
            if (!rule.Enabled && !(rule.Calendar && rule.Action == ActionKind.MonitorOn)) continue;
            if (rule is { Enabled: true, Action: ActionKind.MonitorOn } && Planner.Incomplete(view, rule))
                Target(rule).Incomplete = true;
            var next = rule.Calendar ? Planner.Available(view, rule, after, zone).FirstOrDefault() : default;
            if (rule.Calendar && next.Rule == null) continue;
            if (!rule.Enabled) { Target(rule).Disabled.Enqueue(rule, next.Due); continue; }
            if (Readiness.Of(rule, view) == RunBlock.Screen) { held.Add(rule); continue; }
            if (!rule.Calendar) conditional++;
            else
            {
                if (first is not { } prior || next.Due < prior.Due ||
                    next.Due == prior.Due && rule.Id.CompareTo(prior.Rule.Id) < 0) first = next;
                if (rule.Power && next.Due <= view.Now + PowerWindow) power.Add(next);
                var change = ReviewBoundary(next, view.Now);
                if (deadline == null || change < deadline) deadline = change;
            }
            // Simulation controls no device and is never locked. A read-only view hides the approvals.
            if (!view.Demo && view.CanEdit && DisplayReadiness.SkipsWhileLocked(rule, approvals, view.DisplayId)) locked.Add(rule);
            if (rule.Action == ActionKind.MonitorOff)
                offs.Add((rule, rule.Calendar ? next.Due : after));
            if (rule.Action == ActionKind.MonitorOn)
            {
                var target = Target(rule);
                if (rule.Calendar) target.Enabled.Enqueue(rule, next.Due);
                else if (rule.Trigger == Trigger.Hotkey) target.Hotkey = true;
                else if (rule.Trigger == Trigger.Idle) target.Idle = true;
                else if (rule.Trigger == Trigger.AfterBoot) target.Boot = true;
            }
        }

        // Sweep the off events in time order. Advance only the on schedules that have
        // passed, preserving the original display order in the result. No long-lived cache.
        var plans = new (Schedule Rule, DisplayOnPlan Plan)[offs.Count];
        foreach (int index in Enumerable.Range(0, offs.Count).OrderBy(i => offs[i].After))
        {
            var (off, boundary) = offs[index];
            if (!candidates.TryGetValue(off.Display ?? "", out var target)) { plans[index] = (off, default); continue; }
            DateTimeOffset? NextOn(PriorityQueue<Schedule, DateTimeOffset> queue)
            {
                while (queue.TryPeek(out var rule, out var due))
                {
                    if (due > boundary) return due;
                    queue.Dequeue();
                    var next = Planner.Available(view, rule, boundary, zone).FirstOrDefault();
                    if (next.Rule != null) queue.Enqueue(rule, next.Due);
                }
                return null;
            }
            var on = target.Incomplete ? null : NextOn(target.Enabled);
            plans[index] = (off, new DisplayOnPlan(off.Calendar ? on : null, target.Hotkey, target.Boot, target.Idle,
                !target.Incomplete && on == null && NextOn(target.Disabled) != null)
                { OrderUnknown = !off.Calendar && on != null, Incomplete = target.Incomplete });
        }
        return new(first, power.OrderBy(o => o.Due).ThenBy(o => o.Rule.Id).ToArray(), conditional)
        {
            Held = [.. held], SkippedWhileLocked = [.. locked], DisplayOns = plans, ValidUntil = deadline,
            Incomplete = view.ClaimedSlots?.Any(c => c.Incomplete) == true
        };
    }

    sealed class OnTimes
    {
        internal readonly PriorityQueue<Schedule, DateTimeOffset> Enabled = new(), Disabled = new();
        internal bool Hotkey, Boot, Idle, Incomplete;
    }

    public bool Incomplete { get; init; }

    static (Guid, string, DateTimeOffset) Slot(Occurrence o) => (o.Rule.Id, o.Key, o.Due);
    static bool SameRules(Schedule[] a, Schedule[] b) => a.Select(r => r.Id).SequenceEqual(b.Select(r => r.Id));

    /// <summary>True when the next run and every list are unchanged. A change means the user must confirm again.</summary>
    public bool Same(ResumePreview other) =>
        Incomplete == other.Incomplete && Conditional == other.Conditional &&
        (First is { } a ? other.First is { } b && Slot(a) == Slot(b) && a.Rule == b.Rule : other.First == null) &&
        Power.Select(Slot).SequenceEqual(other.Power.Select(Slot)) &&
        SameRules(Held, other.Held) && SameRules(SkippedWhileLocked, other.SkippedWhileLocked) && DisplayOns.SequenceEqual(other.DisplayOns);
}
