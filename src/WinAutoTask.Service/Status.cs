using System.Diagnostics;
using System.Globalization;
using WinAutoTask.Core;

namespace WinAutoTask.Service;

internal enum OperatingState { Normal, Paused, ResumeHeld, Protected }

// Mode and Reason are fixed tokens chosen by the service. Never put schedule names,
// paths, notice text, key input or user names into a report.
internal readonly record struct StatusReport(OperatingState State, string Mode, string Reason)
{
    internal string Key => State == OperatingState.Protected ? "protected/" + Mode + "/" + Reason : StatusRules.Token(State);
}

internal static class StatusRules
{
    // A timed pause may last a few seconds past its end until the next scheduler check.
    internal static readonly TimeSpan Grace = Readiness.Grace;
    internal static OperatingState Classify(string? mode, bool paused, DateTimeOffset? until, DateTimeOffset now, DateTimeOffset? waiting)
    {
        if (mode != "Normal") return OperatingState.Protected;
        if (!paused) return OperatingState.Normal;
        return waiting != null || until is { } end && now - end > Grace ? OperatingState.ResumeHeld : OperatingState.Paused;
    }
    internal static string Token(OperatingState state) => state switch
    {
        OperatingState.Normal => "normal",
        OperatingState.Paused => "paused",
        OperatingState.ResumeHeld => "resume-held",
        _ => "protected"
    };
    internal static int ExitCode(OperatingState state) => state switch
    {
        OperatingState.Normal => 0,
        OperatingState.Paused => 4,
        OperatingState.ResumeHeld => 5,
        _ => 6
    };
    static string Time(DateTimeOffset value) => value.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
    // Fixed tokens for an overdue timed pause, in the order an operator should check them.
    internal static string HoldReason(bool trayUnconfirmed, bool cancelUnconfirmed, bool schedulerIssue) =>
        trayUnconfirmed ? Readiness.TrayHold : cancelUnconfirmed ? Readiness.CancelHold : schedulerIssue ? Readiness.SchedulerHold : Readiness.PendingHold;
    // Output of --check --strict. Exit codes 2 (no connection) and 3 (rejected) are shared with --check.
    internal static (int Code, string Line) Strict(Snapshot view)
    {
        var state = Classify(view.Diagnostics?.Mode, view.Data.Paused, view.Data.Until, view.Now, view.ResumeWaitingSince);
        var line = "state=" + Token(state) + " mode=" + (view.Diagnostics?.Mode ?? "Unknown") +
            " paused=" + view.Data.Paused + " agent=" + view.AgentOnline;
        if (view.Data.Paused && view.Data.Until is { } until) line += " until=" + Time(until);
        if (view.LastAgentResponse is { } seen) line += " agent-last=" + Time(seen);
        if (state == OperatingState.ResumeHeld && view.ResumeHoldReason is { } hold) line += " reason=" + hold;
        return (ExitCode(state), line);
    }
}

// Writes state changes and recoveries only. A state must hold for settleMs before it is
// written, the same state is never written twice in a row, and at most perHour entries
// are written per rolling hour. A change held back by the limit is written later with
// the number of intermediate changes that were not written.
internal sealed class StatusEvents(Action<EventLogEntryType, int, string> write, int perHour = 12, long settleMs = 10000)
{
    StatusReport logged = new(OperatingState.Normal, "Normal", "none");
    string? candidate;
    string settled = "normal";
    long since;
    int hidden;
    bool failed, initialized;
    readonly Queue<long> written = new();
    internal void Sample(Func<StatusReport> read, long tick)
    {
        // Diagnostics must never stop the scheduler.
        try { Observe(read(), tick); }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            if (!failed) Audit.Log("Status sample failed " + e.GetType().Name);
            failed = true;
        }
    }
    internal void Observe(StatusReport report, long tick)
    {
        var key = report.Key;
        if (key != candidate) { candidate = key; since = tick; }
        if (tick - since < settleMs) return;
        if (!initialized)
        {
            initialized = true;
            // On a restart the first settled normal or intentional pause is the baseline.
            // A startup fault or an overdue hold still deserves a warning.
            if (report.State is OperatingState.Normal or OperatingState.Paused)
            {
                logged = report;
                settled = key;
                return;
            }
        }
        if (key != settled) { settled = key; hidden++; }
        if (key == logged.Key) return;
        while (written.TryPeek(out var first) && tick - first >= 3600000) written.Dequeue();
        if (written.Count >= perHour) return;
        written.Enqueue(tick);
        var (type, id) = report.State switch
        {
            OperatingState.Normal => (EventLogEntryType.Information, 200),
            OperatingState.Paused => (EventLogEntryType.Information, 201),
            OperatingState.ResumeHeld => (EventLogEntryType.Warning, 202),
            _ when report.Mode == "NeedsOperator" => (EventLogEntryType.Error, 204),
            _ => (EventLogEntryType.Warning, 203)
        };
        write(type, id, Message(report, logged, Math.Max(0, hidden - 1)));
        logged = report;
        hidden = 0;
    }
    static string Korean(OperatingState state) => state switch
    {
        OperatingState.Normal => "정상",
        OperatingState.Paused => "계획된 중지",
        OperatingState.ResumeHeld => "자동 재개 보류",
        _ => "보호 중지"
    };
    internal static string Message(StatusReport now, StatusReport before, int suppressed) =>
        "WinAutoTask 상태 변경: " + Korean(before.State) + " → " + Korean(now.State) + "\r\n" +
        "WinAutoTask status changed: " + StatusRules.Token(before.State) + " -> " + StatusRules.Token(now.State) + "\r\n" +
        "state=" + StatusRules.Token(now.State) + " mode=" + now.Mode + " reason=" + now.Reason +
        " previous=" + StatusRules.Token(before.State) + "/" + before.Mode + "/" + before.Reason + " suppressed=" + suppressed;
    internal static void WriteSystem(EventLogEntryType type, int id, string message) =>
        _ = Task.Run(() =>
        {
            try { EventLog.WriteEntry("WinAutoTask", message, type, id); }
            catch (Exception e) { Audit.Log("Event log unavailable " + e.GetType().Name); }
        });
}

public sealed partial class Coordinator
{
    bool AwaitingAgent => store.PendingTrayAck || active != null && agentGeneration != State.Generation;
    // The requested end of a timed pause that has passed while the tray has not yet confirmed
    // the paused generation. Only that confirmation or an operator action releases it.
    DateTimeOffset? ResumeWaiting(DateTimeOffset now) =>
        !fault && !transient && highWater == null && State is { Paused: true, Until: { } until } && until <= now && AwaitingAgent ? until : null;
    // Null unless the pause is classified as resume-held, so the reason and exit code 5 always appear together.
    internal string? ResumeHoldReason(DateTimeOffset now)
    {
        lock (gate)
        {
            var waiting = ResumeWaiting(now);
            return StatusRules.Classify(Condition().Mode, fault || State.Paused, fault ? null : State.Until, now, waiting) != OperatingState.ResumeHeld ? null :
                StatusRules.HoldReason(waiting != null, pending.Values.Any(j => j.Canceled), registration.Errors.Length > 0);
        }
    }
    internal StatusReport Status()
    {
        lock (gate)
        {
            var now = Now;
            var (mode, _, reason) = Condition();
            bool paused = fault || State.Paused;
            DateTimeOffset? until = fault ? null : State.Until;
            var state = StatusRules.Classify(mode, paused, until, now, ResumeWaiting(now));
            if (state == OperatingState.ResumeHeld) reason = ResumeHoldReason(now) ?? "pending";
            else if (state == OperatingState.Paused) reason = until == null ? "indefinite" : "timed";
            return new(state, mode, reason);
        }
    }
}
