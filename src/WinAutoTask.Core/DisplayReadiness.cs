namespace WinAutoTask.Core;

/// <summary>Whether the screen named by a monitor schedule can be used on this PC.</summary>
public enum ScreenCheck { Ready, Missing, Unapproved }

/// <summary>Only a calendar run gives a time. Other ways to turn the same target on depend on the operator or the PC.</summary>
public readonly record struct DisplayOnPlan(DateTimeOffset? Automatic, bool Hotkey, bool AfterBoot, bool Idle, bool Disabled)
{
    /// <summary>A future on slot exists, but the off condition could be met after it.</summary>
    public bool OrderUnknown { get; init; }
    public bool Incomplete { get; init; }

    // For a conditional off, the search starts at the preview boundary only to exclude expired on slots.
    // It cannot establish that any of the remaining slots follow the off event.
    public static DisplayOnPlan After(Schedule off, DateTimeOffset after, IEnumerable<Schedule> rules, TimeZoneInfo zone,
        Snapshot? view = null)
    {
        DateTimeOffset? next = null;
        bool incomplete = Planner.Incomplete(view, off);
        bool hotkey = false, boot = false, idle = false, disabled = false;
        foreach (var on in rules)
        {
            // A Windows all-screen request may not wake a panel turned off by DDC/CI, and one panel is not all screens.
            if (on.Id == off.Id || on.Action != ActionKind.MonitorOn || on.Display != off.Display) continue;
            if (on.Calendar)
            {
                if (on.Enabled && Planner.Incomplete(view, on)) { incomplete = true; continue; }
                var slot = Planner.Available(view, on, after, zone).FirstOrDefault();
                if (slot.Rule == null) continue;
                if (!on.Enabled) disabled = true;
                else if (next == null || slot.Due < next) next = slot.Due;
            }
            else if (on.Enabled)
            {
                hotkey |= on.Trigger == Trigger.Hotkey;
                boot |= on.Trigger == Trigger.AfterBoot;
                idle |= on.Trigger == Trigger.Idle;
            }
        }
        return new(off.Calendar && !incomplete ? next : null, hotkey, boot, idle, !incomplete && disabled && next == null)
            { OrderUnknown = !incomplete && !off.Calendar && next != null, Incomplete = incomplete };
    }
}

/// <summary>
/// What the operator should know about a schedule before saving it on this PC. It explains the checks that the
/// service makes at run time and never replaces them, so a wrong preview cannot send a command.
/// Unattended means that runs of a monitor schedule are skipped while the PC is locked or signed out, because control
/// without a signed-in user is not approved. NoWayOn means no scheduled time is known to follow the off event.
/// </summary>
public sealed record DisplayReadiness(ScreenCheck Screen, bool Unattended, bool NoWayOn)
{
    /// <summary>The monitor schedule acts on every screen.</summary>
    public bool EveryScreen { get; init; }
    /// <summary>Only a future display-off run needs a way back on.</summary>
    public DisplayOnPlan? OnPlan { get; init; }
    public bool WayOnDisabled => NoWayOn && OnPlan is { Disabled: true };
    /// <summary>Runs are skipped while the PC is locked, for any reason. See <see cref="SkipsWhileLocked"/>.</summary>
    public bool SkippedWhileLocked { get; init; }
    /// <summary>The schedule is held even when it is turned on. It never falls back to every screen.</summary>
    public bool Held => Screen != ScreenCheck.Ready;

    /// <param name="all">The complete list as it would be saved.</param>
    /// <param name="approvals">State.VerifiedDisplays of this PC.</param>
    /// <param name="connected">IDs of the screens that can be told apart now.</param>
    /// <param name="topology">Snapshot.DisplayId, or null when the caller does not have it.</param>
    public static DisplayReadiness Check(Schedule rule, IEnumerable<Schedule> all, string[] approvals,
        IReadOnlyCollection<string> connected, string? topology, DateTimeOffset now, TimeZoneInfo zone, Snapshot? view = null)
    {
        bool locked = SkipsWhileLocked(rule, approvals, topology);
        if (!rule.Monitor) return new(ScreenCheck.Ready, false, false) { SkippedWhileLocked = locked };
        var screen = rule.Display is not { } id ? ScreenCheck.Ready :
            !connected.Contains(id) ? ScreenCheck.Missing :
            DisplayTargets.Approved(approvals, id) ? ScreenCheck.Ready : ScreenCheck.Unapproved;
        // A hotkey or an idle condition needs a signed-in user anyway.
        bool unattended = rule.Trigger is not (Trigger.Hotkey or Trigger.Idle) && !UnattendedVerified(approvals, topology);
        DisplayOnPlan? plan = null;
        if (rule.Enabled && rule.Action == ActionKind.MonitorOff)
        {
            if (view != null) now = ResumePreview.CalendarAfter(view.Data, now, view.Started.AddSeconds(view.Data.Settings.StartWait));
            if (Planner.Incomplete(view, rule)) plan = new DisplayOnPlan { Incomplete = true };
            else if (!rule.Calendar) plan = DisplayOnPlan.After(rule, now, all, zone, view);
            else if (Planner.Available(view, rule, now, zone).Cast<Occurrence?>().FirstOrDefault() is { } off)
                plan = DisplayOnPlan.After(rule, off.Due, all, zone, view);
        }
        return new(screen, unattended, plan is { Automatic: null })
            { EveryScreen = rule.Display == null, OnPlan = plan, SkippedWhileLocked = locked };
    }

    /// <summary>
    /// A lock blocks idle sampling, power warnings, session actions and displays without unattended approval.
    /// A hotkey is left out because it cannot be pressed then.
    /// </summary>
    public static bool SkipsWhileLocked(Schedule rule, string[] approvals, string? topology) => rule.Trigger != Trigger.Hotkey &&
        (Readiness.UsesTray(rule) || rule.Monitor && !UnattendedVerified(approvals, topology));

    /// <summary>Approval of the whole display setup. An approved single screen does not include it.</summary>
    static bool UnattendedVerified(string[] approvals, string? topology) => topology == null
        ? approvals.Any(v => DisplayTargets.FromApproval(v) == null)
        : topology.Length > 0 && approvals.Contains(topology);
}
