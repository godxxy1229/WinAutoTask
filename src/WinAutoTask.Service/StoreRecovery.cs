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
            DELETE FROM meta WHERE k='clock-review';
            """, [now.ToUnixTimeMilliseconds(), (int)Outcome.Skipped]);
        cmd.Transaction = tx;
        cmd.ExecuteNonQuery();
        tx.Commit();
        ClockReview=false;
        Checkpoint=now;
    }
    internal bool ReopenExisting()
    {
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
        verify.CommandText = "SELECT v FROM meta WHERE k='state'";
        var state = Json.Read<State>((string?)verify.ExecuteScalar() ?? throw new InvalidDataException());
        if (state.Rules == null || state.Settings == null || state.VerifiedDisplays == null ||
            Validation.All(state.Rules, state.Settings) != null) throw new InvalidDataException();
        return state;
    }

    // Only complete, application-owned recovery directories can be discarded.
    void PruneRestoreCopies(string? keep = null)
    {
        try
        {
            var copies = new DirectoryInfo(root).EnumerateDirectories("before-restore-*")
                .Where(d => Guid.TryParseExact(d.Name["before-restore-".Length..], "N", out _) &&
                    !d.Attributes.HasFlag(FileAttributes.ReparsePoint) && File.Exists(Path.Combine(d.FullName, "state.db")))
                .OrderByDescending(d => d.CreationTimeUtc).ToArray();
            keep ??= copies.FirstOrDefault()?.FullName;
            foreach (var dir in copies)
            {
                if (string.Equals(dir.FullName, keep, StringComparison.OrdinalIgnoreCase)) continue;
                var files = dir.GetFileSystemInfos();
                if (files.Any(f => f is not FileInfo || f.Attributes.HasFlag(FileAttributes.ReparsePoint) ||
                    f.Name is not ("state.db" or "state.db-wal" or "state.db-shm" or "state.db-journal"))) continue;
                foreach (var file in files) file.Delete();
                dir.Delete();
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Audit.Log("Restore copy cleanup deferred"); }
    }

    internal string[] Snapshots()
    {
        try{return Directory.EnumerateFiles(root,"snapshot-*.bak").Where(IsSnapshot)
            .OrderDescending().Take(1).Select(p=>Path.GetFileName(p)!).ToArray();}
        catch(Exception e)when(e is IOException or UnauthorizedAccessException){return [];}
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
            or System.Text.Json.JsonException or ArgumentException or OverflowException or NullReferenceException) { return null; }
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
    internal void Restore(string name,DateTimeOffset now,long ticks)
    {
        // Legacy installations may have older snapshots until the first successful backup.
        if (name != Path.GetFileName(name) || !IsSnapshot(Path.Combine(root,name))) throw new InvalidDataException();
        var path=Path.Combine(root,name);
        var live=Path.Combine(root,"state.db");
        var staged=Path.Combine(root,"restore-"+Guid.NewGuid().ToString("N")+".tmp");
        var saved=Path.Combine(root,"before-restore-"+Guid.NewGuid().ToString("N"));
        try
        {
            using(var source=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=path,Pooling=false,Mode=SqliteOpenMode.ReadOnly}.ToString()))
            {
                source.Open();
                var s = ValidateSnapshot(source);
                using var dest=Open(staged);
                source.BackupDatabase(dest);
                // A restored database cannot silently resume the old schedule or inherit a display approval.
                using var prep=dest.CreateCommand();
                prep.CommandText="PRAGMA journal_mode=DELETE; UPDATE meta SET v=$state WHERE k='state'; DELETE FROM meta WHERE k IN ('cursor','clock-review','uncertain','recovery','display-recovery','replaced-at');";
                prep.Parameters.AddWithValue("$state",Json.Write(s with{Paused=true,Until=null,VerifiedDisplays=[],RecoverMonitor=false,RecoveryFrom=null,
                    Version=checked(Math.Max(s.Version,Current.Version)+1),Generation=checked(Current.Generation+1)}));
                prep.ExecuteNonQuery();
            }
            MarkPaused();
            db?.Dispose();
            Unavailable=true;
            if (new[]{"","-wal","-shm","-journal"}.Any(s => File.Exists(live+s))) Directory.CreateDirectory(saved);
            // Keep the original DB and sidecars together for manual recovery.
            foreach(var suffix in new[]{"-wal","-shm","-journal"})
                if(File.Exists(live+suffix))File.Move(live+suffix,Path.Combine(saved,"state.db"+suffix));
            if(File.Exists(live))File.Replace(staged,live,Path.Combine(saved,"state.db"));
            else File.Move(staged,live);
            unsaved.Clear();
            Checkpoint=null; Uncertain=false;
            Load(now,ticks);
            Unrestrict();
            Unavailable=false;
            PruneRestoreCopies(File.Exists(Path.Combine(saved,"state.db")) ? saved : null);
        }
        finally{DeleteTemporary(staged);}
    }
}
