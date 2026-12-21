using WinAutoTask.Core;

namespace WinAutoTask.Service;

public sealed partial class Coordinator
{
    sealed record DisplayRequest(Schedule Rule, string Slot, DateTimeOffset Ready, DateTimeOffset Expires, long InputBoundary);
    DisplayRequest? recovery;

    // Reconstruct a display state only. Never replay other missed work, one-shots,
    // a skipped transition, or anything that predates an edit or manual pause.
    void ScheduleDisplayRecovery(DateTimeOffset now, bool resume)
    {
        if (!State.RecoverMonitor || blocked || restricted || store.Uncertain || !resume && !store.NewBoot) return;
        var since = now.AddHours(-24);
        if (State.RecoveryFrom is { } boundary && boundary > since) since = boundary;
        if (since >= now) return;
        // An intentionally skipped latest slot vetoes replay of an older slot. At
        // that same instant a holiday substitute takes priority over a skipped rule.
        var slots = Planner.Range(State.Rules.Where(r => r.Monitor && r.Calendar), since, now, zone,
            maxPerRule: 3, includeSkips: true).ToArray();
        if (slots.Length == 0) return;
        var last = slots.LastOrDefault(o => o.Due == slots[^1].Due && DateRules.Exclusion(o.Rule, o.Due, zone) == null);
        if (last.Rule == null || last.Rule.Trigger == Trigger.Once) return;
        var ready = now.AddSeconds(3);
        if (started.AddSeconds(State.Settings.StartWait) > ready) ready = started.AddSeconds(State.Settings.StartWait);
        var cutoff = last.Due.AddHours(24);
        if (ready > cutoff) return;
        var expires = ready.AddSeconds(90);
        if (expires > cutoff) expires = cutoff;
        var tick = uptime();
        var origin = resume ? "resume/" + tick : "start";
        // Include the input that woke the machine, even if it preceded the first tick.
        recovery = new(last.Rule, $"display/{store.Boot}/{origin}/{last.Key}", ready,
            expires, resume ? Math.Max(0, tick - 2000) : 0);
    }

    void RecoverDisplay(DateTimeOffset now, List<Occurrence> due)
    {
        if (recovery is not { } request) return;
        if (blocked || restricted || !State.RecoverMonitor || store.Uncertain || now > request.Expires ||
            due.Any(o => o.Rule.Monitor) || pending.Values.Any(j => j.O.Rule.Monitor) ||
            !State.Rules.Contains(request.Rule))
        {
            recovery = null;
            return;
        }
        if (now < request.Ready) return;
        bool interactive = Online && active is { Locked: false } && agentGeneration == State.Generation;
        bool verified = !string.IsNullOrEmpty(hardware) && State.VerifiedDisplays.Contains(hardware);
        bool off = request.Rule.Action == ActionKind.MonitorOff;
        if (!interactive && (off || !verified) && now < request.Expires.AddSeconds(-1)) return;
        recovery = null;
        // An imminent schedule wins over a recovery command.
        if (queue.UnorderedItems.Any(item => item.Element.Rule.Monitor && item.Priority <= now.AddSeconds(5))) return;
        var item = new Occurrence(request.Rule, now, request.Slot);
        if (!store.Claim(item, now)) return;
        // Never fall back to an unattended display-off when input cannot be verified.
        // Check here, on the next pulse and immediately before the physical command.
        if (off && (!interactive || !IdleForRecovery(active!, request.InputBoundary)))
            store.Finish(item, Result.Skip(AgentMessages.KeepDisplay), now);
        else if (!interactive && !verified && !demo)
            store.Finish(item, Result.Skip("무인 모니터 제어 미검증"), now);
        else Start(item, off ? request.InputBoundary : null);
    }

    bool IdleForRecovery(Session session, long boundary) =>
        !session.Locked && uint.TryParse(session.InputEpoch, out var input) && AgentMessages.IdleSince(uptime(), boundary, input);

    // A schedule for one screen runs only after a local approval of that screen. Checked at start and before each dispatch,
    // so a revoked approval holds work that is already queued.
    bool ScreenApproved(Schedule rule) => !rule.Monitor || rule.Display == null || DisplayTargets.Approved(State.VerifiedDisplays, rule.Display);
}
