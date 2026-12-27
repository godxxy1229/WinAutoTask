using Microsoft.Data.Sqlite;
using WinAutoTask.Core;

namespace WinAutoTask.Service;

public sealed partial class Store
{
    // Edits are immutable and change only on a profile write or restore.
    // One bounded page avoids reading 256 SQLite rows every three seconds.
    LastEdit[]? editCache;
    DateTimeOffset readEditsAt;
    // The summary and its drill-down share predicates. An acknowledged display
    // command cannot prove the physical result, but is not a fault by itself.
    // Older trays reported a canceled relaunch after potentially closing the
    // original application. Preserve the stored outcome but flag it for review.
    static readonly string Intentional = FormattableString.Invariant(
        $"status=2 AND (reason IN ('skip_until','holiday','pause_all','paused_change','startup') OR (reason='cancel' AND kind<>{(int)ActionKind.RestartApp}))");
    static readonly string NeedsAttention = "status=1 OR (status=2 AND NOT (" + Intentional +
        ") AND NOT (slot LIKE 'display/%' AND reason IN ('unverified','keep_display'))) " +
        "OR (status=3 AND reason NOT IN ('panel','wake','power_sent','submitted','notice'))";

    // Remember only the time of the newest trimmed row. Moving rows to the archive
    // must not change a partial 24-hour incident summary into an all-clear.
    internal bool AttentionTruncated(DateTimeOffset now)
    {
        long cutoff = now.AddDays(-1).ToUnixTimeMilliseconds();
        return Scalar("""
            SELECT 1 WHERE CAST((SELECT v FROM meta WHERE k='trimmed-through') AS INTEGER)>=$p0
            OR EXISTS (SELECT 1 FROM runs WHERE status>=0 AND at>=$p0 ORDER BY at DESC,rowid DESC LIMIT 1 OFFSET $p1)
            """, cutoff, HistoryLimit) != null;
    }

    public Incidents Attention(DateTimeOffset now)
    {
        using var cmd = Command($"""
            SELECT status, count(*) FROM (
                SELECT status,reason,slot,kind FROM runs WHERE status>=0 AND at >= $p0
                ORDER BY at DESC,rowid DESC LIMIT $p1
            ) WHERE {NeedsAttention} GROUP BY status
            """, [now.AddDays(-1).ToUnixTimeMilliseconds(), HistoryLimit]);
        using var reader = cmd.ExecuteReader();
        int failed = 0, skipped = 0, unknown = 0;
        while (reader.Read())
        {
            switch ((Outcome)reader.GetInt32(0))
            {
                case Outcome.Failed: failed = reader.GetInt32(1); break;
                case Outcome.Skipped: skipped = reader.GetInt32(1); break;
                case Outcome.Unconfirmed: unknown = reader.GetInt32(1); break;
            }
        }
        return new(failed, skipped, unknown);
    }

    // Keep one edit per rule, never paths, titles, accounts or input contents.
    void TrackEdits(SqliteTransaction tx, Schedule[] next, DateTimeOffset now)
    {
        editCache = null;
        var old = Current.Rules.ToDictionary(r => r.Id);
        using var edit = Command("INSERT OR REPLACE INTO edits VALUES($p0,$p1,$p2)", ["", now.ToUnixTimeMilliseconds(), 0]);
        edit.Transaction = tx;
        edit.Prepare();
        void Add(Guid id, EditKind kind)
        {
            edit.Parameters[0].Value = id.ToString("N");
            edit.Parameters[2].Value = (int)kind;
            edit.ExecuteNonQuery();
        }
        foreach (var rule in next)
        {
            if (!old.Remove(rule.Id, out var prior)) Add(rule.Id, EditKind.Added);
            else if (prior != rule) Add(rule.Id,
                prior.Enabled != rule.Enabled ? rule.Enabled ? EditKind.Enabled : EditKind.Disabled :
                rule.SkipUntil != prior.SkipUntil && rule.SkipUntil > now ? EditKind.Skipped : EditKind.Edited);
        }
        foreach (var id in old.Keys) Add(id, EditKind.Removed);
        using var trim = Command("""
            DELETE FROM edits WHERE at < $p0 OR rowid NOT IN
            (SELECT rowid FROM edits ORDER BY at DESC,rowid DESC LIMIT 256)
            """, [now.AddDays(-HistoryDays).ToUnixTimeMilliseconds()]);
        trim.Transaction = tx;
        trim.ExecuteNonQuery();
    }

    public LastEdit[] Edits(DateTimeOffset now)
    {
        var cutoff = now.AddDays(-HistoryDays).ToUnixTimeMilliseconds();
        if (editCache is { } page && now >= readEditsAt &&
            (page.Length == 0 || page[^1].At.ToUnixTimeMilliseconds() >= cutoff)) return page;
        using var cmd = Command("SELECT id,at,kind FROM edits WHERE at >= $p0 ORDER BY at DESC,rowid DESC LIMIT 256",
            [cutoff]);
        using var reader = cmd.ExecuteReader();
        List<LastEdit> edits = [];
        while (reader.Read())
            edits.Add(new(Guid.Parse(reader.GetString(0)), DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(1)),
                (EditKind)reader.GetInt32(2)));
        readEditsAt = now;
        return editCache = [.. edits];
    }
}
