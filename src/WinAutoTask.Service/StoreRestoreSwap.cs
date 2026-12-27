using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using WinAutoTask.Core;

namespace WinAutoTask.Service;

public sealed partial class Store
{
    // The coordinator has drained backups and closed SQLite. One durable intent
    // covers every rename, including a second interruption while rolling back.
    // Hash only during a restore, never on a normal open or a scheduling tick.
    // Version 1 stages already contain the merged claims or disabled rules.
    // Missing Version denotes the beta.23 digest-only protocol.
    // Version 2 keeps the intent with the original DB and WAL for review.
    sealed record RestoreIntent(Guid Id, string?[] Original, string Replacement, int Version = 0,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] RecoveryInventory? Inventory = null);
    sealed record RetainedBackup(string Name, string Digest);
    sealed record RetainedDraft(string Name, long Bytes, string? Digest);
    sealed record RecoveryInventory(string? Selected, string? Committed, RetainedDraft[] Drafts, RetainedBackup[] Others);
    const int MaxIntentBytes = 16 * 1024;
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

    string[] PendingNames() => Directory.EnumerateFileSystemEntries(root, "snapshot-*.bak.*.pending")
        .Select(p => Path.GetFileName(p)!).Where(IsDraftName).Take(RecoveryFileLimit + 1).ToArray();

    RetainedDraft DescribeDraft(string name)
    {
        var path = Path.Combine(root, name);
        long bytes = new FileInfo(path).Length;
        try { return new(name, bytes, Digest(path) ?? throw new InvalidDataException()); }
        catch (IOException e) when (StorageErrors.Sharing(e))
        {
            // A locked file is review-only even when its contents cannot be read.
            return new(name, bytes, null);
        }
    }

    RecoveryInventory? CaptureInventory(string? selected, string? committed)
    {
        try
        {
            var drafts = PendingNames();
            var others = selected == null ? [] : SnapshotFiles().Where(p => Path.GetFileName(p) != selected)
                .Take(RecoveryFileLimit + 1).ToArray();
            if (drafts.Length == 0 && others.Length == 0) return null;
            if (drafts.Length + others.Length > RecoveryFileLimit) throw RequireReview();
            long bytes = MaxIntentBytes;
            int files = 1;
            foreach (var path in DatabaseFiles.Select(n => Path.Combine(root, n)).Concat(others))
            {
                if (!HasFile(path)) continue;
                files++;
                bytes = checked(bytes + new FileInfo(path).Length);
            }
            CheckRecoveryBudget(files, bytes);
            // Do not disturb the original WAL to infer a commit after a failed
            // open. Keep its exact bytes and the names needed to check it later.
            var retained = others.Select(path =>
            {
                RequireStandalone(path);
                using var pin = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None);
                return new RetainedBackup(Path.GetFileName(path), Convert.ToHexString(SHA256.HashData(pin)));
            }).ToArray();
            return new(selected, committed != null && IsDraftName(committed) ? committed : null,
                drafts.Select(DescribeDraft).ToArray(), retained);
        }
        catch (Exception e) when (e is not RecoveryReviewException && PublicationError(e))
        {
            throw RequireReview(e);
        }
    }

    internal void BeginRestore(Guid id, string? selected = null) => BeginRestore(id, CaptureInventory(selected, null));

    void BeginRestore(Guid id, RecoveryInventory? inventory)
    {
        var stage = RestoreStage(id);
        var intent = new RestoreIntent(id, DatabaseDigests(root), Digest(stage) ?? throw new InvalidDataException(),
            inventory == null ? 1 : 2, inventory);
        var data = Encoding.UTF8.GetBytes(Json.Write(intent));
        if (data.Length > MaxIntentBytes) throw new InvalidDataException("Oversize restore intent");
        var saved = Directory.CreateDirectory(RestoreCopy(id));
        if (saved.Attributes.HasFlag(FileAttributes.ReparsePoint) || saved.EnumerateFileSystemInfos().Any())
            throw new InvalidDataException("Unexpected restore directory");
        using (var file = new FileStream(stage + ".intent", FileMode.CreateNew, FileAccess.Write, FileShare.None,
                   1024, FileOptions.WriteThrough))
        {
            file.Write(data);
            file.Flush(true);
        }
        File.Move(stage + ".intent", RestorePending);
    }

    void PublishRestore(Guid id, RecoveryInventory? inventory)
    {
        BeginRestore(id, inventory);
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
        if (new FileInfo(RestorePending).Length > MaxIntentBytes) throw new InvalidDataException("Invalid restore intent");
        var intent = Json.Read<RestoreIntent>(File.ReadAllText(RestorePending));
        if (intent.Version is not (0 or 1 or 2) || (intent.Version == 2) != (intent.Inventory != null) ||
            intent.Id == Guid.Empty || publishing != null && publishing != intent.Id ||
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
            bool retain = intent.Inventory != null || PendingNames().Length != 0;
            if (intent.Version == 0) File.Move(RestorePending, RestoreReview);
            else if (retain)
            {
                if (intent.Inventory is { } inventory) RetainOtherBackups(saved, inventory);
                File.Move(RestorePending, Path.Combine(saved, ReviewFile));
            }
            else File.Delete(RestorePending);
            unsaved.Clear();
            if (!retain && moved.All(hash => hash == null)) RemoveEmptyRestoreDirectory(saved);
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

    // Move only after the live swap commits. Either side of each move is
    // recoverable, including a second interruption before retiring the intent.
    void RetainOtherBackups(string saved, RecoveryInventory inventory)
    {
        if (inventory.Others == null || inventory.Drafts == null ||
            inventory.Others.Length + inventory.Drafts.Length > RecoveryFileLimit ||
            inventory.Selected != null && !IsSnapshotName(inventory.Selected) ||
            inventory.Drafts.Any(d => d?.Name == null || !IsDraftName(d.Name) || d.Bytes < 0 ||
                d.Digest is not (null or { Length: 64 })) ||
            inventory.Others.Any(b => b?.Name == null || !IsSnapshotName(b.Name) ||
                b.Name == inventory.Selected || b.Digest is not { Length: 64 }))
            throw new InvalidDataException("Invalid recovery inventory");
        foreach (var backup in inventory.Others)
        {
            var original = Path.Combine(root, backup.Name);
            var retained = Path.Combine(saved, backup.Name);
            if (HasFile(retained))
            {
                if (HasFile(original) || Digest(retained) != backup.Digest)
                    throw new InvalidDataException("Ambiguous backup files");
                continue;
            }
            RequireStandalone(original);
            if (Digest(original) != backup.Digest) throw new InvalidDataException("Changed backup");
            File.Move(original, retained);
        }
    }

    static void RemoveEmptyRestoreDirectory(string saved)
    {
        try { Directory.Delete(saved); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Audit.Log("Restore directory cleanup deferred"); }
    }
}
