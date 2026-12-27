using WinAutoTask.Core;
using static WinAutoTask.Core.I18n;

namespace WinAutoTask.Desktop;

// A tray check-in belongs to this service instance. Losing it proves neither exit nor lock.
internal readonly record struct TrayReading(string Status, string Detail, bool CanStart = false, string Advice = "")
{
    internal static TrayReading Of(Snapshot s)
    {
        if (s.Demo) return new(T("모의 실행"), T("모의 모드에서 사용 안 함"));
        var seen = s.LastAgentResponse;
        bool valid = seen is { } at && at <= s.Now && at >= s.Started;
        string detail = valid ? T("마지막 응답 {0}", RecoveryStatus.At(seen!.Value, s.Now)) : T("응답 시각 미확인");
        if (s.AgentOnline)
            return new(s.AgentLocked ? T("연결됨 · PC 잠김") : T("연결됨"), detail);
        if (seen == null)
            return new(T("첫 응답 미확인"), T("서비스 시작 후 응답 기록 없음"), true);
        return new(valid && s.Now - seen.Value >= TimeSpan.FromSeconds(4) ? T("응답 지연") : T("응답 미확인"), detail);
    }
}

internal static class RecoveryStatus
{
    internal static string At(DateTimeOffset at, DateTimeOffset now) =>
        at.LocalDateTime.Date == now.LocalDateTime.Date ? Ui.Local(at, "HH:mm:ss") :
        DateText.Local(at, now.LocalDateTime.Year, "MM.dd HH:mm:ss");

    // A retry deadline and a Windows process are observations, never successful reads.
    internal static string Recovery(HealthNotice? notice, bool running, DateTimeOffset now)
    {
        if (notice == null || notice.State == RecoveryState.None ||
            running != (notice.State == RecoveryState.Limited)) return "";
        string Time(long unix) => At(DateTimeOffset.FromUnixTimeSeconds(unix), now);
        if (notice.Checked <= 0 || notice.Checked > now.ToUnixTimeSeconds() || notice.Last > notice.Checked ||
            notice.State == RecoveryState.Stopped && notice.Next != 0)
            return T("점검 시각 미확인 · 관리자에게 서비스 상태 확인을 요청하세요.");
        string check = T("마지막 점검 {0}", Time(notice.Checked));
        if (notice.Stale(now)) return check + "\n" + T("점검 기록이 오래되었습니다. 관리자에게 서비스와 자동 점검 상태 확인을 요청하세요.");
        if (notice.Last > 0) check += " · " + T("마지막 시도 {0}", Time(notice.Last));
        string next = notice.Next > now.ToUnixTimeSeconds() ? T("다음 자동 시도 {0} 이후", Time(notice.Next)) : T("재시도 결과 미확인");
        string result = notice.State switch
        {
            RecoveryState.Unconfirmed => T(HealthNotice.ConfirmationWarning) + " " + T("관리자에게 중지 의도와 서비스 상태 확인을 요청하세요."),
            RecoveryState.Limited => T("서비스가 반복해서 응답하지 않아 자동 재시작을 잠시 멈췄습니다."),
            RecoveryState.Starting => notice.Next > 0 ? next : T("자동 복구 중 · 서비스 시작 대기"),
            RecoveryState.Stopped => T("자동 시도 종료") + " · " + T("서비스 시작 {0}회 실패", notice.Attempts) + "\n" +
                T("의도한 중지인지 먼저 확인하세요. 운영이 필요하면 관리자에게 복구를 요청하세요."),
            RecoveryState.Retrying => T("서비스 시작 {0}회 실패", notice.Attempts) + " · " + next + "\n" +
                T("의도한 중지인지 확인하고 다음 점검 결과를 기다리세요."),
            _ => ""
        };
        return result + "\n" + check;
    }
}
