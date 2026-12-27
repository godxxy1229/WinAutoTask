namespace WinAutoTask.Core;

public readonly record struct Occurrence(Schedule Rule, DateTimeOffset Due, string Key);

public static class Planner
{
    public static int Bit(DayOfWeek day) => 1 << (((int)day + 6) % 7);

    // A repeated local time belongs to its earlier offset only. A gap has no instant.
    public static DateTimeOffset? Resolve(DateOnly date, TimeOnly time, TimeZoneInfo zone)
    {
        var wall = date.ToDateTime(time, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(wall)) return null;
        var offset = zone.IsAmbiguousTime(wall) ? zone.GetAmbiguousTimeOffsets(wall).Max() : zone.GetUtcOffset(wall);
        return new DateTimeOffset(wall, offset).ToUniversalTime();
    }

    static bool Matches(Schedule s, DateOnly d) => d >= s.Start && s.Trigger switch
    {
        Trigger.Once => s.Start == d,
        Trigger.Weekly => (Bit(d.DayOfWeek) & s.Days) != 0,
        Trigger.EveryNDays => (d.DayNumber - s.Start.DayNumber) % s.Interval == 0,
        _ => false
    };

    // Next is for execution previews and OS registration. Slots also includes deliberate
    // skips so the timeline and ledger can explain why a scheduled time did nothing.
    public static IEnumerable<Occurrence> Next(Schedule rule, DateTimeOffset after, TimeZoneInfo zone, int count = 1) =>
        Enumerate(rule, after, zone, count, false);
    public static bool Incomplete(Snapshot? view, Schedule rule) =>
        rule.Calendar && view?.ClaimedSlots?.Any(x => x.Id == rule.Id && x.Incomplete) == true;

    // Keep the exact local date and time when an editor or import reuses an identity.
    public static IEnumerable<Occurrence> Available(Snapshot? view, Schedule rule, DateTimeOffset after, TimeZoneInfo zone, int count = 1)
    {
        if (view?.ClaimedSlots == null) return Next(rule, after, zone, count);
        var claim = view.ClaimedSlots.FirstOrDefault(x => x.Id == rule.Id);
        if (claim == null) return Next(rule, after, zone, count);
        if (claim.Incomplete || count <= 0) return [];
        var current = (claim.Time ?? view.Data.Rules.FirstOrDefault(r => r.Id == rule.Id)?.Time) == rule.Time;
        int extra = current ? claim.Days.Length : claim.Other?.Length ?? 0;
        if (extra == 0) return Next(rule, after, zone, count);
        int expanded = (int)Math.Min(int.MaxValue, (long)count + extra);
        return Next(rule, after, zone, expanded).Where(o =>
        {
            int day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(o.Due, zone).Date).DayNumber;
            return current ? Array.BinarySearch(claim.Days, day) < 0 :
                Array.BinarySearch(claim.Other!, CalendarClaims.Slot(day, rule.Time)) < 0;
        }).Take(count);
    }
    public static IEnumerable<Occurrence> Slots(Schedule rule, DateTimeOffset after, TimeZoneInfo zone, int count = 1) =>
        Enumerate(rule, after, zone, count, true);
    static IEnumerable<Occurrence> Enumerate(Schedule rule, DateTimeOffset after, TimeZoneInfo zone, int count, bool includeSkips)
    {
        if (!rule.Calendar || count <= 0 || rule.Days is < 1 or > 127 || rule.Interval is < 1 or > 3650) yield break;
        if (!includeSkips && rule.SkipUntil is { } until && until > after) after = until;
        if (rule.OnlyDates)
        {
            var first = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(after, zone).Date);
            foreach (var day in DateRules.Listed(rule.Dates, first))
            {
                if (!Matches(rule, day) || Resolve(day, rule.Time, zone) is not { } occurrence || occurrence <= after) continue;
                yield return new(rule, occurrence, FormattableString.Invariant($"{day:yyyyMMdd}/{rule.Time:HHmmss}"));
                if (--count == 0) yield break;
            }
            yield break;
        }
        var date = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(after, zone).Date);
        if (date < rule.Start) date = rule.Start;
        if (rule.Trigger == Trigger.EveryNDays)
        {
            var delta = (date.DayNumber - rule.Start.DayNumber) % rule.Interval;
            if (delta > 0 && DateOnly.MaxValue.DayNumber - date.DayNumber < rule.Interval - delta) yield break;
            if (delta > 0) date = date.AddDays(rule.Interval - delta);
        }
        int exclusions = includeSkips ? 0 : (rule.Dates.Length + 1) / 11;
        for (long left = ((long)count + exclusions + 1) * 14; left > 0; left--)
        {
            if (rule.Trigger == Trigger.Once && date != rule.Start) yield break;
            if ((rule.Trigger != Trigger.Weekly || (rule.Days & Bit(date.DayOfWeek)) != 0) &&
                (includeSkips || exclusions == 0 || DateRules.Eligible(rule, date)) &&
                Resolve(date, rule.Time, zone) is { } instant && instant > after)
            {
                yield return new(rule, instant, FormattableString.Invariant($"{date:yyyyMMdd}/{rule.Time:HHmmss}"));
                if (--count == 0) yield break;
            }
            int step = rule.Trigger == Trigger.EveryNDays ? rule.Interval : 1;
            if (DateOnly.MaxValue.DayNumber - date.DayNumber < step) yield break;
            date = date.AddDays(step);
        }
    }

    public static IEnumerable<Occurrence> Range(IEnumerable<Schedule> rules, DateTimeOffset after,
        DateTimeOffset through, TimeZoneInfo zone, int maxPerRule = 400, bool includeSkips = false) =>
        rules.Where(r => r.Enabled).SelectMany(r => Enumerate(r, after, zone, maxPerRule, includeSkips).TakeWhile(o => o.Due <= through))
            .OrderBy(o => o.Due).ThenBy(o => o.Rule.Id);

    public static bool TooLate(DateTimeOffset due, DateTimeOffset now) => now - due >= TimeSpan.FromSeconds(2);
    public static uint IdleDelta(uint now, uint input) => unchecked(now - input);

    internal const string DisplayGroup = "display";
    static bool ProgramTarget(Schedule rule) =>
        rule.Action is ActionKind.CloseApp or ActionKind.Launch or ActionKind.RestartApp;

    public static string? ConflictGroup(Schedule r) =>
        r.Monitor ? DisplayGroup : r.Power ? "power" :
        ProgramTarget(r) ? "app:" + r.Value.ToUpperInvariant() :
        r.Action == ActionKind.Volume ? "volume" : null;

    // This runs for each pair in a simultaneous batch. Avoid allocating two
    // upper-case strings plus two prefixed keys for every comparison.
    public static bool SameTarget(Schedule a, Schedule b)
    {
        if (a.Monitor) return b.Monitor && DisplayTargets.Overlap(a.Display, b.Display);
        if (a.Power) return b.Power;
        if (a.Action == ActionKind.Volume) return b.Action == ActionKind.Volume;
        return ProgramTarget(a) && ProgramTarget(b) && SameProgram(a.Value, b.Value);
    }

    static bool SameProgram(string first, string second)
    {
        if (first == second) return true;
        if (System.Text.Ascii.IsValid(first) && System.Text.Ascii.IsValid(second))
            return System.Text.Ascii.EqualsIgnoreCase(first, second);
        // Preserve the exact invariant upper-case grouping for non-ASCII
        // paths as well. Valid schedule values contain at most 512 UTF-16 units.
        if (first.Length <= 512 && second.Length <= 512)
        {
            Span<char> a = stackalloc char[first.Length];
            Span<char> b = stackalloc char[second.Length];
            int la = first.AsSpan().ToUpperInvariant(a);
            int lb = second.AsSpan().ToUpperInvariant(b);
            if (la >= 0 && lb >= 0) return a[..la].SequenceEqual(b[..lb]);
        }
        return first.ToUpperInvariant() == second.ToUpperInvariant();
    }

    public static bool Overlap(Schedule a, Schedule b) => Overlap(a, b, null, null);

    internal static bool Overlap(Schedule a, Schedule b, DateOnly[]? datesA, DateOnly[]? datesB)
    {
        if (a.Trigger == Trigger.Hotkey && b.Trigger == a.Trigger)
            return InputKeys.Chord(a.Hotkey).SequenceEqual(InputKeys.Chord(b.Hotkey));
        if (!a.Calendar || !b.Calendar)
            return a.Trigger == b.Trigger && a.Minutes == b.Minutes;
        if (a.Time != b.Time) return false;
        if (a.OnlyDates || b.OnlyDates)
        {
            datesA ??= DateRules.Listed(a.Dates).ToArray();
            datesB ??= DateRules.Listed(b.Dates).ToArray();
            return a.OnlyDates ? ListedOverlap(a, datesA, b, datesB) : ListedOverlap(b, datesB, a, datesA);
        }
        bool Both(DateOnly d) => Matches(a, d) && Matches(b, d) && DateRules.Eligible(a, d) && DateRules.Eligible(b, d);
        if (a.Trigger == Trigger.Once) return Both(a.Start);
        if (b.Trigger == Trigger.Once) return Both(b.Start);
        if (a.Trigger == Trigger.Weekly && b.Trigger == Trigger.Weekly) return (a.Days & b.Days) != 0;
        if (a.Trigger == Trigger.Weekly || b.Trigger == Trigger.Weekly)
        {
            var (w, n) = a.Trigger == Trigger.Weekly ? (a, b) : (b, a);
            return Enumerable.Range(0, 7).Any(i => (w.Days & Bit((DayOfWeek)(((int)n.Start.DayOfWeek + i * n.Interval) % 7))) != 0);
        }
        int x = a.Interval, y = b.Interval;
        while (y > 0) (x, y) = (y, x % y);
        return (a.Start.DayNumber - b.Start.DayNumber) % x == 0;
    }

    // The first list is an inclusion list. The second is either an inclusion list
    // or holidays. A shared date still has to satisfy BOTH underlying triggers.
    static bool ListedOverlap(Schedule a, DateOnly[] dates, Schedule b, DateOnly[] other)
    {
        if (dates.Length == 0 || b.OnlyDates &&
            (other.Length == 0 || dates[^1] < other[0] || other[^1] < dates[0])) return false;
        int j = 0;
        foreach (var day in dates)
        {
            while (j < other.Length && other[j] < day) j++;
            if (j == other.Length && b.OnlyDates) break;
            if ((j < other.Length && other[j] == day) == b.OnlyDates && Matches(a, day) && Matches(b, day))
                return true;
        }
        return false;
    }
}
