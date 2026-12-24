namespace WinAutoTask.Core;

/// <summary>Whether the screen named by a monitor schedule can be used on this PC.</summary>
public enum ScreenCheck { Ready, Missing, Unapproved }

/// <summary>
/// What the operator should know about a schedule before saving it on this PC. It explains the checks that the
/// service makes at run time and never replaces them, so a wrong preview cannot send a command.
/// Unattended means that runs of a monitor schedule are skipped while the PC is locked or signed out, because control
/// without a signed-in user is not approved. NoWayOn means that no enabled schedule turns the same target on again after
/// the next run turns it off.
/// </summary>
public sealed record DisplayReadiness(ScreenCheck Screen, bool Unattended, bool NoWayOn)
{
    /// <summary>The monitor schedule acts on every screen.</summary>
    public bool EveryScreen { get; init; }
    /// <summary>Set with NoWayOn when a schedule for the same target exists but is turned off.</summary>
    public bool WayOnDisabled { get; init; }
    /// <summary>Runs are skipped while the PC is locked, for any reason. See <see cref="SkipsWhileLocked"/>.</summary>
    public bool SkippedWhileLocked { get; init; }
    /// <summary>The schedule is held even when it is turned on. It never falls back to every screen.</summary>
    public bool Held => Screen != ScreenCheck.Ready;

    /// <param name="all">The complete list as it would be saved.</param>
    /// <param name="approvals">State.VerifiedDisplays of this PC.</param>
    /// <param name="connected">IDs of the screens that can be told apart now.</param>
    /// <param name="topology">Snapshot.DisplayId, or null when the caller does not have it.</param>
    public static DisplayReadiness Check(Schedule rule, IEnumerable<Schedule> all, string[] approvals,
        IReadOnlyCollection<string> connected, string? topology, DateTimeOffset now, TimeZoneInfo zone)
    {
        bool locked = SkipsWhileLocked(rule, approvals, topology);
        if (!rule.Monitor) return new(ScreenCheck.Ready, false, false) { SkippedWhileLocked = locked };
        var screen = rule.Display is not { } id ? ScreenCheck.Ready :
            !connected.Contains(id) ? ScreenCheck.Missing :
            DisplayTargets.Approved(approvals, id) ? ScreenCheck.Ready : ScreenCheck.Unapproved;
        // A hotkey or an idle condition needs a signed-in user anyway.
        bool unattended = rule.Trigger is not (Trigger.Hotkey or Trigger.Idle) && !UnattendedVerified(approvals, topology);
        bool noWayOn = false, disabled = false;
        if (rule.Action == ActionKind.MonitorOff && OffTime(rule, now, zone) is { } off)
        {
            // The all-screen command in a signed-in session is a Windows power request. It is not known to wake a panel that
            // DDC/CI turned off, and a schedule for one screen leaves the others off, so only the same target counts.
            var on = all.Where(o => o.Id != rule.Id && o.Action == ActionKind.MonitorOn && o.Display == rule.Display &&
                (!o.Calendar || Planner.Next(o, off, zone).Any())).ToArray();
            noWayOn = !on.Any(o => !rule.Enabled || o.Enabled);
            disabled = noWayOn && on.Length > 0;
        }
        return new(screen, unattended, noWayOn) { EveryScreen = rule.Display == null, WayOnDisabled = disabled, SkippedWhileLocked = locked };
    }

    /// <summary>
    /// True when the service skips a run because the PC is locked. This covers power actions with a warning, actions in the
    /// signed-in session and displays without unattended approval. A hotkey is left out because it cannot be pressed then.
    /// </summary>
    public static bool SkipsWhileLocked(Schedule rule, string[] approvals, string? topology) => rule.Trigger != Trigger.Hotkey &&
        (Readiness.UsesUnlockedTray(rule) || rule.Monitor && !UnattendedVerified(approvals, topology));

    /// <summary>When the screens go off next. A condition can be met at any time. Null when no run is left.</summary>
    static DateTimeOffset? OffTime(Schedule rule, DateTimeOffset now, TimeZoneInfo zone) => !rule.Calendar ? now :
        Planner.Next(rule, now, zone).Select(o => (DateTimeOffset?)o.Due).FirstOrDefault();

    /// <summary>Approval of the whole display setup. An approved single screen does not include it.</summary>
    static bool UnattendedVerified(string[] approvals, string? topology) => topology == null
        ? approvals.Any(v => DisplayTargets.FromApproval(v) == null)
        : topology.Length > 0 && approvals.Contains(topology);
}
