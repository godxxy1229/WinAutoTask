using WinAutoTask.Core;
namespace WinAutoTask.Service;

public readonly record struct Peer(bool Operator, bool Agent = false, int SessionId = -1, int ProcessId = 0, long LogonId = 0);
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
    readonly long startedUptime;
    long resumedUptime = -1;
    readonly HashSet<Guid> lateBootEdits = [];
    readonly HashSet<Guid> afterBoot = [];
    // Compare values from the pulse directly. Formatting a durable key is only
    // necessary for a new occurrence, not every time the scheduler wakes up.
    readonly Dictionary<Guid, (int Session, string Input)> idleEpoch = [];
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
    long nextPublishRetry;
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
        startedUptime = lastUptime;
        idleBoundary = (lastUptime, ClockGap, State.Rules.Length == 0);
        ObserveStart();
        restricted=store.Limited;
        fault=store.Unavailable;
        var old = store.Checkpoint;
        if (store.ClockReview) highWater = old ?? started;
        else if (old > started.AddSeconds(2)) highWater = old;
        historyReadFailed = historyUnavailable;
        spaceReadFailed = spaceUnknown;
        StartRecovery(failures, spaceLow);
        if (store.RetryOpen)
        {
            try { store.ObserveLockedPause(started); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException) { Protect(false); }
        }
        if (!fault)
        {
            try
            {
                LoadSchedulerClock(started, lastUptime);
                newBoot = store.NewBoot;
                if (highWater == null)
                {
                    if (!State.Paused && old.HasValue && old < started) Missed(old.Value, started, "서비스 중단 중 지나감");
                    store.Cursor(started, lastUptime, zone);
                    if (failures > 0 && !blocked && !restricted) store.RecordRecovery(started);
                }
            }
            catch (Microsoft.Data.Sqlite.SqliteException e) { StorageError(e); }
            catch (IOException e) { StorageError(e); }
            catch (UnauthorizedAccessException) { Protect(false); }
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
        if (store.RecoveryReviewRequired) list.Add(Store.RecoveryReviewMessage);
        if (maintenanceFailed || store.PublicationFailed) list.Add("백업 실패 · 저장소 확인");
        if (highWater != null) list.Add(ClockIssue);
        if (pending.Values.Any(j => j.Canceled)) list.Add("진행 중인 작업 취소 확인 필요");
        if (State.Paused && Online && agentGeneration != State.Generation) list.Add("트레이 중지 응답 대기 중");
        if (!Online && State.Paused && AwaitingAgent) list.Add("트레이 연결 끊김 · 중지 응답 미확인");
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
        // The sealed sandbox registrar never touches Windows or blocks. Keep
        // the same completion path without making its result depend on pool
        // availability. Real scheduler work always stays outside the gate.
        sync = registrar is SandboxRegistrar
            ? Task.FromResult(registrar.Apply(snapshot))
            : Task.Run(() => registrar.Apply(snapshot));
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
        if (request.Until <= Now) return "예정 시각이 지났습니다. 일정을 다시 확인하세요.";
        if (request.Version != State.Version) return "설정이 변경됐습니다. 새로 고친 뒤 다시 시도하세요.";
        if (!State.Paused || State.Until != null || highWater != null || store.Uncertain || fault || transient || pending.Count > 0)
            return "자동화를 기한 없이 중지하고 진행 중인 작업을 확인하세요.";
        if (request.Rules is not { Length: > 0 } rules) return "교체할 예약이 없습니다.";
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

    // Calendar comparisons and the final serialized size are pure work. Keep them
    // off the scheduler lock, and bind the result to this exact state instance.
    // Even a restore that reuses a version number invalidates the preparation.
    sealed record CheckedEdit(State Before, Schedule[] Rules, string? Error);
    internal Func<Schedule[], Preferences, string?> ValidateRules { get; set; } = Validation.All;
    CheckedEdit CheckEdit(Request req, State before)
    {
        var rules = req.Rules ?? before.Rules;
        string? error = ValidateRules(rules, req.Settings ?? before.Settings);
        if (error == null && !ReferenceEquals(rules, before.Rules))
        {
            var edit = Validation.PrepareEdit(before, rules, req.Settings ?? before.Settings, req.Op);
            rules = edit.Rules;
            if (edit.Excess > 0) error = "설정 용량 초과";
        }
        return new(before, rules, error);
    }

    public Response Handle(Request req, Peer peer)
    {
        if (!peer.Operator || req.Op is not (Operation.Backup or Operation.Replace or Operation.Save or Operation.Settings))
            return HandleCore(req, peer);
        CheckedEdit? edit = null;
        if (req.Op != Operation.Backup)
        {
            State before;
            lock (gate)
            {
                if (replies.TryGetValue(req.RequestId, out var cached)) return new(cached.Error);
                // Decline and suppress held display work before a recovery tick
                // can overtake this operator action, even for a stale request.
                if (fault || transient) return HandleCore(req, peer);
                before = State;
                if (req.Version != before.Version) return new("설정이 변경됐습니다. 새로 고친 뒤 다시 시도하세요.");
            }
            if (req.Rules != null) req = req with { Rules = (Schedule[])req.Rules.Clone() };
            edit = CheckEdit(req, before);
        }
        Task task;
        Task<Store.SnapshotDraft>? staging = null;
        lock (gate)
        {
            if (edit != null)
            {
                if (replies.TryGetValue(req.RequestId, out var cached)) return new(cached.Error);
                if (!ReferenceEquals(State, edit.Before)) return new("설정이 변경됐습니다. 새로 고친 뒤 다시 시도하세요.");
                if (req.Op == Operation.Settings && req.Rules == null) return HandleCore(req, peer, edit);
            }
            Schedule[]? protectedRules = null;
            // Legacy clients can combine the recovery preference and an explicit
            // rule set. Give any bulk removal the same protection as a Save.
            if (req.Op is Operation.Save or Operation.Settings)
            {
                var removed = Removed(req);
                if (removed.Length < 2) return HandleCore(req, peer, edit);
                if (req.Until <= Now) return new("예정 시각이 지났습니다. 일정을 다시 확인하세요.");
                if (ProtectedSnapshot(Now)) protectedRules = removed;
                if (edit!.Error != null) return new(edit.Error);
            }
            // A replacement or deletion refused below is still the operator's decision.
            if ((fault || transient) && req.Op != Operation.Backup) { DropRecovery(); DropHeldSlots(); }
            if (!fault && !transient) ObserveRollback(Now);
            if (req.Op == Operation.Replace)
            {
                if (edit!.Error != null) return new(edit.Error);
                if (CheckReplacement(req) is { } error) return new(error);
                // Older clients can send a settings-only import as a replacement,
                // including a different display order. Keep the current list and backup.
                if (edit.Rules.Length == State.Rules.Length && edit.Rules.ToHashSet().SetEquals(State.Rules))
                    return HandleCore(req with { Op = Operation.Settings, Rules = null, RecoverMonitor = null }, peer,
                        edit with { Rules = State.Rules });
            }
            if (highWater != null) return new(ClockIssue);
            if (fault || transient || backupReserved || backup is { IsCompleted: false }) return new("저장소 확인 또는 백업 진행 중");
            if (req.Op != Operation.Backup) staging = store.StageAsync(Now, protectedRules);
            task = backup = staging ?? store.BackupAsync(Now);
            backupReserved = true;
        }
        // Reserve the single backup through the commit, even if a tick observes
        // the completed copy first. Never block the scheduler while waiting on disk.
        try
        {
            try
            {
                if (!task.Wait(TimeSpan.FromSeconds(8)))
                {
                    if (staging != null)
                        _ = staging.ContinueWith(t => t.Result.Dispose(), CancellationToken.None,
                            TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);
                    return new("백업 진행 중 · 나중에 확인하세요.");
                }
            }
            catch (AggregateException e) when (e.GetBaseException() is Store.RecoveryReviewException)
            { return new(Store.RecoveryReviewMessage); }
            catch { return new("백업 실패 · 저장소 확인"); }
            if (staging == null) return new();
            using var draft = staging.Result;
            try { return HandleCore(req, peer, edit, draft); }
            finally { store.PublishCommitted(draft); }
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

    Response HandleCore(Request req, Peer peer, CheckedEdit? edit = null, Store.SnapshotDraft? prepared = null)
    {
        long arrived = awake();
        // Session handling holds the coordinator lock only while accessing state.
        // A slow Windows console lookup must not stall an operator's pause.
        if (req.Op is Operation.Pulse or Operation.Report or Operation.Confirm)
            return TimedSession(req, peer, arrived);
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
                bool readable = !fault && !transient;
                bool hasMore = false;
                var history = readable ? store.HistoryPage(req.Page, req.Filter, now, req.AttentionOnly, out hasMore) : [];
                var metrics = Metrics(peer.Operator);
                return new(View: new(state, started, now, demo, peer.Operator, Online,
                    issues,
                    history, peer.Operator ? hardware ?? "" : "", registration.Count, active?.HotkeyError, highWater != null, metrics,
                    fault || transient ? null : store.Attention(now), fault || transient || !peer.Operator ? null : store.Edits(now),
                    ResumeWaitingSince: ResumeWaiting(now), LastAgentResponse: lastAgent == default ? null : lastAgent,
                    ResumeHoldReason: ResumeHoldReason(now), AgentLocked: Online && active!.Locked,
                    BeforeInstall: peer.Operator && !fault && !transient ? store.BeforeInstall : null,
                    DataUnavailable: store.Unavailable)
                {
                    PauseSavePending = pauseRequested,
                    PendingResumeAt = fault || pauseRequested ? State.Until : null,
                    RequestedResumeAt = pauseRequested ? requestedUntil : null,
                    CanOverridePending = peer.Operator && pauseRequested && requestedUntil != null,
                    AutoMonitorOnRecovery = fault && transient && restricted && !pauseRequested && !store.Unavailable &&
                        (!State.Paused || State.Until != null),
                    MonitorOnlyAfterResume = restricted && State.Until != null && !pauseRequested,
                    HasMoreHistory = hasMore,
                    HistoryTruncated = readable && store.AttentionTruncated(now),
                    ClaimedSlots = readable ? store.FutureClaims(now, zone) : null,
                    Storage = peer.Operator ? storageReport : null
                });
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
            if (req.Op != Operation.Pause && req.Version != State.Version || edit != null && !ReferenceEquals(edit.Before, State))
                return new("설정이 변경됐습니다. 새로 고친 뒤 다시 시도하세요.");
            long beforeVersion = State.Version;
            changing = true;
            string? error;
            try { error = Change(req, now, prepared, edit); }
            catch (Store.ExpiredEdit) { error = "예정 시각이 지났습니다. 일정을 다시 확인하세요."; }
            catch (Exception e) when (State.Version != beforeVersion &&
                e is Microsoft.Data.Sqlite.SqliteException or IOException or UnauthorizedAccessException)
            {
                // Under gate only this edit can publish a new version. Keep changing set
                // until recovery records the operator decision, then cache the warning.
                if (e is Microsoft.Data.Sqlite.SqliteException sql) StorageError(sql);
                else if (e is IOException io) StorageError(io);
                else Protect(false);
                error = req.Op == Operation.Resume
                    ? "자동화 재개 설정이 저장됐습니다. 저장소가 복구되면 예약이 실행될 수 있습니다. 다시 요청하지 말고 새로 고침 후 자동화 상태와 실행 기록을 확인하세요."
                    : "변경 사항은 저장됐지만 후속 처리가 완료됐는지 확인할 수 없습니다. 다시 요청하지 말고 새로 고침 후 자동화 상태와 실행 기록을 확인하세요.";
            }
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
    string ClockIssue => !store.ClockReview ? "시계 역행 · 기존 시각까지 대기" :
        store.PauseReview ? "중지 중 지난 예약 불확실 · 시각과 예약 확인 필요" : "시스템 시각 변경 · 운영자 확인 필요";
    void ObserveRollback(DateTimeOffset now, long? up = null, bool recovering = false)
    {
        if (store.ClockReview || store.Unavailable) return;
        // A rollback freezes the trusted sample. After a restart the checkpoint
        // can still be ahead of our first reading. Allow a return to that mark,
        // but check the overshoot against elapsed uptime (including sleep).
        var trusted = highWater ?? clockSample;
        long elapsed = Math.Max(0, (up ?? uptime()) - lastUptime);
        if ((now - trusted).TotalMilliseconds - elapsed >= 300_000) reviewPending = true;
        if (!recovering && (fault || transient)) return;
        if (reviewPending)
        {
            // A busy write must not lose the decision if the clock changes again.
            store.RequireClockReview();
            reviewPending = false;
            if (highWater != null) { NotifyAgent(); return; }
        }
        else if (highWater != null || now >= clockSample.AddSeconds(-2)) return;
        highWater = clockSample;
        DropRecovery();
        if (!store.ClockReview) store.Cursor(clockSample, lastUptime, zone);
        foreach (var (id, job) in pending.ToArray())
        {
            job.Cancel.Cancel();
            Complete(id, job.Work != null || job.Sent && !job.Prompt
                ? Result.Unknown("시각 변경 · 결과 미확인") : Result.Skip("시각 변경으로 취소"));
        }
        notices.Clear();
        Reconcile();
    }
    string? Change(Request req, DateTimeOffset now, Store.SnapshotDraft? prepared = null, CheckedEdit? edit = null)
    {
        // Keep both clocks paired with the change's start, even if saving or canceling work blocks.
        // The next tick must still see any sleep or wall-clock jump during the change.
        long run = awake(), up = uptime();
        ObserveRollback(now, up);
        State next = State;
        switch (req.Op)
        {
            case Operation.AcceptClock:
                if(highWater==null)return "시각 확인이 필요하지 않습니다.";
                RequestPause(null);
                if (now > highWater.Value) Missed(highWater.Value, now, "서비스 또는 시계 공백");
                store.ResetClock(now, up);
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
                if (req.Until <= now) return "예정 시각이 지났습니다. 일정을 다시 확인하세요.";
                if (highWater != null) return ClockIssue;
                if (pending.Values.Any(j => j.Canceled)) return "진행 중인 작업을 확인하세요.";
                next = State with { Paused = false, Until = null };
                break;
            case Operation.Save:
            case Operation.Settings:
            case Operation.Replace:
                if (req.Op == Operation.Replace && CheckReplacement(req) is { } problem) return problem;
                if (req.Until <= now) return "예정 시각이 지났습니다. 일정을 다시 확인하세요.";
                if (edit == null) return "설정이 변경됐습니다. 새로 고친 뒤 다시 시도하세요.";
                if (edit.Error != null) return edit.Error;
                var rules = edit.Rules;
                var prefs = req.Settings ?? State.Settings;
                if (restricted && (!State.Paused || State.Until != null) &&
                    rules.Any(r => r.Enabled && r.Calendar && r.Monitor && !State.Rules.Contains(r)))
                    return "복구 후 모니터 예약만 실행";
                if (req.Until <= Now) return "예정 시각이 지났습니다. 일정을 다시 확인하세요.";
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
        ObserveWake(now, run, up);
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
        // The old queue is authoritative through the instant of the change. A pause still wins.
        if (highWater == null)
        {
            if (next.Paused || State.Paused)
            {
                if (now > cursor) Missed(cursor, now, "전체 일시 중지");
                RetireConditions(now, up, "전체 일시 중지");
            }
            else ProcessSlots(now, run, up, StillApplies);
        }
        bool reset = next.Paused != State.Paused || req.Op is Operation.Pause or Operation.Resume or Operation.RevokeDisplay
            || pending.Values.Any(j => !StillApplies(j.O.Rule));
        next = next with { Generation = State.Generation + (reset ? 1 : 0) };
        var priorRules = State.Rules;
        bool resuming = State.Paused && !next.Paused;
        Func<bool>? expired = req.Op is Operation.Save or Operation.Settings or Operation.Replace or Operation.Resume && req.Until.HasValue
            ? () => req.Until <= Now : null;
        if (!store.CommitEdit(next, now, reset && active != null, prepared, expired)) return "저장소 응답 대기";
        // A save can block across the deadline. Only committed work is armed.
        if (resuming || priorRules != next.Rules)
        {
            long committed = uptime();
            if (resuming)
            {
                resumedUptime = committed;
                // An idle threshold may have passed inside the SQLite commit,
                // before the first fresh agent sample reaches the service.
                idleBoundary = (committed, "전체 일시 중지",
                    idleBoundary.FirstEnable && committed == idleBoundary.Tick && active == null);
                var released = Now;
                // A slow release can cross a calendar deadline too. Do not
                // turn a clock leap during the write into a long pause.
                if (released > now && (released - now).TotalMilliseconds - (committed - up) < 300_000 &&
                    queue.TryPeek(out _, out var deadline) && deadline <= released)
                    Missed(now, released, "전체 일시 중지");
            }
            if (priorRules != next.Rules) UpdateBootRules(priorRules, next.Rules, committed);
        }
        pauseRequested = false;
        requestedUntil = null;
        if (prepared != null) nextMaintenance = now.AddDays(1);
        if(req.Op==Operation.Resume && restricted && req.Version>=0){store.Unrestrict();restricted=false;}
        Audit.Log(req.Op + " rev=" + State.Version + " count=" + State.Rules.Length);
        if (reset)
        {
            foreach (var (token, j) in pending.ToArray())
            {
                if (CanKeepNotice(req.Op, j)) continue;
                j.Cancel.Cancel();
                if (j.Sent || j.Work != null) j.Canceled = true;
                else Complete(token, Result.Skip("변경 또는 중지됨"));
            }
        }
        if (highWater == null)
        {
            Anchor(now, run, up);
            store.Cursor(now, up, zone);
        }
        if (priorRules != next.Rules)
        {
            // Keep only unchanged input triggers.
            var unchanged = next.Rules.Where(r => r.Enabled && !r.Calendar && priorRules.Contains(r)).Select(r => r.Id).ToHashSet();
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
        if (State.Paused || why == "전체 일시 중지")
        {
            ObservePause(from, to, zone);
            store.FlushPausedSlots(to);
            return;
        }
        store.SkipBatch(CalendarGap(from, to, zone).Where(o => held?.Contains(o) != true), to, why, zone, resumed && !blocked);
    }
    public void Tick()
    {
        lock (gate)
        {
            var now = Now;
            long monotonic = awake(), up = uptime();
            ObserveWake(now, monotonic, up);
            CheckBackground(now);
            if (fault || transient)
            {
                // Remember a leap even if the clock is corrected before the
                // next permitted probe. Do not write SQLite during backoff.
                ObserveRollback(now, up);
                if (clockLoaded && transient && !store.Unavailable && (State.Paused || pauseRequested) && highWater == null && !reviewPending &&
                    queue.TryPeek(out _, out var deadline) && deadline <= now)
                    ObservePause(cursor, now, zone);
                if (!TryRecover()) return;
                // Its writes can be slow. Go on from the current time so that delay is not taken for a clock gap.
                now = Now;
                monotonic = awake();
                up = uptime();
                ObserveWake(now, monotonic, up);
            }
            ObserveRollback(now, up);
            if (highWater is { } mark)
            {
                if (store.ClockReview || now < mark) return;
                if (now > mark) Missed(mark, now, "서비스 또는 시계 공백");
                RetireConditions(now, up, State.Paused ? "전체 일시 중지" : ClockGap);
                highWater = null; Anchor(now, monotonic, up); Rebuild(); Reconcile();
            }
            if (now >= zoneCheck || clock != TimeProvider.System)
            {
                if (clock == TimeProvider.System) TimeZoneInfo.ClearCachedData();
                var local = clock.LocalTimeZone;
                if (!SameZone(zone, local))
                {
                    // Rebuild for local time without masking a simultaneous sleep or clock jump.
                    if (State.Paused && now > cursor) Missed(cursor, now, "전체 일시 중지");
                    zone = local;
                    if (now > cursor) cursor = now;
                    DropRecovery();
                    Rebuild();
                    Reconcile();
                }
                zoneCheck = now.AddMinutes(1);
            }
            if (highWater == null && State.Paused && !pauseRequested && State.Until <= now && !store.Uncertain &&
                registration.Errors.Length == 0 && !pending.Values.Any(j => j.Canceled) && !AwaitingAgent)
                Change(new(Operation.Resume), now);
            bool hadSlots = ProcessSlots(now, monotonic, up);
            if (recovery != null) RecoverDisplay(now);
            TimedJobs(CheckHeld(now, Online ? active : null));
            if (now >= cursor) cursor = now;
            clockSample = now;
            lastAwake = monotonic;
            lastUptime = up;
            // Only an indefinite pause has no automatic transition to runnable work.
            // Changes, due slots and controlled shutdown still persist the cursor.
            var interval = State.Paused && State.Until == null ? TimeSpan.FromMinutes(5) : TimeSpan.FromSeconds(30);
            if (store.Checkpoint == null || now - store.Checkpoint >= interval || hadSlots) store.Cursor(now, up, zone);
            if (!backupReserved && backup == null && highWater == null)
            {
                bool due = now >= nextMaintenance && !ProtectedSnapshot(now) && !DeferMaintenance(now, monotonic);
                if (store.PublicationFailed)
                {
                    // Trim on schedule even when the committed copy cannot be renamed.
                    bool retry = monotonic >= nextPublishRetry;
                    if (retry) nextPublishRetry = monotonic + 60_000;
                    if (due || retry) backup = store.MaintainPendingAsync(due ? now : null, retry);
                }
                else if (due) backup = store.BackupAsync(now, true);
                if (due) nextMaintenance = now.AddHours(24);
            }
            if (!demo && sync == null && up >= nextRegistrationCheck) Reconcile();
        }
    }
}
