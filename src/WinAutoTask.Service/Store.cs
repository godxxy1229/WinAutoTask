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
        editCache = null;
        var path = Path.Combine(root, "state.db");
        bool legacyRestore = HasFile(RestoreReview);
        bool PriorData() => legacyRestore || RestorePause || Directory.EnumerateFiles(root, "snapshot-*.bak").Any(IsSnapshot) ||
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
        Sql("PRAGMA journal_mode=WAL; PRAGMA synchronous=FULL;" + ProfileSchema);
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
        var estimate = (now - TimeSpan.FromMilliseconds(ticks)).ToUnixTimeSeconds();
        bool knownBoot = long.TryParse(Get("boot"), out long prev);
        bool sameBoot = knownBoot && Math.Abs((double)prev - estimate) < 120;
        // If the service was stopped when the clock moved, there was no Tick
        // to set the guard. Compare the previous checkpoint's estimated uptime
        // with this one before writing gap rows or replacing the only snapshot.
        // A lower uptime implies a reboot. A real long sleep advances both clocks.
        if (!ClockReview && knownBoot && Checkpoint is { } prior && now - prior >= TimeSpan.FromMinutes(5) &&
            estimate - (double)prev >= 300 && ticks / 1000 >= prior.ToUnixTimeSeconds() - (double)prev)
            RequireClockReview();
        NewBoot = !sameBoot && ticks is >= 0 and <= 600_000;
        Boot = (sameBoot || ClockReview && knownBoot ? prev : estimate).ToString();
        Put("boot", Boot);
        // Setup deliberately stops automation, including any timer to resume it.
        // Match the exact marker; an unknown or interrupted write is still a fault.
        bool present = File.Exists(marker);
        var flag = present && new FileInfo(marker).Length <= 7 ? File.ReadAllBytes(marker) : [];
        bool installation = flag.AsSpan().SequenceEqual("install"u8);
        bool restoring = flag.AsSpan().SequenceEqual("restore"u8);
        bool priorAlert = Get("uncertain") == "1";
        // Beta 1/2 recorded a normal upgrade as a mismatch. An already paused,
        // empty profile has no scheduled actions to review after reinstalling.
        if (installation && priorAlert && Current is { Paused: true, Until: null, Rules.Length: 0 })
        {
            Put("uncertain","0");
            priorAlert = false;
        }
        Uncertain = priorAlert || (!installation && !restoring && ((present && flag is not [1]) ||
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
        if (raw == null || Uncertain || installation || restoring && (!Current.Paused || Current.Until != null))
            SaveState(Current with { Paused = true, Until = null }, null, false, beforeInstall);
        if (Current.Paused) WritePause([1]);
        Sql(InterruptRuns);
        restoreCopy = Guid.TryParseExact(Get("restore-copy"), "N", out var saved) &&
            Get("restore-unverified") == null ? saved : null;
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
    public void MarkPaused()
    {
        // A fault stop after a failed swap must not downgrade the instruction
        // to cancel the old resume timer. Only Load consumes this marker.
        if (Unavailable && RestorePause) return;
        WritePause([1]);
    }
    void WritePause(ReadOnlySpan<byte> reason)
    {
        using var file = new FileStream(marker, FileMode.Create, FileAccess.Write, FileShare.Read, 8, FileOptions.WriteThrough);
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
    bool SaveState(State data, DateTimeOffset? editedAt, bool replacement, string? beforeInstall, bool waitForTray = false)
    {
        if (data.Paused && !File.Exists(marker)) MarkPaused();
        var updated = data with { Version = checked(Current.Version + 1) };
        bool waiting = updated is { Paused: true, Until: not null } && (waitForTray || PendingTrayAck);
        // Remove the marker while the persisted row is still paused. A crash between
        // the two writes is a mismatch and will require explicit operator approval.
        bool releasing = !updated.Paused && File.Exists(marker);
        if (releasing)
        {
            for (int retry = 0; ; retry++)
            {
                try { File.Delete(marker); break; }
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
            if (track || beforeInstall != BeforeInstall || waiting != PendingTrayAck)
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
                tx.Commit();
                if (replacement && editedAt.HasValue) ReplacedAt = editedAt;
            }
            else Put("state", Json.Write(updated));
        }
        catch
        {
            if (releasing) MarkPaused();
            throw;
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
    {
        // Bound the global window first, including when filtering on an uncommon result.
        if (page >= HistoryLimit / 50) return [];
        using var cmd = Command($"""
            SELECT due,at,id,kind,status,reason,sent,slot,({Intentional}) FROM (
                SELECT rowid AS seq,due,at,id,kind,status,reason,sent,slot FROM runs
                WHERE status>=0 AND at >= $p2 ORDER BY at DESC,rowid DESC LIMIT $p3
            ) WHERE ($p0=-1 OR status=$p0) {(attentionOnly ? "AND (" + NeedsAttention + ")" : "")}
            ORDER BY at DESC,seq DESC LIMIT 50 OFFSET $p1
            """, [filter.HasValue ? (int)filter : -1, Math.Max(page, 0) * 50,
                now.AddDays(attentionOnly ? -1 : -HistoryDays).ToUnixTimeMilliseconds(), HistoryLimit]);
        using var r = cmd.ExecuteReader();
        List<Entry> entries = [];
        while (r.Read()) entries.Add(new(DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(0)), DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(1)),
            Guid.Parse(r.GetString(2)), (ActionKind)r.GetInt32(3), (Outcome)r.GetInt32(4), Reasons.Decode(r.GetString(5)), r.GetBoolean(6), demo)
            { Intentional = r.GetBoolean(8), DisplayRecovery = r.GetString(7).StartsWith("display/", StringComparison.Ordinal) });
        return entries.ToArray();
    }
    // Independent connection: a backup never holds the scheduling lock.
    public Task BackupAsync(DateTimeOffset now, bool maintenance = false, Schedule[]? protectedRules = null)
    {
        return Task.Run(() =>
        {
            if (Unavailable || ClockReview) throw new InvalidOperationException("Backup suspended");
            // Keep the earlier snapshot only when it can recover every deleted
            // rule unchanged. Read and validate off the coordinator lock. On a
            // read failure refuse the delete without disturbing the only copy.
            if (protectedRules != null && LatestSnapshot(listing: false) is { } existing)
            {
                using var saved = Open(Path.Combine(root, existing), SqliteOpenMode.ReadOnly);
                // Revision is a registration generation, not part of the operator's settings.
                var rules = ValidateSnapshot(saved).Rules.ToDictionary(r => r.Id);
                if (protectedRules.All(r => rules.TryGetValue(r.Id, out var prior) &&
                    (r with { Revision = prior.Revision }) == prior)) return;
            }
            using var source = Open(Path.Combine(root, "state.db"), SqliteOpenMode.ReadWrite);
            if (maintenance) Maintain(source, now);
            Backup(source, now, maintenance);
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
                    INSERT OR IGNORE INTO archive SELECT id,slot,at FROM runs WHERE rowid IN (SELECT seq FROM expired);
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
    void Backup(SqliteConnection source, DateTimeOffset now, bool maintenance)
    {
        string file = Path.Combine(root, "snapshot-" + now.ToString("yyyyMMdd-HHmmss-fff",
            System.Globalization.CultureInfo.InvariantCulture) + ".bak");
        // The coordinator serializes publishers. Stamp the copy itself so the
        // rename commits both data and order, even on clock rollback or crash.
        long order = checked(Math.Max(0, SnapshotFiles().Select(p => SnapshotOrder(p)).DefaultIfEmpty().Max()) + 1);
        string stage = file + ".tmp";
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
                    DELETE FROM meta WHERE k IN ('restore-copy','restore-retry');
                    INSERT OR REPLACE INTO meta VALUES('snapshot-order',$order);
                    """;
                checkpoint.Parameters.AddWithValue("$order", order);
                checkpoint.ExecuteNonQuery();
                ValidateSnapshot(copy);
            }
            File.Move(stage, file, true);
        }
        finally { DeleteTemporary(stage); }

        // The new snapshot is committed. A sharing violation here must not turn
        // that success into a backup failure or postpone a protected edit.
        try
        {
            foreach (var old in SnapshotFiles())
            {
                if (string.Equals(old, file, StringComparison.OrdinalIgnoreCase)) continue;
                try { File.Delete(old); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                { Audit.Log("Previous backup cleanup deferred"); }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Audit.Log("Backup cleanup deferred"); }
        PruneRestoreCopies();
    }
    public void Dispose() => db?.Dispose();
}
