using WinAutoTask.Core;

namespace WinAutoTask.Service;

public sealed partial class Coordinator
{
    sealed record DisplayRequest(Schedule Rule, string Slot, DateTimeOffset Ready, DateTimeOffset Expires, long InputBoundary);
    // One request per screen. A request for every screen comes first and later screen commands follow it.
    DisplayRequest[]? recovery;

    // Reconstruct a display state only. Never replay other missed work, one-shots,
    // a skipped transition, or anything that predates an edit or manual pause.
    void ScheduleDisplayRecovery(DateTimeOffset now, bool resume)
    {
        if (!State.RecoverMonitor || blocked || restricted || store.Uncertain || !resume && !store.NewBoot) return;
        var since = now.AddHours(-24);
        if (State.RecoveryFrom is { } boundary && boundary > since) since = boundary;
        if (since >= now) return;
        var plan = DisplayRestore.Plan(State.Rules, since, now, zone);
        if (plan.Length == 0) return;
        var ready = now.AddSeconds(3);
        if (started.AddSeconds(State.Settings.StartWait) > ready) ready = started.AddSeconds(State.Settings.StartWait);
        var tick = uptime();
        var origin = resume ? "resume/" + tick : "start";
        List<DisplayRequest> requests = [];
        foreach (var last in plan)
        {
            var cutoff = last.Due.AddHours(24);
            if (ready > cutoff) continue;
            // A screen command that follows an all-screen command keeps time to run after it.
            var expires = ready.AddSeconds(last.Rule.Display != null && plan[0].Rule.Display == null ? 120 : 90);
            if (expires > cutoff) expires = cutoff;
            // Include the input that woke the machine, even if it preceded the first tick.
            requests.Add(new(last.Rule, $"display/{store.Boot}/{origin}/{last.Key}", ready,
                expires, resume ? Math.Max(0, tick - 2000) : 0));
        }
        recovery = requests.Count == 0 ? null : [.. requests];
    }

    // A newer command that reaches the same screen replaces a recovery that has not started.
    void SupersedeRecovery(Schedule rule)
    {
        if (recovery == null || !rule.Monitor) return;
        var rest = recovery.Where(q => !Planner.SameTarget(q.Rule, rule)).ToArray();
        if (rest.Length != recovery.Length) recovery = rest.Length == 0 ? null : rest;
    }

    void RecoverDisplay(DateTimeOffset now, List<Occurrence> due)
    {
        if (blocked || restricted || !State.RecoverMonitor || store.Uncertain) recovery = null;
        foreach (var o in due) SupersedeRecovery(o.Rule);
        if (recovery is not { } requests) return;
        List<DisplayRequest> waiting = [];
        foreach (var request in requests)
            if (!RecoverScreen(request, now, waiting)) waiting.Add(request);
        if (waiting.Count != requests.Length) recovery = waiting.Count == 0 ? null : [.. waiting];
    }

    // False while the request still has to wait. True once it was started, recorded or dropped.
    // Requests for other screens never hold it back.
    bool RecoverScreen(DisplayRequest request, DateTimeOffset now, List<DisplayRequest> earlier)
    {
        bool Reaches(Schedule rule) => Planner.SameTarget(rule, request.Rule);
        if (now > request.Expires || !State.Rules.Contains(request.Rule)) return true;
        var running = pending.Values.Where(j => Reaches(j.O.Rule)).ToArray();
        if (running.Any(j => !j.O.Key.StartsWith("display/", StringComparison.Ordinal))) return true;
        // The all-screen command must finish before a later command for one of its screens.
        if (now < request.Ready || running.Length > 0 || earlier.Any(q => Reaches(q.Rule))) return false;
        bool interactive = Online && active is { Locked: false } && agentGeneration == State.Generation;
        bool verified = !string.IsNullOrEmpty(hardware) && State.VerifiedDisplays.Contains(hardware);
        bool off = request.Rule.Action == ActionKind.MonitorOff;
        if (!interactive && (off || !verified) && now < request.Expires.AddSeconds(-1)) return false;
        // An imminent schedule wins over a recovery command.
        if (queue.UnorderedItems.Any(item => item.Priority <= now.AddSeconds(5) && Reaches(item.Element.Rule))) return true;
        var item = new Occurrence(request.Rule, now, request.Slot);
        if (!store.Claim(item, now)) return true;
        // Never fall back to an unattended display-off when input cannot be verified.
        // Check here, on the next pulse and immediately before the physical command.
        if (off && (!interactive || !IdleForRecovery(active!, request.InputBoundary)))
            store.Finish(item, Result.Skip(AgentMessages.KeepDisplay), now);
        else if (!interactive && !verified && !demo)
            store.Finish(item, Result.Skip("무인 모니터 제어 미검증"), now);
        else Start(item, off ? request.InputBoundary : null);
        return true;
    }

    bool IdleForRecovery(Session session, long boundary) =>
        !session.Locked && uint.TryParse(session.InputEpoch, out var input) && AgentMessages.IdleSince(uptime(), boundary, input);

    // A schedule for one screen runs only after a local approval of that screen. Checked at start and before each dispatch,
    // so a revoked approval holds work that is already queued.
    bool ScreenApproved(Schedule rule) => !rule.Monitor || rule.Display == null || DisplayTargets.Approved(State.VerifiedDisplays, rule.Display);
}
