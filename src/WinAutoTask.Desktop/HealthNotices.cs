using System.Diagnostics;
using System.Windows;
using WinAutoTask.Core;
using WinAutoTask.Windows;
using static WinAutoTask.Core.I18n;

namespace WinAutoTask.Desktop;

// Findings of the health check that the service itself cannot report, because it is stopped or has no tray.
public partial class MainWindow
{
    /// <summary>Replaces the file and the service state in the offscreen check.</summary>
    internal Func<(HealthNotice? Notice, bool ServiceRunning, int Session)>? ReadHealth { get; set; }
    (HealthNotice? Notice, bool ServiceRunning, int Session) LastFinding()
    {
        if (Testing && ReadHealth is { } hook) return hook();
        if (demo || HealthNotice.Load() is not { } notice) return default;
        using var self = Process.GetCurrentProcess();
        return (notice, Transport.ServicePid() > 0, self.SessionId);
    }
    /// <summary>
    /// Puts the recovery state above the connection message and keeps the full text on the diagnostics page.
    /// Without a finding the message is returned unchanged.
    /// </summary>
    internal string WithHealth(string message)
    {
        var (notice, running, session) = LastFinding();
        var now = DateTimeOffset.Now;
        var recovery = notice?.Recovery(running, now) ?? [];
        ModeDetail.TextWrapping = TextWrapping.Wrap;
        ModeDetail.Text = string.Join("\n", recovery.Concat(notice?.Tray(session, now) ?? []));
        return string.Join("\n", recovery.Append(message));
    }
    /// <summary>
    /// Adds the reason for a missing tray to the diagnostics page. Call it after ShowDiagnostics, which resets the text.
    /// A connected tray adds nothing.
    /// </summary>
    internal void ShowTrayHealth(Snapshot s)
    {
        if (s.AgentOnline) return;
        var (notice, _, session) = LastFinding();
        var lines = notice?.Tray(session, DateTimeOffset.Now).ToList() ?? [];
        if (lines.Count == 0) return;
        if (Readiness.Find(s, RunBlock.Tray, null, TimeZoneInfo.Local) is { } risk)
            lines.Add(T("켜진 예약 {0}건은 트레이가 있어야 실행됩니다.", risk.Count));
        if (NextAction.Tag as string == "tray")
        {
            // Relaunching the tray under the same elevated token would fail again.
            if (vm?.InstallReview == true) NextDetail.Text += "\n" + lines[0];
            else
            {
                NextTitle.Text = lines[0];
                NextDetail.Text = string.Join(" ", lines.Skip(1));
            }
            NextAction.Content = T("진단");
            NextAction.Tag = "tray-rights";
            System.Windows.Automation.AutomationProperties.SetHelpText(NextAction, NextDetail.Text);
        }
        if (ModeDetail.Text.Length > 0) lines.Insert(0, ModeDetail.Text);
        ModeDetail.TextWrapping = TextWrapping.Wrap;
        ModeDetail.Text = string.Join("\n", lines);
    }
}
