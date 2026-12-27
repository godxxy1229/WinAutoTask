using Microsoft.Data.Sqlite;

namespace WinAutoTask.Service;

public sealed partial class Store
{
    internal const int RecoveryFileLimit = 32;
    internal long RecoveryByteLimit { get; init; } = 512L * 1024 * 1024;
    internal const string RecoveryReviewMessage = "복구 사본 확인 필요";
    const string ReviewFile = "recovery.json";
    volatile bool recoveryReviewRequired;
    internal bool RecoveryReviewRequired => recoveryReviewRequired;

    internal sealed class RecoveryReviewException(Exception? cause = null)
        : IOException(RecoveryReviewMessage, cause);

    RecoveryReviewException RequireReview(Exception? cause = null)
    {
        recoveryReviewRequired = true;
        return new(cause);
    }

    static void RequireStandalone(string path)
    {
        if (!HasFile(path) || HasSidecars(path))
            throw new InvalidDataException("Expected a self-contained snapshot");
    }

    static bool HasSidecars(string path) =>
        HasFile(path + "-wal") || HasFile(path + "-shm") || HasFile(path + "-journal");

    void CheckSnapshotPath(string path)
    {
        // A previous database may have disappeared without its SQLite sidecars.
        // Never pair those files with a different backup or count it as restorable.
        if (HasSidecars(path)) throw RequireReview();
    }

    static bool IsRecoveryFile(string name, bool temporary)
    {
        if (name.EndsWith("-wal", StringComparison.Ordinal) || name.EndsWith("-shm", StringComparison.Ordinal))
            name = name[..^4];
        else if (name.EndsWith("-journal", StringComparison.Ordinal)) name = name[..^8];
        if (name.EndsWith(".held", StringComparison.Ordinal)) name = name[..^5];
        return IsDraftName(name) || temporary && name.EndsWith(".tmp", StringComparison.Ordinal) &&
            IsSnapshotName(name[..^4]);
    }

    IEnumerable<DirectoryInfo> RestoreDirectories() =>
        new DirectoryInfo(root).EnumerateDirectories("before-restore-*")
            .Where(dir => Guid.TryParseExact(dir.Name["before-restore-".Length..], "N", out _));

    bool HasRecoveryCopies()
    {
        if (!Directory.EnumerateFileSystemEntries(root, "snapshot-*").Any(p => IsRecoveryFile(Path.GetFileName(p), false)) &&
            !RestoreDirectories().Any()) return false;
        recoveryReviewRequired = true;
        return true;
    }

    // The live transaction is the only publication authority. In particular a
    // replacement profile cannot decide whether the previous writer committed.
    void HoldUnlinkedDrafts(string? key)
    {
        bool review = false;
        try
        {
            foreach (var path in Directory.EnumerateFileSystemEntries(root, "snapshot-*"))
            {
                var name = Path.GetFileName(path);
                if (name == key || !IsRecoveryFile(name, false)) continue;
                review = true;
                if (!IsDraftName(name)) continue;
                try
                {
                    RequireStandalone(path);
                    File.Move(path, path + ".held");
                }
                catch (Exception e) when (PublicationError(e))
                {
                    // A collision or lock leaves both names intact and budgeted.
                    Audit.Log("Recovery copy retained in place");
                }
            }
            recoveryReviewRequired = review || RestoreDirectories().Any(HasReview);
        }
        catch (Exception e) when (PublicationError(e))
        {
            recoveryReviewRequired = true;
            Audit.Log("Recovery inventory unavailable");
        }
    }

    static bool HasReview(DirectoryInfo directory)
    {
        if (directory.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException();
        return HasFile(Path.Combine(directory.FullName, ReviewFile));
    }

    // Recount on disk for each reservation. A crash needs no in-memory counter
    // repair. Ordinary backups and unpinned restore copies keep their own policy.
    void CheckRecoveryBudget(int files = 0, long bytes = 0)
    {
        void Check()
        {
            if (files > RecoveryFileLimit || bytes > RecoveryByteLimit) throw RequireReview();
        }
        void Count(FileSystemInfo entry)
        {
            if (entry is not FileInfo file || file.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw RequireReview();
            files++;
            bytes = checked(bytes + file.Length);
            Check();
        }
        try
        {
            Check();
            foreach (var entry in new DirectoryInfo(root).EnumerateFileSystemInfos("snapshot-*"))
                if (IsRecoveryFile(entry.Name, true)) Count(entry);
            foreach (var dir in RestoreDirectories())
                if (HasReview(dir))
                    foreach (var entry in dir.EnumerateFileSystemInfos()) Count(entry);
        }
        catch (Exception e) when (e is not RecoveryReviewException && PublicationError(e))
        {
            throw RequireReview(e);
        }
    }

    void ReserveDraft(SqliteConnection source)
    {
        using var size = source.CreateCommand();
        size.CommandText = "PRAGMA page_size";
        long pageSize = (long)size.ExecuteScalar()!;
        size.CommandText = "PRAGMA page_count";
        long pages = (long)size.ExecuteScalar()!;
        // Include the copy, its working journal and metadata. Check the actual
        // size again after closing SQLite, before assigning the pending name.
        CheckRecoveryBudget(4, checked(2 * pages * pageSize + 1024 * 1024));
    }
}
