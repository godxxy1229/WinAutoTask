using WinAutoTask.Core;
using static WinAutoTask.Core.I18n;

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

    public static string Upcoming(DateTimeOffset at, DateTimeOffset now)
    {
        var today = now.LocalDateTime.Date;
        string format = at.Second == 0 ? "HH:mm" : "HH:mm:ss";
        return (at.LocalDateTime.Date - today).Days switch
        {
            0 => T("오늘 {0}", Ui.Local(at, format)),
            1 => T("내일 {0}", Ui.Local(at, format)),
            _ => Local(at, today.Year, "MM.dd (ddd) " + format)
        };
    }

    /// <summary>Use the same wording beside the off schedule, at import and before resuming.</summary>
    public static string DisplayOn(DisplayOnPlan plan, DateTimeOffset now)
    {
        if (plan.Automatic is { } at) return T("{0} 자동 켜기 예정", Upcoming(at, now));
        string text;
        if (plan.OrderUnknown || plan.AfterBoot || plan.Idle)
        {
            text = plan.OrderUnknown ? T("끄는 시각에 따라 이후 자동 켜기가 없을 수 있습니다.") : T("정해진 켜기 시각 없음");
            if (plan.AfterBoot) text += " · " + T("부팅 후");
            if (plan.Idle) text += " · " + T("유휴 상태일 때");
            if (plan.Hotkey) text += " · " + T("단축키");
        }
        else text = plan.Hotkey ? T("다음 자동 켜기 없음 · 단축키로만 가능") : T("다음 자동 켜기 없음");
        return plan.Disabled ? text + " · " + T("다시 켜는 예약이 꺼져 있음") : text;
    }
}
