using Microsoft.Data.Sqlite;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using WinAutoTask.Core;

namespace WinAutoTask.Service;

public sealed partial class Store
{
    // The SQLite writer may already be busy. Journal only observed keys,
    // never an instruction to run a job or to advance the scheduling cursor.
    readonly record struct PausedSlot(Guid Id, string Key, long Due, ActionKind Kind, string Reason);
    const int MaxPausedSlots = 110_000; // 256 daily rules, 400 days plus zone boundaries
    sealed record PauseJournal(int Format, string Scope, IReadOnlyCollection<PausedSlot> Slots, string Checksum);
    readonly Dictionary<(Guid, string), PausedSlot> pausedSlots = [];
    string? pendingScope;
    string PauseSlots => Path.Combine(root, "pause-slots");
    string PauseOpen => Path.Combine(root, "pause-open");
    internal bool PauseReview { get; private set; }

    void ResetRestoredPause(bool interrupted)
    {
        ClearPausedSlots();
        PauseReview = interrupted;
        if (!interrupted) return;
        // The replacement was committed with clock review required, all
        // schedules off and automation paused before discarding stale keys.
        foreach (var file in new[] { PauseSlots, PauseSlots + ".new" })
        {
            try { File.Delete(file); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // ReadPausedSlots will recheck the database identity on open.
                Audit.Log("Previous pause journal cleanup deferred");
            }
        }
    }

    internal void RequirePauseReview()
    {
        Sql("""
            INSERT OR REPLACE INTO meta VALUES('clock-review','1'),
                ('pause-review',COALESCE((SELECT v FROM meta WHERE k='clock-accepted'),''))
            """);
        PauseReview = ClockReview = true;
    }

    // With the entire database locked we cannot bind keys to a configuration.
    // This marker can only request review, never add a claim to another DB.
    internal void ObserveLockedPause(DateTimeOffset now)
    {
        if (!File.Exists(marker)) return;
        try
        {
            if (HasFile(PauseOpen + ".new")) return;
            if (HasFile(PauseOpen) && ReadOpenTime(PauseOpen) >= now) return;
            WriteEvidence(PauseOpen, now.ToUnixTimeMilliseconds());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            MarkPaused();
            throw;
        }
    }

    static DateTimeOffset ReadOpenTime(string file)
    {
        using var input = File.OpenRead(file);
        if (input.Length is > 24 or 0) return DateTimeOffset.MaxValue;
        try { return DateTimeOffset.FromUnixTimeMilliseconds(JsonSerializer.Deserialize<long>(input)); }
        catch (Exception ex) when (ex is JsonException or ArgumentOutOfRangeException) { return DateTimeOffset.MaxValue; }
    }

    internal void CheckLockedPause(DateTimeOffset now)
    {
        PauseReview = ClockReview && Get("pause-review") == (Get("clock-accepted") ?? "");
        foreach (string file in new[] { PauseOpen, PauseOpen + ".new" })
        {
            if (!HasFile(file)) continue;
            if (ReadOpenTime(file) > now && Current.Paused) RequirePauseReview();
            File.Delete(file);
        }
    }

    // Even a byte-for-byte copy of a backup is a different database file.
    [StructLayout(LayoutKind.Sequential)]
    struct FileIdentity { public ulong Volume; public Guid Id; }

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int kind, out FileIdentity info, uint size);

    static string DatabaseIdentity(string path)
    {
        using var file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        const int FileIdInfo = 18;
        if (!GetFileInformationByHandleEx(file, FileIdInfo, out var info, (uint)Marshal.SizeOf<FileIdentity>()))
            throw new IOException("Database file identity unavailable");
        return $"{info.Volume:X16}/{info.Id:N}";
    }

    static string Fingerprint<T>(T value)
    {
        // Hash the JSON as a stream. A 400-day recovery must not allocate a
        // second multi-megabyte representation of the entire pause journal.
        using var digest = SHA256.Create();
        using var sink = new CryptoStream(Stream.Null, digest, CryptoStreamMode.Write);
        JsonSerializer.Serialize(sink, value, Json.Options);
        sink.FlushFinalBlock();
        return Convert.ToHexString(digest.Hash!);
    }

    string PauseScope() => Fingerprint(new
    {
        Database = DatabaseIdentity(Path.Combine(root, "state.db")),
        Configuration = Current, Cursor = Checkpoint?.ToUnixTimeMilliseconds(),
        Accepted = Get("clock-accepted"), Restore = Get("restore-copy"), Sample = Get("scheduler-clock")
    });

    static void WriteEvidence<T>(string path, T evidence)
    {
        using (var output = new FileStream(path + ".new", FileMode.CreateNew, FileAccess.Write,
            FileShare.None, 4096, FileOptions.WriteThrough))
        {
            JsonSerializer.Serialize(output, evidence, Json.Options);
            output.Flush(true);
        }
        File.Move(path + ".new", path, true);
    }

    internal void ReadPausedSlots()
    {
        // A cut after flushing but before rename may leave both copies.
        foreach (string file in new[] { PauseSlots, PauseSlots + ".new" })
        {
            try
            {
                if (!HasFile(file)) continue;
                PauseJournal journal;
                using (var input = File.OpenRead(file))
                {
                    if (input.Length > 32 * 1024 * 1024) throw new JsonException();
                    journal = JsonSerializer.Deserialize<PauseJournal>(input, Json.Options) ?? throw new JsonException();
                }
                if (journal.Format != 1 || journal.Slots is not { Count: > 0 and <= MaxPausedSlots } ||
                    journal.Scope != PauseScope() || journal.Checksum != Fingerprint(journal.Slots))
                    throw new JsonException();
                var rules = Current.Rules.Where(r => r.Enabled && r.Calendar).ToDictionary(r => r.Id);
                foreach (var item in journal.Slots)
                {
                    if (!rules.TryGetValue(item.Id, out var rule) || rule.Action != item.Kind ||
                        !DateTime.TryParseExact(item.Key, "yyyyMMdd/HHmmss",
                            CultureInfo.InvariantCulture, DateTimeStyles.None, out var local) ||
                        TimeOnly.FromDateTime(local) != rule.Time ||
                        item.Reason is not ("pause_all" or "holiday" or "skip_until") ||
                        item.Due < DateTimeOffset.MinValue.ToUnixTimeMilliseconds() ||
                        item.Due > DateTimeOffset.MaxValue.ToUnixTimeMilliseconds()) throw new JsonException();
                }
                // Never stage a valid prefix of a damaged batch.
                if (file != PauseSlots)
                {
                    if (pausedSlots.Count != 0 && !pausedSlots.Values.ToHashSet().IsSubsetOf(journal.Slots))
                        throw new JsonException();
                    File.Move(file, PauseSlots, true);
                }
                pendingScope = journal.Scope;
                foreach (var item in journal.Slots) pausedSlots.TryAdd((item.Id, item.Key), item);
            }
            catch (FileNotFoundException) { }
            catch (Exception ex) when (ex is JsonException or InvalidDataException)
            {
                // Never silently release a timer on incomplete evidence.
                RequirePauseReview();
                Audit.Log("Pause journal requires clock review");
                File.Delete(file);
            }
        }
    }

    internal void ObservePausedSlots(IEnumerable<Occurrence> slots, TimeZoneInfo zone)
    {
        try
        {
            if (pausedSlots.Count == 0 && slots.TryGetNonEnumeratedCount(out var count))
                pausedSlots.EnsureCapacity(Math.Min(count, MaxPausedSlots));
            bool added = false;
            foreach (var o in slots)
            {
                var item = new PausedSlot(o.Rule.Id, o.Key, o.Due.ToUnixTimeMilliseconds(), o.Rule.Action,
                    Reasons.Encode(DateRules.Exclusion(o.Rule, o.Due, zone) ?? "전체 일시 중지"));
                var key = (item.Id, item.Key);
                if (pausedSlots.Count >= MaxPausedSlots && !pausedSlots.ContainsKey(key))
                    throw new IOException("Pause journal capacity exceeded");
                added |= pausedSlots.TryAdd(key, item);
            }
            if (!added) return;
            var scope = PauseScope();
            if (pendingScope != null && pendingScope != scope) throw new IOException("Pause context changed");
            pendingScope = scope;
            IReadOnlyCollection<PausedSlot> batch = pausedSlots.Values;
            WriteEvidence(PauseSlots, new PauseJournal(1, scope, batch, Fingerprint(batch)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The old file may cover only part of the interval. Cancel the
            // timer even when the first journal write could not create a file.
            MarkPaused();
            RequirePauseReview();
            throw;
        }
    }

    internal void FlushPausedSlots(DateTimeOffset now)
    {
        if (pausedSlots.Count == 0) return;
        if (pendingScope != PauseScope()) throw new IOException("Pause context changed");
        claimsFor = null;
        using var tx = db.BeginTransaction();
        using (var check = Command("SELECT v FROM meta WHERE k='state'", []))
        {
            check.Transaction = tx;
            if (check.ExecuteScalar() is not string state || state != Json.Write(Current) &&
                Json.Write(Json.Read<State>(state)) != Json.Write(Current))
                throw new IOException("Pause configuration changed");
        }
        InsertPausedSlots(tx, now);
        tx.Commit();
        File.Delete(PauseSlots + ".new");
        File.Delete(PauseSlots);
        ClearPausedSlots();
    }

    // Amortize command execution across a small, fixed number of rows.
    // The entire interval, including a short last group, commits together.
    void InsertPausedSlots(SqliteTransaction tx, DateTimeOffset now)
    {
        const int batchSize = 8;
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        using var items = pausedSlots.Values.GetEnumerator();
        int left = pausedSlots.Count;
        while (left > 0)
        {
            int count = Math.Min(left, batchSize);
            if (cmd.Parameters.Count == 0 || count < batchSize)
            {
                var rows = Enumerable.Range(0, count).Select(i =>
                    $"({i},$id{i},$key{i},$due{i},$kind{i},$reason{i})");
                // Only upgrade reversible gap skips. Never overwrite a delivery,
                // interrupted claim or archived result for the same key.
                cmd.CommandText = $"""
                    WITH batch(pos,sid,occ,ts,action,why) AS (VALUES {string.Join(",", rows)})
                    INSERT INTO runs(id,slot,due,at,kind,status,reason,sent)
                    SELECT sid,occ,ts,$at,action,$skip,why,0 FROM batch WHERE NOT EXISTS
                        (SELECT 1 FROM archive WHERE id=sid AND slot=occ)
                    ORDER BY pos
                    ON CONFLICT(id,slot) DO UPDATE SET reason=excluded.reason,at=excluded.at
                        WHERE {GapSkip}
                    """;
                cmd.Parameters.Clear();
                for (int i = 0; i < count; i++)
                {
                    cmd.Parameters.Add($"$id{i}", SqliteType.Text);
                    cmd.Parameters.Add($"$key{i}", SqliteType.Text);
                    cmd.Parameters.Add($"$due{i}", SqliteType.Integer);
                    cmd.Parameters.Add($"$kind{i}", SqliteType.Integer);
                    cmd.Parameters.Add($"$reason{i}", SqliteType.Text);
                }
                cmd.Parameters.AddWithValue("$at", now.ToUnixTimeMilliseconds());
                cmd.Parameters.AddWithValue("$skip", (int)Outcome.Skipped);
                cmd.Prepare();
            }
            int p = 0;
            for (int i = 0; i < count; i++)
            {
                if (!items.MoveNext()) throw new InvalidOperationException("Incomplete pause batch");
                var item = items.Current;
                cmd.Parameters[p++].Value = item.Id.ToString("N");
                cmd.Parameters[p++].Value = item.Key;
                cmd.Parameters[p++].Value = item.Due;
                cmd.Parameters[p++].Value = (int)item.Kind;
                cmd.Parameters[p++].Value = item.Reason;
            }
            cmd.ExecuteNonQuery();
            left -= count;
        }
    }

    void ClearPausedSlots()
    {
        bool large = pausedSlots.Count > 1024;
        pausedSlots.Clear();
        if (large) pausedSlots.TrimExcess();
        pendingScope = null;
    }
}
