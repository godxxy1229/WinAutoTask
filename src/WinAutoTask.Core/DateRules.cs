using System.Globalization;

namespace WinAutoTask.Core;

/// <summary>Local calendar dates. No machine locale, time-of-day or network dependency.</summary>
public static class DateRules
{
    public const int Limit = 128;
    const string Format = "yyyy-MM-dd";
    static bool ParseDay(ReadOnlySpan<char> text, out DateOnly day) =>
        DateOnly.TryParseExact(text, Format, CultureInfo.InvariantCulture, DateTimeStyles.None, out day) &&
        day.Year is >= 2000 and <= 2099;

    public static bool TryParse(string? input, out string canonical)
    {
        canonical = "";
        if (input == null || input.Length > 16384) return false;
        if (string.IsNullOrWhiteSpace(input)) return true;
        var days = new SortedSet<DateOnly>();
        foreach (var token in input.Split([',', ';', ' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var range = token.IndexOf('~');
            if (!ParseDay(range < 0 ? token : token.AsSpan(0, range), out var from)) return false;
            var to = from;
            if (range >= 0 && (!ParseDay(token.AsSpan(range + 1), out to) || to < from || to.DayNumber - from.DayNumber >= Limit))
                return false;
            for (var d = from; d <= to; d = d.AddDays(1))
                if (days.Add(d) && days.Count > Limit) return false;
        }
        if (days.Count == 0) return false;
        canonical = string.Join(",", days.Select(d => d.ToString(Format, CultureInfo.InvariantCulture)));
        return true;
    }

    // Validate the stored representation directly. The caller can reuse the parsed dates
    // for every conflict check in this batch without retaining them on the schedule.
    internal static bool TryReadCanonical(string dates, out DateOnly[] days)
    {
        days = [];
        if (dates.Length == 0) return true;
        if (dates.Length > Limit * 11 - 1 || dates.Length % 11 != 10) return false;
        days = new DateOnly[(dates.Length + 1) / 11];
        for (int i = 0; i < days.Length; i++)
        {
            int offset = i * 11;
            if (i > 0 && dates[offset - 1] != ',' ||
                !ParseDay(dates.AsSpan(offset, 10), out days[i]) ||
                i > 0 && days[i] <= days[i - 1]) return false;
        }
        return true;
    }

    // The service accepts only this sorted representation. Avoid allocating a calendar per tick.
    internal static bool Contains(string dates, DateOnly day)
    {
        Span<char> needle = stackalloc char[10];
        if (!day.TryFormat(needle, out _, Format, CultureInfo.InvariantCulture)) return false;
        int offset = LowerBound(dates, needle);
        return offset + 10 <= dates.Length && dates.AsSpan(offset, 10).SequenceEqual(needle);
    }

    static int LowerBound(string dates, ReadOnlySpan<char> needle)
    {
        int lo = 0, hi = (dates.Length + 1) / 11;
        while (lo < hi)
        {
            int i = lo + (hi - lo) / 2;
            int cmp = dates.AsSpan(i * 11, 10).SequenceCompareTo(needle);
            if (cmp < 0) lo = i + 1; else hi = i;
        }
        return lo * 11;
    }
    internal static IEnumerable<DateOnly> Listed(string dates, DateOnly? from = null)
    {
        int offset = 0;
        if (from is { } start)
        {
            Span<char> needle = stackalloc char[10];
            if (start.TryFormat(needle, out _, Format, CultureInfo.InvariantCulture)) offset = LowerBound(dates, needle);
        }
        for (int i = offset; i + 10 <= dates.Length; i += 11)
            if (ParseDay(dates.AsSpan(i, 10), out var date)) yield return date;
    }
    internal static bool Eligible(Schedule rule, DateOnly day) => rule.Dates.Length == 0
        ? !rule.OnlyDates : Contains(rule.Dates, day) == rule.OnlyDates;

    public const string Temporary = "건너뛰기 지정", Holiday = "지정일 제외";
    public static string? Exclusion(Schedule rule, DateTimeOffset due, TimeZoneInfo zone)
    {
        if (rule.SkipUntil >= due) return Temporary;
        if (rule.Dates.Length == 0) return null;
        var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(due, zone).DateTime);
        return Eligible(rule, day) ? null : Holiday;
    }
}
