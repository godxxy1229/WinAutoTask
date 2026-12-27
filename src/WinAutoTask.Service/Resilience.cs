using System.Diagnostics;
using Microsoft.Data.Sqlite;
using WinAutoTask.Core;

namespace WinAutoTask.Service;

internal static class StorageErrors
{
    internal static bool Sharing(IOException e) => e.HResult is unchecked((int)0x80070020) or unchecked((int)0x80070021);
    internal static bool OpenIo(Exception? e) => e is SqliteException { SqliteErrorCode: 10 or 14 };
    internal static bool RetryOpen(Exception e) => OpenIo(e) || e is SqliteException { SqliteErrorCode: 5 or 6 } ||
        e is IOException io && Sharing(io);
}

// The running sentinel is removed only on a clean stop. Use one timestamp per failed instance,
// including a hang that the external health checker managed to stop gracefully.
internal sealed class RestartHistory(string root, Action<int>? delay = null)
{
    string Running => Path.Combine(root,"running");
    string Watchdog => Path.Combine(root,"watchdog-restart");
    string History => Path.Combine(root,"failures");
    // Retry only the blocked operation. Restarting Begin after writing the history
    // could count the very same running or watchdog marker twice.
    T RetrySharing<T>(Func<T> operation)
    {
        for (int attempt = 0; ; attempt++)
        {
            try { return operation(); }
            catch (IOException e) when (attempt < 3 && StorageErrors.Sharing(e))
            {
                int ms = 40 << attempt;
                if (delay == null) Thread.Sleep(ms); else delay(ms);
            }
        }
    }
    void RetrySharing(Action operation) => RetrySharing(() => { operation(); return true; });
    long Read(string path)
    {
        try { return long.TryParse(RetrySharing(() => File.ReadAllText(path)), out var t) ? t : 0; }
        catch (FileNotFoundException) { return 0; }
    }
    internal bool Unavailable { get; private set; }
    internal int BeginSafely(DateTimeOffset now,long bootMs)
    {
        Unavailable = false;
        try { return Begin(now,bootMs); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Unavailable = true;
            Audit.Log("Restart history unavailable");
            return 3;
        }
    }
    string[] ReadHistory()
    {
        try { return RetrySharing(() => File.ReadAllLines(History)); }
        catch (FileNotFoundException) { return []; }
    }
    internal int Begin(DateTimeOffset now,long bootMs)
    {
        long time=now.ToUnixTimeSeconds(),from=Math.Max(time-600,time-bootMs/1000-2);
        var failures=ReadHistory().Select(x=>long.TryParse(x,out var t)?t:0)
            .Where(t=>t>=from && t<=time).TakeLast(3).ToList();
        if(new[]{Read(Running),Read(Watchdog)}.Any(t=>t>=from&&t<=time))failures.Add(time);
        RetrySharing(() => File.WriteAllLines(History,failures.TakeLast(3).Select(n=>n.ToString())));
        RetrySharing(() => File.Delete(Watchdog));
        RetrySharing(() => Beat(now));
        return Math.Min(failures.Count,3);
    }
    internal void Beat(DateTimeOffset now)=>File.WriteAllText(Running,now.ToUnixTimeSeconds().ToString());
    internal void CleanStop()=>RetrySharing(() => File.Delete(Running));
}

public sealed partial class Coordinator
{
    const string HistoryIssue = "재시작 기록을 읽지 못했습니다. 기록 파일과 권한을 확인하세요.";
    const string SpaceIssue = "디스크 여유 공간을 확인할 수 없습니다.";
    bool historyReadFailed, spaceReadFailed;
    bool restricted,lowDisk,transient,pauseRequested;
    bool pauseSavedDuringWait;
    DateTimeOffset? requestedUntil;
    int attempts,recentFailures;
    static ReadOnlySpan<int> OpenRetryMs => [1_000, 5_000, 5_000, 5_000, 60_000, 120_000, 240_000, 300_000];
    int openRetry;
    bool persistentOpenIo;
    long nextProbe;
    readonly long initialTick=Environment.TickCount64;
    long cpuTick,privateBytes;
    int handles,threads;
    double cpuPercent;
    TimeSpan used;
    string[] snapshots=[];
    DateTimeOffset? lastBackup;
    int? backupRuleCount;
    long nextScan;
    int scannedRevision;
    StorageReport? storageReport;
    bool Eligible(Schedule rule)=>!restricted || rule.Calendar && rule.Monitor;
    string? ServiceAlert => spaceReadFailed ? SpaceIssue : lowDisk ? "디스크 여유 공간 부족" :
        transient ? "저장소 응답 대기" : fault ? "저장소 이상 · 전체 실행 차단" :
        highWater != null ? ClockIssue :
        store.Uncertain ? "중지 기록 불일치 · 운영자 확인 필요" :
        restricted && historyReadFailed ? HistoryIssue :
        store.RecoveryReviewRequired ? Store.RecoveryReviewMessage :
        maintenanceFailed || store.PublicationFailed ? "백업 실패 · 저장소 확인" :
        State.Paused && ResumeHoldReason(Now) is { } hold ? hold switch
        {
            Readiness.TrayHold => "자동 재개 보류 · 트레이 응답 확인 필요",
            Readiness.SchedulerHold => "자동 재개 보류 · Windows 예약 확인 필요",
            Readiness.CancelHold => "자동 재개 보류 · 작업 취소 확인 필요",
            _ => "자동 재개 보류"
        } :
        registration.Errors.Length > 0 && registration.Errors[0] != "Windows 예약 대조 중" ? "Windows 예약 상태 확인 실패" : null;
    // Keep the short startup retries, then probe an existing store at most
    // once per minute. Count from the end of each probe, even after a slow open.
    void ScheduleOpenRetry()
    {
        nextProbe = awake() + OpenRetryMs[openRetry];
        openRetry = Math.Min(openRetry + 1, OpenRetryMs.Length - 1);
    }
    internal void StartRecovery(int failures,bool spaceLow)
    {
        recentFailures=historyReadFailed ? 0 : failures;
        if (store.RetryOpen)
        {
            transient=true;
            ScheduleOpenRetry();
        }
        if(failures>=3 || store.DiskFull || spaceLow)
        {
            restricted=true;
            try { store.Restrict(); Reconcile(); }
            catch (IOException) { fault=transient=true; nextProbe=awake()+5000; }
            catch (UnauthorizedAccessException) { Protect(false); }
        }
        DiskStatus(spaceReadFailed ? -1 : spaceLow ? 0 : long.MaxValue);
    }
    internal void DiskStatus(long available)
    {
        lock(gate)
        {
            spaceReadFailed = available < 0;
            if(available<100L*1024*1024)
            {
                if(!lowDisk){lowDisk=true;Protect(true);}
            }
            else if(lowDisk && available>=500L*1024*1024){lowDisk=false;nextProbe=0;}
        }
    }
    // An I/O failure can leave the connection unusable even when the file is healthy.
    // Never retry by creating a fresh DB. A different profile or pause marker requires review.
    int reopenAttempts;
    bool reopen;
    void RequestReopen()
    {
        if (fault || store.Unavailable || store.Uncertain || reopenAttempts >= 3)
        {
            Protect(false);
            return;
        }
        if (reopen) return;
        DropRecovery();
        storeWait = null;
        transient = reopen = true;
        nextProbe = awake() + 1000;
        Audit.Log("Storage: retrying existing database");
        Reconcile();
    }
    internal void StorageError(IOException error)
    {
        lock (gate)
        {
            if (StorageErrors.Sharing(error)) RequestReopen();
            else Protect(false);
        }
    }
    public void StorageError(SqliteException e)
    {
        lock(gate)
        {
            if (StorageErrors.OpenIo(e) && !store.Unavailable) { RequestReopen(); return; }
            if (e.SqliteErrorCode is 5 or 6 && !store.Unavailable &&
                (pauseRequested || File.Exists(Path.Combine(store.Root,"paused")) == State.Paused))
            {
                if (!fault || transient)
                {
                    ObserveStoreWait(e.SqliteErrorCode);
                    bool firstWait = !transient;
                    if(firstWait) Audit.Log("SQLite contention");
                    transient=true;
                    if (pauseRequested)
                    {
                        foreach (var j in pending.Values) { j.Canceled = true; j.Cancel.Cancel(); }
                        // A pause that started this wait still needs its first
                        // check. A pause received during it already requested
                        // one in HandleCore. Retry failed removals in either case.
                        if (firstWait || sync == null && registration.Errors.Length != 0) Reconcile();
                    }
                    nextProbe=awake()+Math.Min(5000,200L<<attempts);
                    attempts=Math.Min(5,attempts+1);
                }
                return;
            }
            Protect(e.SqliteErrorCode == 13);
        }
    }
    void Protect(bool recoverable)
    {
        DropRecovery();
        storeWait = null;
        if(recoverable) restricted=true;
        if(fault && (!transient || recoverable))return;
        if(recoverable)
        {
            try{ store.Restrict(); }
            catch(IOException){Audit.Log("Recovery marker pending");}
            catch(UnauthorizedAccessException){recoverable=false;}
        }
        fault=true;
        transient=recoverable;
        nextProbe=awake()+5000;
        foreach(var j in pending.Values){j.Canceled=true;j.Cancel.Cancel();}
        if(!recoverable)try{store.MarkPaused();}catch(Exception e)when(e is IOException or UnauthorizedAccessException){}
        Audit.Log("Protected stop");
        Reconcile();
    }
    bool TryRecover()
    {
        if(!transient || lowDisk || awake()<nextProbe)return false;
        nextProbe=awake()+5000;
        if (reopen)
        {
            if (++reopenAttempts > 3) { Protect(false); return false; }
            try
            {
                if (!store.ReopenExisting()) { Protect(false); return false; }
                reopen = false;
            }
            catch (SqliteException e) when (e.SqliteErrorCode is 5 or 6 or 10 or 14)
            {
                if (reopenAttempts >= 3) Protect(false);
                return false;
            }
            catch (IOException)
            {
                if (reopenAttempts >= 3) Protect(false);
                return false;
            }
        }
        if (restricted && !store.Limited)
        {
            try { store.Restrict(); }
            catch (IOException)
            {
                if (store.RetryOpen) ScheduleOpenRetry();
                return false;
            }
        }
        if (store.Unavailable)
        {
            if (!store.RetryOpen) { transient=false; return false; }
            store.ObserveLockedPause(Now);
            var error = store.OpenOrDiagnose(Now,uptime());
            // Once the file can be opened but SQLite keeps failing, leave a
            // manual restore path while slow probes continue. A sharing lock,
            // busy writer or full disk does not qualify. Both paths hold gate.
            persistentOpenIo = OpenRetryMs[openRetry] >= 60_000 && StorageErrors.OpenIo(error);
            if (store.Unavailable)
            {
                newBoot |= store.NewBoot;
                restricted |= store.DiskFull;
                transient=store.RetryOpen;
                if (transient) ScheduleOpenRetry();
                return false;
            }
            restricted |= store.Limited;
            if (store.Checkpoint is { } previous)
            {
                if (previous > Now.AddSeconds(2)) highWater=previous;
                else if (previous < cursor) cursor=previous;
            }
            if (store.ClockReview) highWater = store.Checkpoint ?? cursor;
        }
        if (!clockLoaded)
        {
            LoadSchedulerClock(Now, uptime());
            newBoot |= store.NewBoot;
        }
        if (store.ClockReview) highWater ??= store.Checkpoint ?? cursor;
        store.FlushPausedSlots(Now);
        if (pauseRequested)
        {
            if (!store.Save(State with { Paused=true, Until=requestedUntil > Now ? requestedUntil : null,
                RecoveryFrom=State.RecoverMonitor ? Now : null, Generation=State.Generation+1 }, waitForTray: active != null))
                return false;
            pauseSavedDuringWait = true;
            pauseRequested=false;
            requestedUntil=null;
        }
        if (store.Uncertain && State.Paused)
        {
            // A durable pause is safe to show to the operator even when its provenance is unclear.
            fault=transient=pauseSavedDuringWait=false;
            DropRecovery();
            var now = Now;
            ObserveRollback(now);
            if (highWater == null) Anchor(now);
            Rebuild(); Reconcile();
            return false;
        }
        if(!store.Probe()) { Protect(false); return false; }
        store.FlushResults();
        var time=Now;
        long run=awake(),up=uptime();
        // The PC can also suspend while the writes above wait.
        ObserveWake(time, run, up);
        ObserveRollback(time, up, recovering: true);
        var conditions = BlockedConditions(time, up);
        var (waited, ready) = AfterWait(time, run, up, conditions);
        if (highWater == null)
        {
            if (time > cursor) Missed(cursor, time, waited, held: ready);
            RetireConditions(time, up, State.Paused ? "전체 일시 중지" : waited, conditions, ready);
        }
        // The same test as the scheduling loop, which could not finish its own check when a write failed right after a wake.
        // clockSample and lastAwake are always taken together, and a failed pass changes neither.
        bool gap = Math.Abs((time - clockSample).TotalMilliseconds - (run - lastAwake)) > 1200;
        foreach(var (id,j) in pending.ToArray())
        {
            // A power warning never outlives a sleep or a clock change, because nobody may be there to cancel it.
            if (gap && j.Prompt && !j.Sent && j.Work == null) { Complete(id, Result.Skip("복귀 후 만료")); continue; }
            // A brief contention need not discard a future, still undelivered deferred job.
            // Never replay a delivery or bypass a prompt that has already been shown.
            if (!fault && !restricted && !State.Paused && highWater == null && !j.Canceled &&
                !j.Sent && j.Work == null && j.Target.AddSeconds(j.Prompt ? -60 : 0) > time &&
                State.Rules.Any(r => r.Id == j.O.Rule.Id && DisplayDelay.SameWork(j.O.Rule, r))) continue;
            Complete(id,j.Sent||j.Work!=null?Result.Unknown("중단 후 결과 미확인"):Result.Skip(waited));
        }
        if (highWater==null) store.RecordRecovery(time);
        StartHeld(ready);
        fault=transient=false;
        storeWait=null;
        attempts=0;
        reopenAttempts=0;
        // Keep the trusted wall/uptime pair throughout a rollback, including
        // recoveries before the clock has caught up.
        if (highWater == null)
        {
            ContinueRecovery(time,up);
            foreach (var slot in conditions) SupersedeRecovery(slot.Rule);
            failedCondition = null;
            Anchor(time, run, up);
        }
        Rebuild();
        // The generation changed, but the requested registration is still empty.
        if (pauseSavedDuringWait && State.Paused && (sync != null || registration.Errors.Length == 0)) NotifyAgent();
        else Reconcile();
        pauseSavedDuringWait = false;
        return true;
    }
    internal int DelayMilliseconds
    {
        get
        {
            lock(gate)
            {
                // Follow the store's awake-time backoff, including the first 200 ms retry.
                // Keep the normal heartbeat during longer holds and while waiting for disk space.
                if (transient && !lowDisk) return (int)Math.Clamp(nextProbe - awake(), 1, 1000);
                if (fault || lowDisk || highWater != null) return 1000;
                // Wake for real deadlines even while paused so the boundary between
                // skipped and runnable slots stays precise. Don't poll inactive inputs.
                var now = Now;
                double delay = NeedsFastPolling(now) ? 250 : 1000;
                if (queue.TryPeek(out _, out var due)) delay = Math.Min(delay, (due - now).TotalMilliseconds);
                if (State.Paused && State.Until is { } resume && resume > now)
                    delay = Math.Min(delay, (resume - now).TotalMilliseconds);
                long? up = null;
                foreach (var r in State.Rules)
                {
                    if (!r.Enabled || r.Calendar) continue;
                    if (r.Trigger == Trigger.AfterBoot)
                    {
                        if (!afterBoot.Contains(r.Id))
                            delay = Math.Min(delay, r.Minutes * 60000L - (up ??= uptime()));
                    }
                    else if (!blocked && NearIdleDeadline(r)) delay = Math.Min(delay, 250);
                }
                return (int)Math.Clamp(delay, 50, 1000);
            }
        }
    }
    internal void FlushPausedCursor()
    {
        lock (gate)
        {
            if (fault || transient || highWater != null || !State.Paused || State.Until != null ||
                store.Checkpoint == cursor || cursor != clockSample) return;
            // Persist the last processed instant, never an unobserved reading from the clock.
            try { store.Cursor(cursor, lastUptime, zone); }
            catch (Exception e) when (e is SqliteException or IOException or UnauthorizedAccessException)
            {
                Audit.Log("Paused cursor unavailable at stop");
            }
        }
    }
    internal void SafeTick()
    {
        try{Tick();}
        catch(SqliteException e){StorageError(e);}
        catch(IOException e){StorageError(e);}
        catch(UnauthorizedAccessException){StopOnFault();}
    }
    Diagnostics Metrics(bool op)
    {
        long tick=Environment.TickCount64;
        if(cpuTick==0||tick-cpuTick>=2500)
        {
            using var p=Process.GetCurrentProcess();
            var current=p.TotalProcessorTime;
            if(cpuTick>0)cpuPercent=Math.Max(0,(current-used).TotalMilliseconds*100/(tick-cpuTick)/Environment.ProcessorCount);
            used=current;cpuTick=tick;
            privateBytes=p.PrivateMemorySize64;handles=p.HandleCount;threads=p.Threads.Count;
        }
        if (fault && !transient)
        {
            // No further DB writes are possible. Wait for local workers before allowing restore.
            foreach (var (id, job) in pending.ToArray())
            {
                if (job.Work is { IsCompleted:false } || (job.Sent && Online && Now < job.Expires)) continue;
                job.Cancel.Dispose();
                pending.Remove(id);
            }
        }
        int revision = store.StorageRevision;
        if(tick>=nextScan || revision != scannedRevision)
        {
            var listed=store.Snapshots();
            DateTimeOffset? modified = null;
            try { if (listed.Length > 0) modified = File.GetLastWriteTimeUtc(Path.Combine(store.Root,listed[0])); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            if (modified!=lastBackup || !listed.SequenceEqual(snapshots))
                backupRuleCount=store.Unavailable && listed.Length>0 ? store.SnapshotRuleCount(listed[0]) : null;
            snapshots=listed;
            storageReport = store.StorageDetails(listed.FirstOrDefault());
            scannedRevision = revision;
            lastBackup=modified;
            nextScan=tick+10000;
        }
        var (mode,detail,_)=Condition();
        return new(mode,detail,(tick-initialTick)/1000,uptime()/1000,cpuPercent,privateBytes,handles,threads,lastBackup,
            op?snapshots:[],recentFailures,op && (State.Paused||fault) && !lowDisk && (!transient || store.Unavailable && persistentOpenIo) &&
                pending.Count==0 && !backupReserved && backup is not {IsCompleted:false} && !store.PublicationFailed,
            store.LastRecovery, store.LastDisplayRecovery, op && store.Unavailable ? backupRuleCount : null);
    }
    // Shared by diagnostics, --check --strict and the event log. Reason is a fixed token.
    (string Mode,string Detail,string Reason) Condition()
    {
        var mode=store.Unavailable && transient?"Recovering":store.Unavailable || highWater!=null || store.Uncertain?"NeedsOperator":
            lowDisk||fault?"Protected":transient?"Recovering":restricted&&!State.Paused?"MonitorOnly":"Normal";
        var (detail,reason)=spaceReadFailed?(SpaceIssue,"space-unavailable"):lowDisk?("디스크 여유 공간 부족","low-disk"):store.Unavailable && transient?("저장소 응답 대기","storage-wait"):
            store.Unavailable?("저장소를 열 수 없습니다. 백업을 확인하세요.","storage-unavailable"):
            highWater!=null?(ClockIssue,store.ClockReview?"clock-review":"clock-rollback"):store.Uncertain?("중지 기록 불일치 · 운영자 확인 필요","pause-record"):
            fault?("저장소 이상 · 전체 실행 차단","storage-fault"):transient?("저장소 응답 대기","storage-wait"):
            restricted&&historyReadFailed?(HistoryIssue,"history-unavailable"):
            mode=="MonitorOnly"?("복구 후 모니터 예약만 실행","monitor-only"):("","none");
        return (mode,detail,reason);
    }
    Response Restore(Request request)
    {
        if(!Metrics(true).CanRestore || request.Version!=State.Version || request.BackupName==null)return new("중지 후 백업을 다시 선택하세요.");
        try
        {
            var now = Now;
            long run = awake(), up = uptime();
            ObserveRollback(now, up);
            bool unverified = store.Restore(request.BackupName, now, up, highWater != null || reviewPending, storageFault: fault, zone: zone);
            restricted=fault=transient=maintenanceFailed=pauseRequested=pauseSavedDuringWait=false;
            requestedUntil=null;
            nextMaintenance=Now.AddMinutes(5);
            zoneCheck=default;
            highWater = store.ClockReview ? now : null;
            Anchor(now, run, up);DropRecovery();
            idleBoundary = (up, ClockGap, false);
            failedCondition = null;
            reviewPending = false;
            reopen=false;reopenAttempts=0;
            replies.Clear();replyOrder.Clear();afterBoot.Clear();lateBootEdits.Clear();idleEpoch.Clear();notices.Clear();announced.Clear();
            Rebuild();Reconcile();
            if (unverified)
            {
                Audit.Log("Backup restored paused with schedules disabled. Prior claims could not be verified.");
                if (store.RecoveryReviewRequired)
                    return new(Alert: "복구 사본 확인 필요 · 복원 전 실행 기록을 확인할 수 없어 예약을 모두 껐습니다. 보관한 사본과 중복 실행 위험이 있는 시각을 확인한 뒤 필요한 예약만 켜세요.");
                return new(Alert: "백업 이후 복원 전까지의 실행 기록을 확인할 수 없어 예약을 모두 껐습니다. 중복 실행 위험이 있는 시각을 확인한 뒤 필요한 예약만 켜세요.");
            }
            Audit.Log("Backup restored paused");
            return new(Alert: store.RecoveryReviewRequired
                ? "복구 사본 확인 필요 · 백업을 복원하고 자동화를 중지했습니다. 별도로 보관한 사본과 예약을 확인한 뒤 재개하세요." : null);
        }
        catch (Store.RecoveryReviewException)
        {
            nextScan = 0;
            return new(Store.RecoveryReviewMessage);
        }
        catch(Exception e)
        {
            Audit.Log("Restore failed "+e.GetType().Name);
            if (store.Unavailable)
            {
                if (!store.RetryOpen || !transient) StopOnFault();
                if (store.RetryOpen && !transient)
                {
                    reopen = false;
                    transient = true;
                    ScheduleOpenRetry();
                }
                if (e is IOException io && StorageErrors.Sharing(io)) persistentOpenIo = false;
                return new("복원 결과를 확인할 수 없습니다. 저장소와 백업을 확인하세요.");
            }
            return new("백업 복원 실패 · 저장소와 백업을 확인하세요.");
        }
    }
}
