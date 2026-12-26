using Microsoft.Data.Sqlite;
using System.Globalization;
using WinAutoTask.Core;

namespace WinAutoTask.Service;

public sealed partial class Store
{
    // A failed COMMIT can have an indeterminate result. Only the database on
    // reopen may then decide whether to keep or discard the staged snapshot.
    internal sealed class SnapshotDraft(string? pending, long started) : IDisposable
    {
        internal string? Pending { get; } = pending;
        internal long Started { get; } = started;
        internal bool Committing, Committed;

        public void Dispose()
        {
            if (!Committing && Pending != null) DeleteTemporary(Pending);
        }
    }

    volatile string? publicationRetry;
    internal bool PublicationFailed => publicationRetry != null;
    internal Task RetryPublicationAsync() => Task.Run(() =>
    {
        if (publicationRetry is { } pending) PublishRecovered(pending);
    });

    internal Task<SnapshotDraft> StageAsync(DateTimeOffset now, Schedule[]? protectedRules) =>
        Task.Run(() => PrepareBackup(now, false, protectedRules, staged: true));

    SnapshotDraft PrepareBackup(DateTimeOffset now, bool maintenance, Schedule[]? protectedRules, bool staged)
    {
        long started = Environment.TickCount64;
        if (Unavailable || ClockReview) throw new InvalidOperationException("Backup suspended");
        // A sharing violation may have delayed publication. Never let a new export
        // or edit silently overwrite the only pending recovery copy.
        if (publicationRetry is { } retry) PublishRecovered(retry);
        if (protectedRules != null && LatestSnapshot(listing: false) is { } existing)
        {
            using var saved = Open(Path.Combine(root, existing), SqliteOpenMode.ReadOnly);
            var rules = ValidateSnapshot(saved).Rules.ToDictionary(r => r.Id);
            if (protectedRules.All(r => rules.TryGetValue(r.Id, out var prior) &&
                (r with { Revision = prior.Revision }) == prior)) return new(null, started);
        }
        using var source = Open(Path.Combine(root, "state.db"), SqliteOpenMode.ReadWrite);
        if (maintenance) Maintain(source, now);
        return Backup(source, now, maintenance, staged, started);
    }

    void Publish(SnapshotDraft draft)
    {
        if (draft.Pending is not { } pending) return;
        // Open the actual candidate as a restore would. A committed draft
        // may have spent an arbitrary time on disk before this rename.
        using (var copy = Open(pending, SqliteOpenMode.ReadOnly)) ValidateSnapshot(copy);
        string file = Path.Combine(root, Path.GetFileName(pending)[..32]);
        File.Move(pending, file, true);
        publicationRetry = null;
        Interlocked.Exchange(ref lastBackupMs, Environment.TickCount64 - draft.Started);
        Interlocked.Increment(ref storageRevision);
        RemoveOlderBackups(file);
    }

    static bool PublicationError(Exception e) => e is SqliteException or IOException or UnauthorizedAccessException
        or InvalidDataException or System.Text.Json.JsonException or ArgumentException or OverflowException
        or InvalidCastException or NullReferenceException;

    internal void PublishCommitted(SnapshotDraft draft)
    {
        if (!draft.Committed || draft.Pending == null) return;
        try { Publish(draft); }
        catch (Exception e) when (PublicationError(e))
        {
            // The state change succeeded. Report the delayed publication separately,
            // keeping the old backup and the pending file through a restart.
            publicationRetry = draft.Pending;
            Audit.Log("Protected backup publication deferred");
        }
    }

    static bool IsDraftName(string name) =>
        name.Length == 73 && name.StartsWith("snapshot-", StringComparison.Ordinal) &&
        name.AsSpan(28, 5).SequenceEqual(".bak.") && name.EndsWith(".pending", StringComparison.Ordinal) &&
        DateTime.TryParseExact(name.AsSpan(9, 19), "yyyyMMdd-HHmmss-fff",
            CultureInfo.InvariantCulture, DateTimeStyles.None, out _) &&
        Guid.TryParseExact(name.AsSpan(33, 32), "N", out _);

    void PublishRecovered(string pending)
    {
        if (!HasFile(pending)) { publicationRetry = null; return; } // Already renamed.
        long started = Environment.TickCount64;
        using var draft = new SnapshotDraft(pending, started) { Committing = true, Committed = true };
        Publish(draft);
    }

    // Called before accepting clients, independently of the regular .tmp sweep.
    // The GUID prevents a future copy with the same wall time from being adopted.
    void RecoverPublication()
    {
        publicationRetry = null;
        var key = Get("protected-snapshot");
        if (key != null && IsDraftName(key))
        {
            var pending = Path.Combine(root, key);
            try { PublishRecovered(pending); }
            catch (Exception e) when (PublicationError(e))
            {
                publicationRetry = pending;
                Audit.Log("Protected backup requires retry");
            }
        }
        try
        {
            foreach (var path in Directory.EnumerateFiles(root, "snapshot-*.bak.*.pending"))
            {
                var name = Path.GetFileName(path);
                if (!name.Equals(key, StringComparison.OrdinalIgnoreCase) && IsDraftName(name))
                    DeleteTemporary(path);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { Audit.Log("Incomplete backup cleanup deferred"); }
    }
}
