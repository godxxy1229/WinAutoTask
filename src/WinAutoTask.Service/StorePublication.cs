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

    internal Task MaintainPendingAsync(DateTimeOffset? due, bool retry) => Task.Run(() =>
    {
        if (Unavailable || ClockReview) throw new InvalidOperationException("Maintenance suspended");
        if (due is { } now)
        {
            using var source = Open(Path.Combine(root, "state.db"), SqliteOpenMode.ReadWrite);
            Maintain(source, now);
        }
        // PublicationFailed already reports the lock. Only a retention error
        // should reschedule the daily sweep after five minutes.
        if (retry && publicationRetry is { } pending)
        {
            try { PublishRecovered(pending); }
            catch (Exception e) when (PublicationError(e)) { Audit.Log("Protected backup still pending"); }
        }
    });

    readonly object draftGate = new();
    internal Task<SnapshotDraft> StageAsync(DateTimeOffset now, Schedule[]? protectedRules) =>
        Task.Run(() =>
        {
            lock (draftGate) return PrepareBackup(now, false, protectedRules, staged: true);
        });

    SnapshotDraft PrepareBackup(DateTimeOffset now, bool maintenance, Schedule[]? protectedRules, bool staged)
    {
        long started = Environment.TickCount64;
        if (Unavailable || ClockReview) throw new InvalidOperationException("Backup suspended");
        // A sharing violation may have delayed publication. Never let a new export
        // or edit silently overwrite the only pending recovery copy.
        if (publicationRetry is { } retry)
        {
            if (maintenance)
            {
                using var live = Open(Path.Combine(root, "state.db"), SqliteOpenMode.ReadWrite);
                Maintain(live, now);
            }
            PublishRecovered(retry);
            if (maintenance) return new(null, started);
        }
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
        RequireStandalone(pending);
        using (var copy = Open(pending, SqliteOpenMode.ReadOnly))
        {
            ValidateSnapshot(copy);
            if (draft.Committed) CheckDraftOwner(pending, copy);
        }
        string file = Path.Combine(root, Path.GetFileName(pending)[..32]);
        CheckSnapshotPath(file);
        _ = HasFile(file); // also reject a directory or reparse point
        File.Move(pending, file, true);
        lastPublished = file;
        publicationRetry = null;
        Interlocked.Exchange(ref lastBackupMs, Environment.TickCount64 - draft.Started);
        Interlocked.Increment(ref storageRevision);
        RemoveOlderBackups(file);
    }

    void CheckDraftOwner(string pending, SqliteConnection copy)
    {
        // Only the live transaction may authorize publication. Older versions
        // wrote the GUID in the owner alone. New copies must match on both sides.
        using var identity = copy.CreateCommand();
        identity.CommandText = "SELECT v FROM meta WHERE k='snapshot-draft'";
        var tag = identity.ExecuteScalar();
        using var owner = Open(Path.Combine(root, "state.db"), SqliteOpenMode.ReadOnly);
        using var check = owner.CreateCommand();
        check.CommandText = """
            SELECT v,(SELECT v FROM meta WHERE k='snapshot-draft') FROM meta WHERE k='protected-snapshot'
            """;
        using var result = check.ExecuteReader();
        var name = Path.GetFileName(pending);
        if (!result.Read() || result.GetString(0) != name || HasFile(pending + ".held") ||
            !(tag == null && result.IsDBNull(1) || Equals(tag, name) && Equals(result[1], name)))
            throw RequireReview();
    }

    static bool PublicationError(Exception e) => e is SqliteException or IOException or UnauthorizedAccessException
        or InvalidDataException or System.Text.Json.JsonException or ArgumentException or OverflowException
        or InvalidCastException or NullReferenceException;

    internal void PublishCommitted(SnapshotDraft draft)
    {
        if (!draft.Committed || draft.Pending == null || publicationRetry != draft.Pending) return;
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
        if (!HasFile(pending))
        {
            if (publicationRetry == pending) throw new InvalidDataException("Missing committed backup");
            return; // A prior process may already have completed the rename.
        }
        long started = Environment.TickCount64;
        using var draft = new SnapshotDraft(pending, started) { Committing = true, Committed = true };
        Publish(draft);
    }

    // Called before accepting clients, independently of the regular .tmp sweep.
    // The GUID prevents a future copy with the same wall time from being adopted.
    void RecoverPublication()
    {
        publicationRetry = null;
        lastPublished = null;
        var key = Get("protected-snapshot");
        HoldUnlinkedDrafts(key);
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
    }
}
