using Microsoft.Data.Sqlite;
using WinAutoTask.Core;

namespace WinAutoTask.Service;

public sealed partial class Coordinator
{
    const int TrayReplySeconds = 20, WorkerReplySeconds = 8;
    sealed class Job(Occurrence o, DateTimeOffset target, JobSession? owner)
    {
        public readonly Occurrence O = o;
        public readonly JobSession? Owner = owner;
        public DateTimeOffset Target = target;
        public bool Sent, Prompt, Deferred, Canceled, DisplayCatchUp;
        public WarningSession? Warning;
        public bool Approved => !Prompt && Warning != null;
        public DateTimeOffset Delivery => Prompt ? Target.AddSeconds(-60) : Target;
        public Peer Recipient;
        public long? NoInputSince { get; init; }
        public DateTimeOffset Expires;
        public CancellationTokenSource Cancel = new();
        public Task<Result>? Work;
        public bool Waiting => !Sent && !Canceled && Work == null && !Cancel.IsCancellationRequested;
    }
    readonly RecentSet<string> announced = new(1024);
    readonly Queue<Dispatch> notices = [];
    // Allow two normal tray pulses before delivery. A deferred warning becomes due
    // a minute before its action. Keep active deliveries and cancellations responsive.
    bool NeedsFastPolling(DateTimeOffset now)
    {
        if (pending.Count == 0) return false;
        var soon = now.AddSeconds(3);
        foreach (var j in pending.Values)
        {
            // A sent cancellation can still get a reply. A deferred or unsent
            // job parked behind a storage hold cannot, even after its due time.
            if (j.Sent ? now < j.Expires : !blocked && !j.Canceled && (j.Work != null || j.Delivery <= soon))
                return true;
        }
        return false;
    }
    // Called after the edit commits. Keep the original claim, token and deadline.
    // A generation change still withdraws every delivery that could have started.
    bool CanKeepNotice(Operation change, Job j)
    {
        if (change is not (Operation.Save or Operation.Settings) || j.O.Rule.Action != ActionKind.Notice ||
            j.Sent || j.Work != null || j.Canceled || j.Cancel.IsCancellationRequested || j.Warning != null ||
            blocked || restricted || !Online || active!.Locked || j.Owner?.Matches(activeTray) != true ||
            !StillIdle(j) || !State.Rules.Contains(j.O.Rule)) return false;
        var now = Now;
        return now >= j.Delivery && !Planner.TooLate(j.Delivery, now) && !ClockDiscontinuity(now, awake(), uptime());
    }
    void Start(Occurrence o, long? noInputSince = null, bool displayCatchUp = false)
    {
        var rule = o.Rule;
        if(!Eligible(rule)){store.Finish(o,Result.Skip("복구 후 모니터 예약만 실행"),Now);return;}
        if(pending.Count>=256){store.Finish(o,Result.Skip("동시 실행 한도"),Now);return;}
        if (!ScreenApproved(rule)) { store.Finish(o, Result.Skip(AgentMessages.ScreenApproval), Now); return; }
        if (demo) { store.Finish(o, Result.Ok("모의 실행 · 장치 제어 없음"), Now); return; }
        if (rule.Action == ActionKind.Wake)
        {
            store.Finish(o, Result.Unknown("깨우기 예약 도달 · 물리 상태 미확인"), Now);
            return;
        }
        JobSession? owner = null;
        bool interactive = rule.Trigger == Trigger.Hotkey || Readiness.NeedsSession(rule.Action) || rule.Power && rule.Warn;
        if (interactive || rule.Trigger == Trigger.Idle)
        {
            if (!Online || !Identified(activeTray)) { store.Finish(o, Result.Skip(NoConsole), Now); return; }
            if (active!.Locked && interactive)
            { store.Finish(o, Result.Skip(LockedConsole), Now); return; }
            owner = new(activeTray, active.Locked, rule.Trigger == Trigger.Idle ? active.InputEpoch : null);
            if (rule.Trigger == Trigger.Idle && rule.Action == ActionKind.MonitorOff)
            {
                // Pass the actual input tick through the existing recovery guard.
                long up = uptime();
                if (!uint.TryParse(active.InputEpoch, out uint tick) || Planner.IdleDelta((uint)up, tick) > up)
                { store.Finish(o, Result.Skip(AgentMessages.KeepDisplay), Now); return; }
                noInputSince = up - Planner.IdleDelta((uint)up, tick);
            }
        }
        // A new ON can reach the same pulse as an older, unsent OFF.
        // Resolve that here, before the tray starts either command.
        if (rule.Monitor && !displayCatchUp)
            foreach (var j in pending.Values)
                if (j.Waiting && ReplacesDisplay(rule, j))
                    j.Canceled = true;
        var target = o.Due;
        if (rule.Action == ActionKind.RandomShutdown) target = target.AddSeconds(Random.Shared.Next(1, int.Parse(rule.Value) * 60));
        if (rule.Power && rule.Warn) target = target.AddSeconds(60);
        pending.Add(Guid.NewGuid(), new(o, target, owner)
            { Prompt = rule.Power && rule.Warn, NoInputSince = noInputSince, DisplayCatchUp = displayCatchUp });
        NotifyAgent();
    }
    void Complete(Guid id, Result result)
    {
        if (!pending.Remove(id, out var j)) return;
        j.Cancel.Cancel();
        Audit.Log($"finish {j.O.Rule.Id:N} {result.Status}");
        j.Cancel.Dispose();
        store.Finish(j.O, result, Now);
    }
    void Announce(DateTimeOffset now)
    {
        if (blocked || restricted || !Online || active!.Locked || !State.Settings.EarlyNotice || demo) return;
        foreach (var item in queue.UnorderedItems)
        {
            var o = item.Element;
            if (o.Rule.Action is not (ActionKind.Shutdown or ActionKind.Restart) ||
                (o.Due - now).TotalSeconds is < 598 or > 600 || DateRules.Exclusion(o.Rule, o.Due, zone) != null) continue;
            if (!announced.Add(o.Rule.Id + "/" + o.Key)) continue;
            while(notices.Count>=256 || notices.TryPeek(out var notice) && notice.Expires<now)notices.Dequeue();
            notices.Enqueue(new(Guid.NewGuid(), o.Rule.Id, State.Generation, now.AddSeconds(3), o.Rule, Early: true));
            NotifyAgent();
        }
    }
    void ProcessJobs(DateTimeOffset now)
    {
        Announce(now);
        foreach (var (id, j) in pending.ToArray())
        {
            var r = j.O.Rule;
            if (j.Work != null)
            {
                if (j.Work.IsCompleted) Complete(id, j.Work.IsCompletedSuccessfully ? j.Work.Result : Result.Unknown("실행기 오류"));
                else if (now > j.Expires) Complete(id, Result.Unknown("장치 응답 제한 시간 초과"));
                continue;
            }
            if (j.Sent)
            {
                if (j.Canceled && (!Online || agentGeneration == State.Generation))
                    Complete(id, j.Prompt ? Result.Skip(AgentMessages.Pause) : Result.Unknown("취소 요청 · 완료 여부 미확인"));
                else if (now > j.Expires)
                    Complete(id, j.Prompt ? Result.Skip("경고 확인 만료") : Result.Unknown("트레이 응답 없음"));
                continue;
            }
            // A key can only be handed back on the pulse that submitted it.
            // Never fall back to an unattended worker after a partial failure.
            if (r.Trigger == Trigger.Hotkey)
            { Complete(id, Result.Skip(AgentMessages.Invalid)); continue; }
            if (blocked || j.Canceled || j.Cancel.IsCancellationRequested || !StillIdle(j))
            { Complete(id, Result.Skip(IdleChanged)); continue; }
            if (j.Approved && (!Online || active!.Locked))
            { Complete(id, Result.Skip(Online ? LockedConsole : NoConsole)); continue; }
            if (j.NoInputSince is long boundary && (!Online || !IdleForRecovery(active!, boundary)))
            { Complete(id, Result.Skip(AgentMessages.KeepDisplay)); continue; }
            if (!ScreenApproved(r)) { Complete(id, Result.Skip(AgentMessages.ScreenApproval)); continue; }
            var due = j.Delivery;
            if (now < due) continue;
            if (Planner.TooLate(due, now)) { Complete(id, Result.Skip("실행 시각 경과")); continue; }
            bool session = Readiness.NeedsSession(r.Action);
            if (j.Prompt || session || (r.Monitor && Online && !active!.Locked))
            {
                if (!Online || active!.Locked) Complete(id, Result.Skip(Online ? LockedConsole : NoConsole));
                continue;
            }
            if (r.Monitor && ApprovedDisplays() == null)
            { Complete(id, Result.Skip("무인 모니터 제어 미검증")); continue; }
            if (j.DisplayCatchUp && DisplayDueSoon(r, now, WorkerReplySeconds))
            { Complete(id, Result.Skip("동시 예약 충돌")); continue; }
            j.Expires = now.AddSeconds(r.Action == ActionKind.SyncTime ? 15 : WorkerReplySeconds);
            j.Cancel.CancelAfter(j.Expires - now);
            var cancel = j.Cancel.Token;
            // Count queue time in the final console check. Let a canceled worker
            // run its guards so it can report a skip before handoff.
            long queued = clock.GetTimestamp();
            j.Work = Task.Run(() => RunWorker(j, cancel, queued));
        }
    }
    static bool ReplacesDisplay(Schedule rule, Job j) =>
        (j.DisplayCatchUp || rule.Action == ActionKind.MonitorOn && j.O.Rule.Action == ActionKind.MonitorOff) &&
        Planner.SameTarget(rule, j.O.Rule);

    static bool ReadyForTray(Job j, Peer peer, Session session, DateTimeOffset now) =>
        j.Waiting && j.Owner?.Matches(peer) != false && SameInput(j, session) &&
        now >= j.Delivery && !Planner.TooLate(j.Delivery, now) &&
        (j.Prompt || j.O.Rule.Monitor || Readiness.NeedsSession(j.O.Rule.Action));

    string? TrayRefusal(Job j, Session session, DateTimeOffset now)
    {
        if (!ScreenApproved(j.O.Rule)) return AgentMessages.ScreenApproval;
        if (j.NoInputSince is long boundary && !IdleForRecovery(session, boundary)) return AgentMessages.KeepDisplay;
        if (j.DisplayCatchUp && DisplayDueSoon(j.O.Rule, now, TrayReplySeconds)) return "동시 예약 충돌";
        return null;
    }

    // A tray serializes pulses. Split a batch only for a strictly earlier
    // delivery, leaving time for the next fast pulse and a full console read.
    bool EarlierTrayWork(Job power, Request req, Peer peer, DateTimeOffset now)
    {
        if (pending.Count < 2 || Planner.TooLate(power.Delivery, now.AddMilliseconds(500) + ConsoleLimit)) return false;
        KeyPress[]? keys = null;
        foreach (var j in pending.Values)
        {
            if (j.Delivery >= power.Delivery || j.O.Rule.Trigger == Trigger.Hotkey ||
                !ReadyForTray(j, peer, req.Session!, now) || TrayRefusal(j, req.Session!, now) != null) continue;
            if (j.O.Rule.Monitor && req.Pressed is { Length: > 0 } &&
                (keys ??= Presses(req, now)).Any(key => ReplacesDisplay(key.Slot.Rule, j))) continue;
            return !ClockDiscontinuity(now, awake(), uptime());
        }
        return false;
    }

    static Result TrayResult(Result report)
    {
        string reason = AgentMessages.All.Contains(report.Reason) ? report.Reason : "실행 결과 수신";
        // A partial delivery cannot be recorded as a clean skip or success.
        if (reason is AgentMessages.InputPartial or AgentMessages.ClosePartial or AgentMessages.RestartIncomplete
            or AgentMessages.RestartCanceled or AgentMessages.DeliveryUnknown or AgentMessages.PanelPartial ||
            report is { Sent: true, Status: Outcome.Skipped })
            return Result.Unknown(reason);
        return report with { Reason = reason };
    }

    Response SessionRequest(Request req, Peer peer, ConsoleSample sample)
    {
        var now = Now;
        if (req.Op != Operation.Pulse)
        {
            if (req.Token == null || !pending.TryGetValue(req.Token.Value, out var j) || !j.Sent)
                return new("회차 만료");
            if (j.Prompt && now >= j.Expires)
            {
                Complete(req.Token.Value, Result.Skip("경고 확인 만료"));
                return new("회차 만료");
            }
            if (j.Expires < now) return new("회차 만료");
            if (j.Prompt && req.Op == Operation.Confirm && req.Result == null && !blocked && !j.Canceled && !j.Cancel.IsCancellationRequested)
            {
                if (CheckWarning(j, peer, sample.Token == req.Token ? sample.Console : null) is { } reason)
                {
                    Complete(req.Token.Value, Result.Skip(reason));
                    return new("회차 만료");
                }
                now = Now;
                if (ClockDiscontinuity(now, awake(), uptime()))
                {
                    Complete(req.Token.Value, Result.Skip("시각 변경 또는 복귀로 취소"));
                    return new("회차 만료");
                }
                if (req.Defer && !j.Deferred && now < j.Expires)
                {
                    j.Deferred = true; j.Sent = false; j.Warning = null; j.Target = j.Target.AddMinutes(10);
                }
                else if (!req.Defer && now >= j.Target.AddMilliseconds(-300) && now < j.Target.AddSeconds(2))
                {
                    j.Prompt = false; j.Sent = false;
                }
                else { Complete(req.Token.Value, Result.Skip("전원 확인 무효")); return new(); }
                // A deferred prompt and a subsequent logoff are distinct deliveries. Never reuse a consumed token.
                pending.Remove(req.Token.Value);
                pending.Add(Guid.NewGuid(), j);
            }
            else if (req.Op == Operation.Report && req.Result is { } result && Enum.IsDefined(result.Status))
            {
                if (!SameTray(j.Recipient, peer)) return new("회차 만료");
                var report = TrayResult(result);
                if (j.Prompt && (report.Sent || report.Status is Outcome.Success or Outcome.Unconfirmed)) return new("유효하지 않은 응답");
                Complete(req.Token.Value, report);
            }
            else return new("유효하지 않은 응답");
            return new();
        }
        var s = req.Session!;
        ObserveIdleSample(s, now, req.Token != null);
        List<Dispatch> tasks = [];
        var hotkeys = PulseBindings(req, peer, s.Locked, out var bindingVersion);
        var presses = restricted || s.Locked || req.Version != State.Generation || !Identified(peer) ||
            req.Pressed is not { Length: > 0 } ? [] : Presses(req, now);
        if (!blocked && !s.Locked && req.Version == State.Generation)
        {
            for (int i = 0; i < presses.Length; i++)
            {
                var press = presses[i];
                bool claimed = false;
                try
                {
                    // The previous claim or an unlocked console read can take
                    // the rest of the four seconds. Never reset age at receipt.
                    if (!FreshPress(press)) continue;
                    // Fresh operator intent still replaces an older recovery
                    // if the database is busy and the new claim cannot commit.
                    SupersedeRecovery(press.Slot.Rule);
                    claimed = store.Claim(press.Slot, now);
                    if (!claimed) continue;
                    if (!FreshPress(press))
                    { store.Finish(press.Slot, Result.Skip(AgentMessages.Invalid), Now); continue; }
                    Start(press.Slot);
                }
                catch (Exception e) when (e is SqliteException or IOException)
                {
                    // The tray never sends these presses again. Record that they were not run, but don't run them late.
                    store.SkipLater(presses.Skip(claimed ? i + 1 : i).Select(p => p.Slot), now);
                    throw;
                }
            }
            while (notices.TryDequeue(out var n)) if (n.Expires >= now && n.Generation == State.Generation) tasks.Add(n);
            foreach (var (id, j) in pending)
            {
                if (!j.Waiting) continue;
                if (j.O.Rule.Trigger == Trigger.Hotkey && !CanSendKey(presses, j.O))
                { Complete(id, Result.Skip(AgentMessages.Invalid)); continue; }
                if (!ReadyForTray(j, peer, s, now)) continue;
                var due = j.Delivery;
                var r = j.O.Rule;
                if (TrayRefusal(j, s, now) is { } refusal)
                { Complete(id, Result.Skip(refusal)); continue; }
                if (r.Power && r.Warn)
                {
                    // A different job may have become due during the unlocked read.
                    if (sample.Token != id) continue;
                    var current = sample.Console;
                    if (current == null) { Complete(id, Result.Skip(NoConsole)); continue; }
                    if (j.Prompt) j.Warning = new(peer, current.Value);
                    else if (CheckWarning(j, peer, current) is { } reason)
                    { Complete(id, Result.Skip(reason)); continue; }
                }
                // A pulse can beat the first tick after a short suspend. Earlier
                // writes in this request can also consume the delivery window.
                var dispatch = Now;
                if (dispatch < due || Planner.TooLate(due, dispatch) || ClockDiscontinuity(dispatch, awake(), uptime()))
                { Complete(id, Result.Skip("실행 시각 경과")); continue; }
                j.Sent = true; j.Recipient = peer;
                j.Expires = j.Prompt ? j.Target.AddSeconds(2) : now.AddSeconds(r.Action == ActionKind.Keys ? 310 : TrayReplySeconds);
                tasks.Add(new(id, r.Id, State.Generation, j.Prompt ? j.Target : j.Expires, r, j.Prompt, j.Deferred,
                    NoInputSince: j.NoInputSince));
            }
        }
        // The keys stay registered until the tray hears about a storage wait. A press in that moment is recorded only.
        // A press during a hold that an operator asked for is ignored as before.
        else if (transient && !fault && !State.Paused && !pauseRequested && highWater == null)
            store.SkipLater(presses.Select(p => p.Slot), now);
        return new(Jobs: tasks.ToArray(), Generation: State.Generation, Hotkeys: hotkeys, Paused: blocked, DoubleClick: State.Settings.DoubleClick,
            CanEdit: peer.Operator, Signal:revision, MonitorOnly:restricted, Alert: ServiceAlert, FastPulse:NeedsFastPolling(now) ||
                (!blocked && State.Rules.Any(NearIdleDeadline))) { HotkeyVersion = bindingVersion };
    }
    Schedule[]? bindingSource;
    Schedule[] bindings = [];
    Guid bindingId;
    HotkeyClock? bindingClock;
    Peer bindingTray;
    int bindingGeneration;
    long bindingSince;
    HotkeyClock HotkeyNow => new(uptime(), awake());
    // Both generations and rule revisions can repeat after restoring an older DB.
    // Issue a new identity for each immutable list, even for an in-process restore.
    Schedule[]? PulseBindings(Request req, Peer peer, bool locked, out Guid? version)
    {
        version = null;
        if (blocked || restricted || locked)
        {
            bindingClock = null;
            return [];
        }
        if (!ReferenceEquals(bindingSource, State.Rules))
        {
            bindingSource = State.Rules;
            bindings = bindingSource.Where(r => r.Enabled && r.Trigger == Trigger.Hotkey).ToArray();
            bindingClock = null;
        }
        if (bindings.Length == 0)
        {
            // Negotiate timestamp support even on an idle-only installation.
            if (req.Token != null) version = Guid.Empty;
            return bindings;
        }
        var now = HotkeyNow;
        if (bindingClock is not { } previous || now.CrossedWake(previous) || !SameTray(bindingTray, peer) ||
            bindingGeneration != State.Generation || req.Version < 0)
        {
            bindingId = Guid.NewGuid();
            bindingSince = now.Uptime;
            bindingGeneration = State.Generation;
            bindingTray = peer;
        }
        bindingClock = now;
        if (req.Token == null) return bindings;
        version = bindingId;
        return req.Token == bindingId && req.Version == State.Generation ? null : bindings;
    }
    // The tray supplies whole seconds. Switch to the short interval early enough for a
    // 1.5 s normal pulse and rounding. Never extrapolate elapsed idle time to issue a job.
    bool NearIdleDeadline(Schedule rule) => NearIdleDeadline(rule, 3);
    bool NearIdleDeadline(Schedule rule, int seconds)
    {
        if (!rule.Enabled || rule.Trigger != Trigger.Idle || !Eligible(rule) ||
            active is not { Locked: false, IdleSeconds: long idle } session || idle < rule.Minutes * 60L - seconds || !Online)
            return false;
        return idleEpoch.GetValueOrDefault(rule.Id) != (session.Id, session.InputEpoch);
    }
    readonly record struct KeyPress(Occurrence Slot, long At);
    KeyPress[] Presses(Request req, DateTimeOffset now)
    {
        // Only pre-delta trays lack a binding token and a Windows message time.
        if (req.Token != null && req.Token != bindingId) return [];
        var key = "key/" + req.RequestId.ToString("N");
        var result = new List<KeyPress>();
        foreach (var p in req.Pressed!.OfType<HotkeyPress>().DistinctBy(p => (p.Id, p.Revision)).Take(8))
        {
            if (p.Revision <= 0 || req.Token != null && p.PressedAtTick == null) continue;
            var rule = State.Rules.FirstOrDefault(r => r.Enabled && r.Trigger == Trigger.Hotkey &&
                r.Id == p.Id && r.Revision == p.Revision);
            if (rule != null) result.Add(new(new(rule, now, key), p.PressedAtTick ?? bindingClock?.Uptime ?? 0));
        }
        return result.ToArray();
    }
    bool FreshPress(KeyPress press)
    {
        var now = HotkeyNow;
        return bindingClock is { } pulse && !now.CrossedWake(pulse) &&
            press.At >= bindingSince && press.At <= pulse.Uptime && now.Fresh(press.At);
    }
    bool CanSendKey(KeyPress[] presses, Occurrence slot)
    {
        foreach (var press in presses)
            if (press.Slot == slot) return FreshPress(press);
        return false;
    }
}
