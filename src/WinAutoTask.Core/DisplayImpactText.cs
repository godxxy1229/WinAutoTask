using System.Globalization;
using static WinAutoTask.Core.I18n;

namespace WinAutoTask.Core;

public static class DisplayImpactText
{
    public static string Target(string? id) => id == null ? T("모든 화면 (기본)") : T("지정 화면") + " · " + id;

    public static string Gap(TimeSpan span) =>
        span.Ticks % TimeSpan.TicksPerHour == 0 ? T("{0}시간 후", (int)span.TotalHours)
        : span.Seconds == 0 ? T("{0}시간 {1}분 후", (int)span.TotalHours, span.Minutes)
        : T("{0}시간 {1}분 {2}초 후", (int)span.TotalHours, span.Minutes, span.Seconds);

    public static string Describe(this DisplayImpact change, TimeZoneInfo zone, bool file = false)
    {
        string At(DateTimeOffset at) => TimeZoneInfo.ConvertTime(at, zone).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        string When(DateTimeOffset? at, TimeSpan? gap)
        {
            if (at == null) return T("다음 자동 켜기 없음");
            if (gap is not { } span) return At(at.Value);
            return At(at.Value) + " (" + Gap(span) + ")";
        }

        var title = Target(change.Display) + (change.Off is { } off ? " · " + T("{0} 끄기", At(off)) : "");
        if (change.PreviousOff is { } previous && change.Off is { } current && previous != current)
            title = Target(change.Display) + " · " + T("{0} 끄기", At(previous) + " → " + At(current));
        string after = When(change.After, change.Gap);
        if (change.Kind == DisplayImpactKind.History)
            return title + "\n" + T("이전 실행 기록을 확인할 수 없어 다음 실행 시각을 알 수 없습니다.");
        if (change.Kind == DisplayImpactKind.Limit)
            return title + "\n" + T("검사 한도를 넘어 이후 켜기 예약을 확인할 수 없습니다.");
        if (change.Kind == DisplayImpactKind.Conditional)
            return title + "\n" + T("끄는 시각에 따라 이후 자동 켜기가 없을 수 있습니다.");
        if (change.Kind == DisplayImpactKind.NoOn) return title + "\n" + after;
        if (change.Kind == DisplayImpactKind.Scheduled && change.Before == change.After && change.PreviousGap == change.Gap)
            return title + "\n" + T("다음 켜기 예약 유지 · {0}", after);
        string before = When(change.Before, change.PreviousGap);
        string heading = change.Kind == DisplayImpactKind.FirstMoved ? T("첫 켜기가 바뀝니다. 현재 화면 상태는 확인할 수 없습니다.") :
            change.Kind == DisplayImpactKind.Delayed ? T("다음 켜기가 늦어집니다.") :
            change.Kind == DisplayImpactKind.Missing ? T("다음 켜기 예약이 빠집니다.") : T("다음 화면 켜기");
        return title + " · " + heading + "\n" + (file ? T("파일 기준 켜기 · {0}", before) : T("변경 전 켜기 · {0}", before)) +
            "\n" + T("변경 후 켜기 · {0}", after);
    }
}
