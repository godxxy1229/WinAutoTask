using Microsoft.Data.Sqlite;
using WinAutoTask.Core;

namespace WinAutoTask.Service;

public sealed partial class Coordinator
{
    const int TrayReplySeconds = 20, WorkerReplySeconds = 8;
    sealed class Job(Occurrence o, DateTimeOffset target)
    {
        public Occurrence O = o;
        public DateTimeOffset Target = target;
        public bool Sent, Prompt, Deferred, Canceled, DisplayCatchUp;
        public WarningSession? Warning;
        public bool Approved => !Prompt && Warning != null;
        public DateTimeOffset Delivery => Prompt ? Target.AddSeconds(-60) : Target;
        public int SessionId = -1;
        public long? NoInputSince;
        public DateTimeOffset Expires;
        public CancellationTokenSource Cancel = new();
        public Task<Result>? Work;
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
            if (j.Sent || j.Work != null || j.Canceled || j.Delivery <= soon) return true;
        return false;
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
        // A new slot or hotkey can arrive between claiming a recovery and handing it over.
        if (rule.Monitor && !displayCatchUp)
            foreach (var j in pending.Values)
                if (j.DisplayCatchUp && !j.Sent && j.Work == null && Planner.SameTarget(rule, j.O.Rule))
                    j.Canceled = true;
        var target = o.Due;
        if (rule.Action == ActionKind.RandomShutdown) target = target.AddSeconds(Random.Shared.Next(1, int.Parse(rule.Value) * 60));
        if (rule.Power && rule.Warn) target = target.AddSeconds(60);
        pending.Add(Guid.NewGuid(), new(o, target)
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
                    Complete(id, Result.Unknown("취소 요청 · 완료 여부 미확인"));
                else if (now > j.Expires)
                    Complete(id, j.Prompt ? Result.Skip("경고 확인 만료") : Result.Unknown("트레이 응답 없음"));
                continue;
            }
            if (blocked || j.Canceled || !StillIdle(r))
            { Complete(id, Result.Skip("중지 또는 유휴 조건 변경")); continue; }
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
            if (r.Monitor && (string.IsNullOrEmpty(hardware) || !State.VerifiedDisplays.Contains(hardware)))
            { Complete(id, Result.Skip("무인 모니터 제어 미검증")); continue; }
            if (j.DisplayCatchUp && DisplayDueSoon(r, now, WorkerReplySeconds))
            { Complete(id, Result.Skip("동시 예약 충돌")); continue; }
            j.Expires = now.AddSeconds(r.Action == ActionKind.SyncTime ? 15 : WorkerReplySeconds);
            j.Cancel.CancelAfter(j.Expires - now);
            var cancel = j.Cancel.Token;
            // A revoked queued confirmation must return its skip reason, even
            // when canceled before the thread pool starts the delegate.
            j.Work = r.Power
                ? Task.Run(() => RunPower(j, cancel))
                : Task.Run(() => execute(r, cancel), cancel);
        }
    }
    Response SessionRequest(Request req, Peer peer)
    {
        var now = Now;
        ObserveRollback(now);
        if (req.Op != Operation.Pulse)
        {
            if (req.Token == null || !pending.TryGetValue(req.Token.Value, out var j) || !j.Sent ||
                j.Expires < now) return new("회차 만료");
            if (j.Prompt && req.Op == Operation.Confirm && !blocked && !j.Canceled)
            {
                if (CheckWarning(j, peer, ReadPowerConsole(peer)) is { } reason)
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
            else if (req.Result is { } result && Enum.IsDefined(result.Status))
            {
                if (j.SessionId != peer.SessionId || j.Warning != null && !j.Warning.Matches(peer)) return new("회차 만료");
                var safe = AgentMessages.All.Contains(result.Reason) ? result.Reason : "실행 결과 수신";
                Complete(req.Token.Value, result with { Reason = safe });
            }
            else return new("유효하지 않은 응답");
            return new();
        }
        if (req.Version is < -1 or > int.MaxValue || req.Session is not { } s || s.Id != peer.SessionId || s.InputEpoch is not { Length: <= 64 } ||
            s.IdleSeconds is < 0 or > 315360000 || s.HotkeyError?.Length > 100) return new("잘못된 세션");
        if (pending.Count != 0) ObservePowerPulse(peer, s, req.Version);
        active = s; lastAgent = now;
        agentGeneration = (int)req.Version;
        List<Dispatch> tasks = [];
        var hotkeys = blocked || restricted || s.Locked ? [] : State.Rules.Where(r => r.Enabled && r.Trigger == Trigger.Hotkey).ToArray();
        var presses = restricted || s.Locked || req.Version != State.Generation ? [] : Presses(req, now);
        if (!blocked && !s.Locked && req.Version == State.Generation)
        {
            for (int i = 0; i < presses.Length; i++)
            {
                bool claimed = false;
                try
                {
                    SupersedeRecovery(presses[i].Rule);
                    claimed = store.Claim(presses[i], now);
                    if (claimed) Start(presses[i]);
                }
                catch (Exception e) when (e is SqliteException or IOException)
                {
                    // The tray never sends these presses again. Record that they were not run, but don't run them late.
                    store.SkipLater(presses.Skip(claimed ? i + 1 : i), now);
                    throw;
                }
            }
            while (notices.TryDequeue(out var n)) if (n.Expires >= now && n.Generation == State.Generation) tasks.Add(n);
            foreach (var (id, j) in pending)
            {
                if (j.Canceled || j.Sent || j.Work != null) continue;
                if (j.O.Rule.Trigger == Trigger.Idle && (s.IdleSeconds is not long seconds ||
                    seconds < j.O.Rule.Minutes * 60L || idleEpoch.GetValueOrDefault(j.O.Rule.Id) != s.Id + "/" + s.InputEpoch)) continue;
                var due = j.Delivery;
                if (now < due || Planner.TooLate(due, now)) continue;
                var r = j.O.Rule;
                if (!j.Prompt && (r.Power && r.Action != ActionKind.LogOff || r.Action == ActionKind.SyncTime)) continue;
                if (!ScreenApproved(r)) { Complete(id, Result.Skip(AgentMessages.ScreenApproval)); continue; }
                if (j.NoInputSince is long boundary && !IdleForRecovery(s, boundary))
                {
                    // Dictionary.Remove does not invalidate a .NET 10 enumerator.
                    Complete(id, Result.Skip(AgentMessages.KeepDisplay));
                    continue;
                }
                // The reply timeout starts on this pulse, which can be later than the claim.
                if (j.DisplayCatchUp && DisplayDueSoon(r, now, TrayReplySeconds))
                { Complete(id, Result.Skip("동시 예약 충돌")); continue; }
                if (r.Power && r.Warn)
                {
                    var current = ReadPowerConsole(peer);
                    if (current == null) { Complete(id, Result.Skip(NoConsole)); continue; }
                    if (j.Prompt) j.Warning = new(peer, current.Value);
                    else if (CheckWarning(j, peer, current) is { } reason)
                    { Complete(id, Result.Skip(reason)); continue; }
                    var dispatch = Now;
                    if (dispatch < due || Planner.TooLate(due, dispatch) || ClockDiscontinuity(dispatch, awake(), uptime()))
                    { Complete(id, Result.Skip("실행 시각 경과")); continue; }
                }
                j.Sent = true; j.SessionId = s.Id;
                j.Expires = j.Prompt ? j.Target.AddSeconds(2) : now.AddSeconds(r.Action == ActionKind.Keys ? 310 : TrayReplySeconds);
                tasks.Add(new(id, r.Id, State.Generation, j.Prompt ? j.Target : j.Expires, r, j.Prompt, j.Deferred,
                    NoInputSince: j.NoInputSince));
            }
        }
        // The keys stay registered until the tray hears about a storage wait. A press in that moment is recorded only.
        // A press during a hold that an operator asked for is ignored as before.
        else if (transient && !fault && !State.Paused && !pauseRequested && highWater == null) store.SkipLater(presses, now);
        return new(Jobs: tasks.ToArray(), Generation: State.Generation, Hotkeys: hotkeys, Paused: blocked, DoubleClick: State.Settings.DoubleClick,
            CanEdit: peer.Operator, Signal:revision, MonitorOnly:restricted, Alert: ServiceAlert, FastPulse:NeedsFastPolling(now) ||
                (!blocked && State.Rules.Any(NearIdleDeadline)));
    }
    // The tray supplies whole seconds. Switch to the short interval early enough for a
    // 1.5 s normal pulse and rounding. Never extrapolate elapsed idle time to issue a job.
    bool NearIdleDeadline(Schedule rule) => NearIdleDeadline(rule, 3);
    bool NearIdleDeadline(Schedule rule, int seconds)
    {
        if (!rule.Enabled || rule.Trigger != Trigger.Idle || !Eligible(rule) ||
            active is not { IdleSeconds: long idle } session || idle < rule.Minutes * 60L - seconds || !Online)
            return false;
        // Locked sessions may still have eligible system or approved display actions.
        // Continue to sample those thresholds, but stop after this input epoch is claimed.
        if (session.Locked && (Readiness.NeedsSession(rule.Action) || (rule.Power && rule.Warn))) return false;
        return idleEpoch.GetValueOrDefault(rule.Id) != session.Id + "/" + session.InputEpoch;
    }
    // A press counts only for the revision that was registered when the key was pressed.
    Occurrence[] Presses(Request req, DateTimeOffset now) => (req.Pressed ?? []).Distinct().Take(8)
        .Select(p => p is { Revision: > 0 } ? State.Rules.FirstOrDefault(r => r.Enabled && r.Trigger == Trigger.Hotkey &&
            r.Id == p.Id && r.Revision == p.Revision) : null)
        .OfType<Schedule>().Select(r => new Occurrence(r, now, "key/" + req.RequestId.ToString("N"))).ToArray();
}
