using Microsoft.Data.Sqlite;
using WinAutoTask.Core;

namespace WinAutoTask.Service;

public sealed partial class Store
{
    public bool Unavailable {get; private set;}
    internal string Root=>root;
    internal bool Limited=>File.Exists(Path.Combine(root,"restricted"));
    internal void Restrict()=>File.WriteAllText(Path.Combine(root,"restricted"),"monitor-only");
    internal void Unrestrict()=>File.Delete(Path.Combine(root,"restricted"));
    internal bool ClockReview { get; private set; }
    // A beta.23 publication never merged the live ledger. Leave its saved
    // database and WAL intact for recovery. Repeating this transaction after
    // a crash is safe, even if the commit preceded removal of the marker.
    State ProtectLegacyRestore(State profile, DateTimeOffset now)
    {
        using (var check = db.CreateCommand()) VerifyTables(check);
        var paused = profile with
        {
            Paused = true, Until = null, VerifiedDisplays = [], RecoverMonitor = false, RecoveryFrom = null,
            Rules = profile.Rules.Select(r => r with { Enabled = false }).ToArray()
        };
        using var tx = db.BeginTransaction();
        using var cmd = Command("""
            DELETE FROM meta WHERE k IN ('cursor','tray-ack','restore-copy','restore-retry','before-install');
            INSERT OR REPLACE INTO meta VALUES('state',$p0),('clock-review','1');
            INSERT OR IGNORE INTO meta VALUES('restore-unverified',$p1),('restore-as-of',$p1);
            """, [Json.Write(paused), now.ToUnixTimeMilliseconds()]);
        cmd.Transaction = tx;
        cmd.ExecuteNonQuery();
        tx.Commit();
        File.Delete(RestoreReview);
        Audit.Log("Legacy restore requires clock review and explicit schedule enablement");
        return paused;
    }
    internal void RequireClockReview()
    {
        Put("clock-review","1");
        ClockReview=true;
    }
    internal void ResetClock(DateTimeOffset now)
    {
        // Only future slots positively identified as undelivered gap skips are reversible.
        // Never speculate about archived, interrupted, sent or explicitly skipped work.
        using var tx = db.BeginTransaction();
        using var cmd = Command("""
            DELETE FROM runs WHERE due>$p0 AND sent=0 AND status=$p1 AND reason IN ('clock_gap','service_gap','storage_busy');
            INSERT OR REPLACE INTO meta VALUES('cursor',$p0);
            UPDATE meta SET v=$p0 WHERE k='replaced-at' AND CAST(v AS INTEGER)>$p0;
            DELETE FROM meta WHERE k IN ('clock-review','restore-as-of');
            """, [now.ToUnixTimeMilliseconds(), (int)Outcome.Skipped]);
        cmd.Transaction = tx;
        cmd.ExecuteNonQuery();
        tx.Commit();
        if (ReplacedAt > now) ReplacedAt = now;
        ClockReview=false;
        Checkpoint=now;
    }
    internal bool ReopenExisting()
    {
        if (Unavailable) return false;
        // Load() performs startup migration and marks in-flight work interrupted.
        // Here we keep the same generation and retry final writes against the same state.
        var existing = db;
        db = Open(Path.Combine(root, "state.db"), SqliteOpenMode.ReadWrite);
        bool accepted = false;
        try
        {
            if ((long)Scalar("PRAGMA user_version")! != 1 ||
                (string?)Scalar("PRAGMA quick_check") != "ok" ||
                Get("state") != Json.Write(Current) || Get("boot") != Boot ||
                Get("uncertain") == "1" || ClockReview != (Get("clock-review") == "1")) return false;
            Sql("PRAGMA synchronous=FULL");
            accepted = true;
            return true;
        }
        finally
        {
            if (accepted) existing.Dispose();
            else { db.Dispose(); db = existing; }
        }
    }
    internal bool Probe()
    {
        if(Unavailable || Uncertain || File.Exists(marker)!=Current.Paused)return false;
        if ((string?)Scalar("PRAGMA quick_check")!="ok" || Get("state")!=Json.Write(Current))return false;
        Put("probe","1");
        return true;
    }
    static bool IsSnapshot(string path)
    {
        var n=Path.GetFileName(path);
        return n.Length==32 && n.StartsWith("snapshot-",StringComparison.Ordinal) &&
            n.EndsWith(".bak",StringComparison.Ordinal) &&
            DateTime.TryParseExact(n[9..^4],"yyyyMMdd-HHmmss-fff",System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None,out _)
            && !File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint);
    }
    static State ValidateSnapshot(SqliteConnection source)
    {
        using var verify = source.CreateCommand();
        verify.CommandText = "PRAGMA integrity_check";
        if ((string?)verify.ExecuteScalar() != "ok") throw new InvalidDataException();
        verify.CommandText = "PRAGMA user_version";
        if ((long?)verify.ExecuteScalar() != 1) throw new InvalidDataException();
        VerifyTables(verify);
        verify.CommandText = "SELECT v FROM meta WHERE k='state'";
        var state = Json.Read<State>((string?)verify.ExecuteScalar() ?? throw new InvalidDataException());
        if (state.Rules == null || state.Settings == null || state.VerifiedDisplays == null ||
            Validation.All(state.Rules, state.Settings) != null) throw new InvalidDataException();
        return state;
    }

    // SQLite's integrity_check accepts renamed columns and missing primary
    // keys. Both the positional writes and the UNIQUE claim keys must match.
    static void VerifyTables(SqliteCommand command)
    {
        command.CommandText = "SELECT 1 FROM sqlite_master WHERE type IN ('view','trigger') LIMIT 1";
        if (command.ExecuteScalar() != null) throw new InvalidDataException("Unexpected profile schema");
        bool Table(string table, int keys, params string[] names)
        {
            command.CommandText = $"PRAGMA table_info({table})";
            using var columns = command.ExecuteReader();
            int i = 0;
            while (columns.Read())
            {
                if (i >= names.Length || columns.GetString(1) != names[i] || columns.GetInt32(5) != (i < keys ? i + 1 : 0))
                    throw new InvalidDataException("Incompatible " + table);
                i++;
            }
            if (i == 0 && table == "edits") return false; // Added after beta.5.
            if (i != names.Length) throw new InvalidDataException("Incomplete " + table);
            return true;
        }
        Table("meta", 1, "k", "v");
        Table("runs", 2, "id", "slot", "due", "at", "kind", "status", "reason", "sent");
        Table("archive", 2, "id", "slot", "at");
        bool edits = Table("edits", 1, "id", "at", "kind");
        // Exercise the rowid reads used by history, retention and last edits.
        command.CommandText = "SELECT rowid FROM archive LIMIT 0";
        command.ExecuteNonQuery();
        command.CommandText = "SELECT id,at,due,rowid FROM runs" +
            (edits ? " UNION ALL SELECT id,at,at,rowid FROM edits" : "");
        using var rows = command.ExecuteReader();
        while (rows.Read())
        {
            if (rows.IsDBNull(0) || rows.IsDBNull(1) || rows.IsDBNull(2) || !Guid.TryParse(rows.GetString(0), out _))
                throw new InvalidDataException("Invalid history record");
            _ = DateTimeOffset.FromUnixTimeMilliseconds(rows.GetInt64(1));
            _ = DateTimeOffset.FromUnixTimeMilliseconds(rows.GetInt64(2));
        }
    }

    // Recorded in the staged DB only for a verified original. This also covers
    // a crash after retiring restore.pending but before the first full Load.
    // Never infer the last good copy from a directory timestamp.
    Guid? restoreCopy;
    void PruneRestoreCopies(Guid? obsoleteRetry = null)
    {
        if (restoreCopy == null && obsoleteRetry == null) return;
        try
        {
            var keep = restoreCopy is { } id ? Path.GetFullPath(RestoreCopy(id)) : null;
            var copies = new DirectoryInfo(root).EnumerateDirectories("before-restore-*")
                .Where(d => Guid.TryParseExact(d.Name["before-restore-".Length..], "N", out _) &&
                    !d.Attributes.HasFlag(FileAttributes.ReparsePoint) && File.Exists(Path.Combine(d.FullName, "state.db")))
                .ToArray();
            if (keep != null && (!copies.Any(d => string.Equals(d.FullName, keep, StringComparison.OrdinalIgnoreCase)) ||
                !HasFile(Path.Combine(keep, "state.db")))) return;
            foreach (var dir in copies)
            {
                // While history is uncertain, only the previous retry may be
                // superseded. The initial original and its WAL stay untouched.
                if (keep == null && dir.Name != $"before-restore-{obsoleteRetry:N}") continue;
                if (string.Equals(dir.FullName, keep, StringComparison.OrdinalIgnoreCase)) continue;
                var files = dir.GetFileSystemInfos();
                if (files.Any(f => f is not FileInfo || f.Attributes.HasFlag(FileAttributes.ReparsePoint) ||
                    f.Name is not ("state.db" or "state.db-wal" or "state.db-shm" or "state.db-journal"))) continue;
                foreach (var file in files) file.Delete();
                dir.Delete();
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException) { Audit.Log("Restore copy cleanup deferred"); }
    }

    IEnumerable<string> SnapshotFiles() => Directory.EnumerateFiles(root, "snapshot-*.bak").Where(IsSnapshot);
    static long SnapshotOrder(string path, bool listing = false)
    {
        try
        {
            using var saved = Open(path, SqliteOpenMode.ReadOnly);
            using var read = saved.CreateCommand();
            read.CommandText = "SELECT v FROM meta WHERE k='snapshot-order'";
            return long.TryParse(read.ExecuteScalar() as string, out var order) ? order : 0;
        }
        // An inaccessible leftover should not hide a readable publication.
        // Writers must be able to determine the maximum before assigning it.
        catch (SqliteException e) when (listing || e.SqliteErrorCode is 1 or 11 or 26) { return -1; }
    }
    string? LatestSnapshot(bool listing)
    {
        var files = SnapshotFiles().ToArray();
        if (files.Length == 0) return null;
        // No SQLite open on the normal diagnostics path. Only legacy
        // snapshots without publication order need a timestamp tie-break.
        var latest = files.Length == 1 ? files[0] : files.OrderByDescending(p => SnapshotOrder(p, listing))
            .ThenByDescending(File.GetLastWriteTimeUtc).ThenByDescending(p => p, StringComparer.Ordinal).First();
        return Path.GetFileName(latest);
    }
    internal string[] Snapshots()
    {
        try { return LatestSnapshot(listing: true) is { } name ? [name] : []; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or SqliteException) { return []; }
    }
    internal int? SnapshotRuleCount(string name)
    {
        try
        {
            var path = Path.Combine(root, name);
            if (name != Path.GetFileName(name) || !IsSnapshot(path)) return null;
            using var copy = Open(path, SqliteOpenMode.ReadOnly);
            return ValidateSnapshot(copy).Rules.Length;
        }
        catch (Exception e) when (e is SqliteException or IOException or UnauthorizedAccessException or InvalidDataException
            or System.Text.Json.JsonException or ArgumentException or OverflowException or NullReferenceException or InvalidCastException) { return null; }
    }
    static void DeleteTemporary(string name)
    {
        foreach(var suffix in new[]{"","-wal","-shm","-journal"})
            try{File.Delete(name+suffix);}catch(Exception e)when(e is IOException or UnauthorizedAccessException){Audit.Log("Temporary backup cleanup failed");}
    }
    internal void CleanTemporary()
    {
        try{
            foreach(var name in Directory.EnumerateFiles(root,"snapshot-*.bak.tmp"))
                if(name.Length>4 && Path.GetFileName(name).Length==36)DeleteTemporary(name);
        }catch(Exception e)when(e is IOException or UnauthorizedAccessException){Audit.Log("Backup directory unavailable");}
    }
    // The coordinator has drained writers. Attach only while preparing the
    // disposable stage so the live WAL is visible and only the stage is written.
    // Keep the snapshot's visible history. Don't turn reversible gap skips
    // into permanent exclusions, or let such a skip hide a later delivery.
    static void MergeClaims(SqliteConnection stage, string live, DateTimeOffset asOf)
    {
        using var cmd = stage.CreateCommand();
        cmd.CommandText = "ATTACH DATABASE $live AS prior";
        cmd.Parameters.AddWithValue("$live", live);
        cmd.ExecuteNonQuery();
        cmd.Parameters.Clear();
        cmd.Parameters.AddWithValue("$cutoff", asOf.AddDays(-ArchiveDays).ToUnixTimeMilliseconds());
        cmd.Parameters.AddWithValue("$skip", (int)Outcome.Skipped);
        cmd.CommandText = """
            INSERT INTO main.archive(id,slot,at)
            SELECT kept.id,kept.slot,kept.at FROM (
                SELECT id,slot,at FROM prior.archive WHERE at >= $cutoff
                UNION ALL
                SELECT id,slot,at FROM prior.runs WHERE at >= $cutoff AND NOT
                    (status=$skip AND sent=0 AND reason IN ('clock_gap','service_gap','storage_busy'))
            ) AS kept
            WHERE NOT EXISTS (
                SELECT 1 FROM main.runs AS r WHERE r.id=kept.id AND r.slot=kept.slot AND r.at >= kept.at
                AND NOT (r.status=$skip AND r.sent=0 AND r.reason IN ('clock_gap','service_gap','storage_busy')))
            ON CONFLICT(id,slot) DO UPDATE SET at=excluded.at WHERE excluded.at>archive.at
            """;
        cmd.ExecuteNonQuery();
        cmd.CommandText = "DETACH DATABASE prior";
        cmd.ExecuteNonQuery();
    }

    // Throws on failure. The return value indicates that the operator must
    // review and explicitly enable rules because prior claims are unverifiable.
    internal bool Restore(string name, DateTimeOffset now, long ticks, bool clockHold = false, bool storageFault = false)
    {
        if (HasFile(RestorePending)) throw new InvalidDataException("Unresolved restore");
        // Legacy installations may have older snapshots until the first successful backup.
        if (name != Path.GetFileName(name) || !IsSnapshot(Path.Combine(root,name))) throw new InvalidDataException();
        bool readable = !Unavailable;
        if (readable)
        {
            try
            {
                if (Json.Write(ValidateSnapshot(db)) != Json.Write(Current) || Get("boot") != Boot)
                    throw new InvalidDataException("Live profile changed");
            }
            catch (Exception e) when (storageFault && e is SqliteException or InvalidDataException or System.Text.Json.JsonException
                or ArgumentException or OverflowException or NullReferenceException)
            {
                readable = false;
            }
        }
        bool trusted = readable && !storageFault && !Uncertain && File.Exists(marker) == Current.Paused;
        // A retry against the newly restored database cannot recreate lost
        // claims. Keep that boundary across repeated restores and restarts.
        var asOf = (clockHold || ClockReview) && Checkpoint is { } previous && previous < now ? previous : now;
        // The scheduling cursor is reset on restore. Keep the earlier trusted
        // retention boundary independently until ResetClock commits acceptance.
        if (readable && ClockReview && long.TryParse(Get("restore-as-of"), out var frozen) &&
            frozen < asOf.ToUnixTimeMilliseconds())
            asOf = DateTimeOffset.FromUnixTimeMilliseconds(frozen);
        long? unknown = trusted ? null : now.ToUnixTimeMilliseconds();
        if (readable && long.TryParse(Get("restore-unverified"), out var prior) &&
            prior >= asOf.AddDays(-ArchiveDays).ToUnixTimeMilliseconds())
            unknown = Math.Max(prior, unknown ?? prior);
        clockHold |= unknown != null || ClockReview || Checkpoint > now;
        bool retry = trusted && unknown != null;
        Guid? obsoleteRetry = retry && Guid.TryParseExact(Get("restore-retry"), "N", out var priorRetry) ? priorRetry : null;
        var id = Guid.NewGuid();
        var staged = RestoreStage(id);
        try
        {
            using (var source = Open(Path.Combine(root, name), SqliteOpenMode.ReadOnly))
            {
                var s = ValidateSnapshot(source);
                using var dest = Open(staged);
                source.BackupDatabase(dest);
                // A restored database cannot silently resume the old schedule or inherit a display approval.
                using var prep = dest.CreateCommand();
                prep.CommandText = "PRAGMA journal_mode=DELETE";
                if ((string?)prep.ExecuteScalar() != "delete") throw new InvalidDataException("Restore stage requires a WAL");
                prep.CommandText = "PRAGMA synchronous=FULL;" + ProfileSchema + InterruptRuns;
                prep.ExecuteNonQuery();
                if (readable) MergeClaims(dest, db.DataSource, asOf);
                prep.CommandText = """
                    UPDATE meta SET v=$state WHERE k='state';
                    DELETE FROM meta WHERE k IN ('cursor','uncertain','recovery','display-recovery','replaced-at','before-install',
                        'tray-ack','restore-copy','restore-retry','restore-unverified','restore-as-of','snapshot-order');
                    INSERT OR REPLACE INTO meta VALUES('boot',$boot);
                    INSERT INTO meta SELECT 'restore-copy',$copy WHERE $copy IS NOT NULL;
                    INSERT INTO meta SELECT 'restore-retry',$retry WHERE $retry IS NOT NULL;
                    INSERT INTO meta SELECT 'restore-unverified',$unknown WHERE $unknown IS NOT NULL;
                    INSERT INTO meta SELECT 'restore-as-of',$asOf WHERE $hold;
                    INSERT INTO meta SELECT 'cursor',$now WHERE NOT $hold;
                    INSERT OR REPLACE INTO meta SELECT 'clock-review','1' WHERE $hold;
                    """;
                prep.Parameters.AddWithValue("$boot", readable ? Boot : (now - TimeSpan.FromMilliseconds(ticks)).ToUnixTimeSeconds().ToString());
                prep.Parameters.AddWithValue("$copy", trusted && unknown == null ? id.ToString("N") : DBNull.Value);
                prep.Parameters.AddWithValue("$retry", retry ? id.ToString("N") : DBNull.Value);
                prep.Parameters.AddWithValue("$asOf", asOf.ToUnixTimeMilliseconds());
                prep.Parameters.AddWithValue("$now", now.ToUnixTimeMilliseconds());
                prep.Parameters.AddWithValue("$unknown", (object?)unknown ?? DBNull.Value);
                prep.Parameters.AddWithValue("$hold", clockHold);
                prep.Parameters.AddWithValue("$state",Json.Write(s with{Paused=true,Until=null,VerifiedDisplays=[],RecoverMonitor=false,RecoveryFrom=null,
                    Rules=unknown == null ? s.Rules : s.Rules.Select(r => r with { Enabled=false }).ToArray(),
                    Version=checked(Math.Max(s.Version,Current.Version)+1),Generation=checked(Current.Generation+1)}));
                prep.ExecuteNonQuery();
                if (ValidateSnapshot(dest) is not { Paused: true, Until: null, VerifiedDisplays.Length: 0, RecoverMonitor: false })
                    throw new InvalidDataException("Invalid restored state");
            }
            // If the original comes back after a crash it must not auto-resume a timed pause.
            WritePause("restore"u8);
            Unavailable = true;
            RetryOpen = false;
            try
            {
                db?.Dispose();
                PublishRestore(id);
                Load(now, ticks);
                Unrestrict();
                Unavailable = DiskFull = false;
                unavailableOpens = 0;
                PruneRestoreCopies(obsoleteRetry);
                return unknown != null;
            }
            catch (Exception e)
            {
                db?.Dispose();
                // The same process can also hit a sharing violation while undoing
                // a failed move. Retry opening the verified set, never the restore.
                if (e is IOException io && StorageErrors.Sharing(io) && HasRecoverySource())
                {
                    RetryOpen = true;
                    unavailableOpens = Math.Max(1, unavailableOpens);
                }
                throw;
            }
        }
        finally
        {
            DeleteTemporary(staged);
            DeleteTemporary(staged + ".intent");
        }
    }
}
