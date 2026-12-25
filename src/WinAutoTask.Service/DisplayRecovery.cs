using WinAutoTask.Core;

namespace WinAutoTask.Service;

public sealed partial class Coordinator
{
    sealed record DisplayRequest(Schedule Rule, string Slot, DateTimeOffset Ready, DateTimeOffset Expires, long InputBoundary);
    // One request per screen. A request for every screen comes first and later screen commands follow it.
    DisplayRequest[]? recovery;
    // The first tick after a suspend, or the start of this process. Tick and InputBoundary are system uptimes.
    sealed record RecoveryOrigin(DateTimeOffset At, long Tick, long InputBoundary, bool Resume);
    // Set until the displays are planned. It outlives a storage wait, so a late plan still uses the original time.
    RecoveryOrigin? origin;
    // A failed open can already have recorded this boot. The next attempt no longer sees it as new.
    bool newBoot;
    long seenAwake, seenUptime;

    void ObserveStart()
    {
        origin = new(started, lastUptime, 0, false);
        newBoot = store.NewBoot;
        (seenAwake, seenUptime) = (lastAwake, lastUptime);
    }

    // Runs on every tick, including those that cannot write. The scheduling cursor stays behind during a storage wait.
    void ObserveWake(DateTimeOffset now) => ObserveWake(now, awake(), uptime());
    void ObserveWake(DateTimeOffset now, long run, long up)
    {
        long ran = run - seenAwake;
        // Include the input that woke the machine, even if it preceded the first tick or a blocked write delayed that tick.
        if (up - seenUptime - ran > 1200) origin = new(now, up, Math.Max(0, up - Math.Max(2000, ran)), true);
        (seenAwake, seenUptime) = (run, up);
    }

    void DropRecovery()
    {
        recovery = null;
        origin = null;
    }

    // The store accepts writes again. Call before the clocks are anchored to the end of the wait.
    void ContinueRecovery(DateTimeOffset now, long up)
    {
        bool Matches(DateTimeOffset at, long tick) => Math.Abs((now - at).TotalMilliseconds - (up - tick)) <= 1200;
        // A wall clock change during the wait makes the original times unusable.
        if (!Matches(clockSample, lastUptime) || origin is { } from && !Matches(from.At, from.Tick)) DropRecovery();
        var after = origin?.At ?? cursor;
        ScheduleDisplayRecovery();
        if (recovery == null) return;
        // Commands that came due during the wait were recorded as missed. They still replace an older display state.
        foreach (var o in Planner.Range(State.Rules.Where(r => r.Monitor), after, now, zone, maxPerRule: 1, includeSkips: true))
            SupersedeRecovery(o.Rule);
    }

    // Reconstruct a display state only. Never replay other missed work, one-shots,
    // a skipped transition, or anything that predates an edit or manual pause.
    void ScheduleDisplayRecovery()
    {
        // Until the store opens, neither the opt-in nor a new boot is known.
        if (transient || origin is not { } from) return;
        DropRecovery();
        if (!State.RecoverMonitor || blocked || restricted || store.Uncertain || !from.Resume && !newBoot) return;
        var now = from.At;
        var since = now.AddHours(-24);
        if (State.RecoveryFrom is { } boundary && boundary > since) since = boundary;
        if (since >= now) return;
        var plan = DisplayRestore.Plan(State.Rules, since, now, zone);
        if (plan.Length == 0) return;
        var ready = now.AddSeconds(3);
        if (started.AddSeconds(State.Settings.StartWait) > ready) ready = started.AddSeconds(State.Settings.StartWait);
        var source = from.Resume ? "resume/" + from.Tick : "start";
        List<DisplayRequest> requests = [];
        foreach (var last in plan)
        {
            var cutoff = last.Due.AddHours(24);
            if (ready > cutoff) continue;
            // A screen command that follows an all-screen command keeps time to run after it.
            var expires = ready.AddSeconds(last.Rule.Display != null && plan[0].Rule.Display == null ? 120 : 90);
            if (expires > cutoff) expires = cutoff;
            requests.Add(new(last.Rule, $"display/{store.Boot}/{source}/{last.Key}", ready, expires, from.InputBoundary));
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

    // Retire both ordinary and recovery commands before admitting another slot. A timeout
    // after handoff says nothing about the actual state of the screen. Never retry that job.
    static Result? FinishedDisplay(Job job, DateTimeOffset now)
    {
        if (job.Work is { } worker)
        {
            if (worker.IsCompleted) return worker.IsCompletedSuccessfully ? worker.Result : Result.Unknown("실행기 오류");
            return now >= job.Expires ? Result.Unknown("장치 응답 제한 시간 초과") : null;
        }
        if (job.Sent) return now >= job.Expires ? Result.Unknown("트레이 응답 없음") : null;
        return Planner.TooLate(job.Delivery, now) ? Result.Skip("실행 시각 경과") : null;
    }

    int DisplayReplySeconds => Online && !active!.Locked ? TrayReplySeconds : WorkerReplySeconds;

    // Calendar slots include intentional skips. Boot and observed idle deadlines are outside the queue.
    bool DisplayDueSoon(Schedule rule, DateTimeOffset now, int seconds)
    {
        var through = now.AddSeconds(seconds);
        foreach (var (slot, due) in queue.UnorderedItems)
            if (due <= through && Planner.SameTarget(rule, slot.Rule) && DateRules.Exclusion(slot.Rule, due, zone) == null)
                return true;
        long? up = null;
        foreach (var next in State.Rules)
        {
            if (!next.Enabled || next.Calendar || !Planner.SameTarget(rule, next)) continue;
            if (next.Trigger == Trigger.AfterBoot && !afterBoot.Contains(next.Id) &&
                next.Minutes * 60000L - (up ??= uptime()) <= seconds * 1000L)
                return true;
            if (NearIdleDeadline(next, seconds)) return true;
        }
        return false;
    }

    void RecoverDisplay(DateTimeOffset now)
    {
        if (blocked || restricted || !State.RecoverMonitor || store.Uncertain) recovery = null;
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
        if (DisplayDueSoon(request.Rule, now, DisplayReplySeconds)) return true;
        var item = new Occurrence(request.Rule, now, request.Slot);
        if (!store.Claim(item, now)) return true;
        // Never fall back to an unattended display-off when input cannot be verified.
        // Check here, on the next pulse and immediately before the physical command.
        if (off && (!interactive || !IdleForRecovery(active!, request.InputBoundary)))
            store.Finish(item, Result.Skip(AgentMessages.KeepDisplay), now);
        else if (!interactive && !verified && !demo)
            store.Finish(item, Result.Skip("무인 모니터 제어 미검증"), now);
        else Start(item, off ? request.InputBoundary : null, displayCatchUp: true);
        return true;
    }

    bool IdleForRecovery(Session session, long boundary) =>
        !session.Locked && uint.TryParse(session.InputEpoch, out var input) && AgentMessages.IdleSince(uptime(), boundary, input);

    // A schedule for one screen runs only after a local approval of that screen. Checked at start and before each dispatch,
    // so a revoked approval holds work that is already queued.
    bool ScreenApproved(Schedule rule) => !rule.Monitor || rule.Display == null || DisplayTargets.Approved(State.VerifiedDisplays, rule.Display);
}
