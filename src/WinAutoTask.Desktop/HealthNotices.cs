using System.Diagnostics;
using WinAutoTask.Core;
using WinAutoTask.Windows;
using static WinAutoTask.Core.I18n;

namespace WinAutoTask.Desktop;

// Findings of the health check that the service itself cannot report, because it is stopped or has no tray.
public partial class MainWindow
{
    /// <summary>Replaces the file and the service state in the offscreen check.</summary>
    internal Func<(HealthNotice? Notice, bool ServiceRunning, int Session)>? ReadHealth { get; set; }
    (HealthNotice? Notice, bool ServiceRunning, int Session) LastFinding(bool checkService)
    {
        if (Testing && ReadHealth is { } hook) return hook();
        if (demo) return default;
        bool running = false;
        if (checkService)
        {
            try { running = Transport.ServicePid() > 0; }
            catch (Exception) { }
        }
        var notice = HealthNotice.Load();
        if (checkService || notice is not { ElevatedSession: > 0 }) return (notice, running, 0);
        using var self = Process.GetCurrentProcess();
        return (notice, running, self.SessionId);
    }
    // Only consult the local recovery notice on a failed read. A service error is already an answer.
    string WithHealth(string message, out bool serviceRunning)
    {
        var (notice, running, _) = LastFinding(checkService: true);
        serviceRunning = running;
        var now = DateTimeOffset.Now;
        string recovery = RecoveryStatus.Recovery(notice, running, now);
        if (running)
        {
            message = T("서비스는 실행 중이지만 응답하지 않습니다. 자동으로 다시 확인합니다.");
        }
        else if (message.Length == 0 && recovery.Length == 0)
            message = demo && !Testing ? T("같은 폴더에 모의 엔진이 필요합니다.") :
                T("서비스와 연결할 수 없습니다. 설치 및 실행 상태를 확인하세요.");
        return recovery.Length == 0 ? message : message.Length == 0 ? recovery : recovery + "\n" + message;
    }

    DateTimeOffset? trayRequested;
    TrayReading TrayHealth(Snapshot s, TrayReading tray, ref NextStep? step)
    {
        if (s.Demo || s.AgentOnline)
        {
            trayRequested = null;
            return tray;
        }
        var (notice, _, session) = LastFinding(checkService: false);
        var now = DateTimeOffset.Now;
        bool needsTray = step?.Key is "tray" or "tray-check";
        if (notice != null && notice.Checked <= now.ToUnixTimeSeconds() &&
            (s.LastAgentResponse == null || s.LastAgentResponse.Value.ToUnixTimeSeconds() < notice.Checked) &&
            notice.Tray(session, now) is [var title, var advice])
        {
            string check = T("마지막 점검 {0}", RecoveryStatus.At(DateTimeOffset.FromUnixTimeSeconds(notice.Checked), now));
            if (needsTray) step = new("tray-rights", title, advice, T("진단 보기"));
            return new(title, check, Advice: advice);
        }
        if (trayRequested is not { } at) return tray;
        string pending = T("시작 요청됨 · 응답 대기");
        string detail = T("요청 시각 {0} · 트레이가 새로 실행됐는지는 확인되지 않았습니다. 시작을 반복하지 마세요.", RecoveryStatus.At(at, now));
        if (needsTray) step = new("tray-check", pending, detail, T("상태 새로 고침"));
        return new(pending, T("요청 시각 {0}", RecoveryStatus.At(at, now)), Advice: detail);
    }
}
