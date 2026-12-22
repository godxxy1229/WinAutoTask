using WinAutoTask.Core;

namespace WinAutoTask.Desktop;

/// <summary>Short local dates. The year is left out only within the current year, so a run next January never reads like one this January.</summary>
static class DateText
{
    /// <param name="year">The current local year.</param>
    /// <param name="format">A format with MM.dd, optionally followed by the weekday and a time.</param>
    /// <param name="compact">Leaves the weekday out next to a year, where the space is narrow.</param>
    public static string Local(DateTimeOffset at, int year, string format, bool compact = false) =>
        Ui.Local(at, at.ToLocalTime().Year == year ? format :
            (compact ? format.Replace(" (ddd)", "") : format).Replace("MM.dd", "yyyy-MM-dd"));
}
