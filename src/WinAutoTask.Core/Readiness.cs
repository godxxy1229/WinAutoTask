namespace WinAutoTask.Core;

/// <summary>What stops an enabled schedule at its time, as far as one snapshot can show.</summary>
public enum RunBlock
{
    None,
    /// <summary>The tray delivers this run and it is not connected.</summary>
    Tray,
    /// <summary>A read-only view hides the device approval, so a display schedule may or may not need the tray.</summary>
    TrayUnknown,
    /// <summary>The tray is connected but its session is locked, so the run is skipped until it is unlocked.</summary>
    Locked,
    /// <summary>The schedule targets one screen that is not approved on this PC.</summary>
    Screen
}

/// <summary>Enabled schedules stopped for the same reason. Next is null when no run time can be named.</summary>
public sealed record RunRisk(Schedule Rule, Occurrence? Next, int Count);

/// <summary>
/// Run conditions derived from a snapshot only. Nothing here starts, resumes or approves anything.
/// The delivery rules mirror the service job queue.
/// </summary>
public static class Readiness
{
    // Tokens of Snapshot.ResumeHoldReason. Checking is local and covers the seconds before the next service check.
    public const string TrayHold = "tray-confirmation", CancelHold = "cancel-unconfirmed", SchedulerHold = "task-scheduler",
        PendingHold = "pending", Checking = "checking";
    // The same allowance as the service status before an overdue pause counts as held.
    public static readonly TimeSpan Grace = TimeSpan.FromSeconds(15);

    /// <summary>Actions that only an unlocked signed-in session can carry out. The service job queue uses the same list.</summary>
    public static bool NeedsSession(ActionKind action) => action is ActionKind.Keys or ActionKind.Click or ActionKind.LogOff
        or ActionKind.Notice or ActionKind.Sound or ActionKind.Volume or ActionKind.Launch or ActionKind.RestartApp or ActionKind.CloseApp;

    /// <summary>True when the run needs the signed-in tray whatever the device approval says.</summary>
    public static bool UsesTray(Schedule rule) => rule.Trigger == Trigger.Idle || UsesUnlockedTray(rule);
    // Idle time is still reported while locked. Key presses, power prompts and session actions are not handled there.
    internal static bool UsesUnlockedTray(Schedule rule) => rule.Trigger == Trigger.Hotkey || rule.Power && rule.Warn || NeedsSession(rule.Action);

    /// <summary>After a recovery only calendar display schedules run until an operator returns to normal.</summary>
    public static bool Eligible(Schedule rule, Snapshot view) =>
        view.Diagnostics?.Mode != "MonitorOnly" || rule.Calendar && rule.Monitor;

    public static RunBlock Of(Schedule rule, Snapshot view)
    {
        if (view.Demo) return RunBlock.None;
        // A read-only view carries neither approvals nor the device ID, so a missing approval proves nothing there.
        if (view.CanEdit && rule.Monitor && rule.Display != null && !DisplayTargets.Approved(view.Data.VerifiedDisplays, rule.Display))
            return RunBlock.Screen;
        bool locked = view.AgentOnline && view.AgentLocked;
        if (view.AgentOnline && !locked) return RunBlock.None;
        var block = locked ? RunBlock.Locked : RunBlock.Tray;
        if (locked ? UsesUnlockedTray(rule) : UsesTray(rule)) return block;
        if (!rule.Monitor) return RunBlock.None;
        // A read-only view cannot tell whether a locked PC still runs display schedules, so it does not report a lock.
        if (!view.CanEdit) return locked ? RunBlock.None : RunBlock.TrayUnknown;
        return view.DisplayId.Length > 0 && view.Data.VerifiedDisplays.Contains(view.DisplayId) ? RunBlock.None : block;
    }

    /// <summary>
    /// Enabled schedules with a future run or a condition that are stopped by <paramref name="block"/>. Null when there are none.
    /// </summary>
    /// <param name="from">Earliest moment a run can start. Null while nothing runs, so no time is named.</param>
    public static RunRisk? Find(Snapshot view, RunBlock block, DateTimeOffset? from, TimeZoneInfo zone)
    {
        Occurrence? first = null;
        Schedule? rule = null;
        int count = 0;
        foreach (var r in view.Data.Rules)
        {
            if (!r.Enabled || !Eligible(r, view) || Of(r, view) != block) continue;
            var next = Planner.Next(r, from ?? view.Now, zone).Cast<Occurrence?>().FirstOrDefault();
            // A one-time schedule in the past stays enabled and needs nothing.
            if (r.Calendar && next == null) continue;
            count++;
            rule ??= r;
            if (from != null && next is { } o && (first == null || o.Due < first.Value.Due)) { first = o; rule = r; }
        }
        return rule == null ? null : new(rule, first, count);
    }

    /// <summary>Why a timed pause that has reached its end is still in place. Null when no pause is overdue.</summary>
    public static string? ResumeHold(Snapshot view)
    {
        if (view.Data is not { Paused: true, Until: { } until } || until > view.Now) return null;
        // Services before beta.14 send no reason. The waiting mark and the elapsed time still separate a hold from a short check.
        return view.ResumeHoldReason ?? (view.ResumeWaitingSince != null ? TrayHold : view.Now - until > Grace ? PendingHold : Checking);
    }
}
