using System.Diagnostics;
using Microsoft.Data.Sqlite;
using WinAutoTask.Core;

namespace WinAutoTask.Service;

// The running sentinel is removed only on a clean stop. Use one timestamp per failed instance,
// including a hang that the external health checker managed to stop gracefully.
internal sealed class RestartHistory(string root)
{
    string Running => Path.Combine(root,"running");
    string Watchdog => Path.Combine(root,"watchdog-restart");
    string History => Path.Combine(root,"failures");
    static long Read(string path)=> File.Exists(path) && long.TryParse(File.ReadAllText(path),out var t)?t:0;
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
        for (int attempt = 0; ; attempt++)
        {
            try { return File.ReadAllLines(History); }
            catch (FileNotFoundException) { return []; }
            catch (IOException e) when (attempt < 3 && e.HResult is unchecked((int)0x80070020) or unchecked((int)0x80070021))
            { Thread.Sleep(40 << attempt); }
        }
    }
    internal int Begin(DateTimeOffset now,long bootMs)
    {
        long time=now.ToUnixTimeSeconds(),from=Math.Max(time-600,time-bootMs/1000-2);
        var failures=ReadHistory().Select(x=>long.TryParse(x,out var t)?t:0)
            .Where(t=>t>=from && t<=time).TakeLast(3).ToList();
        if(new[]{Read(Running),Read(Watchdog)}.Any(t=>t>=from&&t<=time))failures.Add(time);
        File.WriteAllLines(History,failures.TakeLast(3).Select(n=>n.ToString()));
        File.Delete(Watchdog);
        Beat(now);
        return Math.Min(failures.Count,3);
    }
    internal void Beat(DateTimeOffset now)=>File.WriteAllText(Running,now.ToUnixTimeSeconds().ToString());
    internal void CleanStop()=>File.Delete(Running);
}

public sealed partial class Coordinator
{
    const string HistoryIssue = "재시작 기록을 읽지 못했습니다. 기록 파일과 권한을 확인하세요.";
    const string SpaceIssue = "디스크 여유 공간을 확인할 수 없습니다.";
    bool historyReadFailed, spaceReadFailed;
    bool restricted,lowDisk,transient,pauseRequested;
    DateTimeOffset? requestedUntil;
    int attempts,recentFailures;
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
    bool Eligible(Schedule rule)=>!restricted || rule.Calendar && rule.Monitor;
    string? ServiceAlert => spaceReadFailed ? SpaceIssue : lowDisk ? "디스크 여유 공간 부족" :
        transient ? "저장소 응답 대기" : fault ? "저장소 이상 · 전체 실행 차단" :
        highWater != null ? ClockIssue :
        store.Uncertain ? "중지 기록 불일치 · 운영자 확인 필요" :
        restricted && historyReadFailed ? HistoryIssue :
        maintenanceFailed ? "백업 실패 · 저장소 확인" :
        State.Paused && ResumeHoldReason(Now) is { } hold ? hold switch
        {
            Readiness.TrayHold => "자동 재개 보류 · 트레이 응답 확인 필요",
            Readiness.SchedulerHold => "자동 재개 보류 · Windows 예약 확인 필요",
            Readiness.CancelHold => "자동 재개 보류 · 작업 취소 확인 필요",
            _ => "자동 재개 보류"
        } :
        registration.Errors.Length > 0 && registration.Errors[0] != "Windows 예약 대조 중" ? "Windows 예약 상태 확인 실패" : null;
    internal void StartRecovery(int failures,bool spaceLow)
    {
        recentFailures=historyReadFailed ? 0 : failures;
        if (store.RetryOpen)
        {
            transient=true;
            nextProbe=awake()+1000;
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
            if (error.HResult is unchecked((int)0x80070020) or unchecked((int)0x80070021)) RequestReopen();
            else Protect(false);
        }
    }
    public void StorageError(SqliteException e)
    {
        lock(gate)
        {
            if (e.SqliteErrorCode is 10 or 14 && !store.Unavailable) { RequestReopen(); return; }
            if (e.SqliteErrorCode is 5 or 6 && !store.Unavailable &&
                (pauseRequested || File.Exists(Path.Combine(store.Root,"paused")) == State.Paused))
            {
                if (!fault || transient)
                {
                    ObserveStoreWait(e.SqliteErrorCode);
                    if(!transient) Audit.Log("SQLite contention");
                    transient=true;
                    if (pauseRequested)
                    {
                        foreach (var j in pending.Values) { j.Canceled = true; j.Cancel.Cancel(); }
                        Reconcile();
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
            catch (IOException) { return false; }
        }
        if (store.Unavailable)
        {
            if (!store.RetryOpen) { transient=false; return false; }
            store.OpenOrDiagnose(Now,uptime());
            newBoot |= store.NewBoot;
            if (store.Unavailable)
            {
                restricted |= store.DiskFull;
                transient=store.RetryOpen;
                return false;
            }
            if (store.Checkpoint is { } previous)
            {
                if (previous > Now.AddSeconds(2)) highWater=previous;
                else if (previous < cursor) cursor=previous;
            }
            if (store.ClockReview) highWater = store.Checkpoint ?? cursor;
        }
        if (pauseRequested)
        {
            store.Save(State with { Paused=true, Until=requestedUntil > Now ? requestedUntil : null,
                RecoveryFrom=State.RecoverMonitor ? Now : null, Generation=State.Generation+1 });
            pauseRequested=false;
            requestedUntil=null;
        }
        if (store.Uncertain && State.Paused)
        {
            // A durable pause is safe to show to the operator even when its provenance is unclear.
            fault=transient=false;
            DropRecovery();
            Anchor(Now);
            Rebuild(); Reconcile();
            return false;
        }
        if(!store.Probe()) { Protect(false); return false; }
        store.FlushResults();
        var time=Now;
        long run=awake(),up=uptime();
        // The PC can also suspend while the writes above wait.
        ObserveWake(time);
        ObserveRollback(time, recovering: true);
        var (waited, ready) = AfterWait(time, run, up);
        if(highWater==null && time>cursor)Missed(cursor,time,waited,held:ready);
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
        ContinueRecovery(time,up);
        Anchor(time);
        // Pair the clocks with that time. The writes above can wait for the store.
        (lastAwake,lastUptime)=(run,up);
        Rebuild();Reconcile();
        return true;
    }
    internal int DelayMilliseconds
    {
        get
        {
            lock(gate)
            {
                if(fault||transient)return 500;
                if(highWater!=null)return 1000;
                if(pending.Count>0)return 250;
                // Wake for real deadlines even while paused so the boundary between
                // skipped and runnable slots stays precise. Don't poll inactive inputs.
                var now = Now;
                double delay = 1000;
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
                store.Checkpoint == cursor) return;
            // Persist the last processed instant, never an unobserved reading from the clock.
            try { store.Cursor(cursor); }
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
        if(tick>=nextScan)
        {
            var listed=store.Snapshots();
            DateTimeOffset? modified=listed.Length==0?null:File.GetLastWriteTimeUtc(Path.Combine(store.Root,listed[0]));
            if (modified!=lastBackup || !listed.SequenceEqual(snapshots))
                backupRuleCount=store.Unavailable && listed.Length>0 ? store.SnapshotRuleCount(listed[0]) : null;
            snapshots=listed;
            lastBackup=modified;
            nextScan=tick+10000;
        }
        var (mode,detail,_)=Condition();
        return new(mode,detail,(tick-initialTick)/1000,uptime()/1000,cpuPercent,privateBytes,handles,threads,lastBackup,
            op?snapshots:[],recentFailures,op && (State.Paused||fault) && !lowDisk && !transient && pending.Count==0 && !backupReserved && backup is not {IsCompleted:false},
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
            store.Restore(request.BackupName,Now,uptime());
            restricted=fault=transient=maintenanceFailed=pauseRequested=false;
            requestedUntil=null;
            nextMaintenance=Now.AddMinutes(5);
            zoneCheck=default;
            highWater=null;
            Anchor(Now);DropRecovery();
            reopen=false;reopenAttempts=0;
            replies.Clear();replyOrder.Clear();afterBoot.Clear();idleEpoch.Clear();notices.Clear();announced.Clear();
            Rebuild();Reconcile();
            Audit.Log("Backup restored paused");
            return new();
        }
        catch(Exception e)
        {
            Audit.Log("Restore failed "+e.GetType().Name);
            if(store.Unavailable)StopOnFault();
            return new("백업 복원 실패 · 원본 보관");
        }
    }
}
