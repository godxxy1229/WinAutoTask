using System.Diagnostics;
using System.IO;
using System.Windows;
using WinAutoTask.Core;
using static WinAutoTask.Core.I18n;

namespace WinAutoTask.Desktop;

/// <summary>
/// First-time warning while the original WindowexeTaskOnOff is running. Only the process name is read. Its settings are
/// unknown here, so the text says that runs may repeat. The other program is never changed or closed.
/// </summary>
internal sealed class LegacyNotice(Func<bool>? running = null, string? file = null)
{
    internal const string ProcessName = "WindowexeTaskOnOff";
    readonly Func<bool> running = running ?? Detect;
    readonly string file = file ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinAutoTask", "legacy-notice");
    bool acknowledged;

    static bool Detect()
    {
        var found = Process.GetProcessesByName(ProcessName);
        foreach (var process in found) process.Dispose();
        return found.Length > 0;
    }
    /// <summary>True until the user acknowledges it. An unreadable process list or file never blocks the window.</summary>
    internal bool Check()
    {
        try { return !acknowledged && !(acknowledged = File.Exists(file)) && running(); }
        catch (Exception) { return false; }
    }
    internal bool Done => acknowledged;
    /// <summary>Returns false when the choice could not be saved. It still holds until this window closes.</summary>
    internal bool Acknowledge()
    {
        acknowledged = true;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, "1");
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }
}

public partial class MainWindow
{
    // UI checks replace it, so they never touch the user's own choice.
    internal LegacyNotice Legacy { get; set; } = new();
    long legacyChecked = -LegacyEvery;
    const int LegacyEvery = 60000;
    bool legacyRunning;

    /// <summary>Looks once a minute in the background until the warning is acknowledged. The demo controls nothing, so it never asks.</summary>
    async void CheckLegacy()
    {
        long now = Environment.TickCount64;
        if (demo || Legacy.Done || now - legacyChecked < LegacyEvery) return;
        legacyChecked = now;
        bool found = await Task.Run(Legacy.Check);
        if (CanRefresh) ShowLegacy(found && !Legacy.Done);
    }
    internal void ShowLegacy(bool show)
    {
        bool appeared = show && !legacyRunning;
        legacyRunning = show;
        LegacyCard.Visibility = VisibleIf(show);
        if (appeared) Announce(LegacyText);
    }
    void LegacyClick(object sender, RoutedEventArgs e)
    {
        ShowLegacy(false);
        Legacy.Acknowledge();
    }
    /// <summary>Added to the resume confirmation, where a repeated run would start.</summary>
    string LegacyWarning => legacyRunning ? "\n\n" + T("WindowexeTaskOnOff도 실행 중입니다. 같은 예약이 있으면 두 번 실행될 수 있습니다.") : "";
}
