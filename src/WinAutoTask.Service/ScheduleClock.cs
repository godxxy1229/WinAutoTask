using WinAutoTask.Core;

namespace WinAutoTask.Service;

public sealed partial class Coordinator
{
    bool clockLoaded;

    static bool SameZone(TimeZoneInfo a, TimeZoneInfo b) => a.Id == b.Id && a.HasSameRules(b);

    // Retain both endpoints of the archive window. A fixed count from the
    // beginning of a long outage would lose the most recent occurrences.
    IEnumerable<Occurrence> CalendarGap(DateTimeOffset from, DateTimeOffset to, TimeZoneInfo local)
    {
        if (to - from > TimeSpan.FromDays(Store.ArchiveDays))
            from = to.AddDays(-Store.ArchiveDays).AddTicks(-1);
        return Planner.Range(State.Rules, from, to, local, Store.ArchiveDays + 3, includeSkips: true);
    }

    void ObservePause(DateTimeOffset from, DateTimeOffset through, TimeZoneInfo previous)
    {
        if (through <= from) return;
        store.ObservePausedSlots(CalendarGap(from, through, previous), previous);
        var local = clock.LocalTimeZone;
        if (!SameZone(previous, local))
            store.ObservePausedSlots(CalendarGap(from, through, local), local);
    }

    // Run on an ordinary start and after a deferred open. The durable cursor
    // remains the lower bound until the pause ledger has committed.
    void LoadSchedulerClock(DateTimeOffset now, long up)
    {
        if (clockLoaded) return;
        var bootId = clock == TimeProvider.System && !demo ? HealthBoot.Current() : Guid.Empty;
        store.CheckLockedPause(now);
        var priorZone = store.SchedulerClock(now, up, bootId, zone);
        store.ReadPausedSlots();
        var prior = store.Checkpoint;
        if (store.ClockReview || prior == null && State.Paused && State.Until != null)
        {
            if (!store.ClockReview) store.RequirePauseReview();
            highWater = prior ?? now;
        }
        else if (prior > now.AddSeconds(2)) highWater = prior;
        if (State.Paused && highWater == null && prior is { } from)
            ObservePause(from, now, priorZone);
        clockLoaded = true;
        store.FlushPausedSlots(now);
        // Deferred open also runs the storage recovery pass below. Only
        // revisit the interval after the successful pause ledger commit.
        if (State.Paused && highWater == null && prior < now && cursor < now) cursor = now;
    }
}
