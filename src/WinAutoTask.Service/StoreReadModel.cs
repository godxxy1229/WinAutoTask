using System.Globalization;
using WinAutoTask.Core;

namespace WinAutoTask.Service;

public sealed partial class Store
{
    // An accepted clock correction or a restore can bring already claimed local times
    // into the future. Never return the names, keys or payloads of deleted rules.
    Schedule[]? claimsFor;
    DateTimeOffset claimsAt;
    TimeZoneInfo? claimsZone;
    CalendarClaims[]? claims;

    internal CalendarClaims[]? FutureClaims(DateTimeOffset now, TimeZoneInfo zone)
    {
        var local = TimeZoneInfo.ConvertTime(now, zone);
        if (ReferenceEquals(claimsFor, Current.Rules) && claimsZone == zone && claimsAt.Date == local.Date &&
            claimsAt.DateTime <= local.DateTime) return claims;

        // Seek the two (id,slot) indexes. Don't scan 400 days of hotkeys, and bound even
        // a damaged profile's reply. For an incomplete list the preview makes no promise.
        int remaining = 8192;
        using var cmd = Command("""
            SELECT slot FROM runs WHERE id=$p0 AND slot>$p1 AND slot<':' AND substr(slot,9,1)='/'
            UNION ALL
            SELECT slot FROM archive WHERE id=$p0 AND slot>$p1 AND slot<':' AND substr(slot,9,1)='/'
            LIMIT $p2
            """, ["", local.ToString("yyyyMMdd/HHmmss", CultureInfo.InvariantCulture), 0]);
        cmd.Prepare();
        List<CalendarClaims>? found = null;
        foreach (var rule in Current.Rules)
        {
            const int perRule = 512;
            int count = Math.Min(remaining, perRule);
            cmd.Parameters[0].Value = rule.Id.ToString("N");
            cmd.Parameters[2].Value = count + 1;
            using var reader = cmd.ExecuteReader();
            if (!reader.Read()) continue;
            List<int> days = [];
            List<long>? other = null;
            bool incomplete = false;
            do
            {
                var key = reader.GetString(0);
                if (days.Count + (other?.Count ?? 0) == count || key.Length != 15 ||
                    !DateOnly.TryParseExact(key.AsSpan(0, 8), "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ||
                    !TimeOnly.TryParseExact(key.AsSpan(9), "HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
                {
                    incomplete = true;
                    break;
                }
                if (time == rule.Time) days.Add(day.DayNumber);
                else (other ??= []).Add(CalendarClaims.Slot(day.DayNumber, time));
            } while (reader.Read());
            days.Sort();
            other?.Sort();
            remaining -= days.Count + (other?.Count ?? 0);
            (found ??= []).Add(new(rule.Id, [.. days], incomplete, rule.Time) { Other = other?.ToArray() });
        }
        claimsAt = local;
        claimsZone = zone;
        claimsFor = Current.Rules;
        return claims = found?.ToArray();
    }

    int storageRevision;
    internal int StorageRevision => Volatile.Read(ref storageRevision);
    long lastBackupMs = -1;

    internal StorageReport StorageDetails(string? backup)
    {
        static long? Size(string path, bool optional = false)
        {
            try { return new FileInfo(path).Length; }
            catch (FileNotFoundException) when (optional) { return 0; }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { return null; }
        }
        var dbPath = Path.Combine(root, "state.db");
        var bytes = Size(dbPath) + Size(dbPath + "-wal", optional: true);
        long? snapshotBytes = backup == null ? null : Size(Path.Combine(root, backup));
        long duration = Interlocked.Read(ref lastBackupMs);
        return new(bytes, snapshotBytes, duration >= 0 && backup != null ? duration : null);
    }
}
