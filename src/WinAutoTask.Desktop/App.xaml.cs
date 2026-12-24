using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;
using WinAutoTask.Core;
using WinAutoTask.Windows;

namespace WinAutoTask.Desktop;

public partial class App : Application
{
    // WPF also queues startup for a test dispatcher that never calls Application.Run.
    internal bool OffscreenCheck { get; init; }
    public App() => Motion.Register();
    internal bool Contrast { get; private set; }
    Mutex? mutex;
    readonly List<(EventWaitHandle, RegisteredWaitHandle)> handles = [];
    [DllImport("user32.dll")] static extern bool AllowSetForegroundWindow(int processId);
    protected override void OnStartup(StartupEventArgs e)
    {
        if (OffscreenCheck) return;
        base.OnStartup(e);
        try { I18n.Refresh(); } catch (Exception) { }
        bool demo = e.Args.Contains("--demo") || (!e.Args.Contains("--live") && Transport.ServicePid() == 0);
        string name = @"Local\WinAutoTask.UI." + (demo ? "Demo" : "Live");
        mutex = new Mutex(false, name, out bool first);
        // The position is the signal number shared with a running window, so new commands are only added at the end.
        string[] actions = ["--home", "--history", "--add", "--settings", "--pause", "--diagnostics", "--resume"];
        int command = Math.Max(0, Array.FindIndex(actions, e.Args.Contains));
        if (!first)
        {
            // Lets the running window come to the front. The first instance may still be starting, so wait for its handles.
            AllowSetForegroundWindow(-1);
            for (int i = 0; i < 80; i++)
            {
                if (EventWaitHandle.TryOpenExisting(name + command, out var remote))
                {
                    using (remote) remote.Set();
                    break;
                }
                Thread.Sleep(100);
            }
            Shutdown(); return;
        }
        // Register handoff signals before building the window so a launch during a cold start is queued.
        for (int i = 0; i < actions.Length; i++)
        {
            int n = i;
            var signal = new EventWaitHandle(false, EventResetMode.AutoReset, name + n);
            var registered = ThreadPool.RegisterWaitForSingleObject(signal,
                (_, _) => Dispatcher.InvokeAsync(() => (MainWindow as MainWindow)?.NavigateTo(n)), null, -1, false);
            handles.Add((signal, registered));
        }
        Theme();
        SystemEvents.UserPreferenceChanged += Changed;
        var window = new MainWindow(demo, command);
        MainWindow = window;
        window.Show();
    }
    void Changed(object sender, UserPreferenceChangedEventArgs e) => Dispatcher.InvokeAsync(Theme);
    void Theme()
    {
        bool dark = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1) is 0;
        ApplyPalette(dark, SystemParameters.HighContrast);
    }
    internal void ApplyPalette(bool dark, bool highContrast)
    {
        Contrast = highContrast;
        string[] keys = ["Canvas", "Rail", "Card", "Ink", "Muted", "Line", "Tint", "Blue", "Good", "Alert", "Hint"];
        string[] colors = dark ? ["202020", "1C1C1C", "2B2B2B", "FAFAFA", "C6C6C6", "404040", "243F52", "60CDFF", "74DDAD", "FFA48B", "3F3027"] :
            ["F9F9F9", "F3F3F3", "FFFFFF", "1A1A1A", "606060", "E5E5E5", "E5F1FB", "0067C0", "127457", "A23C1F", "FEF3DD"];
        Brush[] high = [SystemColors.WindowBrush,SystemColors.WindowBrush,SystemColors.WindowBrush,SystemColors.WindowTextBrush,
            SystemColors.WindowTextBrush,SystemColors.WindowTextBrush,SystemColors.WindowBrush,SystemColors.HotTrackBrush,
            SystemColors.WindowTextBrush,SystemColors.WindowTextBrush,SystemColors.WindowBrush];
        for (int i = 0; i < keys.Length; i++) Resources[keys[i]] = highContrast ? high[i] :
            new SolidColorBrush((Color)ColorConverter.ConvertFromString("#" + colors[i]));
        Resources["SelectedRow"] = highContrast ? SystemColors.HighlightBrush : Resources["Tint"];
        Resources["SelectedNav"] = highContrast ? SystemColors.HighlightBrush : Resources["Line"];
        Resources["SelectedInk"] = highContrast ? SystemColors.HighlightTextBrush : Resources["Ink"];
        Resources["SelectedAccent"] = highContrast ? SystemColors.HighlightTextBrush : Resources["Blue"];
    }
    protected override void OnExit(ExitEventArgs e)
    {
        SystemEvents.UserPreferenceChanged -= Changed;
        foreach (var (s, r) in handles) { r.Unregister(null); s.Dispose(); }
        mutex?.Dispose(); base.OnExit(e);
    }
}
