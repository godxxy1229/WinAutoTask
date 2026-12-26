using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using WinAutoTask.Core;
using WinAutoTask.Desktop;
using Trigger = WinAutoTask.Core.Trigger;
using static WinAutoTask.Core.I18n;

namespace WinAutoTask.UiChecks;

partial class Program
{
    // Synthetic local times and offscreen controls only. No service or device is needed.
    static async Task CheckEditJourney()
    {
        var now = new DateTimeOffset(new DateTime(2027, 1, 1, 8, 59, 59, DateTimeKind.Local));
        var open = new Schedule { Name = "Lobby", Enabled = true, Trigger = Trigger.Once, Action = ActionKind.MonitorOn,
            Start = DateOnly.FromDateTime(now.LocalDateTime), Time = new(9, 0) };
        var close = open with { Id = Guid.NewGuid(), Name = "Hall", Action = ActionKind.MonitorOff, Time = new(21, 0) };
        var view = new Snapshot(new State { Paused = false, Version = 4, Rules = [open, close] }, now.AddHours(-1),
            now, true, true, true, [], [], "", 0, null);
        CheckMidnightChoice(view, open);
        CheckDayOffSelection(view, open, close);
        CheckEnableDecision(view, open, close);
        await CheckActivationControls(view, open, close);
        CheckStartupWait(view, close);
        await CheckBulkStartup(view, open, close);
        await CheckWarningKeys(view, open, close);
        await CheckResumeBoundary(view, open, close);
        await CheckSlowSaveStop(view, close);
        await CheckImportRepair();
        Console.WriteLine("PASS edit journey" + suffix + ": midnight, consent, enable expiry, disabled skip, startup and keyboard review");
    }

    static void ShowEditCheck(Window window)
    {
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.ShowActivated = window.ShowInTaskbar = false;
        window.Left = window.Top = -20000;
        window.Show();
        window.UpdateLayout();
    }

    static async Task CheckBulkStartup(Snapshot view, Schedule open, Schedule close)
    {
        var off = close with { Enabled = false, Time = new(9, 1) };
        var state = view.Data with { Settings = view.Data.Settings with { StartWait = 30 },
            Rules = [open with { Enabled = false }, off] };
        var model = view with { Started = view.Now, Data = state };
        var prior = Dialogs.Answer;
        string prompt = "";
        int writes = 0;
        var w = new MainWindow(true, 0)
        {
            EditClock = () => model.Now,
            ReadService = _ => Task.FromResult(new Response(View: model)),
            SendService = _ => { writes++; return Task.FromResult(new Response()); }
        };
        try
        {
            ShowEditCheck(w);
            await Until(() => w.Connected, 3000, "No bulk activation test data");
            ((RadioButton)w.NavBar.Children[1]).IsChecked = true;
            w.TableMode.IsChecked = true;
            w.UpdateLayout();
            Dialogs.Answer = message => { prompt = message; return false; };
            Press(w, "BulkOn");
            if (writes != 0 || !prompt.Contains(T("시작 대기로 {0} 실행을 건너뜁니다.", T("오늘 {0}", "09:00"))) ||
                !prompt.Contains(T("첫 실행 가능 시각 · {0}", T("오늘 {0}", "09:01")) + " · " + off.Label))
                throw new Exception("Bulk activation used a skipped startup occurrence as its first run: " + prompt);
        }
        finally { Dialogs.Answer = prior; w.Close(); }
    }

    static void CheckMidnightChoice(Snapshot view, Schedule open)
    {
        var time = view.Now.AddHours(15);
        var midnight = time.AddSeconds(1);
        var snapshot = view with { Now = time, Data = view.Data with { Rules = [open with { Start = open.Start.AddDays(1) }] } };
        var picker = new PausePicker(snapshot, () => time);
        picker.Select(T("오늘까지"));
        if (picker.Confirmed() != midnight || picker.NeedsReview(time) || picker.Preview.Runs.Length != 0)
            throw new Exception("Wrong original end of today");
        time = midnight;
        if (!picker.NeedsReview(time) || picker.Confirmed() != midnight) throw new Exception("Midnight advanced a confirmed end");
        time = time.AddSeconds(1);
        picker.Refresh();
        if (!picker.NeedsReview(time) || picker.Confirmed() != midnight || !picker.Text.Contains(PausePicker.ExpiredNotice) ||
            picker.Preview.Runs.Length != 1) throw new Exception("Timer transferred consent to a new day");
        var fresh = new PausePicker(snapshot with { Now = time }, () => time);
        fresh.Select(picker.SelectedLabel);
        if (fresh.NeedsReview(time) || fresh.Confirmed() != midnight.AddDays(1) || fresh.Preview.Runs.Length != 1)
            throw new Exception("Reconfirmation did not show the new deadline and impact");
        fresh.Select(T("직접 재개할 때까지"));
        if (fresh.Confirmed() != null || fresh.NeedsReview(time)) throw new Exception("Manual pause gained an end");
    }

    static void CheckDayOffSelection(Snapshot view, Schedule open, Schedule close)
    {
        var day = view.Now.LocalDateTime.Date.AddDays(1);
        var a = open with { Start = open.Start.AddDays(1) };
        var b = close with { Start = close.Start.AddDays(3) };
        var daily = open with { Id = Guid.NewGuid(), Trigger = Trigger.Weekly, Time = new(12, 0) };
        foreach (bool mixed in new[] { false, true })
        {
            var state = view.Data with { Rules = mixed ? [a, b, daily] : [a, b] };
            var picker = new DayOffPicker(view with { Data = state }, [.. state.Rules.Select(r => r.Id)]);
            var dialog = picker.CreateDialog(null);
            ShowEditCheck(dialog);
            try
            {
                var from = Child<DatePicker>(picker)!;
                var consent = picker.Children.OfType<CheckBox>().Single();
                void ExpectReset()
                {
                    if (!consent.IsVisible || consent.IsChecked != false || dialog.PrimaryButton.IsEnabled != mixed ||
                        picker.Plan?.Applied != (mixed ? 1 : 0) || picker.Plan.Rules[0] != a || picker.Plan.Rules[1] != b)
                        throw new Exception("Consent transferred between schedules or blocked ordinary changes");
                }
                ExpectReset();
                consent.IsChecked = true;
                if (!dialog.PrimaryButton.IsEnabled || picker.Plan?.Rules[0].Dates != "2027-01-02")
                    throw new Exception("Explicit day-off approval was ignored");
                from.SelectedDate = day.AddDays(2);
                ExpectReset();
                consent.IsChecked = true;
                from.SelectedDate = day.AddDays(1);
                if (consent.IsVisible || consent.IsChecked == true) throw new Exception("Consent survived a hidden checkbox");
                from.SelectedDate = day;
                ExpectReset();
                consent.IsChecked = true;
                var field = Child<DatePickerTextBox>(from)!;
                field.Text = "x";
                if (picker.Plan != null || consent.IsChecked == true || dialog.PrimaryButton.IsEnabled)
                    throw new Exception("Invalid date kept the old day-off plan");
                field.Text = day.ToString("d", Ui.Culture);
                ExpectReset();
                CheckLanguage(dialog, "days off after a date change");
                if (!mixed && string.IsNullOrWhiteSpace(AutomationProperties.GetName(consent)))
                    throw new Exception("The review checkbox has no accessible name");
            }
            finally { dialog.Close(); }
        }
    }

    static void CheckEnableDecision(Snapshot view, Schedule open, Schedule close)
    {
        var now = view.Now;
        var due = now.AddSeconds(1);
        var state = view.Data with { Rules = [close with { Enabled = false }, open with { Enabled = false }] };
        Guid[] both = [close.Id, open.Id];
        var first = ScheduleChanges.Enable(state, both, now, TimeZoneInfo.Local);
        var save = EditPreview.EnableRequest(state, first, now);
        if (save.Op != Operation.Save || save.Version != state.Version || save.Until != due || first.Changed != 2)
            throw new Exception("Bulk enable lost the earliest newly enabled time");
        var later = ScheduleChanges.Enable(state, both, due, TimeZoneInfo.Local);
        if (later.Changed != 1 || later.Rules[1].Enabled ||
            EditPreview.EnableRequest(state, later, due).Until != due.AddHours(12))
            throw new Exception("A fresh decision kept an elapsed one-time run");
        var conditional = state with { Rules = [open, close with { Trigger = Trigger.Idle, Enabled = false }] };
        var only = ScheduleChanges.Enable(conditional, both, now, TimeZoneInfo.Local);
        if (only.Changed != 1 || EditPreview.EnableRequest(conditional, only, now).Until != null)
            throw new Exception("An unchanged calendar rule expired a conditional enable");

        var off = open with { Enabled = false, SkipUntil = due };
        if (!MainWindow.CanManageSkip(off, now) || MainWindow.CanManageSkip(off, due) ||
            !EditPreview.SkipHidesLastRun(off, now) || EditPreview.SkipHidesLastRun(off with { Trigger = Trigger.Weekly }, now))
            throw new Exception("Wrong recovery action on a disabled skip");
        var clear = SkipPlan.Create(state with { Rules = [off] }, open.Id, now, TimeZoneInfo.Local, clear: true);
        if (clear.Rules.Single() != (open with { Enabled = false }) ||
            ScheduleChanges.Enable(state with { Rules = clear.Rules }, [open.Id], now, TimeZoneInfo.Local).Changed != 1)
            throw new Exception("Cancel skip did not leave the original run off and available");
    }

    static void CheckStartupWait(Snapshot view, Schedule close)
    {
        var started = view.Now.AddMinutes(-4).AddSeconds(-59);
        var state = view.Data with { Settings = new(StartWait: 600), Rules = [] };
        var early = close with { Time = new(9, 4, 59) };
        foreach (var rule in new[] { early, early with { Trigger = Trigger.Weekly }, early with { Time = new(9, 5) } })
        {
            var editor = new Editor(rule, state, true, false, "", started, () => view.Now);
            ShowEditCheck(editor);
            try
            {
                var snapshot = view with { Data = state with { Rules = [rule] }, Started = started };
                bool skipped = new Dashboard(snapshot).Filter("", 0, true).First().Status == T("건너뜀 예정");
                var help = AutomationProperties.GetHelpText(editor.Save);
                if (skipped != (rule.Time.Minute == 4) || !editor.Save.IsEnabled || !help.Contains(editor.SoonNotice.Text) ||
                    !editor.SoonNotice.IsVisible) throw new Exception("Editor and timeline disagree at the start boundary");
                if (skipped)
                {
                    var review = EditPreview.Create(snapshot, rule, false);
                    var next = rule.Trigger == Trigger.Once ? T("다음 실행 없음") : T("내일 {0}", "09:04:59");
                    if (!editor.SoonNotice.Text.Contains("09:04:59") || !editor.SoonNotice.Text.Contains(next) ||
                        !review.Text.Contains(editor.SoonNotice.Text) || editor.Preview.Text.Contains(T("1분 이내")) ||
                        (rule.Trigger == Trigger.Once && (editor.Preview.Text != T("다음 실행 없음") || editor.ScreenHint.IsVisible)))
                        throw new Exception("Startup skip or the first eligible run was lost: " + help);
                }
                else if (editor.SoonNotice.Text != T("오늘 {0}에 모든 화면을 끕니다", "09:05"))
                    throw new Exception("Exact start boundary was skipped");
                CheckLanguage(editor, "startup delay");
                if (rule.Trigger == Trigger.Weekly) VisualChecks.Run(editor, "edit-startup", output, suffix);
            }
            finally { Discard(editor); }
        }
    }

    // Both service hooks are installed before Loaded. This window never opens a connection.
    static async Task CheckActivationControls(Snapshot view, Schedule open, Schedule close)
    {
        if (Application.Current is not App { OffscreenCheck: true }) throw new Exception("Offscreen check only");
        var due = view.Now.AddSeconds(1);
        var skipped = open with { Id = Guid.NewGuid(), Name = "Gallery", Enabled = false, Time = new(11, 0), SkipUntil = due.AddHours(2) };
        var state = view.Data with { Rules = [open with { Enabled = false }, close with { Enabled = false, Name = "Lobby close" }, skipped] };
        var now = view.Now;
        List<Request> sent = [];
        List<string> prompts = [];
        var previous = Dialogs.Answer;
        var w = new MainWindow(true, 0)
        {
            EditClock = () => now,
            ReadService = _ => Task.FromResult(new Response(View: view with { Data = state, Now = now })),
            SendService = request =>
            {
                sent.Add(request);
                state = state with { Version = state.Version + 1, Rules = request.Rules! };
                return Task.FromResult(new Response());
            }
        };
        try
        {
            bool acceptRevised = false;
            Dialogs.Answer = message =>
            {
                prompts.Add(message);
                now = due;
                return prompts.Count == 1 || acceptRevised;
            };
            ShowEditCheck(w);
            await Until(() => w.Connected, 3000, "Mock schedule view not loaded");
            ((RadioButton)w.NavBar.Children[1]).IsChecked = true;
            w.TableMode.IsChecked = true;
            w.SearchOptions.IsChecked = true;
            w.Search.Text = "Lobby";
            w.UpdateLayout();
            Press(w, "BulkOn");
            if (prompts.Count != 2 || sent.Count != 0 || prompts.Any(p => p.Contains(skipped.Name)) ||
                !prompts[1].Contains(T("다음 실행 없음 · {0}건", 1)))
                throw new Exception("Filtered enable did not stop for the revised selection");
            prompts.Clear();
            acceptRevised = true;
            now = view.Now;
            w.Search.Clear();
            w.List.SelectedItems.Clear();
            foreach (var row in w.List.Items.OfType<RuleRow>().Where(r => r.Rule.Id != skipped.Id)) w.List.SelectedItems.Add(row);
            w.UpdateLayout();
            Press(w, "SelectedOn");
            await Until(() => sent.Count > 0 && w.List.Tag is true, 3000, "Selected save did not finish");
            if (prompts.Count != 2 || sent is not [{ Op: Operation.Save } save] || save.Until != due.AddHours(12) ||
                state.Rules[0].Enabled || !state.Rules[1].Enabled || state.Rules[2] != skipped)
                throw new Exception("Selected enable sent an unreviewed or stale plan");
            w.CardsMode.IsChecked = true;
            w.UpdateLayout();
            var card = w.RuleCards.Items.OfType<RuleRow>().Single(r => r.Rule.Id == skipped.Id);
            var menu = w.BuildCardMenu(new Button { DataContext = card }, PlacementMode.Bottom)!;
            var items = menu.Items.OfType<MenuItem>().ToArray();
            if (items.Any(i => Equals(i.Header, T("이번 실행만 건너뛰기")) || Equals(i.Header, T("오늘 또는 지정 시각까지…"))))
                throw new Exception("Disabled card offered a new skip");
            Dialogs.Answer = message => { prompts.Add(message); return false; };
            items.Single(i => Equals(i.Header, T("건너뛰기 취소"))).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            if (sent.Count != 1 || prompts.Count != 3 || !prompts[^1].Contains(T("‘{0}’의 건너뛰기만 취소합니다. 예약은 꺼진 상태로 유지됩니다.", skipped.Name)))
                throw new Exception("Disabled card did not explain that canceling a skip leaves the schedule off");
            w.TableMode.IsChecked = true;
            w.UpdateLayout();
            prompts.Clear();
            Dialogs.Answer = message => { prompts.Add(message); return true; };
            Press(SwitchFor(w, skipped.Id));
            await Until(() => sent.Count > 1 && w.List.Tag is true, 3000, "Skip cancellation did not finish");
            if (prompts.Count != 1 || !prompts[0].Contains(T("건너뛰기 취소")) || prompts[0].Contains(T("예약 겹침")) ||
                state.Rules[2] != (skipped with { SkipUntil = null })) throw new Exception("Clearing the skip also enabled the schedule");
            Press(SwitchFor(w, skipped.Id));
            await Until(() => sent.Count > 2 && w.List.Tag is true, 3000, "Separate activation did not finish");
            if (sent.Count != 3 || sent[2].Until != skipped.SkipUntil || !state.Rules[2].Enabled || prompts.Count != 1)
                throw new Exception("Normal enable did not recover the original time");
        }
        finally { Dialogs.Answer = previous; w.Close(); }
    }

    static async Task CheckWarningKeys(Snapshot view, Schedule open, Schedule close)
    {
        var rules = Enumerable.Range(1, 8).Select(i => close with { Id = Guid.NewGuid(), Time = new(9, i),
            Action = i <= 3 ? ActionKind.MonitorOff : ActionKind.Shutdown, Name = "Hall " + i }).ToArray();
        var paused = view with { Data = view.Data with { Paused = true, Rules = rules } };
        var preview = MainWindow.PreviewOf(paused);
        var summary = FluentDialog.ResumeSummary(preview);
        if (summary != T("전원 작업 {0}건", 5) + " · " + T("자동 켜기 없음 {0}건", 3) ||
            FluentDialog.ResumeSummary(ResumePreview.Create([open], view.Now, TimeZoneInfo.Local)) != null)
            throw new Exception("Warning counts must come from the reviewed schedules");
        var dialog = new FluentDialog(null, T("자동화 재개"), MainWindow.ResumeMessage(paused, preview, false),
            T("재개"), T("취소"), DialogTone.Warning).WithSummary(summary);
        ShowEditCheck(dialog);
        try
        {
            dialog.Width = 480;
            dialog.Height = 420;
            dialog.UpdateLayout();
            await Task.Delay(240);
            Capture(dialog, "resume-warning");
            dialog.Height = 260;
            dialog.UpdateLayout();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var scroll = ((Grid)dialog.Content).Children.OfType<ScrollViewer>().Single();
            var text = Child<TextBox>(scroll)!;
            if (FocusManager.GetFocusedElement(dialog) != dialog.CancelButton || dialog.CancelButton?.IsCancel != true ||
                dialog.PrimaryButton.IsDefault || scroll.ScrollableHeight <= 0 || !text.IsTabStop || !text.IsReadOnly ||
                AutomationProperties.GetHelpText(dialog.CancelButton) != summary)
                throw new Exception("Warning cannot be read safely with a keyboard");
            async Task PressKey(Button sender, Key key)
            {
                var args = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(dialog)!, 0, key)
                    { RoutedEvent = Keyboard.KeyDownEvent };
                sender.RaiseEvent(args);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                if (!args.Handled || dialog.Confirmed) throw new Exception("Unhandled warning key: " + key);
            }
            foreach (var button in new[] { dialog.CancelButton, dialog.PrimaryButton })
            {
                await PressKey(button, Key.Down);
                if (scroll.VerticalOffset <= 0) throw new Exception("No line scroll from warning footer");
                await PressKey(button, Key.Up);
                await PressKey(button, Key.PageDown);
                if (scroll.VerticalOffset <= 0) throw new Exception("No page scroll from warning footer");
                await PressKey(button, Key.End);
                if (Math.Abs(scroll.VerticalOffset - scroll.ScrollableHeight) > 1 || !Shown(dialog).Contains(summary))
                    throw new Exception("Final warning or fixed summary is unreachable");
                await PressKey(button, Key.PageUp);
                if (scroll.VerticalOffset >= scroll.ScrollableHeight) throw new Exception("Could not leave the final warning");
                await PressKey(button, Key.Home);
                if (scroll.VerticalOffset > 0) throw new Exception("Could not return to start of warning");
            }
            CheckLanguage(dialog, "long warning");
            VisualChecks.Run(dialog, "edit-warning", output, suffix);
        }
        finally { dialog.Close(); }
        var shortDialog = new FluentDialog(null, T("예약 확인"), open.Name, T("확인"), T("취소"));
        ShowEditCheck(shortDialog);
        try
        {
            if (Child<TextBox>(shortDialog)!.IsTabStop) throw new Exception("Short notice gained an unnecessary tab stop");
        }
        finally { shortDialog.Close(); }
    }
}
