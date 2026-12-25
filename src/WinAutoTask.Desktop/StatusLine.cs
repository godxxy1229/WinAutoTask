using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using WinAutoTask.Core;
using WinAutoTask.Windows;
using static WinAutoTask.Core.I18n;
namespace WinAutoTask.Desktop;

/// <summary>
/// One line under the page title for states that change what runs: no connection, clock hold, protection, pause and
/// monitor-only mode. It is hidden in normal operation, appears on every page and at every width, and trims instead of
/// pushing the header buttons. Screen readers hear it only when the text changes, never on each three-second read.
/// </summary>
public partial class MainWindow
{
    /// <summary>Optional part that shows why an automatic resume is on hold. Receives null while disconnected.</summary>
    partial void UpdateResumeHold(Snapshot? s);

    internal string StateLineText => StateLine.Visibility == Visibility.Visible ? StateText.Text : "";

    void UpdateStateLine()
    {
        string text = "", glyph = "\uE7BA";
        if (waiting == TrayIntent.Pause && IntentBlocked && !(HasData && model?.Data.Paused == true)) text = WaitingText(TrayIntent.Pause);
        else if (!connected)
        {
            if (ServiceStatus.Text != T("연결 중")) text = ServiceStatus.Text + " · " + T("자동화 상태를 확인할 수 없음");
        }
        else if (vm?.Unavailable == true) text = T("예약과 설정을 읽을 수 없음") + " · " + T("실행 차단");
        else if (model is { } s)
        {
            var d = s.Diagnostics;
            var paused = s.Data;
            // An overdue timed pause names what it waits for. It never shows an end time that has already passed.
            string overdue = vm?.HoldLabel ?? "";
            bool held = vm?.Hold is not (null or Readiness.Checking);
            string pause = !paused.Paused || paused.Rules.Length == 0 && paused.Until == null ? "" : overdue.Length > 0 ? overdue : paused.Until is { } end
                ? T("중지 중 · {0}까지", Ui.Local(end, end.ToLocalTime().Date == s.Now.ToLocalTime().Date ? "HH:mm" : "MM.dd HH:mm"))
                : T("중지 중 · 직접 재개할 때까지");
            if (s.ClockHold) text = T("시각 확인 필요") + " · " + T("시각 변경으로 실행 차단 중");
            else if (d?.Mode is "NeedsOperator" or "Protected" or "Recovering") text = ModeName(d.Mode) + (pause.Length > 0 ? " · " + pause : "");
            else if (pause.Length > 0) { text = pause + (d?.Mode == "MonitorOnly" ? " · " + T("모니터 전용") : ""); glyph = held ? "\uE7BA" : "\uE769"; }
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
    static void Announce(System.Windows.Controls.TextBlock text) =>
        UIElementAutomationPeer.FromElement(text)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
}
