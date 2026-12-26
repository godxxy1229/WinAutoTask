using WinAutoTask.Core;

namespace WinAutoTask.Service;

public sealed partial class Coordinator
{
    const string SlotCollision = "동시 예약 충돌";
    // A tray logoff can be delivered and reported between ticks. Reserve through the
    // report for slots the scheduler has not seen yet, even though Complete removed it.
    DateTimeOffset? reportedPowerThrough;
    bool reviewPending;
    (long Tick, string Reason, bool FirstEnable) idleBoundary;
    (Session Source, long Since, bool Rounded, bool Negotiating)? idleSample;

    // Old trays round down to seconds and give a pulse two seconds to reach
    // the service. Their input tick is usable only if it fits that sample:
    // a lock or a sampling gap can reset idle without changing the input.
    const int LegacyIdleUncertaintyMs = 1000 + 2000;
    void ObserveIdleSample(Session session, DateTimeOffset now, bool versioned)
    {
        idleSample = null;
        if (session.Locked || session.IdleSeconds is not long seconds || seconds < 60) return;
        // Validate once at receipt. A contradictory timestamp must never
        // become usable merely because another scheduler tick has passed.
        long up = uptime(), minimum = seconds * 1000;
        if (session.IdleSinceTick is long since)
        {
            if (since >= 0 && since <= up - minimum) idleSample = (session, since, false, false);
            return;
        }

        long age = minimum + Math.Max(0, (long)(now - lastAgent).TotalMilliseconds);
        if (uint.TryParse(session.InputEpoch, out uint input))
        {
            long elapsed = Planner.IdleDelta((uint)up, input);
            if (elapsed <= up && elapsed >= minimum && elapsed - age < LegacyIdleUncertaintyMs)
            {
                idleSample = (session, up - elapsed, false, versioned);
                return;
            }
        }
        idleSample = (session, up - age, true, versioned);
    }

    // A condition has no calendar cursor. Build the same durable key for a
    // normal claim, a pause boundary and a retry after a failed write.
    Occurrence? DueCondition(Schedule rule, DateTimeOffset now, long up, Session? session, out string? missed)
    {
        missed = null;
        long seconds = rule.Minutes * 60L;
        if (rule.Trigger == Trigger.AfterBoot && up >= seconds * 1000 && !afterBoot.Contains(rule.Id))
        {
            var due = now.AddMilliseconds(seconds * 1000 - up);
            if (due <= started) missed = ClockGap;
            return new(rule, due, $"boot/{store.Boot}/{rule.Minutes}");
        }
        // Only a positive unlocked report can arm a rule. Never extrapolate
        // from an earlier pulse even when its threshold is known exactly.
        if (rule.Trigger != Trigger.Idle || session?.IdleSeconds is not long idle || idle < seconds ||
            idleSample is not { } sample || !ReferenceEquals(sample.Source, session))
            return null;
        string epoch = session.Id + "/" + session.InputEpoch;
        if (idleEpoch.GetValueOrDefault(rule.Id) == epoch) return null;

        // Compare on the boot clock. Conversion to wall time is only for
        // history, exclusions and the ordinary two-second delivery window.
        long tick = sample.Since + seconds * 1000;
        long after = tick - idleBoundary.Tick;
        if (after < 0 || !idleBoundary.FirstEnable && (after == 0 || sample.Rounded && after < LegacyIdleUncertaintyMs))
            missed = idleBoundary.Reason;
        var threshold = now.AddMilliseconds(tick - up);
        // Admission uses the threshold. Keep the full warning interval
        // measured from the positive pulse, even if that pulse was delayed.
        if (missed == null && rule.Power && rule.Warn && !Planner.TooLate(threshold, now))
            threshold = lastAgent.AddSeconds(seconds - idle);
        return new(rule, threshold, $"idle/{store.Boot}/{epoch}/{seconds}");
    }

    void MarkCondition(Schedule rule)
    {
        if (rule.Trigger == Trigger.AfterBoot) afterBoot.Add(rule.Id);
        if (rule.Trigger == Trigger.Idle && active is { } session)
            idleEpoch[rule.Id] = session.Id + "/" + session.InputEpoch;
    }

    // A stale tray report is evidence for a skip only. Never advance its
    // reported idle seconds to authorize a new occurrence.
    List<Occurrence> BlockedConditions(DateTimeOffset now, long up)
    {
        List<Occurrence> slots = [];
        foreach (var rule in State.Rules)
            if (rule.Enabled && !rule.Calendar && DueCondition(rule, now, up, active, out _) is { } slot)
                slots.Add(failedCondition is { Slot: var failed } && failed.Rule.Id == rule.Id && failed.Key == slot.Key ? failed : slot);
        return slots;
    }

    void RetireConditions(DateTimeOffset now, long up, string reason,
        List<Occurrence>? slots = null, Occurrence[]? held = null)
    {
        slots ??= BlockedConditions(now, up);
        if (failedCondition is { Slot: var failed } && !slots.Contains(failed))
            store.SkipBatch([failed], now, reason, zone);
        if (held is { Length: > 0 }) slots.RemoveAll(o => held.Contains(o));
        if (slots.Count > 0) store.SkipBatch(slots, now, reason, zone);
        // A BUSY/failed transaction leaves the entire batch eligible for retry.
        foreach (var slot in slots) MarkCondition(slot.Rule);
        if (failedCondition is { } item && held?.Contains(item.Slot) != true) failedCondition = null;
        // An empty profile enabled immediately has no preceding blocked
        // occurrence. Keep its first report at the instant of activation.
        idleBoundary = (up, reason, idleBoundary.FirstEnable && up == idleBoundary.Tick && active == null);
    }

    // Compare clocks sampled together, even when a small rollback left the cursor ahead.
    bool ClockDiscontinuity(DateTimeOffset now, long run, long up) =>
        Math.Abs((now - clockSample).TotalMilliseconds - (run - lastAwake)) > 1200 ||
        up - lastUptime - (run - lastAwake) > 1200;

    // Both Tick and Change hold gate. Change processes the old rules and rebuilds the queue
    // after saving. Only unchanged work may be admitted across that boundary.
    bool ProcessSlots(DateTimeOffset now, long run, long up, Func<Schedule, bool>? stillApplies = null)
    {
        bool gap = ClockDiscontinuity(now, run, up);
        bool register = false;
        if (gap)
        {
            foreach (var rule in State.Rules)
                if (rule.Enabled && Registrar.RequiresNextSlot(rule, cursor)) { register = true; break; }
            // Uptime includes sleep. A wall-clock jump alone cannot authorize a display recovery.
            bool resumed = up - lastUptime - (run - lastAwake) > 1200 &&
                Math.Abs((now - clockSample).TotalMilliseconds - (up - lastUptime)) <= 1200;
            if (now > cursor) Missed(cursor, now, ClockGap, resumed);
            recovery = null;
            if (resumed) ScheduleDisplayRecovery();
            if (now > cursor) { cursor = now; Rebuild(); }
            foreach (var (id, j) in pending)
            {
                if (j.O.Rule.Power && j.Work is { IsCompleted: false })
                {
                    // The worker may still be checking the console when this pass
                    // resets the clock sample. Keep the revocation past that reset.
                    if (j.Warning is { } warning) warning.Revoked ??= "복귀 후 만료";
                    j.Cancel.Cancel();
                }
                if (j.Work == null && (j.Prompt || !j.Sent && (j.Approved || j.Target <= now)))
                    Complete(id, Result.Skip("복귀 후 만료"));
            }
        }
        origin = null;

        // Decide eligibility once per occurrence. An expired, excluded or removed slot
        // still needs a ledger entry, but cannot occupy a target in this batch.
        List<(Occurrence Slot, string? Skip)>? due = null;
        void Add(Occurrence o, string? missed = null)
        {
            register |= Registrar.RequiresNextSlot(o.Rule, cursor);
            var skip = DateRules.Exclusion(o.Rule, o.Due, zone) ??
                (blocked ? "전체 일시 중지" : missed) ??
                (gap || Planner.TooLate(o.Due, now) ? "실행 시각 경과" :
                 o.Rule.Calendar && o.Due < started.AddSeconds(State.Settings.StartWait) ? "시작 대기 중" :
                 stillApplies != null && !stillApplies(o.Rule) ? "설정 변경 또는 대기" : null);
            (due ??= []).Add((o, skip));
            // Even a failed write must not bring back an older screen state after a storage wait.
            SupersedeRecovery(o.Rule);
        }
        while (queue.TryPeek(out var o, out var when) && when <= now)
        {
            queue.Dequeue();
            Add(o);
            Enqueue(o.Rule, when);
        }
        // Keep polling during negotiation. A rounded handshake pulse is
        // sufficient to retire blocked work, never to start or spend a live slot.
        var session = idleSample is { } sample && (blocked || !sample.Negotiating) && Online ? active : null;
        foreach (var rule in State.Rules)
            if (rule.Enabled && !rule.Calendar && DueCondition(rule, now, up, session, out var missed) is { } slot)
                Add(slot, missed);
        if (register && stillApplies == null && !blocked) Reconcile();

        if (reportedPowerThrough is { } end && (Planner.TooLate(now, end) || Planner.TooLate(end, now)))
            reportedPowerThrough = null;
        if (due == null && recovery == null && stillApplies == null) return false;
        // Complete only removes dictionary entries. No execution or new delivery during cleanup.
        foreach (var (id, job) in pending)
        {
            if (job.O.Rule.Monitor && FinishedDisplay(job, now) is { } result) Complete(id, result);
            else if (job.Prompt && job.Sent && now >= job.Expires) Complete(id, Result.Skip("경고 확인 만료"));
            else if (job.O.Rule.Power && job.Work == null && !job.Sent && Planner.TooLate(job.Delivery, now))
                Complete(id, Result.Skip("실행 시각 경과"));
        }
        if (due == null) return false;
        foreach (var (slot, skip) in due)
        {
            // A failed write leaves the trigger eligible for the recovery pass. A duplicate
            // is already durable and can be retired just like a new claim.
            bool claimed;
            try { claimed = store.Claim(slot, now); }
            catch (Exception e) when (!slot.Rule.Calendar && e is Microsoft.Data.Sqlite.SqliteException or IOException)
            {
                failedCondition = (slot, skip == null && slot.Rule.Action == ActionKind.MonitorOn && !Conflicts(slot, due));
                throw;
            }
            MarkCondition(slot.Rule);
            if (!claimed) continue;
            if (skip != null) store.Finish(slot, Result.Skip(skip), now);
            else if (Conflicts(slot, due)) store.Finish(slot, Result.Skip(SlotCollision), now);
            else Start(slot);
        }
        return true;
    }

    bool Conflicts(Occurrence slot, List<(Occurrence Slot, string? Skip)> due)
    {
        if (slot.Rule.Power && slot.Due <= reportedPowerThrough) return true;
        foreach (var (other, skip) in due)
            if (skip == null && other.Rule.Id != slot.Rule.Id && Planner.SameTarget(slot.Rule, other.Rule)) return true;
        foreach (var job in pending.Values)
        {
            // A scheduled display command supersedes an unstarted recovery. Once handed
            // over, the recovery reserves the same screens as any ordinary command.
            if (job.DisplayCatchUp && !job.Sent && job.Work == null) continue;
            if (Planner.SameTarget(slot.Rule, job.O.Rule)) return true;
        }
        return false;
    }

    // One last check under gate before either dispatch path. No hotkey can create
    // power work. If two jobs ever made it past admission, fail closed for both.
    void GuardPowerDispatch(DateTimeOffset now, long run)
    {
        if (blocked) return;
        int count = 0;
        foreach (var j in pending.Values)
            if (j.O.Rule.Power) count++;
        if (count == 0) return;
        bool gap = ClockDiscontinuity(now, run, uptime());
        if (!gap && count == 1) return;
        foreach (var (id, j) in pending)
        {
            if (!j.O.Rule.Power || j.Work != null || j.Sent && !j.Prompt) continue;
            if (count > 1) Complete(id, Result.Skip(SlotCollision));
            else if (j.Prompt || j.Approved || j.Target <= now) Complete(id, Result.Skip("복귀 후 만료"));
        }
    }
}
