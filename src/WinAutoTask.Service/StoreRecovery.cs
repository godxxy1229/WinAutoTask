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
    internal void ResetClock(DateTimeOffset now)
    {
        Put("cursor",now.ToUnixTimeMilliseconds().ToString());
        Checkpoint=now;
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
    internal string[] Snapshots()
    {
        try{return Directory.EnumerateFiles(root,"snapshot-*.bak").Where(IsSnapshot)
            .OrderDescending().Take(7).Select(p=>Path.GetFileName(p)!).ToArray();}
        catch(Exception e)when(e is IOException or UnauthorizedAccessException){return [];}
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
        if(!Snapshots().Contains(name,StringComparer.Ordinal))throw new InvalidDataException();
        var path=Path.Combine(root,name);
        var live=Path.Combine(root,"state.db");
        var staged=Path.Combine(root,"restore-"+Guid.NewGuid().ToString("N")+".tmp");
        var saved=Path.Combine(root,"before-restore-"+Guid.NewGuid().ToString("N"));
        try
        {
            using(var source=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=path,Pooling=false,Mode=SqliteOpenMode.ReadOnly}.ToString()))
            {
                source.Open();
                using var verify=source.CreateCommand();
                verify.CommandText="PRAGMA integrity_check";
                if ((string?)verify.ExecuteScalar()!="ok")throw new InvalidDataException();
                verify.CommandText="PRAGMA user_version";
                if ((long?)verify.ExecuteScalar()!=1)throw new InvalidDataException();
                verify.CommandText="SELECT v FROM meta WHERE k='state'";
                var s=Json.Read<State>((string?)verify.ExecuteScalar()??throw new InvalidDataException());
                if(s.Rules==null || s.Settings==null || s.VerifiedDisplays==null || Validation.All(s.Rules,s.Settings)!=null)throw new InvalidDataException();
                using var dest=Open(staged);
                source.BackupDatabase(dest);
                // A restored database cannot silently resume the old schedule or inherit a display approval.
                using var prep=dest.CreateCommand();
                prep.CommandText="PRAGMA journal_mode=DELETE; UPDATE meta SET v=$state WHERE k='state'; DELETE FROM meta WHERE k IN ('cursor','uncertain');";
                prep.Parameters.AddWithValue("$state",Json.Write(s with{Paused=true,Until=null,VerifiedDisplays=[],
                    Version=checked(Math.Max(s.Version,Current.Version)+1),Generation=checked(Current.Generation+1)}));
                prep.ExecuteNonQuery();
            }
            MarkPaused();
            Directory.CreateDirectory(saved);
            db?.Dispose();
            Unavailable=true;
            // Keep the original DB and sidecars together for manual recovery.
            foreach(var suffix in new[]{"-wal","-shm","-journal"})
                if(File.Exists(live+suffix))File.Move(live+suffix,Path.Combine(saved,"state.db"+suffix));
            if(File.Exists(live))File.Replace(staged,live,Path.Combine(saved,"state.db"));
            else File.Move(staged,live);
            Checkpoint=null; Uncertain=false;
            Load(now,ticks);
            Unrestrict();
            Unavailable=false;
        }
        finally{DeleteTemporary(staged);}
    }
}
