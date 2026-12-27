using System.Globalization;
using System.Runtime.Serialization;
using System.Text.Json;
using WinAutoTask.Core;

namespace WinAutoTask.Service;

public sealed partial class Store
{
    internal bool HasClaim(Occurrence slot) => Scalar("""
        SELECT 1 FROM runs WHERE id=$p0 AND slot=$p1
        UNION ALL SELECT 1 FROM archive WHERE id=$p0 AND slot=$p1 LIMIT 1
        """, slot.Rule.Id.ToString("N"), slot.Key) != null;

    sealed record ClockSample(long Wall, long Up, string Boot, Guid MachineBoot, string Zone);
    Guid machineBoot;
    TimeZoneInfo? savedZone;
    string? serializedZone;

    internal static TimeZoneInfo ReadZone(string serialized, TimeZoneInfo current) =>
        serialized == current.ToSerializedString() ? current : TimeZoneInfo.FromSerializedString(serialized);

    // Load's legacy boot estimate can change on a wall adjustment alone. Use
    // the last paired checkpoint when present, never a snapshot's stale sample.
    internal TimeZoneInfo SchedulerClock(DateTimeOffset now, long up, Guid id, TimeZoneInfo local)
    {
        machineBoot = id;
        if (Checkpoint is not { } prior) return local;
        if (Get("scheduler-clock") is not { } raw)
        {
            // A legacy origin can predate a correction at the last checkpoint.
            // A clock estimate alone is not proof of a new display recovery.
            NewBoot = false;
            if (!ClockReview && Current.Paused && Current.Until <= now && now - prior >= TimeSpan.FromMinutes(5))
                RequirePauseReview();
            return local;
        }
        ClockSample previous;
        TimeZoneInfo zone;
        try
        {
            previous = Json.Read<ClockSample>(raw);
            if (previous.Wall != prior.ToUnixTimeMilliseconds() ||
                Get("scheduler-epoch") != (string?)Scalar($"SELECT {ClockEpoch}")) return local;
            if (previous.Up < 0 || !long.TryParse(previous.Boot, CultureInfo.InvariantCulture, out _))
                throw new JsonException();
            zone = ReadZone(previous.Zone, local);
        }
        catch (Exception ex) when (ex is JsonException or SerializationException or ArgumentException or InvalidTimeZoneException)
        {
            RequireClockReview();
            return local;
        }

        bool identified = id != Guid.Empty && previous.MachineBoot != Guid.Empty;
        bool reset = up < previous.Up;
        bool reboot = identified ? id != previous.MachineBoot : reset;
        bool alreadyRecorded = !NewBoot && Boot != previous.Boot;
        if (!reboot)
        {
            if (!ClockReview && (reset || now.ToUnixTimeMilliseconds() - previous.Wall - (up - previous.Up) >= 300_000))
                RequireClockReview();
            Boot = previous.Boot;
        }
        else if (Boot == previous.Boot)
        {
            long estimated = DateTimeOffset.FromUnixTimeMilliseconds(now.ToUnixTimeMilliseconds() - up).ToUnixTimeSeconds();
            Boot = Math.Max(estimated, checked(long.Parse(previous.Boot, CultureInfo.InvariantCulture) + 1))
                .ToString(CultureInfo.InvariantCulture);
        }
        NewBoot = reboot && !alreadyRecorded && up is >= 0 and <= 600_000;
        return zone;
    }

    const string ClockEpoch = """
        COALESCE((SELECT v FROM meta WHERE k='clock-accepted'),'') || '/' ||
        COALESCE((SELECT v FROM meta WHERE k='restore-copy'),'')
        """;

    // A cursor without its corresponding uptime must never become visible.
    internal void Cursor(DateTimeOffset now, long up, TimeZoneInfo zone)
    {
        if (Checkpoint is { } old && now < old) return;
        if (!ReferenceEquals(zone, savedZone))
        {
            serializedZone = zone.ToSerializedString();
            savedZone = zone;
        }
        long wall = now.ToUnixTimeMilliseconds();
        var sample = new ClockSample(wall, up, Boot, machineBoot, serializedZone!);
        Sql($"""
            INSERT OR REPLACE INTO meta VALUES('cursor',$p0),('clock-origin-ms',$p1),
                ('boot',$p2),('scheduler-clock',$p3),('scheduler-epoch',{ClockEpoch})
            """, wall, wall - up, Boot, Json.Write(sample));
        Checkpoint = now;
    }
}
