using System.IO;
using System.Text.RegularExpressions;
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
    /// <summary>Home must never ask the user to sign out, sign back in or restart the PC.</summary>
    static readonly string[] SignOutWords = ["로그아웃", "다시 로그인", "재부팅", "sign out", "sign back in", "log off", "log out", "reboot", "restart the pc", "restart windows"];
    static bool SignOut(string text) => SignOutWords.Any(x => text.Contains(x, StringComparison.OrdinalIgnoreCase));
    /// <summary>Text the user can see right now, including button captions.</summary>
    static List<string> Shown(Window w)
    {
        w.UpdateLayout();
        var shown = new List<string>();
        void Walk(DependencyObject d)
        {
            if (d is TextBlock { IsVisible: true } t && t.Text.Length > 0) shown.Add(t.Text);
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(d); i++) Walk(VisualTreeHelper.GetChild(d, i));
        }
        Walk(w);
        return shown;
    }
    static bool Visible(Window w, string name) => ((FrameworkElement)w.FindName(name)).IsVisible;
    /// <summary>English runs must not show Korean text. Korean runs must show Korean page titles.</summary>
    static void CheckLanguage(Window w, string where)
    {
        var shown = Shown(w);
        if (korean)
        {
            if (!shown.Any(Hangul)) throw new Exception($"{where}: Korean run shows no Korean text");
            return;
        }
        var bad = shown.Where(Hangul).Where(t => t != "한국어").Distinct().ToArray();
        if (bad.Length > 0) throw new Exception($"{where}: untranslated text: " + string.Join(" | ", bad.Take(10)));
    }
    /// <summary>Banner lines must be unique and must not repeat the next-step card.</summary>
    static void CheckBanner(Window w, string where)
    {
        var lines = ((TextBlock)w.FindName("WarningText")).Text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length != lines.Distinct().Count()) throw new Exception($"{where}: repeated banner line: " + string.Join(" | ", lines));
        if (Visible(w, "Warning") && Visible(w, "NextStepCard") && lines.Contains(((TextBlock)w.FindName("NextDetail")).Text))
            throw new Exception($"{where}: banner repeats the next step");
        if (Shown(w).FirstOrDefault(SignOut) is { } bad) throw new Exception($"{where}: asks to sign out or restart: " + bad);
    }
    /// <summary>
    /// Clean install: one first-schedule card with create as the accent action and import as an optional secondary action.
    /// No warning banner, no checklist counter, no empty summary or today cards and no repeated instructions.
    /// </summary>
    static void CheckFirstRun(MainWindow w)
    {
        if (!Visible(w, "Onboarding") || !Visible(w, "FirstPause")) throw new Exception("first schedule or pause explanation hidden on a clean install");
        var create = (Button)w.FindName("FirstCreate");
        if (!create.IsVisible || !create.IsEnabled || create.Style != w.TryFindResource("AccentButtonStyle")) throw new Exception("create schedule is not the primary action");
        if (!Visible(w, "FirstImport") || !((Button)w.FindName("FirstImport")).IsEnabled) throw new Exception("optional import missing");
        foreach (var name in new[] { "Summary", "TodayCard", "RecentCard", "NextStepCard", "Warning", "NewRule" })
            if (Visible(w, name)) throw new Exception(name + " is shown on a clean install. It repeats the first-schedule card or warns without a fault");
        var texts = Shown(w);
        if (!texts.Contains(I18n.T("첫 예약을 만들어 보세요"))) throw new Exception("first-schedule title missing");
        var repeated = texts.Select(t => t.Trim()).Where(t => t.Length >= 6).GroupBy(t => t).Where(g => g.Count() > 1).Select(g => g.Key).ToArray();
        if (repeated.Length > 0) throw new Exception("repeated text on first run: " + string.Join(" | ", repeated));
        if (texts.FirstOrDefault(t => Regex.IsMatch(t, @"\d+\s*/\s*\d+")) is { } counter) throw new Exception("checklist counter shown: " + counter);
        CheckBanner(w, "first run");
    }
    /// <summary>
    /// Pure next-step and banner rules on synthetic snapshots. Covers states the isolated demo cannot reach:
    /// tray offline, read-only, the reported read-only screenshot with an uncertain pause record, and clock hold.
    /// </summary>
    static void CheckHomeRules()
    {
        var now = DateTimeOffset.Now;
        var on = new Schedule { Name = "x", Enabled = true };
        Snapshot Make(State data, bool agent = true, bool edit = true, string[]? issues = null, Diagnostics? diag = null, bool clock = false) =>
            new(data, now.AddHours(-2), now, false, edit, agent, issues ?? [], [], "", 0, null, clock, diag);
        static Diagnostics Mode(string mode, string detail) => new(mode, detail, 7200, 7200, 0.4, 40L << 20, 300, 20, null, [], 0, false);
        var fresh = new State { Paused = true };
        var paused = new State { Paused = true, Rules = [on] };
        var off = new State { Paused = false, Rules = [on with { Enabled = false }] };
        var running = new State { Paused = false, Rules = [on] };
        void Expect(Snapshot s, string? key, string what)
        {
            var step = new Dashboard(s).Next;
            if (step?.Key != key) throw new Exception($"next step for {what}: expected {key ?? "none"}, got {step?.Key ?? "none"}");
            if (step == null) return;
            string all = step.Title + " " + step.Detail + " " + step.Action;
            if (step.Title.Length == 0 || step.Detail.Length == 0 || step.Action.Length == 0) throw new Exception("next step text missing: " + what);
            if (SignOut(all)) throw new Exception("next step asks to sign out or restart: " + what);
            if (!korean && Hangul(all)) throw new Exception("untranslated next step: " + all);
        }
        Expect(Make(fresh), null, "clean install");
        Expect(Make(fresh, diag: Mode("Normal", "")), null, "clean install with diagnostics");
        Expect(Make(fresh, agent: false), "tray", "tray offline");
        Expect(Make(paused, agent: false, edit: false), "tray", "tray offline and read-only");
        Expect(Make(fresh, edit: false), "access", "read-only");
        Expect(Make(paused), "resume", "paused with schedules on");
        Expect(Make(paused, clock: true), null, "clock hold, shown in the banner");
        Expect(Make(off), "enable", "every schedule off");
        Expect(Make(off with { Paused = true }), "enable", "paused and every schedule off");
        Expect(Make(running), null, "running");
        if (new Dashboard(Make(fresh, diag: Mode("Normal", ""))).Warnings.Length != 0) throw new Exception("clean install shows a warning");
        // The reported screenshot: read-only, no schedules, generic operator issue plus an uncertain pause record.
        string detail = I18n.T("중지 기록 불일치 · 운영자 확인 필요");
        var real = new Dashboard(Make(fresh, edit: false, issues: [I18n.T("운영자 확인 필요")], diag: Mode("NeedsOperator", detail)));
        if (real.Warnings is not [var only] || only != detail) throw new Exception("uncertain pause record not shown exactly once: " + string.Join(" | ", real.Warnings));
        if (real.Next?.Key != "access") throw new Exception("read-only next step missing beside a real fault");
        // The same clock fault from issues and diagnostics is shown once and is never hidden.
        string clock = I18n.T("시계 역행 · 기존 시각까지 대기");
        if (new Dashboard(Make(paused, issues: [clock, clock], diag: Mode("NeedsOperator", clock), clock: true)).Warnings is not [var c] || c != clock)
            throw new Exception("clock fault repeated or hidden");
    }
    /// <summary>Synthetic, time-neutral examples for the populated captures. The window keeps its demo label.</summary>
    static Schedule[] Examples()
    {
        static TimeOnly At(int minutes) { var t = DateTime.Now.AddMinutes(minutes); t = t.AddMinutes(5 - t.Minute % 5); return new(t.Hour, t.Minute, 0); }
        static string L(string ko, string en) => korean ? ko : en;
        return
        [
            new() { Name = L("회의실 디스플레이 켜기", "Meeting room display on"), Action = ActionKind.MonitorOn, Time = At(25), Enabled = true },
            new() { Name = L("휴식 알림", "Break reminder"), Action = ActionKind.Notice, Value = L("잠시 쉬어 가세요. 자리를 비울 때는 화면을 잠가 주세요.", "Time for a short break. Please lock your screen if you leave."), Time = At(70), Enabled = true },
            new() { Name = L("회의실 볼륨 30%", "Meeting room volume 30%"), Action = ActionKind.Volume, Value = "30", Time = At(130), Enabled = true },
            new() { Name = L("로비 디스플레이 끄기", "Lobby display off"), Action = ActionKind.MonitorOff, Time = At(215), Enabled = true },
            new() { Name = L("주간 점검 알림", "Weekly check reminder"), Action = ActionKind.Notice, Value = L("주간 점검 시간입니다.", "Time for the weekly check."), Time = At(300), Enabled = false }
        ];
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
        CheckHomeRules();
        await Until(() => w.Connected, 20000, "sandbox engine did not answer within 20 s");
        await Task.Delay(300);
        if (Application.Current.Windows.Count != 1) throw new Exception("Unexpected extra window");
        Capture(w, "empty");
        CheckLanguage(w, "home (empty)");
        CheckFirstRun(w);
        async Task<Response> Send(Request req)
        {
            var res = (await Transport.Call(req, true)).Localized();
            if (res.Error != null) throw new InvalidOperationException(res.Error);
            return res;
        }
        var view = (await Send(new(Operation.Read))).View!;
        if (!view.Demo || !view.Data.Paused || view.Data.Rules.Length > 0) throw new Exception("Expected isolated empty demo");
        var nav = (StackPanel)w.FindName("NavBar");
        if (nav.Children.Count != 5) throw new Exception("Diagnostics navigation must be the fifth entry");
        // Paused with schedules on: Home offers review and resume once. Nothing resumes by itself.
        await Send(new(Operation.Save) { Version = view.Data.Version, Rules = Examples() });
        ((RadioButton)nav.Children[1]).IsChecked = true; await Task.Delay(250);
        ((RadioButton)nav.Children[0]).IsChecked = true;
        await Until(() => ((Button)w.FindName("NextAction")).Tag as string == "resume" && Visible(w, "NextStepCard"), 6000, "paused prompt missing");
        await Task.Delay(200);
        if (!((Button)w.FindName("NextAction")).IsEnabled || !Visible(w, "NextSecondary")) throw new Exception("paused prompt actions unavailable");
        if (Visible(w, "Onboarding") || Visible(w, "Pause")) throw new Exception("first-schedule card or duplicate resume shown with schedules");
        if (Shown(w).Count(t => t == I18n.T("자동화가 일시 중지되어 있습니다")) != 1) throw new Exception("paused prompt repeated");
        if (!(await Send(new(Operation.Read))).View!.Data.Paused) throw new Exception("automation resumed without confirmation");
        CheckBanner(w, "home (paused)");
        CheckLanguage(w, "home (paused)");
        Capture(w, "home-paused");
        view = (await Send(new(Operation.Read))).View!;
        var time = DateTime.Now.AddSeconds(5);
        var rule = new Schedule { Name = korean ? "대기 화면 끄기" : "Idle display off", Start = DateOnly.FromDateTime(time), Time = new(time.Hour, time.Minute, time.Second), Enabled = true };
        await Send(new(Operation.Save) { Version = view.Data.Version, Rules = [rule, .. view.Data.Rules] });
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
        // Include the complete Recent runs section in the guide capture.
        w.Height = 852;
        // Refresh the home view after execution, independently of its timer phase.
        ((RadioButton)nav.Children[2]).IsChecked = true;
        await Task.Delay(350);
        foreach (int idx in new[] { 0, 1, 2, 3, 4 })
        {
            ((RadioButton)nav.Children[idx]).IsChecked = true;
            await Task.Delay(400);
            Capture(w, "page-" + idx);
            CheckLanguage(w, "page " + idx);
            if (idx == 0)
            {
                // Running with schedules: summary, today and recent cards. No first-run card and no next step.
                foreach (var name in new[] { "Summary", "TodayCard", "RecentCard", "NewRule" })
                    if (!Visible(w, name)) throw new Exception(name + " hidden on a populated home");
                foreach (var name in new[] { "Onboarding", "NextStepCard" })
                    if (Visible(w, name)) throw new Exception(name + " shown while automation runs normally");
                if (((ItemsControl)w.FindName("Upcoming")).Items.Count < 1) throw new Exception("today card is not populated");
                CheckBanner(w, "home (populated)");
            }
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
        Console.WriteLine($"PASS ({(korean ? "ko" : "en")}): isolated demo IPC, safe default, first-schedule home, next steps, unique banner lines, save/resume, single execution, pause, editor and 5 WPF views");
    }
}
