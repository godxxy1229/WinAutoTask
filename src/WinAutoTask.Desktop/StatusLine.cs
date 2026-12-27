using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using WinAutoTask.Core;
using WinAutoTask.Windows;
using static WinAutoTask.Core.I18n;
namespace WinAutoTask.Desktop;

/// <summary>
/// A status line under the page title for states that change what runs. Storage deadlines can wrap on narrow screens.
/// Screen readers hear it only when the text changes, never on each three-second read.
/// </summary>
public partial class MainWindow
{
    /// <summary>Optional part that shows why an automatic resume is on hold. Receives null while disconnected.</summary>
    partial void UpdateResumeHold(Snapshot? s);

    internal string StateLineText => StateLine.Visibility == Visibility.Visible ? StateText.Text : "";

    static void SetStatus(System.Windows.Controls.TextBlock target, string label, string value)
    {
        if (target.Text == value && AutomationProperties.GetName(target).Length != 0) return;
        target.Text = value;
        AutomationProperties.SetName(target, label + " · " + value);
        Announce(target);
    }

    void SetPauseAction()
    {
        bool replace = vm?.MayOverridePending == true;
        bool stop = vm?.ProtectiveStop == true || model?.Data.Paused != true;
        bool check = vm?.SavePending == true && !replace;
        Pause.IsEnabled = replace ? CanOverridePending : check ? CanAct : stop ? CanPause || CanStopWhileSaving : CanEdit;
        Pause.Tag = stopping || sendingPause || check || !connected ? "\uE72C" : replace || stop ? "\uE769" : "\uE768";
        Pause.Content = stopping || sendingPause ? T("중지 요청 중") : !connected ? T("확인할 수 없음") :
            replace ? T("직접 재개할 때까지 중지") : check ? T("저장 상태 다시 확인") :
            vm?.ProtectiveStop == true ? T("복구 후에도 중지") : stop ? T("모두 일시 중지") :
            vm?.Hold != null ? T("직접 재개 검토") : T("자동화 재개");
    }

    void UpdateStateLine()
    {
        string text = "", glyph = "\uE7BA";
        if (stopping || sendingPause) text = PauseReport.Sending.Text;
        else if (waiting == TrayIntent.Pause && IntentBlocked && !(HasData && model?.Data.Paused == true)) text = WaitingText(TrayIntent.Pause);
        else if (!connected)
        {
            if (ServiceStatus.Text != T("연결 중")) text = ServiceStatus.Text + " · " + T("자동화 상태를 확인할 수 없음");
        }
        else if (vm?.SavePending == true) text = T("중지 저장 확인 필요") +
            (model is { PendingResumeAt: null, RequestedResumeAt: null } ? "" : " · " + vm.ProtectionSummary);
        else if (vm?.Unavailable == true) text = T("예약과 설정을 읽을 수 없음") + " · " + T("실행 차단");
        else if (vm?.ProtectiveStop == true) text = T("저장소 보호") + " · " + vm.ProtectionSummary +
            (model is { AutoMonitorOnRecovery: true, PendingResumeAt: not null } ? " · " + T("복구 후 모니터 전용") : "");
        else if (model is { } s)
        {
            var d = s.Diagnostics;
            var paused = s.Data;
            // An overdue timed pause names what it waits for. It never shows an end time that has already passed.
            string overdue = vm?.HoldLabel ?? "";
            bool held = vm?.Hold is not (null or Readiness.Checking);
            string pause = !paused.Paused || paused.Rules.Length == 0 && paused.Until == null ? "" : overdue.Length > 0 ? overdue : paused.Until is { } end
                ? T("중지 중 · {0}까지", vm!.PauseTime(end))
                : T("중지 중 · 직접 재개할 때까지");
            if (s.ClockHold) text = T("시각 확인 필요") + " · " + T("시각 변경으로 실행 차단 중");
            else if (d?.Mode is "NeedsOperator" or "Protected" or "Recovering") text = ModeName(d.Mode) + (pause.Length > 0 ? " · " + pause : "");
            else if (pause.Length > 0)
            {
                text = pause + (vm?.LimitedResume == true ? " · " + T("재개 후 모니터 전용") :
                    d?.Mode == "MonitorOnly" ? " · " + T("모니터 전용") : "");
                glyph = held ? "\uE7BA" : "\uE769";
            }
            else if (d?.Mode == "MonitorOnly") { text = T("모니터 전용") + " · " + T("모니터 예약만 실행합니다."); glyph = "\uE7F4"; }
        }
        StateLine.Visibility = VisibleIf(text.Length > 0);
        StateGlyph.Text = glyph;
        if (StateText.Text == text) return;
        StateText.Text = text;
        StateLine.ToolTip = text.Length > 0 ? text : null;
        AutomationProperties.SetName(StateLine, text);
        if (text.Length > 0) Announce(StateText);
    }
    /// <summary>A text block has an automation peer. A border has none, so it could never be announced.</summary>
    static void Announce(System.Windows.Controls.TextBlock text)
    {
        if (text.IsVisible && AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged))
            UIElementAutomationPeer.CreatePeerForElement(text)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }
}
