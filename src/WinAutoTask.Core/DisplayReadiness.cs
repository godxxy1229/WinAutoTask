namespace WinAutoTask.Core;

/// <summary>Whether the screen named by a monitor schedule can be used on this PC.</summary>
public enum ScreenCheck { Ready, Missing, Unapproved }

/// <summary>
/// What the operator should know about a monitor schedule before saving it on this PC. It explains the checks that the
/// service makes at run time and never replaces them, so a wrong preview cannot send a command.
/// Unattended means that runs are skipped while the PC is locked or signed out. NoWayOn means that no enabled schedule
/// turns the same screen on again after this one turns it off.
/// </summary>
public sealed record DisplayReadiness(ScreenCheck Screen, bool Unattended, bool NoWayOn)
{
    /// <summary>The schedule is held even when it is turned on. It never falls back to every screen.</summary>
    public bool Held => Screen != ScreenCheck.Ready;

    /// <param name="all">The complete list as it would be saved.</param>
    /// <param name="approvals">State.VerifiedDisplays of this PC.</param>
    /// <param name="connected">IDs of the screens that can be told apart now.</param>
    /// <param name="topology">Snapshot.DisplayId, or null when the caller does not have it.</param>
    public static DisplayReadiness Check(Schedule rule, IEnumerable<Schedule> all, string[] approvals,
        IReadOnlyCollection<string> connected, string? topology, DateTimeOffset now, TimeZoneInfo zone)
    {
        if (!rule.Monitor) return new(ScreenCheck.Ready, false, false);
        var screen = rule.Display is not { } id ? ScreenCheck.Ready :
            !connected.Contains(id) ? ScreenCheck.Missing :
            DisplayTargets.Approved(approvals, id) ? ScreenCheck.Ready : ScreenCheck.Unapproved;
        // A hotkey or an idle condition needs a signed-in user anyway.
        bool unattended = rule.Trigger is not (Trigger.Hotkey or Trigger.Idle) && !UnattendedVerified(approvals, topology);
        // The all-screen command in a signed-in session is a Windows power request. It is not known to wake a panel that
        // DDC/CI turned off, so only a schedule for the same screen counts.
        bool noWayOn = rule is { Action: ActionKind.MonitorOff, Display: { } target } && !all.Any(o => o.Id != rule.Id &&
            (!rule.Enabled || o.Enabled) && o.Action == ActionKind.MonitorOn && o.Display == target &&
            (!o.Calendar || Planner.Next(o, now, zone).Any()));
        return new(screen, unattended, noWayOn);
    }

    /// <summary>Approval of the whole display setup. An approved single screen does not include it.</summary>
    static bool UnattendedVerified(string[] approvals, string? topology) => topology == null
        ? approvals.Any(v => DisplayTargets.FromApproval(v) == null)
        : topology.Length > 0 && approvals.Contains(topology);
}
