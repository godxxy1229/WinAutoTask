using WinAutoTask.Core;
namespace WinAutoTask.Service;

public readonly record struct Peer(bool Operator, bool Agent = false, int SessionId = -1);
public sealed partial class Coordinator : IAsyncDisposable
{
    readonly Store store;
    readonly IRegistrar registrar;
    readonly bool demo;
    readonly TimeProvider clock;
    DateTimeOffset started;
    readonly object gate = new();
    long revision;
    TaskCompletionSource<long> signal = new(TaskCreationOptions.RunContinuationsAsynchronously);
    void NotifyAgent()
    {
        signal.TrySetResult(++revision);
        signal=new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
    public async Task<Response> Watch(long observed,Peer peer,CancellationToken ct)
    {
        if(!peer.Agent||demo)return new("권한 없음");
        Task<long> next;
        lock(gate)
        {
            if(observed!=revision)return new(Signal:revision);
            next=signal.Task;
        }
        try{return new(Signal:await next.WaitAsync(TimeSpan.FromSeconds(7),ct));}
        catch(TimeoutException){return new(Signal:observed);}
    }
    TimeZoneInfo zone;
    readonly Dictionary<Guid, (long Version, string? Error)> replies = [];
    readonly Queue<Guid> replyOrder = new();
    readonly Dictionary<Guid, Job> pending = [];
    DateTimeOffset zoneCheck;
    readonly HashSet<Guid> afterBoot = [];
    readonly Dictionary<Guid, string> idleEpoch = [];
    readonly PriorityQueue<Occurrence, DateTimeOffset> queue = new();
    readonly Func<long> uptime;
    readonly Func<Schedule, CancellationToken, Task<Result>> execute;
    readonly Func<long> awake;
    long lastAwake;
    long lastUptime;
    DateTimeOffset clockSample;
    // A delayed database open can move the scheduling cursor to an old checkpoint.
    // Only compare elapsed time against a sample taken in this process.
    void Anchor(DateTimeOffset now) => Anchor(now, awake(), uptime());
    void Anchor(DateTimeOffset now, long run, long up)
    {
        cursor = clockSample = now;
        lastAwake = run;
        lastUptime = up;
    }
    Task<Registration>? sync;
    Task? backup;
    bool backupReserved;
    bool repeatSync;
    const int RegistrationIntervalMinutes = 15;
    int registrationRetryMinutes = 1;
    long syncSince, nextRegistrationCheck;
    DateTimeOffset cursor, lastAgent, nextMaintenance;
    DateTimeOffset? highWater;
    Session? active;
    Registration registration = new([], 0);
    bool fault, maintenanceFailed;
    string? hardware;
    State State => store.Current;
    DateTimeOffset Now => clock.GetUtcNow();
    bool Online => active != null && Now >= lastAgent && Now - lastAgent < TimeSpan.FromSeconds(4);
    bool blocked => State.Paused || pauseRequested || fault || transient || highWater != null;
    public Coordinator(Store store, bool demo, IRegistrar registrar, TimeProvider clock, Func<long> uptime,
        Func<Schedule, CancellationToken, Task<Result>> execute, string? hardware = null, Func<long>? awake = null, int failures = 0, bool spaceLow = false, bool historyUnavailable = false, bool spaceUnknown = false)
    {
        this.store = store; this.registrar = registrar; this.demo = demo; this.clock = clock; this.uptime = uptime; this.execute = execute;
        this.hardware = hardware;
        zone = clock.LocalTimeZone;
        this.awake = awake ?? (() => clock.GetUtcNow().ToUnixTimeMilliseconds());
        started = Now;
        Anchor(started);
        ObserveStart();
        restricted=store.Limited;
        fault=store.Unavailable;
        var old = store.Checkpoint;
        if (store.ClockReview) highWater = old ?? started;
        else if (old > started.AddSeconds(2)) highWater = old;
        historyReadFailed = historyUnavailable;
        spaceReadFailed = spaceUnknown;
        StartRecovery(failures, spaceLow);
        if (!fault && highWater == null)
        {
            try
            {
                if (!State.Paused && old.HasValue && old < started) Missed(old.Value, started, "서비스 중단 중 지나감");
                store.Cursor(started);
                if (failures > 0 && !blocked && !restricted) store.RecordRecovery(started);
            }
            catch (Microsoft.Data.Sqlite.SqliteException e) { StorageError(e); }
        }
        nextMaintenance = started.AddMinutes(5);
        // One verified backup, also across a service restart. A manual backup or
        // another explicitly confirmed replacement may still supersede it.
        if (store.ReplacedAt is { } replaced && replaced <= started && started - replaced < TimeSpan.FromDays(1))
            nextMaintenance = replaced.AddDays(1);
        Rebuild();
        ScheduleDisplayRecovery();
        if (sync == null) Reconcile();
    }
    public async ValueTask DisposeAsync()
    {
        Task? writing;
        lock (gate)
        {
            fault = true;
            foreach (var job in pending.Values) { job.Cancel.Cancel(); job.Cancel.Dispose(); }
            pending.Clear();
            writing = backup;
        }
        if (writing != null)
        {
            try { await writing.WaitAsync(TimeSpan.FromSeconds(8)); }
            catch (Exception e) { Audit.Log("Backup shutdown " + e.GetType().Name); }
        }
    }
    string[] Issues()
    {
        var list = registration.Errors.ToList();
        if (restricted && historyReadFailed) list.Add(HistoryIssue);
        if (spaceReadFailed) list.Add(SpaceIssue);
        if(restricted && !State.Paused)list.Add("복구 후 모니터 예약만 실행");
        if(transient)list.Add("저장소 응답 대기");
        if (fault) list.Add("저장소 이상 · 전체 실행 차단");
        if (store.Uncertain) list.Add("중지 기록 불일치 · 운영자 확인 필요");
        if (maintenanceFailed) list.Add("백업 실패 · 저장소 확인");
        if (highWater != null) list.Add(ClockIssue);
        if (pending.Values.Any(j => j.Canceled)) list.Add("진행 중인 작업 취소 확인 필요");
        if (State.Paused && Online && agentGeneration != State.Generation) list.Add("트레이 중지 응답 대기 중");
        if (!Online && agentGeneration >= 0 && State.Paused && agentGeneration != State.Generation) list.Add("트레이 연결 끊김 · 중지 응답 미확인");
        return list.ToArray();
    }
    int agentGeneration = -1;
    void Reconcile()
    {
        NotifyAgent();
        if (demo) { registration = new([], 0); return; }
        if (sync != null) { repeatSync = true; return; }
        var snapshot = State with { Paused = blocked || restricted };
        syncSince = uptime();
        registration = new(["Windows 예약 대조 중"], -1);
        sync = Task.Run(() => registrar.Apply(snapshot));
    }
    void CheckBackground(DateTimeOffset now)
    {
        if (sync?.IsCompleted == true)
        {
            registration = sync.IsCompletedSuccessfully ? sync.Result : new(["Windows 예약 상태 확인 실패"], -1);
            if (sync.IsFaulted) _ = sync.Exception;
            sync = null;
            // Only the check for the latest state counts. A queued change still
            // runs immediately, and resume waits for that check to succeed.
            if (repeatSync) { repeatSync = false; Reconcile(); }
            else if (registration.Errors.Length == 0)
            {
                registrationRetryMinutes = 1;
                nextRegistrationCheck = syncSince + RegistrationIntervalMinutes * 60_000L;
            }
            else
            {
                nextRegistrationCheck = uptime() + registrationRetryMinutes * 60_000L;
                registrationRetryMinutes = Math.Min(RegistrationIntervalMinutes, registrationRetryMinutes * 2);
            }
        }
        else if (sync != null && uptime() - syncSince > 10_000) registration = new(["Windows 예약 응답 지연 · 중지 결과 미확인"], -1);
        // A storage or clock hold can return from Tick before the periodic check.
        // Retry failed removals with a paused snapshot even throughout a long hold.
        else if (sync == null && registration.Errors.Length > 0 && (fault || transient || highWater != null) &&
            uptime() >= nextRegistrationCheck) Reconcile();
        if (backup?.IsCompleted == true)
        {
            maintenanceFailed = backup.IsFaulted; nextScan=0;
            if (backup.IsFaulted)
            {
                Audit.Log("Backup failed " + backup.Exception.GetBaseException().GetType().Name);
                // A busy database during the upgrade sweep must not delay the next
                // chance to take a verified snapshot for another full day.
                if (nextMaintenance > now.AddMinutes(5) &&
                    !ProtectedSnapshot(now))
                    nextMaintenance = now.AddMinutes(5);
            }
            backup = null;
        }
    }
    public void StopOnFault() { lock(gate)Protect(false); }
    string? CheckReplacement(Request request)
    {
        if (request.Version != State.Version) return "설정이 변경됐습니다. 새로 고친 뒤 다시 시도하세요.";
        if (!State.Paused || State.Until != null || highWater != null || store.Uncertain || fault || transient || pending.Count > 0)
            return "자동화를 기한 없이 중지하고 진행 중인 작업을 확인하세요.";
        if (request.Rules is not { Length: > 0 } rules) return "교체할 예약이 없습니다.";
        if (Validation.All(rules, request.Settings ?? State.Settings) is { } error) return error;
        if (!Validation.Fits(rules)) return "설정 용량 초과";
        var local = State.Rules.ToDictionary(r => r.Id);
        bool unchanged = rules.Length == local.Count && (request.Settings ?? State.Settings) == State.Settings;
        foreach (var rule in rules)
        {
            local.TryGetValue(rule.Id, out var previous);
            if (rule.Enabled && !ScheduleChanges.CanQuickEnable(rule) && rule != previous)
                return "개별 편집에서 동작을 확인한 후 켜세요.";
            if (previous == null || (rule with { Revision = previous.Revision }) != previous) unchanged = false;
        }
        return unchanged ? "바뀌는 예약 없음" : null;
    }

    // A future start is protected too. AcceptClock rebases it durably.
    bool ProtectedSnapshot(DateTimeOffset now) =>
        store.ReplacedAt is { } at && now - at < TimeSpan.FromDays(1);

    // Count removed identities rather than the net change. A single edit may add
    // rules while removing others. Reject malformed input in normal validation.
    Schedule[] Removed(Request req)
    {
        if (State.Rules.Length < 2 || req.Rules is not { } kept || kept.Any(r => r == null)) return [];
        var ids = kept.Select(r => r.Id).ToHashSet();
        return State.Rules.Where(r => !ids.Contains(r.Id)).ToArray();
    }

    public Response Handle(Request req, Peer peer)
    {
        if (req.Op is not (Operation.Backup or Operation.Replace or Operation.Save) || !peer.Operator) return HandleCore(req, peer);
        Task task;
        lock (gate)
        {
            Schedule[]? protectedRules = null;
            if (req.Op == Operation.Save)
            {
                if (replies.TryGetValue(req.RequestId, out var saved)) return new(saved.Error);
                var removed = Removed(req);
                if (removed.Length < 2 || req.Version != State.Version) return HandleCore(req, peer);
                if (ProtectedSnapshot(Now)) protectedRules = removed;
                if (Validation.All(req.Rules!, req.Settings ?? State.Settings) is { } invalid) return new(invalid);
                if (!Validation.Fits(req.Rules!)) return new("설정 용량 초과");
            }
            // A replacement or deletion refused below is still the operator's decision.
            if ((fault || transient) && req.Op != Operation.Backup) { DropRecovery(); DropHeldSlots(); }
            if (!fault && !transient) ObserveRollback(Now);
            if (req.Op == Operation.Replace)
            {
                if (replies.TryGetValue(req.RequestId, out var cached)) return new(cached.Error);
                if (CheckReplacement(req) is { } error) return new(error);
            }
            if (highWater != null) return new(ClockIssue);
            if (fault || transient || backupReserved || backup is { IsCompleted: false }) return new("저장소 확인 또는 백업 진행 중");
            task = backup = store.BackupAsync(Now, protectedRules: protectedRules);
            backupReserved = true;
        }
        // Reserve the single backup through the commit, even if a tick observes
        // the completed copy first. Never block the scheduler while waiting on disk.
        try
        {
            try { if (!task.Wait(TimeSpan.FromSeconds(8))) return new("백업 진행 중 · 나중에 확인하세요."); }
            catch { return new("백업 실패 · 저장소 확인"); }
            return req.Op == Operation.Backup ? new() : HandleCore(req, peer, prepared: true);
        }
        finally
        {
            lock (gate)
            {
                backupReserved = false;
                nextScan = 0;
            }
        }
    }

    Response HandleCore(Request req, Peer peer, bool prepared = false)
    {
        long arrived = awake();
        lock (gate)
        {
            var now = Now;
            if (req.Op == Operation.Health) return new(fault ? "저장소 오류" : null);
            if (req.Op == Operation.Read)
            {
                var visible = fault || pauseRequested ? State with { Paused = true, Until = null } : State;
                var state = peer.Operator ? visible : visible with { Rules = visible.Rules.Select(r => r with { Name = r.Label, Value = "", Hotkey = "" }).ToArray(), VerifiedDisplays = [] };
                var issues = Issues();
                if (!peer.Operator && issues.Length > 0)
                    issues = issues.Contains("Windows 예약 대조 중")
                        ? issues.Length == 1 ? ["Windows 예약 대조 중"] : ["Windows 예약 대조 중", "운영자 확인 필요"]
                        : ["운영자 확인 필요"];
                return new(View: new(state, started, now, demo, peer.Operator, Online,
                    issues,
                    fault||transient?[]:store.History(req.Page, req.Filter, now, req.AttentionOnly), peer.Operator ? hardware ?? "" : "", registration.Count, active?.HotkeyError, highWater != null, Metrics(peer.Operator),
                    fault || transient ? null : store.Attention(now), fault || transient || !peer.Operator ? null : store.Edits(now),
                    ResumeWaitingSince: ResumeWaiting(now), LastAgentResponse: lastAgent == default ? null : lastAgent,
                    ResumeHoldReason: ResumeHoldReason(now), AgentLocked: Online && active!.Locked,
                    BeforeInstall: peer.Operator && !fault && !transient ? store.BeforeInstall : null));
            }
            if (req.Op is Operation.Pulse or Operation.Report or Operation.Confirm)
            {
                if (!peer.Agent || demo) return new("권한 없음");
                if (req.Op == Operation.Pulse) CheckHeld(now, req.Session);
                return TimedSession(req, peer, arrived);
            }
            if (!peer.Operator) return new("운영자 권한이 필요합니다.");
            // A storage wait refuses the change, but an operator acted after the wake. Keep the displays as they are.
            if ((fault || transient) && req.Op != Operation.Reconcile) { DropRecovery(); DropHeldSlots(); }
            if(req.Op==Operation.Restore)return Restore(req);
            if (replies.TryGetValue(req.RequestId, out var cached)) return new(cached.Error);
            // A stop without a deadline always wins. A timed stop also authorizes
            // future execution, so a stale dialog must never shorten another hold.
            if (req.Op == Operation.Pause && req.Until != null)
            {
                if (req.Version != State.Version || pauseRequested)
                    return new("설정이 변경됐습니다. 새로 고친 뒤 다시 시도하세요.");
                if (highWater != null) return new(ClockIssue);
                if (store.Uncertain || restricted || fault)
                    return new("보호 중에는 자동 재개를 설정할 수 없습니다.");
            }
            if (fault||transient)
            {
                if(req.Op==Operation.Pause)
                {
                    if (req.Until is { } end && (end <= now || end > now.AddDays(2))) return new("기한이 유효하지 않습니다.");
                    RequestPause(req.Until);
                    if (transient) nextProbe = 0;
                }
                if (req.Op is Operation.Pause or Operation.Reconcile) { Reconcile(); return new("실행 차단 중 · Windows 예약 확인 중"); }
                return new("저장소 오류 · 복구 후 다시 시작하세요.");
            }
            if (req.Op != Operation.Pause && req.Version != State.Version) return new("설정이 변경됐습니다. 새로 고친 뒤 다시 시도하세요.");
            changing = true;
            string? error;
            try { error = Change(req, now, prepared); }
            catch (Microsoft.Data.Sqlite.SqliteException e) when (e.SqliteErrorCode == 5) { throw; }
            catch { changing = false; throw; }
            changing = false;
            replies[req.RequestId] = (State.Version, error);
            replyOrder.Enqueue(req.RequestId);
            if (replyOrder.Count > 128) replies.Remove(replyOrder.Dequeue());
            return new(error);
        }
    }
    void RequestPause(DateTimeOffset? until)
    {
        requestedUntil = until;
        pauseRequested = true;
        store.MarkPaused();
    }
    string ClockIssue => store.ClockReview ? "시스템 시각 변경 · 운영자 확인 필요" : "시계 역행 · 기존 시각까지 대기";
    void ObserveRollback(DateTimeOffset now, bool recovering = false)
    {
        if (highWater != null || fault && !recovering || store.Unavailable) return;
        // Uptime includes sleep. A leap unmatched by elapsed boot time must not
        // expire backups, archive slots or dispatch a future day's work.
        var leap = (now - clockSample).TotalMilliseconds - (uptime() - lastUptime);
        if (leap >= 300_000 && now > clockSample) store.RequireClockReview();
        else if (now >= clockSample.AddSeconds(-2)) return;
        highWater = clockSample;
        DropRecovery();
        if (!store.ClockReview) store.Cursor(clockSample);
        foreach (var (id, job) in pending.ToArray())
        {
            job.Cancel.Cancel();
            Complete(id, job.Work != null || job.Sent && !job.Prompt
                ? Result.Unknown("시각 변경 · 결과 미확인") : Result.Skip("시각 변경으로 취소"));
        }
        notices.Clear();
        Reconcile();
    }
    string? Change(Request req, DateTimeOffset now, bool protectedChange = false)
    {
        // Keep both clocks paired with the change's start, even if saving or canceling work blocks.
        // The next tick must still see any sleep or wall-clock jump during the change.
        long run = awake(), up = uptime();
        ObserveRollback(now);
        State next = State;
        switch (req.Op)
        {
            case Operation.AcceptClock:
                if(highWater==null)return "시각 확인이 필요하지 않습니다.";
                RequestPause(null);
                if (now > highWater.Value) Missed(highWater.Value, now, "서비스 또는 시계 공백");
                store.ResetClock(now);
                highWater=null;Anchor(now, run, up);
                if (started > now) started = now;
                zoneCheck=default;
                nextMaintenance=now.AddMinutes(5);
                if (store.ReplacedAt is { } replaced && replaced <= now && now - replaced < TimeSpan.FromDays(1))
                    nextMaintenance=replaced.AddDays(1);
                next=State with{Paused=true,Until=null};
                break;
            case Operation.Pause:
                if (req.Until is { } end && (end <= now || end > now.AddDays(2))) return "기한이 유효하지 않습니다.";
                RequestPause(req.Until);
                next = State with { Paused = true, Until = req.Until };
                break;
            case Operation.Resume:
                if (highWater != null) return ClockIssue;
                if (pending.Values.Any(j => j.Canceled)) return "진행 중인 작업을 확인하세요.";
                next = State with { Paused = false, Until = null };
                break;
            case Operation.Save:
            case Operation.Settings:
            case Operation.Replace:
                if (req.Op == Operation.Replace && CheckReplacement(req) is { } problem) return problem;
                if (req.Op == Operation.Save && req.Until <= now) return "예정 시각이 지났습니다. 일정을 다시 확인하세요.";
                var rules = req.Rules ?? State.Rules;
                var prefs = req.Settings ?? State.Settings;
                if (Validation.All(rules, prefs) is { } error) return error;
                if (!Validation.Fits(rules)) return "설정 용량 초과";
                var before = State.Rules.ToDictionary(r => r.Id);
                if (restricted && (!State.Paused || State.Until != null) &&
                    rules.Any(r => r.Enabled && r.Calendar && r.Monitor && before.GetValueOrDefault(r.Id) != r))
                    return "복구 후 모니터 예약만 실행";
                // Undo can recreate a removed ID between two pulses. Its old registration
                // must not match the replacement even when the key combination is identical.
                rules = rules.Select(r => r with { Revision = before.TryGetValue(r.Id, out var old)
                    ? old == r ? old.Revision : checked(old.Revision + 1)
                    : r.Trigger == Trigger.Hotkey ? checked((int)State.Version + 1) : 1 }).ToArray();
                next = State with { Rules = rules, Settings = prefs,
                    RecoverMonitor = req.Op == Operation.Settings ? req.RecoverMonitor ?? State.RecoverMonitor : State.RecoverMonitor };
                break;
            case Operation.Backup: return "백업 상태 확인 필요";
            case Operation.Reconcile: Reconcile(); return null;
            // Records an operator's local test of one screen. Topology approval and its revocation below still apply.
            case Operation.VerifyDisplay when DisplayTargets.FromApproval(req.DisplayId) is { } screen:
                if (DisplayTargets.Approve(State.VerifiedDisplays, screen) is not { } approved) return "승인할 수 있는 화면 수를 넘었습니다.";
                next = State with { VerifiedDisplays = approved }; break;
            case Operation.VerifyDisplay:
                if (demo || string.IsNullOrEmpty(hardware) || req.DisplayId != hardware) return "장비 정보를 확인할 수 없습니다.";
                next = State with { VerifiedDisplays = [hardware, .. DisplayTargets.Approvals(State.VerifiedDisplays)] }; break;
            case Operation.RevokeDisplay:
                next = State with { VerifiedDisplays = req.DisplayId == DisplayTargets.ClearScreens
                    ? State.VerifiedDisplays.Where(x => DisplayTargets.FromApproval(x) == null).ToArray() : [] };
                break;
            default: return "지원하지 않는 요청입니다.";
        }
        bool newRecoveryBoundary = next.RecoverMonitor != State.RecoverMonitor || next.Paused != State.Paused ||
            req.Op is Operation.Pause or Operation.Resume or Operation.AcceptClock or Operation.RevokeDisplay ||
            !next.Rules.Where(r => r.Monitor && r.Calendar).SequenceEqual(State.Rules.Where(r => r.Monitor && r.Calendar));
        if (newRecoveryBoundary)
        {
            next = next with { RecoveryFrom = next.RecoverMonitor ? now : null };
            // The operator's decision holds even if the writes below fail.
            DropRecovery();
        }
        // A temporary exception affects future occurrences only. Retain a dispatch
        // already in progress (including a delayed power prompt) and unrelated jobs.
        bool StillApplies(Schedule old) => next.Rules.Any(r => r.Id == old.Id && DisplayDelay.SameWork(old, r));
        bool reset = next.Paused != State.Paused || req.Op is Operation.Pause or Operation.Resume or Operation.RevokeDisplay
            || pending.Values.Any(j => !StillApplies(j.O.Rule));
        next = next with { Generation = State.Generation + (reset ? 1 : 0) };
        // Account for pre-change deadlines before replacing the queue. Pausing wins over a pending tick.
        if (highWater == null && now > cursor)
        {
            if (next.Paused || State.Paused)
                Missed(cursor, now, "전체 일시 중지");
            else if (now - cursor >= TimeSpan.FromSeconds(2))
                Missed(cursor, now, "중지 또는 설정 변경 중 경과");
            else
                foreach (var due in Planner.Range(State.Rules, cursor, now, zone, includeSkips: true))
                {
                    if (!store.Claim(due, now)) continue;
                    if (DateRules.Exclusion(due.Rule, due.Due, zone) is { } skip) store.Finish(due, Result.Skip(skip), now);
                    else if (!StillApplies(due.Rule) || due.Due < started.AddSeconds(State.Settings.StartWait) || blocked)
                        store.Finish(due, Result.Skip("설정 변경 또는 대기"), now);
                    else Start(due);
                }
        }
        var priorRules = State.Rules;
        if (!store.Save(next, now, protectedChange)) return "저장소 응답 대기";
        pauseRequested = false;
        requestedUntil = null;
        if (protectedChange) nextMaintenance = now.AddDays(1);
        if(req.Op==Operation.Resume && restricted && req.Version>=0){store.Unrestrict();restricted=false;}
        Audit.Log(req.Op + " rev=" + State.Version + " count=" + State.Rules.Length);
        if (reset)
        {
            foreach (var (token, j) in pending.ToArray())
            {
                j.Cancel.Cancel();
                if (j.Sent || j.Work != null) j.Canceled = true;
                else Complete(token, Result.Skip("변경 또는 중지됨"));
            }
        }
        if (highWater == null)
        {
            Anchor(now, run, up);
            store.Cursor(now);
        }
        if (priorRules != next.Rules)
        {
            // Keep only unchanged input / boot triggers. A new duration is a new condition.
            var unchanged = next.Rules.Where(r => r.Enabled && !r.Calendar && priorRules.Contains(r)).Select(r => r.Id).ToHashSet();
            afterBoot.RemoveWhere(id => !unchanged.Contains(id));
            foreach (var id in idleEpoch.Keys)
                if (!unchanged.Contains(id)) idleEpoch.Remove(id);
        }
        Rebuild();
        Reconcile();
        return null;
    }

    void Rebuild()
    {
        queue.Clear();
        foreach (var r in State.Rules.Where(r => r.Enabled)) Enqueue(r, cursor);
    }
    void Enqueue(Schedule rule, DateTimeOffset after)
    {
        foreach (var occurrence in Planner.Slots(rule, after, zone))
            queue.Enqueue(occurrence, occurrence.Due);
    }
    void Missed(DateTimeOffset from, DateTimeOffset to, string why, bool resumed = false, Occurrence[]? held = null)
    {
        store.SkipBatch(Planner.Range(State.Rules, from, to, zone, includeSkips: true).Where(o => held?.Contains(o) != true), to,
            State.Paused ? "전체 일시 중지" : why, zone, resumed && !blocked);
    }
    public void Tick()
    {
        lock (gate)
        {
            var now = Now;
            ObserveWake(now);
            CheckBackground(now);
            if (fault || transient)
            {
                if (!TryRecover()) return;
                // Its writes can be slow. Go on from the current time so that delay is not taken for a clock gap.
                now = Now;
                ObserveWake(now);
            }
            ObserveRollback(now);
            if (highWater is { } mark)
            {
                if (store.ClockReview || now < mark) return;
                if (now > mark) Missed(mark, now, "서비스 또는 시계 공백");
                highWater = null; Anchor(now); Rebuild(); Reconcile();
            }
            if (now >= zoneCheck)
            {
                if (clock == TimeProvider.System) TimeZoneInfo.ClearCachedData();
                var local = clock.LocalTimeZone;
                if (zone.Id != local.Id || !zone.HasSameRules(local)) { zone = local; Anchor(now); DropRecovery(); Rebuild(); Reconcile(); }
                zoneCheck = now.AddMinutes(1);
            }
            var monotonic = awake();
            var up = uptime();
            bool discontinuity = Math.Abs((now - cursor).TotalMilliseconds - (monotonic - lastAwake)) > 1200;
            // GetTickCount64 includes suspend time, QueryUnbiasedInterruptTime excludes it.
            // Wall-clock changes alone must never issue a monitor command.
            bool resumed = discontinuity && up - lastUptime - (monotonic - lastAwake) > 1200 &&
                Math.Abs((now - cursor).TotalMilliseconds - (up - lastUptime)) <= 1200;
            if (highWater == null && State.Paused && State.Until <= now && !store.Uncertain &&
                registration.Errors.Length == 0 && !pending.Values.Any(j => j.Canceled) && !AwaitingAgent)
                Change(new(Operation.Resume), now);
            var previousTick = cursor;
            bool gap = discontinuity && now > cursor;
            if (gap)
            {
                Missed(cursor, now, "서비스 또는 시계 공백", resumed);
                recovery = null;
                if (resumed) ScheduleDisplayRecovery();
                cursor = now;
                Rebuild();
                foreach (var (id, j) in pending.ToArray())
                    if (j.Work == null && (j.Prompt || !j.Sent && j.Target <= now)) Complete(id, Result.Skip("복귀 후 만료"));
            }
            // A wake that is still unplanned here followed an edit, a hold or a clock change.
            origin = null;
            List<Occurrence> due = [];
            while (queue.TryPeek(out var o, out var when) && when <= now)
            {
                queue.Dequeue(); due.Add(o); Enqueue(o.Rule, when);
            }
            foreach (var r in State.Rules)
            {
                if (!r.Enabled || r.Calendar) continue;
                if (r.Trigger == Trigger.AfterBoot && up >= r.Minutes * 60000L && !afterBoot.Contains(r.Id))
                    due.Add(new(r, now.AddMilliseconds(r.Minutes * 60000L - up), "boot/" + store.Boot + "/" + r.Minutes));
                if (r.Trigger == Trigger.Idle && Online && active is { IdleSeconds: long idle } && idle >= 0)
                {
                    long limit = r.Minutes * 60L;
                    string epoch = active.Id + "/" + active.InputEpoch;
                    if (idle >= limit && idleEpoch.GetValueOrDefault(r.Id) != epoch)
                    {
                        due.Add(new(r, now.AddSeconds(limit - idle), "idle/" + store.Boot + "/" + epoch + "/" + limit));
                    }
                    // One claim per distinct input epoch.
                }
            }
            if (!blocked && (gap && State.Rules.Any(r => r.Enabled && Registrar.RequiresNextSlot(r, previousTick)) ||
                due.Any(o => Registrar.RequiresNextSlot(o.Rule, previousTick)))) Reconcile();
            // Before any write can fail, so a storage wait cannot bring back an older display state.
            foreach (var o in due) SupersedeRecovery(o.Rule);
            foreach (var o in due)
            {
                // A failed transaction must leave the trigger eligible for the recovery pass.
                // A duplicate is already durable and can be retired just like a new claim.
                bool claimed = store.Claim(o, now);
                if (o.Rule.Trigger == Trigger.AfterBoot) afterBoot.Add(o.Rule.Id);
                if (o.Rule.Trigger == Trigger.Idle && active is { } session)
                    idleEpoch[o.Rule.Id] = session.Id + "/" + session.InputEpoch;
                if (!claimed) continue;
                string? reason = DateRules.Exclusion(o.Rule, o.Due, zone) ?? (blocked ? "전체 일시 중지" : gap || Planner.TooLate(o.Due, now) ? "실행 시각 경과" :
                    o.Rule.Calendar && o.Due < started.AddSeconds(State.Settings.StartWait) ? "시작 대기 중" :
                    due.Any(d => d.Rule.Id != o.Rule.Id && Planner.SameTarget(o.Rule,d.Rule) && DateRules.Exclusion(d.Rule, d.Due, zone) == null) ||
                        pending.Values.Any(j => BlocksSlot(j, now) && Planner.SameTarget(o.Rule,j.O.Rule)) ? "동시 예약 충돌" : null);
                if (reason != null) { store.Finish(o, Result.Skip(reason), now); continue; }
                Start(o);
            }
            if (recovery != null) RecoverDisplay(now);
            TimedJobs(CheckHeld(now, Online ? active : null));
            if (now >= cursor) cursor = now;
            clockSample = now;
            lastAwake = monotonic;
            lastUptime = up;
            // Only an indefinite pause has no automatic transition to runnable work.
            // Changes, due slots and controlled shutdown still persist the cursor.
            var interval = State.Paused && State.Until == null ? TimeSpan.FromMinutes(5) : TimeSpan.FromSeconds(30);
            if (store.Checkpoint == null || now - store.Checkpoint >= interval || due.Count > 0) store.Cursor(now);
            if (now >= nextMaintenance && !backupReserved && backup == null && highWater == null &&
                !ProtectedSnapshot(now) && !DeferMaintenance(now, monotonic))
            {
                backup = store.BackupAsync(now, true);
                nextMaintenance = now.AddHours(24);
            }
            if (!demo && sync == null && up >= nextRegistrationCheck) Reconcile();
        }
    }
}
