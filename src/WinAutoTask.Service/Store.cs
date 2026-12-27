using Microsoft.Data.Sqlite;
using WinAutoTask.Core;

namespace WinAutoTask.Service;

// Only the coordinator holds this connection. No OS work inside DB transactions.
public sealed partial class Store : IDisposable
{
    static Store() => SQLitePCL.raw.SetProvider(new SQLitePCL.SQLite3Provider_winsqlite3());
    SqliteConnection db=null!;
    readonly string root, marker;
    readonly bool demo;
    public State Current { get; private set; }=new();
    public DateTimeOffset? Checkpoint { get; private set; }
    public string Boot { get; private set; }="";
    internal bool NewBoot { get; private set; }
    public bool Uncertain { get; private set; }
    internal DateTimeOffset? LastRecovery { get; private set; }
    internal DateTimeOffset? LastDisplayRecovery { get; private set; }
    internal string? BeforeInstall { get; private set; }
    internal DateTimeOffset? ReplacedAt { get; private set; }
    internal void RecordRecovery(DateTimeOffset time)
    {
        Put("recovery", time.ToUnixTimeMilliseconds().ToString());
        LastRecovery = time;
    }

    public Store(string folder, bool demo, DateTimeOffset now, long ticks, bool diagnostic=false)
    {
        this.demo = demo;
        root = folder;
        Directory.CreateDirectory(root);
        marker = Path.Combine(root, "paused");
        OpenOrDiagnose(now,ticks,diagnostic);
    }
    internal bool RetryOpen { get; private set; }
    int unavailableOpens;
    internal bool DiskFull { get; private set; }
    internal Exception? OpenOrDiagnose(DateTimeOffset now,long ticks,bool diagnostic=true)
    {
        var path = Path.Combine(root, "state.db");
        try
        {
            // A pending swap may need to move the main file back before it can be pinned.
            bool recovered = RecoverRestore();
            // Only the first open may initialize a profile. Pin the live file against
            // deletion while Load checks its presence and selects the SQLite open mode.
            bool allowCreate = unavailableOpens == 0 && !recovered;
            using var live = allowCreate ? null : File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
            if (live is { Length: 0 }) throw new InvalidDataException("Missing live database");
            Load(now, ticks, allowCreate);
            Unavailable=RetryOpen=DiskFull=false;
            unavailableOpens=0;
            PruneRestoreCopies();
            return null;
        }
        catch (Exception e) when (diagnostic && e is SqliteException or IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException or ArgumentException or OverflowException or NullReferenceException)
        {
            db?.Dispose();
            Current=new State();
            Checkpoint=null;
            Unavailable=true;
            DiskFull=e is SqliteException { SqliteErrorCode: 13 } || PipeFaults.Classify(e)==PipeFault.DiskFull;
            // Windows SQLite can report an exclusive lock as CANTOPEN. The
            // coordinator spaces out retries, including repeated sharing violations.
            RetryOpen = (DiskFull || StorageErrors.RetryOpen(e)) && HasRecoverySource();
            if (++unavailableOpens == 1 || !RetryOpen) Audit.Log("Store open failed "+e.GetType().Name);
            return e;
        }
    }
    // During rollback the main file is restored last. A lock on a sidecar
    // can leave only the intent in the live directory until the next probe.
    bool HasRecoverySource() => File.Exists(Path.Combine(root, "state.db")) || File.Exists(RestorePending);

    const string ProfileSchema = """
        CREATE TABLE IF NOT EXISTS meta(k TEXT PRIMARY KEY,v TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS runs(id TEXT NOT NULL, slot TEXT NOT NULL, due INTEGER NOT NULL,
            at INTEGER NOT NULL, kind INTEGER NOT NULL, status INTEGER NOT NULL, reason TEXT NOT NULL,
            sent INTEGER NOT NULL, PRIMARY KEY(id,slot));
        CREATE INDEX IF NOT EXISTS run_time ON runs(at);
        CREATE INDEX IF NOT EXISTS run_status ON runs(status,at);
        CREATE TABLE IF NOT EXISTS archive(id TEXT,slot TEXT,at INTEGER,PRIMARY KEY(id,slot));
        CREATE TABLE IF NOT EXISTS edits(id TEXT PRIMARY KEY,at INTEGER NOT NULL,kind INTEGER NOT NULL);
        PRAGMA user_version=1;
        """;
    const string InterruptRuns = "UPDATE runs SET status=3, reason='interrupted',sent=0 WHERE status=-1";

    void Load(DateTimeOffset now, long ticks, bool allowCreate = false)
    {
        claimsFor = null;
        Interlocked.Increment(ref storageRevision);
        Interlocked.Exchange(ref lastBackupMs, -1);
        editCache = null;
        var path = Path.Combine(root, "state.db");
        bool legacyRestore = HasFile(RestoreReview);
        bool PriorData() => legacyRestore || RestorePause || HasRecoveryCopies() || SnapshotFiles().Any() ||
            File.Exists(path + "-wal") || File.Exists(path + "-journal") || File.Exists(path + "-shm");
        bool exists = File.Exists(path);
        bool fresh = !exists || new FileInfo(path).Length == 0;
        if (fresh && (!allowCreate || PriorData()))
            throw new InvalidDataException("Missing live database");
        db = Open(path, exists ? SqliteOpenMode.ReadWrite : SqliteOpenMode.ReadWriteCreate);
        if ((long)Scalar("PRAGMA user_version")! > 1 || (string?)Scalar("PRAGMA quick_check") != "ok")
            throw new InvalidDataException("Unsupported or damaged database");
        // Check ownership before changing journal mode or migrating older profiles.
        // A valid SQLite file alone is not evidence of a WinAutoTask profile.
        string? raw = null;
        if (!fresh || (long)Scalar("PRAGMA page_count")! != 0)
        {
            if (Scalar("SELECT 1 FROM sqlite_master WHERE type='table' AND name='meta' COLLATE NOCASE") == null)
                throw new InvalidDataException("Missing profile metadata");
            raw = Get("state") ?? throw new InvalidDataException("Missing configuration");
        }
        var profile = raw == null ? new State() : Json.Read<State>(raw);
        if (profile.Settings == null || profile.Rules == null || profile.VerifiedDisplays == null ||
            Validation.All(profile.Rules, profile.Settings) != null) throw new InvalidDataException("Invalid state");
        if (raw != null) VerifyExistingLedger();
        Sql("PRAGMA journal_mode=WAL; PRAGMA synchronous=FULL;" + ProfileSchema);
        // A legacy profile might already have trimmed today's 501st result.
        // Seed this once on upgrade, never scan the archive from a status poll.
        if (Get("trimmed-through") == null)
            Sql("INSERT OR IGNORE INTO meta SELECT 'trimmed-through',CAST(COALESCE(MAX(at),0) AS TEXT) FROM archive");
        if (legacyRestore) profile = ProtectLegacyRestore(profile, now);
        ClockReview = Get("clock-review") == "1";
        LastRecovery = long.TryParse(Get("recovery"), out var last) ? DateTimeOffset.FromUnixTimeMilliseconds(last) : null;
        LastDisplayRecovery = long.TryParse(Get("display-recovery"), out var display) ? DateTimeOffset.FromUnixTimeMilliseconds(display) : null;
        ReplacedAt = long.TryParse(Get("replaced-at"), out var replaced) ? DateTimeOffset.FromUnixTimeMilliseconds(replaced) : null;
        Current = profile;
        // The requirement survives a process restart. A missing tray on a PC that
        // never had one must not prevent an unattended timed resume.
        PendingTrayAck = profile is { Paused: true, Until: not null } && Get("tray-ack") != null;
        Checkpoint = long.TryParse(Get("cursor"), out var ts) ? DateTimeOffset.FromUnixTimeMilliseconds(ts) : null;
        // Boot is part of existing claim keys. After a clock correction it
        // no longer describes the relationship between wall time and uptime.
        long estimate = now.ToUnixTimeMilliseconds() - ticks;
        bool knownBoot = long.TryParse(Get("boot"), out long prev);
        long baseline = long.TryParse(Get("clock-origin-ms"), out long origin) ? origin : checked(prev * 1000);
        long shift = checked(estimate - baseline);
        // Compare uptime at legacy boot precision, but keep millisecond
        // precision for the five-minute wall-clock threshold itself.
        bool uptimeReset = Checkpoint is { } cursor && ticks / 1000 < checked(cursor.ToUnixTimeMilliseconds() - baseline) / 1000;
        // If the service was stopped when the clock moved, there was no Tick
        // to set the guard. Compare the previous checkpoint's estimated uptime
        // with this one before writing gap rows or replacing the only snapshot.
        // A lower uptime implies a reboot. A real long sleep advances both clocks.
        if (!ClockReview && knownBoot && Checkpoint is { } prior && now - prior >= TimeSpan.FromMinutes(5) &&
            shift >= 300_000 && !uptimeReset)
            RequireClockReview();
        bool sameBoot = knownBoot && (Math.Abs(shift) < 120_000 || !uptimeReset && (ClockReview || Checkpoint > now));
        NewBoot = !sameBoot && ticks is >= 0 and <= 600_000;
        long identity = sameBoot ? prev : DateTimeOffset.FromUnixTimeMilliseconds(estimate).ToUnixTimeSeconds();
        // A rollback can place a genuine reboot at the old boot's wall time.
        if (!sameBoot && knownBoot && identity == prev) identity++;
        Boot = identity.ToString();
        Sql("INSERT OR REPLACE INTO meta VALUES('boot',$p0),('clock-origin-ms',$p1)", Boot, sameBoot ? baseline : estimate);
        // Setup deliberately stops automation, including any timer to resume it.
        // Match the exact marker; an unknown or interrupted write is still a fault.
        bool present = File.Exists(marker);
        var flag = present && new FileInfo(marker).Length <= 7 ? File.ReadAllBytes(marker) : [];
        bool installation = flag.AsSpan().SequenceEqual("install"u8);
        bool restoring = flag.AsSpan().SequenceEqual("restore"u8);
        // A timed pause already has a [1] marker. If its cancellation beat the DB commit,
        // consume the durable stop before the coordinator can observe the old deadline.
        bool canceledTimer = flag is [2];
        bool priorAlert = Get("uncertain") == "1";
        // Beta 1/2 recorded a normal upgrade as a mismatch. An already paused,
        // empty profile has no scheduled actions to review after reinstalling.
        if (installation && priorAlert && Current is { Paused: true, Until: null, Rules.Length: 0 })
        {
            Put("uncertain","0");
            priorAlert = false;
        }
        Uncertain = priorAlert || (!installation && !restoring && ((present && !canceledTimer && flag is not [1]) ||
            (raw != null && present != Current.Paused)));
        if (Uncertain) Put("uncertain", "1");
        // A repair can write "install" again before anyone has seen the first pause.
        // Commit its original meaning together with the pause, before consuming the marker.
        var stored = Get("before-install");
        BeforeInstall = raw != null && Current is { Paused: true, Until: null } && stored is ("timed" or "paused" or "running")
            ? stored : null;
        var beforeInstall = BeforeInstall;
        if (beforeInstall == null && installation && raw != null && !Uncertain)
            beforeInstall = Current.Until != null ? "timed" : Current.Paused ? "paused" : "running";
        if (raw == null || Uncertain || installation || (restoring || canceledTimer) && (!Current.Paused || Current.Until != null))
            SaveState(Current with { Paused = true, Until = null }, null, false, beforeInstall);
        if (Current.Paused) WritePause([1]);
        timerBarrier = false;
        Sql(InterruptRuns);
        restoreCopy = Guid.TryParseExact(Get("restore-copy"), "N", out var saved) &&
            Get("restore-unverified") == null ? saved : null;
        RecoverPublication();
    }
    static SqliteConnection Open(string path, SqliteOpenMode mode = SqliteOpenMode.ReadWriteCreate)
    {
        var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = mode, Pooling = false, DefaultTimeout = 1 }.ToString());
        try { c.Open(); return c; }
        catch { c.Dispose(); throw; }
    }
    SqliteCommand Command(string sql, object[] args)
    {
        var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        for (int i = 0; i < args.Length; i++) cmd.Parameters.AddWithValue("$p" + i, args[i]);
        return cmd;
    }
    void Sql(string sql, params object[] args) { using var cmd = Command(sql, args); cmd.ExecuteNonQuery(); }
    object? Scalar(string sql, params object[] args) { using var cmd = Command(sql, args); return cmd.ExecuteScalar(); }
    string? Get(string key) => Scalar("SELECT v FROM meta WHERE k=$p0", key) as string;
    void Put(string key, string value) => Sql("INSERT OR REPLACE INTO meta VALUES($p0,$p1)", key, value);
    bool RestorePause => File.Exists(marker) && new FileInfo(marker).Length == 7 &&
        File.ReadAllBytes(marker).AsSpan().SequenceEqual("restore"u8);
    bool timerBarrier;
    public void MarkPaused()
    {
        // A fault stop after a failed swap must not downgrade the instruction
        // to cancel the old resume timer. Only Load consumes this marker.
        if (Unavailable && (RestorePause || File.Exists(marker) && new FileInfo(marker).Length == 7 &&
            File.ReadAllBytes(marker).AsSpan().SequenceEqual("install"u8))) return;
        // Flush the stop intent even if the live profile cannot be opened. A truncated
        // marker still triggers the existing mismatch guard. Never re-arm an old timer.
        timerBarrier = Unavailable || Current.Until != null;
        WritePause(timerBarrier ? [2] : [1]);
    }
    void WritePause(ReadOnlySpan<byte> reason, FileMode mode = FileMode.Create)
    {
        using var file = new FileStream(marker, mode, FileAccess.Write, FileShare.Read, 8, FileOptions.WriteThrough);
        file.Write(reason);
        file.Flush(true);
    }
    internal bool PendingTrayAck { get; private set; }
    // A first connection during an existing pause also establishes a hold.
    // Only transitions write to disk. A failed write must never authorize a resume.
    internal void ObserveTray(long generation)
    {
        bool waiting = generation < 0 || generation != Current.Generation;
        if (Unavailable || waiting == PendingTrayAck) return;
        if (waiting) Put("tray-ack", "1");
        else Sql("DELETE FROM meta WHERE k='tray-ack'");
        PendingTrayAck = waiting;
    }
    public bool Save(State data, DateTimeOffset? editedAt = null, bool replacement = false, bool waitForTray = false)
        => !Unavailable && SaveState(data, editedAt, replacement, null, waitForTray);
    internal bool CommitEdit(State data, DateTimeOffset now, bool waitForTray, SnapshotDraft? draft, Func<bool>? expired)
    {
        if (Unavailable) return false;
        // Pin the verified file through the transaction. No open or rename
        // belongs inside the SQLite commit boundary.
        using var pin = draft?.Pending is { } path
            ? File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read) : null;
        return SaveState(data, now, draft != null, null, waitForTray, draft, expired);
    }
    internal sealed class ExpiredEdit : Exception { }
    bool SaveState(State data, DateTimeOffset? editedAt, bool replacement, string? beforeInstall, bool waitForTray = false,
        SnapshotDraft? draft = null, Func<bool>? expired = null)
    {
        if (data.Paused && !File.Exists(marker)) MarkPaused();
        var updated = data with { Version = checked(Current.Version + 1) };
        bool waiting = updated is { Paused: true, Until: not null } && (waitForTray || PendingTrayAck);
        // Remove the marker while the persisted row is still paused. A crash between
        // the two writes is a mismatch and will require explicit operator approval.
        bool releasing = !updated.Paused && File.Exists(marker);
        bool restoreTimer = false;
        if (releasing)
        {
            for (int retry = 0; ; retry++)
            {
                try
                {
                    // Only the ordinary marker of a known timer can survive a failed
                    // release. A flushed cancellation must win over the old DB row.
                    restoreTimer = !timerBarrier && !Uncertain && Current is { Paused: true, Until: not null } &&
                        new FileInfo(marker).Length == 1 && File.ReadAllBytes(marker) is [1];
                    File.Delete(marker);
                    break;
                }
                catch (IOException)
                {
                    if (retry == 2) return false;
                    Thread.Sleep(20 << retry);
                }
            }
        }
        try
        {
            bool track = editedAt.HasValue && (replacement || !Current.Rules.SequenceEqual(updated.Rules));
            // Use an explicit commit boundary even for a single timed resume write.
            if (restoreTimer || track || beforeInstall != BeforeInstall || waiting != PendingTrayAck || expired != null)
            {
                using var tx = db.BeginTransaction();
                if (waiting != PendingTrayAck)
                {
                    using var ack = Command(waiting
                        ? "INSERT OR REPLACE INTO meta VALUES('tray-ack','1')"
                        : "DELETE FROM meta WHERE k='tray-ack'", []);
                    ack.Transaction = tx;
                    ack.ExecuteNonQuery();
                }
                if (track) TrackEdits(tx, updated.Rules, editedAt!.Value);
                if (replacement && editedAt is { } at)
                {
                    using var protect = Command("INSERT OR REPLACE INTO meta VALUES('replaced-at',$p0)", [at.ToUnixTimeMilliseconds()]);
                    protect.Transaction = tx;
                    protect.ExecuteNonQuery();
                    // Commit the decision to publish with the actual edit. Neither a
                    // stale preview nor an aborted DB transaction can rotate the backup.
                    if (draft?.Pending != null)
                    {
                        using var record = Command("INSERT OR REPLACE INTO meta VALUES('protected-snapshot',$p0),('snapshot-draft',$p0)",
                            [Path.GetFileName(draft.Pending)]);
                        record.Transaction = tx;
                        record.ExecuteNonQuery();
                    }
                }
                if (beforeInstall != BeforeInstall)
                {
                    using var notice = beforeInstall == null
                        ? Command("DELETE FROM meta WHERE k='before-install'", [])
                        : Command("INSERT OR REPLACE INTO meta VALUES('before-install',$p0)", [beforeInstall]);
                    notice.Transaction = tx;
                    notice.ExecuteNonQuery();
                }
                using var change = Command("INSERT OR REPLACE INTO meta VALUES('state',$p0)", [Json.Write(updated)]);
                change.Transaction = tx;
                change.ExecuteNonQuery();
                if (expired?.Invoke() == true) throw new ExpiredEdit();
                if (draft != null) draft.Committing = true;
                restoreTimer = false; // A commit failure may have an ambiguous outcome.
                tx.Commit();
                if (draft != null)
                {
                    draft.Committed = true;
                    if (draft.Pending != null) publicationRetry = draft.Pending;
                }
                if (replacement && editedAt.HasValue) ReplacedAt = editedAt;
            }
            else Put("state", Json.Write(updated));
        }
        catch (Exception error)
        {
            // The transaction has unwound. BUSY before commit (including BEGIN)
            // or a rejected preview may keep the prior timer only after rollback.
            if (restoreTimer && !timerBarrier && error is (SqliteException { SqliteErrorCode: 5 } or ExpiredEdit) &&
                db.Handle is { } handle && SQLitePCL.raw.sqlite3_get_autocommit(handle) != 0)
            {
                if (!File.Exists(marker)) WritePause([1], FileMode.CreateNew);
            }
            else if (releasing) MarkPaused();
            throw;
        }
        // Changing a timer invalidates its predecessor first. Permit the new
        // deadline only after it is durable. A crash before this write is a stop.
        if (updated.Paused && updated.Until.HasValue && timerBarrier)
        {
            WritePause([1]);
            timerBarrier = false;
        }
        Current = updated;
        PendingTrayAck = waiting;
        BeforeInstall = beforeInstall;
        if (Uncertain && !updated.Paused) { Put("uncertain", "0"); Uncertain = false; }
        return true;
    }
    public void Cursor(DateTimeOffset now)
    {
        if (Checkpoint is { } old && now < old) return;
        Put("cursor", now.ToUnixTimeMilliseconds().ToString());
        Checkpoint = now;
    }
    public bool Claim(Occurrence o, DateTimeOffset now)
    {
        if (o.Rule.Calendar) claimsFor = null;
        using var cmd = Command("""
            INSERT OR IGNORE INTO runs(id,slot,due,at,kind,status,reason,sent)
            SELECT $p0,$p1,$p2,$p3,$p4,-1,'',0 WHERE NOT EXISTS
              (SELECT 1 FROM archive WHERE id=$p0 AND slot=$p1)
            """, [o.Rule.Id.ToString("N"), o.Key, o.Due.ToUnixTimeMilliseconds(), now.ToUnixTimeMilliseconds(), (int)o.Rule.Action]);
        return cmd.ExecuteNonQuery() == 1;
    }
    // After a long shutdown, avoid two synchronous disk flushes for every missed slot.
    public void SkipBatch(IEnumerable<Occurrence> items, DateTimeOffset now, string reason, TimeZoneInfo? zone = null,
        bool resumed = false)
    {
        using var it = items.GetEnumerator();
        if (!it.MoveNext()) return;
        claimsFor = null;
        using var tx = db.BeginTransaction();
        using var cmd = Command("""
            INSERT OR IGNORE INTO runs(id,slot,due,at,kind,status,reason,sent)
            SELECT $p0,$p1,$p2,$p3,$p4,$p5,$p6,0 WHERE NOT EXISTS
              (SELECT 1 FROM archive WHERE id=$p0 AND slot=$p1)
            """, ["", "", 0L, now.ToUnixTimeMilliseconds(), 0, (int)Outcome.Skipped, Reasons.Encode(reason)]);
        cmd.Transaction = tx;
        cmd.Prepare();
        do
        {
            var o = it.Current;
            cmd.Parameters[0].Value = o.Rule.Id.ToString("N");
            cmd.Parameters[1].Value = o.Key;
            cmd.Parameters[2].Value = o.Due.ToUnixTimeMilliseconds();
            cmd.Parameters[4].Value = (int)o.Rule.Action;
            if (zone != null)
            {
                var skip = DateRules.Exclusion(o.Rule, o.Due, zone);
                // Waking up next to a wake trigger is expected. It cannot prove what woke the PC.
                bool wake = resumed && skip == null && o.Rule.Action == ActionKind.Wake &&
                    now >= o.Due && now - o.Due <= TimeSpan.FromSeconds(90);
                cmd.Parameters[5].Value = (int)(wake ? Outcome.Unconfirmed : Outcome.Skipped);
                cmd.Parameters[6].Value = wake ? "wake" : Reasons.Encode(skip ?? reason);
            }
            cmd.ExecuteNonQuery();
        } while (it.MoveNext());
        tx.Commit();
    }
    // Jobs are at-most-once. Retain only their final writes after a busy/failed
    // commit, never the commands themselves. A blocked engine accepts no new work.
    // Claimed is false for a key press that never got a row.
    readonly Queue<(Occurrence Item, Result Result, DateTimeOffset At, bool Claimed)> unsaved = new();
    public void Finish(Occurrence o, Result result, DateTimeOffset now)
    {
        try { WriteResult(o, result, now); }
        catch (Exception e) when (e is SqliteException or IOException)
        {
            // At most 256 in flight and one additional claim which hit the limit.
            if (unsaved.Count(u => u.Claimed) < 257) unsaved.Enqueue((o, result, now, true));
            else Audit.Log("Result retry capacity exhausted");
            throw;
        }
    }
    // Key presses that were not run because the store did not answer. Only the record is kept, so they never run later.
    // They have their own limit and cannot take the place of a job result.
    internal const int UnclaimedLimit = 64;
    internal void SkipLater(IEnumerable<Occurrence> items, DateTimeOffset now)
    {
        foreach (var o in items)
        {
            if (unsaved.Count(u => !u.Claimed) >= UnclaimedLimit) { Audit.Log("Key press record capacity exhausted"); return; }
            unsaved.Enqueue((o, Result.Skip("서비스 또는 시계 공백"), now, false));
        }
    }
    internal void FlushResults()
    {
        while (unsaved.TryPeek(out var next))
        {
            if (next.Claimed) WriteResult(next.Item, next.Result, next.At);
            // Inserted as a finished row. An existing row, in progress or finished, is left alone.
            else SkipBatch([next.Item], next.At, next.Result.Reason);
            unsaved.Dequeue();
        }
    }
    void WriteResult(Occurrence o, Result result, DateTimeOffset now)
    {
        Sql("UPDATE runs SET status=$p0,reason=$p1,at=$p2,sent=$p3 WHERE id=$p4 AND slot=$p5 AND status=-1",
            (int)result.Status, Reasons.Encode(result.Reason), now.ToUnixTimeMilliseconds(), result.Sent ? 1 : 0, o.Rule.Id.ToString("N"), o.Key);
        if (o.Key.StartsWith("display/", StringComparison.Ordinal) && result.Sent && result.Status is Outcome.Success or Outcome.Unconfirmed)
        {
            Put("display-recovery", now.ToUnixTimeMilliseconds().ToString());
            LastDisplayRecovery = now;
        }
    }
    internal const int HistoryLimit = 500, HistoryDays = 7, ArchiveDays = 400;
    public Entry[] History(int page, Outcome? filter, DateTimeOffset now, bool attentionOnly = false)
        => HistoryPage(page, filter, now, attentionOnly, out _);
    internal Entry[] HistoryPage(int page, Outcome? filter, DateTimeOffset now, bool attentionOnly, out bool hasNext)
    {
        hasNext = false;
        // Bound the global window first, including when filtering on an uncommon result.
        if (page >= HistoryLimit / 50) return [];
        using var cmd = Command($"""
            SELECT due,at,id,kind,status,reason,sent,slot,({Intentional}) FROM (
                SELECT rowid AS seq,due,at,id,kind,status,reason,sent,slot FROM runs
                WHERE status>=0 AND at >= $p2 ORDER BY at DESC,rowid DESC LIMIT $p3
            ) WHERE ($p0=-1 OR status=$p0) {(attentionOnly ? "AND (" + NeedsAttention + ")" : "")}
            ORDER BY at DESC,seq DESC LIMIT 51 OFFSET $p1
            """, [filter.HasValue ? (int)filter : -1, Math.Max(page, 0) * 50,
                now.AddDays(attentionOnly ? -1 : -HistoryDays).ToUnixTimeMilliseconds(), HistoryLimit]);
        using var r = cmd.ExecuteReader();
        List<Entry> entries = [];
        while (entries.Count < 50 && r.Read()) entries.Add(new(DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(0)), DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(1)),
            Guid.Parse(r.GetString(2)), (ActionKind)r.GetInt32(3), (Outcome)r.GetInt32(4), Reasons.Decode(r.GetString(5)), r.GetBoolean(6), demo)
            { Intentional = r.GetBoolean(8), DisplayRecovery = r.GetString(7).StartsWith("display/", StringComparison.Ordinal) });
        hasNext = entries.Count == 50 && r.Read();
        return entries.ToArray();
    }
    // Independent connection: a backup never holds the scheduling lock.
    public Task BackupAsync(DateTimeOffset now, bool maintenance = false, Schedule[]? protectedRules = null)
    {
        return Task.Run(() =>
        {
            using var draft = PrepareBackup(now, maintenance, protectedRules, staged: false);
            Publish(draft);
        });
    }
    static void Maintain(SqliteConnection source, DateTimeOffset now)
    {
        // Migrate large legacy histories in short transactions. An interrupted
        // migration must never leave a slot missing from both tables.
        using var cmd = source.CreateCommand();
        cmd.CommandText = "DELETE FROM edits WHERE at < $cutoff";
        cmd.Parameters.AddWithValue("$cutoff", now.AddDays(-HistoryDays).ToUnixTimeMilliseconds());
        cmd.ExecuteNonQuery();
        cmd.Parameters.Clear();
        cmd.CommandText = "CREATE TEMP TABLE expired(seq INTEGER PRIMARY KEY)";
        cmd.ExecuteNonQuery();
        cmd.Parameters.AddWithValue("$cutoff", now.AddDays(-HistoryDays).ToUnixTimeMilliseconds());
        cmd.Parameters.AddWithValue("$keep", HistoryLimit);
        while (true)
        {
            using var tx = source.BeginTransaction();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO expired SELECT rowid FROM runs WHERE status>=0 AND
                (at<$cutoff OR rowid NOT IN (SELECT rowid FROM runs WHERE status>=0
                   ORDER BY at DESC,rowid DESC LIMIT $keep))
                ORDER BY at,rowid LIMIT 512
                """;
            int count = cmd.ExecuteNonQuery();
            if (count != 0)
            {
                cmd.CommandText = """
                    INSERT OR REPLACE INTO meta(k,v)
                    SELECT 'trimmed-through',CAST(MAX(COALESCE((SELECT CAST(v AS INTEGER) FROM meta WHERE k='trimmed-through'),0), MAX(at)) AS TEXT)
                    FROM runs WHERE rowid IN (SELECT seq FROM expired);
                    INSERT INTO archive SELECT id,slot,at FROM runs WHERE rowid IN (SELECT seq FROM expired)
                    ON CONFLICT(id,slot) DO UPDATE SET at=excluded.at WHERE excluded.at>archive.at;
                    DELETE FROM runs WHERE rowid IN (SELECT seq FROM expired);
                    DELETE FROM expired;
                    """;
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
            cmd.Transaction = null;
            if (count < 512) break;
        }
        cmd.Parameters.Clear();
        cmd.Parameters.AddWithValue("$archive", now.AddDays(-ArchiveDays).ToUnixTimeMilliseconds());
        cmd.CommandText = "DELETE FROM archive WHERE rowid IN (SELECT rowid FROM archive WHERE at<$archive LIMIT 1024)";
        while (cmd.ExecuteNonQuery() == 1024) { }
        cmd.CommandText = "PRAGMA wal_checkpoint(PASSIVE)";
        cmd.ExecuteNonQuery();
    }
    SnapshotDraft Backup(SqliteConnection source, DateTimeOffset now, bool maintenance, bool staged, long started)
    {
        string file = Path.Combine(root, "snapshot-" + now.ToString("yyyyMMdd-HHmmss-fff",
            System.Globalization.CultureInfo.InvariantCulture) + ".bak");
        CheckSnapshotPath(file);
        // The coordinator serializes publishers. Stamp the copy itself so the
        // rename commits both data and order, even on clock rollback or crash.
        long order = checked(Math.Max(0, SnapshotFiles().Select(p => SnapshotOrder(p)).DefaultIfEmpty().Max()) + 1);
        string stage = file + ".tmp";
        CheckSnapshotPath(stage);
        string? pending = staged ? file + $".{Guid.NewGuid():N}.pending" : null;
        if (staged) ReserveDraft(source);
        try
        {
            using (var copy = Open(stage))
            {
                source.BackupDatabase(copy);
                // A manual backup can be requested before the first daily maintenance.
                if (!maintenance) Maintain(copy, now);
                using var checkpoint = copy.CreateCommand();
                checkpoint.CommandText = "PRAGMA journal_mode=DELETE";
                if ((string?)checkpoint.ExecuteScalar() != "delete") throw new InvalidDataException("Backup requires a WAL");
                checkpoint.CommandText = """
                    PRAGMA synchronous=FULL;
                    DELETE FROM meta WHERE k IN ('restore-copy','restore-retry','protected-snapshot','snapshot-draft');
                    INSERT OR REPLACE INTO meta VALUES('snapshot-order',$order);
                    INSERT INTO meta SELECT 'snapshot-draft',$draft WHERE $draft IS NOT NULL;
                    """;
                checkpoint.Parameters.AddWithValue("$order", order);
                checkpoint.Parameters.AddWithValue("$draft", (object?)Path.GetFileName(pending) ?? DBNull.Value);
                checkpoint.ExecuteNonQuery();
                // A protected edit needs a verified draft before it can commit.
                // Immediate backups proceed straight to the publication check.
                if (staged) ValidateSnapshot(copy);
            }
            if (pending == null) return new(stage, started);
            // Include the finished file before it can become a recoverable draft.
            CheckRecoveryBudget();
            File.Move(stage, pending);
            return new(pending, started);
        }
        catch { DeleteTemporary(stage); throw; }
    }
    void RemoveOlderBackups(string file)
    {
        lockedPredecessor = null;
        // The new snapshot is committed. A sharing violation here must not turn
        // that success into a backup failure or postpone a protected edit.
        try
        {
            foreach (var old in SnapshotFiles())
            {
                if (string.Equals(old, file, StringComparison.OrdinalIgnoreCase)) continue;
                try { CheckSnapshotPath(old); File.Delete(old); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    lockedPredecessor = old;
                    Audit.Log("Previous backup cleanup deferred");
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        { Audit.Log("Backup cleanup deferred"); }
        PruneRestoreCopies();
    }
    public void Dispose() => db?.Dispose();
}
