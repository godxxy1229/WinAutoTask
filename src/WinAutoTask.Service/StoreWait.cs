using WinAutoTask.Core;

namespace WinAutoTask.Service;

// Scheduled work around a busy database. A slot that no write has claimed yet was certainly not delivered, so a monitor-on
// can still run inside the normal two second limit. Power, input and program actions are never started late.
public sealed partial class Coordinator
{
    internal const string StorageBusy = "저장소 사용 중";
    const string ClockGap = "서비스 또는 시계 공백";
    // The clocks may drift apart by less than this during a wait. More means a sleep or a clock change.
    const int WaitDriftMs = 500;
    readonly record struct SessionMark(int Id, bool Locked, string Input);
    // Taken when SQLite first reports BUSY. Any difference at the end of the wait means the slot is only recorded.
    sealed record StoreWait(State State, string? Hardware, SessionMark? Session, bool Changed)
    {
        public HashSet<Occurrence>? Collisions;
    }
    StoreWait? storeWait;
    HashSet<Occurrence>? interruptedDisplays;
    // Remember the original time and input key if the first claim itself
    // failed. A later heartbeat can already describe a different idle period.
    (Occurrence Slot, bool RetryOn)? failedCondition;
    // True from the start of an operator change until it is stored. A change that hits the lock still counts as a decision.
    bool changing;
    Occurrence[] held = [];
    SessionMark? heldSession;

    static SessionMark? Mark(Session? s) => s == null ? null : new(s.Id, s.Locked, s.InputEpoch);

    // Call before the wait begins. Only BUSY proves that the write did nothing and that the connection is still good.
    void ObserveStoreWait(int code)
    {
        if (code != 5 || fault) storeWait = null;
        else if (!transient) storeWait = new(State, hardware, Mark(Online ? active : null), changing)
            { Collisions = interruptedDisplays };
        interruptedDisplays = null;
        changing = false;
    }
    // An operator decision or an intervening input change invalidates the retry.
    void DropHeldSlots()
    {
        if (storeWait != null) storeWait = storeWait with { Changed = true };
    }

    // Compares with the last completed tick. A failed pass leaves those samples alone.
    bool Continuous(DateTimeOffset now, long run, long up)
    {
        long ran = run - lastAwake;
        return Math.Abs((now - clockSample).TotalMilliseconds - ran) <= WaitDriftMs && Math.Abs(up - lastUptime - ran) <= WaitDriftMs;
    }
    bool SameZone()
    {
        if (clock == TimeProvider.System) TimeZoneInfo.ClearCachedData();
        var local = clock.LocalTimeZone;
        return zone.Id == local.Id && zone.HasSameRules(local);
    }

    // The reason for slots missed during the wait, and the slots that may still run.
    (string Reason, Occurrence[] Held) AfterWait(DateTimeOffset now, long run, long up, List<Occurrence> conditions)
    {
        if (storeWait is not { } before || fault || highWater != null || State.Paused || !Continuous(now, run, up)) return (ClockGap, []);
        // A small correction can put an observed slot ahead of now and make
        // the last heartbeat look offline. Missed only covers through now.
        if (before.Collisions is { } rejected)
            store.SkipBatch(rejected.Where(o => o.Due > now), now, SlotCollision);
        if (before.Changed || !ReferenceEquals(before.State, State) || pauseRequested || restricted || lowDisk || store.Uncertain ||
            before.Hardware != hardware || before.Session != Mark(Online ? active : null)) return (StorageBusy, []);
        var from = now.AddSeconds(-2);
        if (from < cursor) from = cursor;
        // A monitor command for the same screen that is just as recent or about to run wins over the late one.
        var slots = Planner.Range(State.Rules.Where(r => r.Monitor), from, now.AddSeconds(DisplayReplySeconds), zone, includeSkips: true)
            .Concat(conditions.Where(o => o.Rule.Monitor && !Planner.TooLate(o.Due, now)))
            .Where(o => DateRules.Exclusion(o.Rule, o.Due, zone) == null && !store.HasClaim(o)).ToArray();
        bool Collision(Occurrence slot)
        {
            if (before.Collisions?.Contains(slot) == true) return true;
            if (!slots.Any(other => other.Rule.Id != slot.Rule.Id && Planner.SameTarget(slot.Rule, other.Rule)) &&
                !pending.Values.Any(j => (!j.DisplayCatchUp || j.Sent || j.Work != null) &&
                    Planner.SameTarget(slot.Rule, j.O.Rule) && FinishedDisplay(j, now) == null)) return false;
            // A second BUSY can outlast the other command's delivery window.
            if (slot.Rule.Calendar) (before.Collisions ??= []).Add(slot);
            return true;
        }
        // Keep the short retry for an otherwise eligible ON whose claim hit
        // BUSY. Conditions first reached inside the wait are only recorded.
        var ready = slots.Where(o => o.Rule.Action == ActionKind.MonitorOn && o.Due <= now && !Planner.TooLate(o.Due, now) &&
            (o.Rule.Calendar ? o.Due >= started.AddSeconds(State.Settings.StartWait) :
                failedCondition is { RetryOn: true } failed && o == failed.Slot && (o.Rule.Trigger != Trigger.Idle || Online)) &&
            !Collision(o)).ToArray();
        return (StorageBusy, ready.Length > 0 && SameZone() ? ready : []);
    }

    // Still inside the wait. If a claim is busy again, the next pass decides anew, and a slot already claimed is never repeated.
    void StartHeld(Occurrence[] slots)
    {
        if (slots.Length == 0) return;
        held = slots;
        heldSession = storeWait?.Session;
        foreach (var o in slots)
        {
            bool claimed = store.Claim(o, Now);
            MarkCondition(o.Rule);
            if (!claimed) continue;
            // The writes since the decision can wait too, and the PC can suspend during them.
            var now = Now;
            string? reason = !Continuous(now, awake(), uptime()) ? ClockGap : Planner.TooLate(o.Due, now) ? StorageBusy :
                pending.Values.Any(j => Planner.SameTarget(o.Rule, j.O.Rule)) ? "동시 예약 충돌" : null;
            if (reason != null) store.Finish(o, Result.Skip(reason), now);
            else Start(o, displayCatchUp: true);
        }
    }

    // Run before a held slot can be handed over. Returns the current time while one waits, because earlier writes in the same
    // pass can use up the rest of its two seconds.
    DateTimeOffset CheckHeld(DateTimeOffset now, Session? session)
    {
        if (storeWait is { Changed: false } before && before.Session != Mark(session)) DropHeldSlots();
        if (held.Length == 0) return now;
        now = Now;
        bool waiting = false;
        foreach (var (id, j) in pending.ToArray())
        {
            if (j.Sent || j.Work != null || !held.Contains(j.O)) continue;
            if (Planner.TooLate(j.O.Due, now) || Mark(session) != heldSession) Complete(id, Result.Skip(StorageBusy));
            else waiting = true;
        }
        if (!waiting) held = [];
        return now;
    }

    // Daily maintenance writes to the same database. Keep it away from scheduled work, but never for more than an hour.
    // The hour counts awake time, so a morning wake just before the first schedule does not use it up.
    const long MaintenanceTightMs = 30 * 60000, MaintenanceLimitMs = 60 * 60000;
    (DateTimeOffset Planned, long Since)? maintenanceHold;
    bool DeferMaintenance(DateTimeOffset now, long run)
    {
        if (maintenanceHold is not { } hold || hold.Planned != nextMaintenance) maintenanceHold = hold = (nextMaintenance, run);
        long waited = run - hold.Since;
        // In a long busy period a short pause between two schedules is enough.
        if (waited < MaintenanceLimitMs && NearWork(now, waited < MaintenanceTightMs ? 60 : 5)) return true;
        maintenanceHold = null;
        return false;
    }
    bool NearWork(DateTimeOffset now, int seconds)
    {
        // Slots during an indefinite pause are only recorded.
        if (State.Paused && State.Until == null) return false;
        if (pending.Count > 0 || recovery != null || queue.TryPeek(out _, out var due) && due <= now.AddSeconds(seconds)) return true;
        long up = uptime();
        return State.Rules.Any(r => r.Enabled && r.Trigger == Trigger.AfterBoot && !afterBoot.Contains(r.Id) &&
            r.Minutes * 60000L - up <= seconds * 1000L);
    }
}
