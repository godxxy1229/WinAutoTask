using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using WinAutoTask.Core;
using WinAutoTask.Desktop;
using WinAutoTask.Windows;
namespace WinAutoTask.UiChecks;

// Runs a dedicated sandbox, renders only our own WPF visual tree and never calls a device API.
// WAT_TEST_LANGUAGE=ko|en selects the language for this process only. The saved preference is never written.
class Program
{
    static string output = "", suffix = "";
    static bool korean = true;
    const int TimeLimitSeconds = 150;
    [STAThread]
    static int Main(string[] args)
    {
        if (args.Length != 1) { Console.Error.WriteLine("FAIL: usage WinAutoTask.UiChecks <output folder>"); return 2; }
        output = Path.GetFullPath(args[0]);
        Directory.CreateDirectory(output);
        Environment.SetEnvironmentVariable("WAT_TEST_PROFILE", Guid.NewGuid().ToString("N"));
        string lang = (Environment.GetEnvironmentVariable("WAT_TEST_LANGUAGE") ?? "ko").Trim().ToLowerInvariant();
        if (lang is not ("ko" or "en")) { Console.Error.WriteLine("FAIL: WAT_TEST_LANGUAGE must be ko or en"); return 2; }
        Environment.SetEnvironmentVariable("WAT_TEST_LANGUAGE", lang);
        korean = lang == "ko"; suffix = "-" + lang;
        I18n.Refresh();
        if (I18n.IsKorean != korean || I18n.Language != lang) { Console.Error.WriteLine("FAIL: I18n did not apply WAT_TEST_LANGUAGE=" + lang); return 2; }
        // Fails fast instead of hanging on a stuck sandbox, a modal dialog or a dispatcher deadlock.
        using var watchdog = new Timer(_ =>
        {
            Console.Error.WriteLine($"FAIL: UI checks ({lang}) did not finish within {TimeLimitSeconds} s");
            Environment.Exit(3);
        }, null, TimeSpan.FromSeconds(TimeLimitSeconds), Timeout.InfiniteTimeSpan);
        // XAML uses the assembly-qualified component paths.
        var app = new App { OffscreenCheck = true };
        app.InitializeComponent();
        app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        var window = new MainWindow(true, 0)
        {
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -20000,
            Top = -20000,
            ShowActivated = false
        };
        // Only the offscreen demo window belongs to this dispatcher.
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        var frame = new DispatcherFrame();
        int result = 1;
        window.Show();
        async Task Test()
        {
            try
            {
                await Run(window);
                result = 0;
            }
            catch (Exception e) { Console.Error.WriteLine("FAIL (" + lang + "): " + e); }
            finally { window.Close(); frame.Continue = false; }
        }
        _ = Test();
        Dispatcher.PushFrame(frame);
        return result;
    }
    static void Capture(Window w, string name)
    {
        w.UpdateLayout();
        var root = (FrameworkElement)w.Content;
        var bmp = new RenderTargetBitmap((int)root.ActualWidth, (int)root.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        bmp.Render(root);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(bmp));
        using var file = File.Create(Path.Combine(output, name + suffix + ".png"));
        png.Save(file);
    }
    static bool Hangul(string text) => text.Any(c => c is >= '\uAC00' and <= '\uD7A3' or >= '\u3131' and <= '\u318E');
    /// <summary>English runs must not show Korean text. Korean runs must show Korean page titles.</summary>
    static void CheckLanguage(Window w, string where)
    {
        w.UpdateLayout();
        var shown = new List<string>();
        void Walk(DependencyObject d)
        {
            if (d is TextBlock { IsVisible: true } t && t.Text.Length > 0) shown.Add(t.Text);
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(d); i++) Walk(VisualTreeHelper.GetChild(d, i));
        }
        Walk(w);
        if (korean)
        {
            if (!shown.Any(Hangul)) throw new Exception($"{where}: Korean run shows no Korean text");
            return;
        }
        var bad = shown.Where(Hangul).Where(t => t != "한국어").Distinct().ToArray();
        if (bad.Length > 0) throw new Exception($"{where}: untranslated text: " + string.Join(" | ", bad.Take(10)));
    }
    static async Task Until(Func<bool> condition, int milliseconds, string failure)
    {
        for (int waited = 0; !condition(); waited += 100)
        {
            if (waited >= milliseconds) throw new TimeoutException(failure);
            await Task.Delay(100);
        }
    }
    static async Task Run(MainWindow w)
    {
        await Until(() => w.Connected, 20000, "sandbox engine did not answer within 20 s");
        await Task.Delay(300);
        if (Application.Current.Windows.Count != 1) throw new Exception("Unexpected extra window");
        Capture(w, "empty");
        CheckLanguage(w, "home (empty)");
        var checklist = (ItemsControl)w.FindName("Checklist");
        if (checklist.Items.Count != 4 || ((FrameworkElement)w.FindName("Onboarding")).Visibility != Visibility.Visible) throw new Exception("onboarding checklist missing");
        async Task<Response> Send(Request req)
        {
            var res = (await Transport.Call(req, true)).Localized();
            if (res.Error != null) throw new InvalidOperationException(res.Error);
            return res;
        }
        var view = (await Send(new(Operation.Read))).View!;
        if (!view.Demo || !view.Data.Paused || view.Data.Rules.Length > 0) throw new Exception("Expected isolated empty demo");
        var time = DateTime.Now.AddSeconds(5);
        var rule = new Schedule { Name = korean ? "화면 자동화 검증" : "Screen automation check", Start = DateOnly.FromDateTime(time), Time = new(time.Hour, time.Minute, time.Second), Enabled = true };
        await Send(new(Operation.Save) { Version = view.Data.Version, Rules = [rule, rule with { Id = Guid.NewGuid(), Name = korean ? "오후 안내" : "Afternoon notice", Action = ActionKind.MonitorOn, Time = rule.Time.AddMinutes(10) }] });
        await Send(new(Operation.Resume) { Version = view.Data.Version + 1 });
        await Task.Delay(1100);
        var editor = new Editor(rule, view.Data, true) { WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000, ShowActivated = false, ShowInTaskbar = false };
        editor.Show(); await Task.Delay(450);
        Capture(editor, "editor");
        CheckLanguage(editor, "editor");
        if (!((Button)editor.FindName("Save")).IsEnabled) throw new Exception("valid form disabled");
        ((ComboBox)editor.FindName("Kind")).SelectedIndex = (int)ActionKind.Shutdown;
        if (((Button)editor.FindName("Save")).IsEnabled) throw new Exception("unguarded power event");
        ((ComboBox)editor.FindName("Kind")).SelectedIndex = (int)ActionKind.MonitorOff;
        editor.Close();
        await Task.Delay(5100);
        var final = (await Send(new(Operation.Read))).View!;
        if (final.History.Length != 1 || final.History[0].Status != Outcome.Success || !final.History[0].Demo) throw new Exception("Unexpected dispatch count");
        var nav = (StackPanel)w.FindName("NavBar");
        if (nav.Children.Count != 5) throw new Exception("Diagnostics navigation must be the fifth entry");
        // Refresh the home view after execution, independently of its timer phase.
        ((RadioButton)nav.Children[2]).IsChecked = true;
        await Task.Delay(350);
        foreach (int idx in new[] { 0, 1, 2, 3, 4 })
        {
            ((RadioButton)nav.Children[idx]).IsChecked = true;
            await Task.Delay(400);
            Capture(w, "page-" + idx);
            CheckLanguage(w, "page " + idx);
            if (idx == 1)
            {
                var timeline = (CheckBox)w.FindName("Timeline");
                timeline.IsChecked = true;
                timeline.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
                await Task.Delay(250);
                Capture(w, "timeline");
                if (((Canvas)w.FindName("Track")).Children.Count < 12) throw new Exception("timeline empty");
            }
            if (idx == 4)
            {
                if (((FrameworkElement)w.FindName("DiagPage")).Visibility != Visibility.Visible) throw new Exception("diagnostics page hidden");
                if (string.IsNullOrWhiteSpace(((TextBlock)w.FindName("ModeText")).Text)) throw new Exception("diagnostics mode empty");
                if (final.Diagnostics != null && ((TextBlock)w.FindName("CpuValue")).Text == "—") throw new Exception("diagnostics metrics not shown");
                // Recovery actions stay behind confirmation dialogs. The check never opens them.
                if (((Button)w.FindName("RestoreButton")).IsEnabled && final.Diagnostics?.CanRestore != true) throw new Exception("restore enabled without permission");
            }
        }
        w.Width = 680; w.NavigateTo(0);
        await Task.Delay(400); Capture(w, "compact");
        await Send(new(Operation.Pause) { Version = final.Data.Version });
        Console.WriteLine($"PASS ({(korean ? "ko" : "en")}): isolated demo IPC, safe default, save/resume, single execution, pause, editor, onboarding and 5 WPF views");
    }
}
