using System.Security.Cryptography;
using System.Text;
using WinAutoTask.Core;

namespace WinAutoTask.Service;

public sealed partial class Store
{
    // The coordinator has drained backups and closed SQLite. One durable intent
    // covers every rename, including a second interruption while rolling back.
    // Hash only during a restore, never on a normal open or a scheduling tick.
    // Version 1 stages already contain the merged claims or disabled rules.
    // Missing Version denotes the beta.23 digest-only protocol.
    sealed record RestoreIntent(Guid Id, string?[] Original, string Replacement, int Version = 0);
    static readonly string[] DatabaseFiles = ["state.db", "state.db-wal", "state.db-shm", "state.db-journal"];
    string RestorePending => Path.Combine(root, "restore.pending");
    string RestoreReview => Path.Combine(root, "restore.review");
    string RestoreStage(Guid id) => Path.Combine(root, $"restore-{id:N}.tmp");
    string RestoreCopy(Guid id) => Path.Combine(root, $"before-restore-{id:N}");

    // File.Exists silently treats inaccessible paths and directories as absent.
    static bool HasFile(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new InvalidDataException("Unexpected restore path");
            return true;
        }
        catch (FileNotFoundException) { return false; }
    }
    static string? Digest(string path)
    {
        if (!HasFile(path)) return null;
        using var file = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(file));
    }
    static string?[] DatabaseDigests(string directory) =>
        DatabaseFiles.Select(name => Digest(Path.Combine(directory, name))).ToArray();

    internal void BeginRestore(Guid id)
    {
        var stage = RestoreStage(id);
        var intent = new RestoreIntent(id, DatabaseDigests(root), Digest(stage) ?? throw new InvalidDataException(), Version: 1);
        var saved = Directory.CreateDirectory(RestoreCopy(id));
        if (saved.Attributes.HasFlag(FileAttributes.ReparsePoint) || saved.EnumerateFileSystemInfos().Any())
            throw new InvalidDataException("Unexpected restore directory");
        using (var file = new FileStream(stage + ".intent", FileMode.CreateNew, FileAccess.Write, FileShare.None,
                   1024, FileOptions.WriteThrough))
        {
            file.Write(Encoding.UTF8.GetBytes(Json.Write(intent)));
            file.Flush(true);
        }
        File.Move(stage + ".intent", RestorePending);
    }

    void PublishRestore(Guid id)
    {
        BeginRestore(id);
        try
        {
            // Main first. If it is locked, no WAL can have been detached.
            foreach (var name in DatabaseFiles)
            {
                var path = Path.Combine(root, name);
                if (HasFile(path)) File.Move(path, Path.Combine(RestoreCopy(id), name));
            }
            if (DatabaseFiles.Any(name => HasFile(Path.Combine(root, name))))
                throw new InvalidDataException("Live database changed during restore");
            File.Move(RestoreStage(id), Path.Combine(root, "state.db"));
        }
        catch
        {
            // Roll back immediately when possible. On another sharing violation
            // the intent stays in place and the next open must finish recovery.
            RecoverRestore();
            throw;
        }
        RecoverRestore(id);
    }

    bool RecoverRestore(Guid? publishing = null)
    {
        if (!HasFile(RestorePending))
        {
            if (publishing != null) throw new InvalidDataException("Missing restore intent");
            return false;
        }
        if (new FileInfo(RestorePending).Length > 1024) throw new InvalidDataException("Invalid restore intent");
        var intent = Json.Read<RestoreIntent>(File.ReadAllText(RestorePending));
        if (intent.Version is not (0 or 1) || intent.Id == Guid.Empty || publishing != null && publishing != intent.Id ||
            intent.Original?.Length != DatabaseFiles.Length || intent.Replacement is not { Length: 64 })
            throw new InvalidDataException("Invalid restore intent");
        var saved = RestoreCopy(intent.Id);
        if (File.GetAttributes(saved).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("Invalid restore directory");
        var stage = RestoreStage(intent.Id);
        var live = DatabaseDigests(root);
        var moved = DatabaseDigests(saved);
        // Only the verified, self-contained stage may be opened as the new DB.
        // No SQLite connection can touch it until the intent has been retired.
        if (live[0] == intent.Replacement && !HasFile(stage))
        {
            if (!moved.SequenceEqual(intent.Original) || live.Skip(1).Any(hash => hash != null))
                throw new InvalidDataException("Incomplete restore");
            // A legacy digest says nothing about claims made since the backup.
            // Atomically hand off to Load before SQLite can change the digest.
            if (intent.Version == 0) File.Move(RestorePending, RestoreReview);
            else File.Delete(RestorePending);
            unsaved.Clear();
            if (moved.All(hash => hash == null)) RemoveEmptyRestoreDirectory(saved);
            // A matching digest proves the rename, not that SQLite can load
            // the profile. Only a successful open may retire a previous copy.
            return true;
        }
        if (publishing != null) throw new InvalidDataException("Restore stage changed");

        // Require every original component exactly once, including the absence
        // of sidecars that were never in the set. Never guess between two WALs.
        for (int i = 0; i < DatabaseFiles.Length; i++)
            if ((live[i] != null && moved[i] != null) || (live[i] ?? moved[i]) != intent.Original[i])
                throw new InvalidDataException("Ambiguous restore files");
        for (int i = DatabaseFiles.Length - 1; i >= 0; i--)
            if (moved[i] != null)
                File.Move(Path.Combine(saved, DatabaseFiles[i]), Path.Combine(root, DatabaseFiles[i]));
        if (!DatabaseDigests(root).SequenceEqual(intent.Original))
            throw new InvalidDataException("Original database changed during recovery");
        File.Delete(RestorePending);
        DeleteTemporary(stage);
        RemoveEmptyRestoreDirectory(saved);
        return true;
    }

    static void RemoveEmptyRestoreDirectory(string saved)
    {
        try { Directory.Delete(saved); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Audit.Log("Restore directory cleanup deferred"); }
    }
}
