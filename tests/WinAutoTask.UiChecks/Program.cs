using System.IO;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using WinAutoTask.Core;
using WinAutoTask.Desktop;
using WinAutoTask.Windows;
namespace WinAutoTask.UiChecks;

// Runs a dedicated sandbox, renders only our own WPF visual tree and never calls a device API.
// WAT_TEST_LANGUAGE=ko|en selects the language for this process only. The saved preference is never written.
partial class Program
{
    static string output = "", suffix = "";
    static bool korean = true;
    const int TimeLimitSeconds = 240;
    [STAThread]
    static int Main(string[] args)
    {
        bool recoveryOnly = args is [_, "--recovery-only"];
        if (args.Length != 1 && !recoveryOnly) { Console.Error.WriteLine("FAIL: usage WinAutoTask.UiChecks <output folder> [--recovery-only]"); return 2; }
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
        if (recoveryOnly)
        {
            // Install the mocks before Loaded, so even startup uses no service or sandbox.
            var now = DateTimeOffset.Now;
            var empty = new Snapshot(new(), now, now, true, true, false, [], [], "", 0, null);
            window.ReadService = _ => Task.FromResult(new Response(View: empty));
            window.SendService = _ => throw new Exception("Unexpected command in recovery checks");
            window.ReadHealth = () => default;
            window.PlatformInfo.Visibility = Visibility.Collapsed;
            window.InstallInfo.Text = "Fixture";
        }
        window.Show();
        async Task Test()
        {
            try
            {
                await Run(window, recoveryOnly);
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
        var bmp = VisualChecks.Render(w);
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
        CheckOrder(Make(fresh));
        Expect(Make(fresh), null, "clean install");
        Expect(Make(fresh, diag: Mode("Normal", "")), null, "clean install with diagnostics");
        Expect(Make(fresh, agent: false), null, "tray offline with nothing to run");
        Expect(Make(running, agent: false), "tray", "tray offline");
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
        Expect(Make(fresh, edit: false, diag: Mode("NeedsOperator", detail)) with { DataUnavailable = true },
            "diagnostics", "read-only with confirmed storage failure");
        Expect(Make(fresh, diag: Mode("Recovering", "")), "diagnostics", "legacy operator placeholder");
        Expect(Make(fresh with { Version = 1 }, diag: Mode("NeedsOperator", detail)), null, "loaded pause record awaiting an operator");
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
            new() { Name = L("회의실 디스플레이 켜기", "Meeting room display on"), Action = ActionKind.MonitorOn, Time = At(25), Days = 31, Enabled = true },
            new() { Name = L("휴식 알림", "Break reminder"), Action = ActionKind.Notice, Value = L("잠시 쉬어 가세요. 자리를 비울 때는 화면을 잠가 주세요.", "Time for a short break. Please lock your screen if you leave."), Time = At(70), Enabled = true },
            new() { Name = L("회의실 볼륨 30%", "Meeting room volume 30%"), Action = ActionKind.Volume, Value = "30", Time = At(130), Days = 21, Enabled = true },
            new() { Name = L("로비 디스플레이 끄기", "Lobby display off"), Action = ActionKind.MonitorOff, Time = At(215), Days = 10, Enabled = true },
            new() { Name = L("주간 점검 알림", "Weekly check reminder"), Action = ActionKind.Notice, Value = L("주간 점검 시간입니다.", "Time for the weekly check."), Time = At(300), Days = 16, Enabled = false }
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
    /// <summary>Import settings comparison lists differences only and explains each one in the current language.</summary>
    static void CheckSettingDifferences()
    {
        if (PreferenceChanges.Compare(new(), new()).Length != 0) throw new Exception("equal settings listed as changes");
        var diff = PreferenceChanges.Compare(new(0, false, false, true), new(30, false, true, true));
        if (diff.Select(d => d.Key).ToArray() is not ["StartWait", "EarlyNotice"]) throw new Exception("settings differences: " + string.Join(",", diff.Select(d => d.Key)));
        foreach (var d in diff)
        {
            if (new[] { d.Name, d.Meaning, d.Current, d.Incoming }.Any(string.IsNullOrWhiteSpace) || d.Current == d.Incoming) throw new Exception("settings difference text missing: " + d.Key);
            if (!korean && Hangul(d.Name + d.Meaning + d.Current + d.Incoming)) throw new Exception("untranslated settings difference: " + d.Name);
        }
    }
    static TChild? Child<TChild>(DependencyObject parent) where TChild : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is TChild hit) return hit;
            if (Child<TChild>(child) is { } deep) return deep;
        }
        return null;
    }
    /// <summary>The row switch of one schedule in the Schedules grid.</summary>
    static CheckBox SwitchFor(MainWindow w, Guid id)
    {
        var list = (DataGrid)w.FindName("List");
        list.UpdateLayout();
        var row = list.Items.OfType<RuleRow>().FirstOrDefault(r => r.Rule.Id == id) ?? throw new Exception("schedule row missing");
        list.ScrollIntoView(row); list.UpdateLayout();
        var container = list.ItemContainerGenerator.ContainerFromItem(row) as DataGridRow ?? throw new Exception("schedule row not realized");
        return Child<CheckBox>(container) ?? throw new Exception("row switch missing");
    }
    /// <summary>What a mouse click does: toggle without replacing the binding, then raise Click.</summary>
    static void Press(CheckBox box)
    {
        if (!box.IsVisible || !box.IsEnabled) throw new Exception("switch is not available");
        box.SetCurrentValue(ToggleButton.IsCheckedProperty, box.IsChecked != true);
        box.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, box));
    }
    static void Press(Window w, string name)
    {
        var button = (Button)w.FindName(name);
        if (!button.IsVisible || !button.IsEnabled) throw new Exception(name + " is not available");
        button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, button));
    }
    /// <summary>
    /// Schedules tab on demo data: instant switch, risky switch routed to the editor with confirmation, failed save resets the switch,
    /// bulk changes limited to filtered rows, review rows skipped, no resume, selection actions only with a selection and kept after saves.
    /// Confirmations are answered yes through the test hook. Nothing reaches a device. The demo engine only records.
    /// </summary>
    static async Task CheckSchedules(MainWindow w, Func<Request, Task<Response>> send)
    {
        var answers = new List<string>();
        Editor? opened = null;
        Dialogs.Answer = text => { answers.Add(text); return true; };
        w.ShowEditor = e =>
        {
            if (w.EditorShade.Visibility != Visibility.Visible) throw new Exception("Editor backdrop missing");
            opened = e;
            return false;
        };
        var list = (DataGrid)w.FindName("List");
        var search = (TextBox)w.FindName("Search");
        var filter = (ComboBox)w.FindName("RuleFilter");
        async Task<State> Read() => (await send(new(Operation.Read))).View!.Data;
        async Task Settle(Func<State, bool> done, string failure)
        {
            for (int i = 0; ; i++)
            {
                if (done(await Read())) break;
                if (i > 60) throw new TimeoutException(failure);
                await Task.Delay(100);
            }
            await Until(() => list.Tag is true, 6000, "edit guard did not return after a save");
            await Task.Delay(200);
        }
        static bool On(State s, Guid id) => s.Rules.First(r => r.Id == id).Enabled;
        var launch = new Schedule { Name = korean ? "메모장 실행" : "Open Notepad", Action = ActionKind.Launch, Value = @"C:\Windows\System32\notepad.exe", Time = new(23, 30, 0), Enabled = false };
        try
        {
            var s0 = await Read();
            await send(new(Operation.Save) { Version = s0.Version, Rules = [.. s0.Rules, launch] });
            await send(new(Operation.Pause) { Version = (await Read()).Version });
            var pause = (Button)w.FindName("Pause");
            await Until(() => list.Items.OfType<RuleRow>().Any(r => r.Rule.Id == launch.Id) && pause.Content as string == I18n.T("자동화 재개") && list.Tag is true,
                8000, "schedules tab did not show the new state");
            await Task.Delay(200);
            var s = await Read();
            var weekly = s.Rules.First(r => r.Action == ActionKind.Notice && !r.Enabled);
            var reminder = s.Rules.First(r => r.Action == ActionKind.Notice && r.Enabled);

            ((RadioButton)w.FindName("CardsMode")).IsChecked = true;
            search.Clear();
            var cards = (ItemsControl)w.FindName("RuleCards");
        if (!Visible(w, "StateLine")) throw new Exception("Cards do not indicate that the service is paused");
            var originalCards = cards.Items.Cast<RuleRow>().ToArray();
            var quick = Child<ScheduleSwitch>(CardFor(cards, reminder.Id))!;
            quick.BringIntoView();
            // Allow the ScrollViewer's deferred request and the 180 ms page
            // transition to settle before generating one pointer gesture.
            await Task.Delay(240);
            await w.Dispatcher.InvokeAsync(w.UpdateLayout, DispatcherPriority.ContextIdle);
            await Pointer(w, quick);
            await Settle(x => !On(x, reminder.Id), "card switch did not disable");
            if (opened != null || answers.Count > 0 || !originalCards.SequenceEqual(cards.Items.Cast<RuleRow>()))
                throw new Exception("Card switch opened an editor or moved a card");
            AccessibleToggle(quick);
            await Settle(x => On(x, reminder.Id), "accessible card switch did not enable");
            var risky = Child<ScheduleSwitch>(CardFor(cards, launch.Id))!;
            AccessibleToggle(risky);
            if (opened == null || risky.IsChecked == true || On(await Read(), launch.Id))
                throw new Exception("Risky card skipped review");
            opened = null;
            ((RadioButton)w.FindName("TableMode")).IsChecked = true;
            if (!SwitchFor(w, reminder.Id).IsChecked.GetValueOrDefault() || !(await Read()).Paused)
                throw new Exception("Switch state or pause changed between views");
            Console.WriteLine("PASS card pointer, accessible toggle, risk review and shared table state");

            // The original bug involved DataGrid's pointer handling, not just the Click handler.
            var rows = list.Items.OfType<RuleRow>().ToArray();
            var selected = rows.Where(row => row.Rule.Id != weekly.Id).Take(2).ToArray();
            foreach (var row in selected) list.SelectedItems.Add(row);
            await Task.Delay(240);
            var target = SwitchFor(w, weekly.Id);
            await Pointer(w, target, dragAway: true);
            if (target.IsChecked != false || !selected.SequenceEqual(list.SelectedItems.OfType<RuleRow>()))
                throw new Exception("Dragging away changed the switch or selection");
            await Task.Delay(150);
            list.UpdateLayout();
            await Pointer(w, target);
            await Settle(x => On(x, weekly.Id), "switch did not turn the schedule on");
            if (SwitchFor(w, weekly.Id).IsChecked != true) throw new Exception("switch does not show the saved state");
            if (answers.Count != 0 || opened != null)
                throw new Exception($"Unexpected prompt on quick-enable (editor={opened != null}): " + string.Join(" | ", answers));

            if (!rows.SequenceEqual(list.Items.OfType<RuleRow>()) || !selected.SequenceEqual(list.SelectedItems.OfType<RuleRow>()))
                throw new Exception("A switch moved rows, rebuilt the grid or changed the selection");
            list.SelectedItems.Clear();
            Console.WriteLine("PASS switch: drag cancel, click, multi-selection and row identity across saves");

            // A program launch needs review. The switch opens the editor with explicit confirmation and changes nothing itself.
            Press(SwitchFor(w, launch.Id));
            if (opened == null) throw new Exception("risky switch did not open the editor");
            if (w.EditorShade.Visibility != Visibility.Collapsed) throw new Exception("Backdrop remained after cancellation");
            if (((FrameworkElement)opened.FindName("Consent")).Visibility != Visibility.Visible || ((Button)opened.FindName("Save")).IsEnabled)
                throw new Exception("editor opened from a switch does not require explicit confirmation");
            await Task.Delay(300);
            if (On(await Read(), launch.Id)) throw new Exception("risky schedule turned on without review");
            if (SwitchFor(w, launch.Id).IsChecked == true) throw new Exception("risky switch left in the on position");

            // A failed save (stale version) is reported and the switch returns to the saved state.
            var field = typeof(MainWindow).GetField("model", BindingFlags.NonPublic | BindingFlags.Instance) ?? throw new Exception("model field missing");
            var snap = (Snapshot)field.GetValue(w)!;
            field.SetValue(w, snap with { Data = snap.Data with { Version = snap.Data.Version - 1 } });
            Press(SwitchFor(w, weekly.Id));
            await Until(() => answers.Count > 0, 8000, "failed switch save was not reported");
            await Until(() => list.Tag is true, 6000, "edit guard did not return after a failed save");
            await Task.Delay(300);
            if (!On(await Read(), weekly.Id)) throw new Exception("stale switch save changed the schedule");
            if (SwitchFor(w, weekly.Id).IsChecked != true) throw new Exception("switch kept the failed state");
            answers.Clear();

            // Turning off is always instant, including after the failure.
            AccessibleToggle(SwitchFor(w, weekly.Id));
            await Settle(x => !On(x, weekly.Id), "switch did not turn the schedule off");

            // Search narrows bulk changes to the rows shown.
            search.Text = korean ? "회의실" : "Meeting room";
            var shown = list.Items.OfType<RuleRow>().Select(r => r.Rule.Id).ToHashSet();
            if (shown.Count != 2) throw new Exception("search should show two schedules, got " + shown.Count);
            if (((Button)w.FindName("BulkOff")).Content as string != I18n.T("검색 결과 끄기") || ((Button)w.FindName("BulkOn")).Content as string != I18n.T("검색 결과 켜기"))
                throw new Exception("filtered bulk buttons are not labelled as search results");
            var before = await Read();
            Press(w, "BulkOff");
            await Settle(x => x.Rules.Where(r => shown.Contains(r.Id)).All(r => !r.Enabled), "filtered turn-off did not apply");
            var after = await Read();
            foreach (var r in before.Rules.Where(r => !shown.Contains(r.Id)))
                if (On(after, r.Id) != r.Enabled) throw new Exception("bulk change touched a hidden row: " + r.Name);
            if (answers.Count != 1) throw new Exception("bulk turn-off did not confirm exactly once");
            Press(w, "BulkOn");
            await Settle(x => x.Rules.Where(r => shown.Contains(r.Id)).All(r => r.Enabled), "filtered turn-on did not apply");
            if (!(await Read()).Paused) throw new Exception("bulk turn-on resumed automation");

            // Status filter: the eligible schedule turns on, the launch that needs review is skipped.
            search.Text = ""; filter.SelectedIndex = 2;
            var offIds = list.Items.OfType<RuleRow>().Select(r => r.Rule.Id).ToHashSet();
            if (!offIds.Contains(weekly.Id) || !offIds.Contains(launch.Id) || list.Items.OfType<RuleRow>().Any(r => r.Rule.Enabled))
                throw new Exception("status filter shows unexpected rows");
            var beforeFilter = await Read();
            Press(w, "BulkOn");
            await Settle(x => On(x, weekly.Id), "eligible schedule not turned on by the filtered bulk action");
            var bulk = await Read();
            if (list.Items.OfType<RuleRow>().Any(r => r.Rule.Enabled)) throw new Exception("Saved row still in the off filter");
            if (On(bulk, launch.Id)) throw new Exception("bulk action turned on a schedule that needs review");
            if (!bulk.Paused) throw new Exception("bulk action resumed automation");
            foreach (var r in beforeFilter.Rules.Where(r => !offIds.Contains(r.Id)))
                if (On(bulk, r.Id) != r.Enabled) throw new Exception("filtered bulk action touched a hidden row: " + r.Name);
            filter.SelectedIndex = 0;
            if (((Button)w.FindName("BulkOn")).Content as string != I18n.T("전체 켜기") || ((Button)w.FindName("BulkOff")).Content as string != I18n.T("전체 끄기"))
                throw new Exception("unfiltered bulk buttons are not labelled for all rows");

            // Selection actions appear only with a selection and keep the selection across saves.
            list.SelectedItems.Clear(); w.UpdateLayout();
            if (Visible(w, "SelectionGroup")) throw new Exception("selection actions shown without a selection");
            // Exercise the same live view used by an explicit column header sort.
            list.Items.SortDescriptions.Add(new("Rule.Name", System.ComponentModel.ListSortDirection.Descending));
            var sorted = list.Items.OfType<RuleRow>().ToArray();
            list.SelectedItem = list.Items.OfType<RuleRow>().First(r => r.Rule.Id == reminder.Id); w.UpdateLayout();
            if (!Visible(w, "SelectionGroup") || !((Button)w.FindName("EditButton")).IsEnabled) throw new Exception("selection actions missing for one selected row");
            Press(w, "SelectedOff");
            await Settle(x => !On(x, reminder.Id), "selected turn-off did not apply");
            if (On(await Read(), reminder.Id) || !On(await Read(), weekly.Id)) throw new Exception("selected turn-off changed other rows");
            if (!list.SelectedItems.OfType<RuleRow>().Any(r => r.Rule.Id == reminder.Id)) throw new Exception("selection lost after a save");
            Press(w, "SelectedOn");
            await Settle(x => On(x, reminder.Id), "selected turn-on did not apply");
            if (list.Items.SortDescriptions.Count != 1 || !sorted.SequenceEqual(list.Items.OfType<RuleRow>()))
                throw new Exception("Explicit header sort lost on save");
            list.Items.SortDescriptions.Clear();
            list.SelectedItems.Add(list.Items.OfType<RuleRow>().First(r => r.Rule.Id == weekly.Id)); w.UpdateLayout();
            if (((Button)w.FindName("EditButton")).IsEnabled || ((Button)w.FindName("CopyButton")).IsEnabled) throw new Exception("edit or copy enabled for several rows");
            if (!korean && Shown(w).FirstOrDefault(Hangul) is { } bad && bad != "한국어") throw new Exception("untranslated schedules text: " + bad);
            Console.WriteLine("PASS accessible toggle persisted, header sort preserved and filtered changes removed");

            // Use the actual Schedules buttons and modal Apply, bypassing only the native file pickers.
            search.Text = launch.Name;
            var original = await Read();
            var path = Path.Combine(Path.GetTempPath(), $"wat-ui-{Guid.NewGuid():N}.json");
            try
            {
                answers.Clear();
                w.PickExportFile = w.PickImportFile = () => path;
                Press(w, "ListExport");
                await Until(() => answers.Count > 0, 8000, "JSON export did not complete");
                var json = await File.ReadAllTextAsync(path);
                var exported = Json.Read<Configuration>(json);
                if (exported.Format != 1 || exported.Settings != original.Settings || !original.Rules.SequenceEqual(exported.Rules)
                    || json.Contains("VerifiedDisplays") || json.Contains("History")) throw new Exception("filtered export changed the configuration");
                var extra = new Schedule { Name = "UI test", Action = ActionKind.Notice, Value = "Demo only", Time = new(14, 2), Enabled = true };
                var incoming = original.Settings with { StartWait = 17 };
                await File.WriteAllTextAsync(path, Json.Write(new Configuration(1, incoming, [.. exported.Rules, extra])));
                Exception? modalError = null;
                w.ShowImport = review =>
                {
                    Offscreen(review);
                    review.ContentRendered += (_, _) =>
                    {
                        try
                        {
                            if (review.Current?.Added.Length != 1 || review.ApplySettings) throw new Exception("incorrect import preview");
                            review.Choose(ImportMode.Preserve, true);
                            Press(review, "Apply");
                        }
                        catch (Exception ex) { modalError = ex; review.Close(); }
                    };
                    return review.ShowDialog();
                };
                answers.Clear();
                Press(w, "ListImport");
                await Settle(x => x.Rules.Length == original.Rules.Length + 1 || modalError != null || answers.Count > 0, "JSON import did not finish");
                if (modalError != null) throw modalError;
                var imported = await Read();
                if (!imported.Paused || imported.Settings != incoming || imported.Rules.Length != original.Rules.Length + 1 ||
                    !imported.Rules.Single(r => r.Name == extra.Name).Enabled || On(imported, launch.Id))
                    throw new Exception("incorrect import state: " + string.Join(" ", answers));
                await send(new(Operation.Save) { Version = imported.Version, Rules = original.Rules, Settings = original.Settings });
                await Until(() => list.Items.Count == original.Rules.Length, 8000, "import fixture still displayed after cleanup");
                Console.WriteLine("PASS filtered full export, modal import, duplicate exclusion, settings and paused state");
            }
            finally
            {
                w.PickExportFile = w.PickImportFile = null;
                w.ShowImport = null;
                File.Delete(path);
            }
        }
        finally
        {
            Dialogs.Answer = null; w.ShowEditor = null;
            opened?.Close();
            search.Text = ""; filter.SelectedIndex = 0;
            var s = await Read();
            await send(new(Operation.Save) { Version = s.Version, Rules = s.Rules.Where(r => r.Id != launch.Id).ToArray() });
            if (await Read() is { Paused: true } paused) await send(new(Operation.Resume) { Version = paused.Version });
        }
    }
    static ImportReview Offscreen(ImportReview review)
    {
        review.WindowStartupLocation = WindowStartupLocation.Manual; review.Left = -20000; review.Top = -20000;
        review.ShowActivated = false; review.ShowInTaskbar = false; review.Width = 1000; review.Height = 910;
        return review;
    }
    /// <summary>
    /// Import review on synthetic TXT and JSON: Preserve is the default, TXT turns on quick-eligible rows only, review rows keep
    /// action, time and target visible, mode and settings changes recalculate at once, and the settings option exists only for differences.
    /// </summary>
    static async Task CheckImport(State state)
    {
        string txt = string.Join("\n", "StartWait:30", "EnableNotifyIconClick:True",
            "09:15:07:000//ShowBalloonMsg//" + (korean ? "회의 10분 전입니다." : "Meeting in 10 minutes.") + "//Monday.Wednesday",
            "18:00:00:000//Shutdown//-//Friday",
            @"08:30:00:000//StartApp//C:\Windows\System32\notepad.exe:False//Monday",
            "not a schedule");
        var plan = Migration.Parse(txt, state.Settings, DateOnly.FromDateTime(DateTime.Today));
        var review = Offscreen(new ImportReview(state, plan, false, "a.txt", true));
        review.Show(); await Task.Delay(450);
        try
        {
            if (review.Mode != ImportMode.Preserve || ((RadioButton)review.FindName("ModeKeep")).IsChecked != true) throw new Exception("import does not default to the original state");
            if (!Visible(review, "SettingsCard") || ((CheckBox)review.FindName("UseSettings")).IsChecked == true || review.ApplySettings)
                throw new Exception("settings option must be shown unticked when the file's settings differ");
            if (review.SettingDifferences.Count != 2) throw new Exception("only changed settings may be listed, got " + review.SettingDifferences.Count);
            var preview = review.Current ?? throw new Exception("no preview");
            if (preview.Error != null) throw new Exception("synthetic import blocked: " + preview.Error);
            var notice = review.Rows.FirstOrDefault(r => r.Action.Contains(Korean.ActionName(ActionKind.Notice)));
            if (notice?.Status != ImportDisposition.Enabled) throw new Exception("TXT notice is not turned on in the original-state mode");
            if (review.Rows.First(r => r.Action.Contains(Korean.ActionName(ActionKind.Shutdown))).Status == ImportDisposition.Enabled) throw new Exception("power schedule turned on by import");
            var app = review.Rows.FirstOrDefault(r => r.Target.Contains("notepad.exe")) ?? throw new Exception("program target hidden in the import review");
            if (app.Status == ImportDisposition.Enabled || !app.Action.Contains(Korean.ActionName(ActionKind.Launch)) || app.Reason.Length == 0)
                throw new Exception("program row lacks action, reason or stays enabled");
            if (preview.Added.Any(r => r.Enabled && !ScheduleChanges.CanQuickEnable(r))) throw new Exception("import turned on a schedule that needs review");
            if (!((Button)review.FindName("Apply")).IsEnabled) throw new Exception("apply disabled for a valid import");
            Capture(review, "import");
            CheckLanguage(review, "import");
            VisualChecks.Run(review, "import", output, suffix);
            review.Choose(ImportMode.Disabled, false);
            if (review.Current!.Added.Any(r => r.Enabled) || review.Rows.Any(r => r.Status == ImportDisposition.Enabled)) throw new Exception("all-off mode still turns schedules on");
            review.Choose(ImportMode.EnableEligible, true);
            if (!review.ApplySettings || review.Rows.All(r => r.Status != ImportDisposition.Enabled)) throw new Exception("eligible mode or settings choice did not update");
            review.Choose(ImportMode.Preserve, false);
            if (review.ApplySettings || review.Current!.Added.Length != preview.Added.Length) throw new Exception("returning to the default did not restore the preview");
        }
        finally { review.Close(); }
        // JSON with the current settings: no settings option at all, and the saved on state is kept for an eligible schedule.
        var rule = new Schedule { Name = korean ? "가져온 점심 알림" : "Imported lunch reminder", Action = ActionKind.Notice, Value = korean ? "점심 시간입니다." : "Lunch time.", Time = new(12, 5, 13), Days = 31, Enabled = true };
        var json = Offscreen(new ImportReview(state, ScheduleChanges.FromJson(Json.Write(new Configuration(1, state.Settings, [rule]))), true, "settings.json", true));
        json.Show(); await Task.Delay(350);
        try
        {
            if (Visible(json, "SettingsCard") || json.SettingDifferences.Count != 0) throw new Exception("settings option shown although nothing differs");
            if (json.Rows is not [{ Status: ImportDisposition.Enabled }]) throw new Exception("JSON saved on state not kept for an eligible schedule");
            CheckLanguage(json, "import (json)");
        }
        finally { json.Close(); }
    }
    static async Task Run(MainWindow w, bool recoveryOnly)
    {
        CheckHomeRules();
        CheckHomeText();
        CheckLinkAndLegacy();
        CheckSettingDifferences();
        await Until(() => w.Connected, 20000, "sandbox engine did not answer within 20 s");
        await Task.Delay(300);
        if (Application.Current.Windows.Count != 1) throw new Exception("Unexpected extra window");
        Capture(w, "empty");
        CheckLanguage(w, "home (empty)");
        CheckFirstRun(w);
        CheckHealthNotice();
        CheckRecoveryForecast();
        await CheckRecoveryScreen();
        await CheckUpgradeHome(w);
        await CheckReviewAndRecovery(w);
        await CheckQueue();
        Console.WriteLine("PASS pause queue" + suffix);
        if (recoveryOnly) return;
        await CheckEditJourney();
        await CheckOverrideExpiry();
        await CheckPractice(w);
        await CheckResume(w, true);
        await CheckEditor();
        await CheckClickConfirmation();
        async Task<Response> Send(Request req)
        {
            // Match Desktop's read and mutation deadlines. A protected save
            // may wait for up to eight seconds for its pre-change backup.
            int timeout = req.Op is Operation.Read or Operation.Health ? 3500 : 12000;
            Response res;
            try { res = (await Transport.Call(req, true, timeout)).Localized(); }
            catch (Exception e) when (CallFault.TimedOut(e))
            {
                throw new TimeoutException($"Demo {req.Op} timed out at {CallFault.Stage(e)} ({timeout} ms)", e);
            }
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
        await CheckResume(w, false);
        view = (await Send(new(Operation.Read))).View!;
        var time = DateTime.Now.AddSeconds(5);
        var rule = new Schedule { Name = korean ? "대기 화면 끄기" : "Idle display off", Start = DateOnly.FromDateTime(time), Time = new(time.Hour, time.Minute, time.Second), Enabled = true };
        await Send(new(Operation.Save) { Version = view.Data.Version, Rules = [rule, .. view.Data.Rules] });
        await Send(new(Operation.Resume) { Version = view.Data.Version + 1 });
        await Task.Delay(1100);
        var editor = new Editor(rule, view.Data, true) { WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000, ShowActivated = false, ShowInTaskbar = false };
        editor.Show(); await Task.Delay(450);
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
                var today = ((ItemsControl)w.FindName("Upcoming")).Items.Cast<ShortRow>().ToArray();
                if (Visible(w, "HomeEmpty") != (today.Length == 0) || today.Intersect(new Dashboard(final).Recent).Any())
                    throw new Exception("Today repeats a completed run or has an inconsistent empty state");
                CheckBanner(w, "home (populated)");
                CheckRecentDay(w);
                CheckPausePreview(w, final);
                CheckLongSkip(w, final);
            }
            if (idx == 1)
            {
                if (!Visible(w, "RuleCards") || Visible(w, "TablePanel") || Visible(w, "Actions") || Visible(w, "Filters"))
                    throw new Exception("Default card view shows extra tools");
                VisualChecks.Run(w, "cards", output, suffix);
                CheckCardLayout(w);
                ((RadioButton)w.FindName("TableMode")).IsChecked = true;
                ((ToggleButton)w.FindName("SearchOptions")).IsChecked = true;
                await Task.Delay(200);
                // The table keeps selection actions, switches, import/export and bulk changes.
                foreach (var name in new[] { "BulkOn", "BulkOff" })
                    if (!Visible(w, name)) throw new Exception(name + " hidden on the schedules tab");
                if (Visible(w, "SelectionGroup") || Visible(w, "NoteBar")) throw new Exception("selection actions or a stale note shown without a selection");
                var grid = (DataGrid)w.FindName("List");
                grid.SelectedIndex = 2;
                await Task.Delay(240);
                Capture(w, "selection");
                VisualChecks.Run(w, "schedules", output, suffix);
                grid.SelectedItems.Clear();
                await CheckSchedules(w, Send);
                // Keep a selection to prove the timeline hides selection actions.
                var list = (DataGrid)w.FindName("List");
                await Until(() => list.Items.Count > 0, 6000, "schedule list empty");
                list.SelectedItem = list.Items[0];
                var picked = ((RuleRow)list.SelectedItem).Rule.Id;
                var timeline = (RadioButton)w.FindName("Timeline");
                timeline.IsChecked = true;
                await Task.Delay(250);
                Capture(w, "timeline");
                VisualChecks.Timeline((Canvas)w.FindName("Track"));
                if (((Canvas)w.FindName("Track")).Children.Count < 12) throw new Exception("timeline empty");
                if (((DataGridColumn)list.Columns[0]).Visibility == Visibility.Visible && list.Columns[0] is DataGridTemplateColumn)
                    throw new Exception("timeline shows switches");
                foreach (var name in new[] { "BulkGroup", "SelectionGroup" })
                    if (Visible(w, name)) throw new Exception(name + " shown on the timeline");
                ((RadioButton)w.FindName("TableMode")).IsChecked = true;
                if (!list.SelectedItems.OfType<RuleRow>().Any(r => r.Rule.Id == picked)) throw new Exception("Timeline dropped table selection");
                list.SelectedItems.Clear();
                ((RadioButton)w.FindName("CardsMode")).IsChecked = true;
            }
            if (idx == 2 && !Visible(w, "Retention")) throw new Exception("history retention explanation hidden");
            if (idx == 3) CheckLanguageChoice(w);
            if (idx == 4 && final.Diagnostics is { } diag && !((TextBlock)w.FindName("BackupInfo")).Text.Contains(I18n.T("보관 중 {0}개", diag.Backups.Length)))
            {
                // Read the latest list in case a backup finished between snapshots.
                var latest = (await Send(new(Operation.Read))).View!.Diagnostics!;
                if (!((TextBlock)w.FindName("BackupInfo")).Text.Contains(I18n.T("보관 중 {0}개", latest.Backups.Length))) throw new Exception("operator backup count missing");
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
        await CheckImport((await Send(new(Operation.Read))).View!.Data);
        await CheckTimeline(w, Send);
        await CheckOperations(w, Send);
        await CheckDraftResumeAndState(w, Send);
        await CheckTrayRequests(w, Send);
        await CheckManyCards(w, Send);
        w.Width = 680; w.NavigateTo(0);
        await Task.Delay(400); Capture(w, "compact");
        await Send(new(Operation.Pause) { Version = (await Send(new(Operation.Read))).View!.Data.Version });
        Console.WriteLine($"PASS ({(korean ? "ko" : "en")}): isolated demo IPC, safe default, first-schedule home, next steps, unique banner lines, save/resume, single execution, pause, editor, " +
            "row switches, filtered and selected bulk changes, read-only timeline, import modes and settings differences, and 5 WPF views");
    }
}
