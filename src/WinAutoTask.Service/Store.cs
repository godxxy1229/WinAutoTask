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
    public bool Uncertain { get; private set; }

    public Store(string folder, bool demo, DateTimeOffset now, long ticks, bool diagnostic=false)
    {
        this.demo = demo;
        root = folder;
        Directory.CreateDirectory(root);
        marker = Path.Combine(root, "paused");
        OpenOrDiagnose(now,ticks,diagnostic);
    }
    internal bool RetryOpen { get; private set; }
    internal bool DiskFull { get; private set; }
    internal void OpenOrDiagnose(DateTimeOffset now,long ticks,bool diagnostic=true)
    {
        try { Load(now,ticks); Unavailable=RetryOpen=DiskFull=false; }
        catch (Exception e) when (diagnostic && e is SqliteException or IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException or ArgumentException or OverflowException or NullReferenceException)
        {
            db?.Dispose();
            Current=new State();
            Checkpoint=null;
            Unavailable=true;
            DiskFull=e is SqliteException { SqliteErrorCode: 13 } || PipeFaults.Classify(e)==PipeFault.DiskFull;
            RetryOpen=DiskFull || e is SqliteException { SqliteErrorCode: 5 or 6 } ||
                e is IOException { HResult: unchecked((int)0x80070020) or unchecked((int)0x80070021) };
            Audit.Log("Store open failed "+e.GetType().Name);
        }
    }
    void Load(DateTimeOffset now,long ticks)
    {
        db = Open(Path.Combine(root, "state.db"));
        if ((long)Scalar("PRAGMA user_version")! > 1 || (string?)Scalar("PRAGMA quick_check") != "ok")
            throw new InvalidDataException("Unsupported or damaged database");
        Sql("""
            PRAGMA journal_mode=WAL;
            PRAGMA synchronous=FULL;
            CREATE TABLE IF NOT EXISTS meta(k TEXT PRIMARY KEY,v TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS runs(id TEXT NOT NULL, slot TEXT NOT NULL, due INTEGER NOT NULL,
                at INTEGER NOT NULL, kind INTEGER NOT NULL, status INTEGER NOT NULL, reason TEXT NOT NULL,
                sent INTEGER NOT NULL, PRIMARY KEY(id,slot));
            CREATE INDEX IF NOT EXISTS run_time ON runs(at);
            CREATE INDEX IF NOT EXISTS run_status ON runs(status,at);
            CREATE TABLE IF NOT EXISTS archive(id TEXT,slot TEXT,at INTEGER,PRIMARY KEY(id,slot));
            PRAGMA user_version=1;
            """);
        var raw = Get("state");
        Current = raw == null ? new State() : Json.Read<State>(raw);
        if (Current.Settings == null || Current.Rules == null || Current.VerifiedDisplays == null ||
            Validation.All(Current.Rules, Current.Settings) != null) throw new InvalidDataException("Invalid state");
        if (long.TryParse(Get("cursor"), out var ts)) Checkpoint = DateTimeOffset.FromUnixTimeMilliseconds(ts);
        var estimate = (now - TimeSpan.FromMilliseconds(ticks)).ToUnixTimeSeconds();
        Boot = long.TryParse(Get("boot"), out long prev) && Math.Abs(prev - estimate) < 120 ? prev.ToString() : estimate.ToString();
        Put("boot", Boot);
        // Setup deliberately stops automation, including any timer to resume it.
        // Match the exact marker; an unknown or interrupted write is still a fault.
        bool present = File.Exists(marker);
        var flag = present && new FileInfo(marker).Length <= 7 ? File.ReadAllBytes(marker) : [];
        bool installation = flag.AsSpan().SequenceEqual("install"u8);
        bool priorAlert = Get("uncertain") == "1";
        // Beta 1/2 recorded a normal upgrade as a mismatch. An already paused,
        // empty profile has no scheduled actions to review after reinstalling.
        if (installation && priorAlert && Current is { Paused: true, Until: null, Rules.Length: 0 })
        {
            Put("uncertain","0");
            priorAlert = false;
        }
        Uncertain = priorAlert || (!installation && ((present && flag is not [1]) ||
            (raw != null && present != Current.Paused)));
        if (Uncertain) Put("uncertain", "1");
        if (raw == null || Uncertain || installation) Save(Current with { Paused = true, Until = null });
        if (Current.Paused) MarkPaused();
        Sql("UPDATE runs SET status=3, reason='interrupted',sent=0 WHERE status=-1");
    }
    static SqliteConnection Open(string path)
    {
        var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false, DefaultTimeout = 1 }.ToString());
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
    public void MarkPaused()
    {
        using var file = new FileStream(marker, FileMode.Create, FileAccess.Write, FileShare.Read, 8, FileOptions.WriteThrough);
        file.WriteByte(1);
        file.Flush(true);
    }
    public bool Save(State data)
    {
        if (data.Paused && !File.Exists(marker)) MarkPaused();
        var updated = data with { Version = checked(Current.Version + 1) };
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
        try { Put("state", Json.Write(updated)); }
        catch
        {
            if (releasing) MarkPaused();
            throw;
        }
        Current = updated;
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
    public void SkipBatch(IEnumerable<Occurrence> items, DateTimeOffset now, string reason)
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
            cmd.ExecuteNonQuery();
        } while (it.MoveNext());
        tx.Commit();
    }
    public void Finish(Occurrence o, Result result, DateTimeOffset now)
    {
        Sql("UPDATE runs SET status=$p0,reason=$p1,at=$p2,sent=$p3 WHERE id=$p4 AND slot=$p5 AND status=-1",
            (int)result.Status, Reasons.Encode(result.Reason), now.ToUnixTimeMilliseconds(), result.Sent ? 1 : 0, o.Rule.Id.ToString("N"), o.Key);
    }
    internal const int HistoryLimit = 500, HistoryDays = 7;
    public Entry[] History(int page, Outcome? filter, DateTimeOffset now)
    {
        // Bound the global window first, including when filtering on an uncommon result.
        if (page >= HistoryLimit / 50) return [];
        using var cmd = Command("""
            SELECT due,at,id,kind,status,reason,sent FROM (
                SELECT rowid AS seq,due,at,id,kind,status,reason,sent FROM runs
                WHERE status>=0 AND at >= $p2 ORDER BY at DESC,rowid DESC LIMIT $p3
            ) WHERE $p0=-1 OR status=$p0 ORDER BY at DESC,seq DESC LIMIT 50 OFFSET $p1
            """, [filter.HasValue ? (int)filter : -1, Math.Max(page, 0) * 50,
                now.AddDays(-HistoryDays).ToUnixTimeMilliseconds(), HistoryLimit]);
        using var r = cmd.ExecuteReader();
        List<Entry> entries = [];
        while (r.Read()) entries.Add(new(DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(0)), DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(1)),
            Guid.Parse(r.GetString(2)), (ActionKind)r.GetInt32(3), (Outcome)r.GetInt32(4), Reasons.Decode(r.GetString(5)), r.GetBoolean(6), demo));
        return entries.ToArray();
    }
    // Independent connection: a backup never holds the scheduling lock.
    public Task BackupAsync(DateTimeOffset now, bool maintenance = false)
    {
        return Task.Run(() =>
        {
            using var source = Open(Path.Combine(root, "state.db"));
            if (maintenance) Maintain(source, now);
            Backup(source, now, maintenance);
        });
    }
    static void Maintain(SqliteConnection source, DateTimeOffset now)
    {
        // Migrate large legacy histories in short transactions. An interrupted
        // migration must never leave a slot missing from both tables.
        using var cmd = source.CreateCommand();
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
        cmd.Parameters.AddWithValue("$archive", now.AddDays(-400).ToUnixTimeMilliseconds());
        cmd.CommandText = "DELETE FROM archive WHERE rowid IN (SELECT rowid FROM archive WHERE at<$archive LIMIT 1024)";
        while (cmd.ExecuteNonQuery() == 1024) { }
        cmd.CommandText = "PRAGMA wal_checkpoint(PASSIVE)";
        cmd.ExecuteNonQuery();
    }
    void Backup(SqliteConnection source, DateTimeOffset now, bool maintenance)
    {
        string file = Path.Combine(root, "snapshot-" + now.ToString("yyyyMMdd-HHmmss-fff",
            System.Globalization.CultureInfo.InvariantCulture) + ".bak");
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
                checkpoint.ExecuteNonQuery();
                ValidateSnapshot(copy);
            }
            File.Move(stage, file, true);
        }
        finally { DeleteTemporary(stage); }

        // Keep the verified replacement even when the system clock moved backwards.
        foreach (var old in Directory.EnumerateFiles(root, "snapshot-*.bak").Where(IsSnapshot))
            if (!string.Equals(old, file, StringComparison.OrdinalIgnoreCase)) File.Delete(old);
        PruneRestoreCopies();
    }
    public void Dispose() => db?.Dispose();
}
