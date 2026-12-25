using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using WinAutoTask.Core;
using WinAutoTask.Desktop;
using static WinAutoTask.Core.I18n;
using Trigger = WinAutoTask.Core.Trigger;

namespace WinAutoTask.UiChecks;

partial class Program
{
    /// <summary>Review an upgrade that left scheduling paused. Only in-memory replies are used for the decisions.</summary>
    static async Task CheckUpgradeHome(MainWindow w)
    {
        var now = new DateTimeOffset(new DateTime(2028, 1, 10, 17, 30, 0, DateTimeKind.Local));
        Schedule Display(bool on, int hour, int minute = 0) => new()
        {
            Name = on ? T("모니터 켜기") : T("모니터 끄기"), Enabled = true,
            Action = on ? ActionKind.MonitorOn : ActionKind.MonitorOff, Time = new(hour, minute),
            Start = DateOnly.FromDateTime(now.LocalDateTime)
        };
        var state = new State { Paused = true, Rules = [Display(false, 18), Display(true, 8, 30),
            .. Enumerable.Range(9, 9).Select(hour => Display(hour % 2 == 0, hour))] };
        var installed = new Snapshot(state, now.AddMinutes(-5), now, false, true, true, [], [], "synthetic", 0, null,
            BeforeInstall: "running");
        var current = installed;
        var read = w.ReadService;
        var send = w.SendService;
        var present = Dialogs.Present;
        double width = w.Width;
        List<Request> sent = [];
        int reads = 0;
        w.ReadService = _ => { reads++; return Task.FromResult(new Response(View: current)); };
        w.SendService = request =>
        {
            sent.Add(request);
            current = current with { BeforeInstall = null, Data = current.Data with { Paused = true, Until = null } };
            return Task.FromResult(new Response());
        };
        try
        {
            await w.SetSessionLocked(true);
            if (w.RefreshInterval != TimeSpan.FromSeconds(30)) throw new Exception("Locked window still polls at full speed");
            await w.SetSessionLocked(false);
            if (reads == 0 || w.RefreshInterval != TimeSpan.FromSeconds(3)) throw new Exception("Unlock did not refresh immediately");
            if (!w.StayPaused.IsVisible || w.NextAction.Content as string != T("재개 전 확인") ||
                !w.NextDetail.Text.Contains(T("예약 {0}건이 켜져 있지만 재개하기 전에는 실행되지 않습니다.", 11)) ||
                !w.NextDetail.Text.Contains(T("오늘 {0}", "18:00")) || !w.NextDetail.Text.Contains(T("내일 {0}", "08:30")) ||
                System.Windows.Automation.AutomationProperties.GetHelpText(w.NextAction) != w.NextDetail.Text)
                throw new Exception("Upgrade review lacks the pause impact or the next display times: " + w.NextDetail.Text);
            foreach (int size in new[] { 1000, 560 })
            {
                w.Width = size;
                CheckLanguage(w, "upgrade");
                foreach (var button in new[] { w.StayPaused, w.NextAction })
                    if (button.TranslatePoint(new Point(button.ActualWidth, 0), w.Scroll).X > w.Scroll.ViewportWidth + 1)
                        throw new Exception("Clipped upgrade action at " + size);
                Capture(w, size == 1000 ? "upgrade-paused" : "upgrade-paused-narrow");
            }
            Dialogs.Present = _ => false;
            Press(w, "StayPaused");
            if (sent.Count != 0) throw new Exception("Closing the upgrade decision acknowledged it");
            Dialogs.Present = _ => true;
            Press(w, "StayPaused");
            await Until(() => !w.StayPaused.IsVisible, 3000, "Upgrade decision did not clear");
            if (sent is not [{ Op: Operation.Pause, Until: null }]) throw new Exception("Staying paused must never resume");

            w.Width = 1000;
            current = installed with { BeforeInstall = null,
                Diagnostics = new("Recovering", "저장소 응답 대기", 300, 310, 0, 0, 0, 0, null, [], 0, false) };
            await w.SetSessionLocked(true);
            await w.SetSessionLocked(false);
            if (!w.Connected || !w.ServiceStatus.Text.Contains(T("실행 차단")) || !w.RailStatus.Text.Contains(T("실행 차단")) ||
                w.NextStepCard.IsVisible || w.NextTime.Text != "—") throw new Exception("A connected but blocked service looks ready");
            CheckLanguage(w, "connected but blocked");
            Capture(w, "connected-blocked");
            await CheckTimedTray(w, installed, view => current = view, sent);
        }
        finally
        {
            w.Width = width;
            w.ReadService = read;
            w.SendService = send;
            Dialogs.Present = present;
            await w.SetSessionLocked(true);
            await w.SetSessionLocked(false);
        }
    }

    /// <summary>Next steps, overdue pauses, older dates and the count of further runs on synthetic snapshots.</summary>
    static void CheckHealthNotice(MainWindow w)
    {
        var now = DateTimeOffset.Now;
        var t = now.ToUnixTimeSeconds();
        var notice = new HealthNotice(t, RecoveryState.Retrying, 5, t-60, t+3540, 3);
        var info = w.ModeDetail.Text;
        var title = w.NextTitle.Text;
        var detail = w.NextDetail.Text;
        var tag = w.NextAction.Tag;
        var caption = w.NextAction.Content;
        var help = System.Windows.Automation.AutomationProperties.GetHelpText(w.NextAction);
        try
        {
            w.ReadHealth = () => (notice, false, 3);
            string offline = w.WithHealth("offline");
            if (!offline.Contains("5") || !offline.EndsWith("offline") || !w.ModeDetail.Text.Contains("13"))
                throw new Exception("Missed the last recovery or elevated session");
            w.ReadHealth = () => (notice, true, 4);
            if (w.WithHealth("online") != "online" || w.ModeDetail.Text.Length > 0)
                throw new Exception("Stale recovery or wrong session");
            w.ReadHealth = () => (notice, true, 3);
            w.NextAction.Tag = "tray";
            w.ShowTrayHealth(new(new State(),now,now,false,true,false,[],[],"",0,null));
            if (w.NextAction.Tag as string != "tray-rights" || !w.ModeDetail.Text.Contains("13") ||
                !korean && Hangul(w.ModeDetail.Text + offline)) throw new Exception("Elevation advice missing");
        }
        finally
        {
            w.ReadHealth = null;
            w.ModeDetail.Text = info;
            w.NextTitle.Text = title;
            w.NextDetail.Text = detail;
            w.NextAction.Tag = tag;
            w.NextAction.Content = caption;
            System.Windows.Automation.AutomationProperties.SetHelpText(w.NextAction, help);
        }
        Console.WriteLine("PASS updated schedule summary, offline recovery and elevated tray guidance");
    }

    static void CheckHomeText()
    {
        // A Monday morning.
        var now = new DateTimeOffset(new DateTime(2028, 1, 10, 9, 0, 0, DateTimeKind.Local));
        const string device = "device";
        Schedule At(int hour, ActionKind action, int minute = 0) => new() { Name = "Lobby " + hour, Enabled = true, Warn = false,
            Start = DateOnly.FromDateTime(now.LocalDateTime), Time = new(hour, minute), Action = action };
        Snapshot Make(Schedule[] rules, bool agent = true, bool locked = false, string[]? verified = null, Entry[]? history = null) =>
            new(new State { Paused = false, Rules = rules, VerifiedDisplays = verified ?? [] }, now.AddDays(-2), now, false, true, agent, [],
                history ?? [], device, 0, null) { AgentLocked = locked };
        void Expect(Snapshot view, string? key, string? title, string what, string part = "")
        {
            var step = new Dashboard(view).Next;
            if (step?.Key != key || title != null && step!.Title != title || part.Length > 0 && !step!.Detail.Contains(part))
                throw new Exception($"Next step for {what}: {step}");
            if (step != null && !korean && Hangul(step.Title + step.Detail + step.Action)) throw new Exception("Untranslated next step: " + step);
        }
        var notice = At(10, ActionKind.Notice);
        var installed = Make([notice]);
        installed = installed with { Data = installed.Data with { Paused = true } };
        Expect(installed with { BeforeInstall = "running" }, "resume", T("설치 전 실행 중 → 현재 일시 중지"), "upgrade from running", "10:00");
        Expect(installed with { BeforeInstall = "paused" }, "resume", T("설치 전과 같이 일시 중지"), "upgrade from paused", "10:00");
        Expect(installed with { BeforeInstall = "timed" }, "resume", T("시간제 중지 → 직접 재개할 때까지 중지"), "upgrade from timed pause", "10:00");
        var sync = At(9, ActionKind.SyncTime, 30);
        var display = At(11, ActionKind.MonitorOff);
        Expect(Make([notice, display], agent: false), "tray", T("다음 알림을 표시할 수 없습니다"), "missing tray before a notice", "10:00 Lobby 10");
        Expect(Make([display], agent: false), "tray", T("다음 예약을 실행할 수 없습니다"), "missing tray before a display run", "11:00");
        Expect(Make([sync, notice], agent: false), "tray", T("트레이를 시작하세요"), "an unattended run first", "10:00");
        Expect(Make([sync, At(18, ActionKind.Shutdown)], agent: false), null, null, "unattended work without a tray");
        Expect(Make([display], agent: false, verified: [device]), null, null, "a verified unattended display");
        Expect(Make([notice with { Trigger = Trigger.Hotkey, Hotkey = "Ctrl.Alt.M" }], agent: false), "tray", T("트레이를 시작하세요"), "a hotkey");
        Expect(Make([notice], locked: true), "locked", null, "a locked PC with a connected tray", "10:00");
        Expect(Make([notice], agent: false, locked: true), "tray", null, "a missing tray with an old lock flag");
        Expect(Make([notice with { Start = notice.Start.AddDays(3) }], locked: true), null, null, "a locked PC with a run days ahead");
        var target = display with { Display = "0123456789ABCDEF" };
        Expect(Make([target]), "screen", null, "an unapproved screen", "11:00");
        if (new Dashboard(Make([target])).Next!.Rule != target.Id) throw new Exception("Screen step does not name its schedule");

        // An overdue pause names its cause and never shows the passed end as if it were still ahead.
        var until = now.AddMinutes(-5);
        foreach (var (reason, agent) in new[] { ("tray-confirmation", false), ("tray-confirmation", true), ("cancel-unconfirmed", true),
            ("task-scheduler", true), ("pending", true) })
        {
            var running = Make([notice], agent);
            var view = new Dashboard(running with { ResumeHoldReason = reason, Data = running.Data with { Paused = true, Until = until } });
            if (!view.HoldLabel.StartsWith(T("자동 재개 보류"), StringComparison.Ordinal) || view.HoldLabel.Contains("08:55") || view.HoldDetail.Length == 0)
                throw new Exception($"Overdue pause {reason}: {view.HoldLabel} / {view.HoldDetail}");
            if (!korean && Hangul(view.HoldLabel + view.HoldDetail)) throw new Exception("Untranslated hold: " + view.HoldLabel + view.HoldDetail);
            if ((view.Next?.Key == "tray") == agent) throw new Exception("Wrong step for hold " + reason);
        }
        var timed = Make([notice]);
        if (new Dashboard(timed with { Data = timed.Data with { Paused = true, Until = now.AddMinutes(5) } }).HoldLabel.Length > 0)
            throw new Exception("A running timed pause shows a hold");

        Entry Done(DateTimeOffset at) => new(at, at, notice.Id, ActionKind.Notice, Outcome.Success, "", true, false);
        var midnight = new DateTimeOffset(now.LocalDateTime.Date);
        var recent = new Dashboard(Make([notice], history: [Done(midnight), Done(midnight.AddMinutes(-1)), Done(now.AddDays(-3))])).Recent;
        if (recent[0].Day != "" || recent[1].Day != T("어제") || recent[2].Day != Ui.Local(now.AddDays(-3), "MM.dd (ddd)"))
            throw new Exception("Recent run dates: " + string.Join(" | ", recent.Select(r => r.Day)));
        foreach (int count in new[] { 5, 6, 7 })
        {
            var view = new Dashboard(Make([.. Enumerable.Range(0, count).Select(i => At(10 + i, ActionKind.Notice))]));
            if (view.Today.Length != 5 || view.MoreToday != count - 5) throw new Exception($"{count} runs today: {view.Today.Length} + {view.MoreToday}");
        }
        Console.WriteLine("PASS next steps for tray, lock and approval, overdue pause causes, older run dates and further runs");
    }

    static IEnumerable<TextBlock> TextBlocks(DependencyObject parent)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is TextBlock text) yield return text;
            foreach (var deep in TextBlocks(child)) yield return deep;
        }
    }

    /// <summary>The day of an older run fits on one line at both narrow widths. A run from today reserves no space for it.</summary>
    static void CheckRecentDay(MainWindow w)
    {
        var before = w.Recent.ItemsSource;
        double width = w.Width;
        string day = korean ? "12.29 (수)" : "Wed, Dec 29";
        try
        {
            foreach (double size in new[] { 560.0, 760.0 })
            {
                w.Width = size;
                w.Recent.ItemsSource = new[] { new ShortRow("09:00:00", "A", "B", "C", day), new ShortRow("09:00:00", "A", "B", "C") };
                w.UpdateLayout();
                var older = TextBlocks(w.Recent.ItemContainerGenerator.ContainerFromIndex(0)).Single(t => t.Text == day);
                if (!older.IsVisible || older.ActualHeight > 24) throw new Exception($"Older run date is hidden or wrapped at {size}");
                if (TextBlocks(w.Recent.ItemContainerGenerator.ContainerFromIndex(1)).Any(t => t.Text.Length == 0 && t.IsVisible))
                    throw new Exception("A run from today reserves space for a date");
            }
        }
        finally { w.Recent.ItemsSource = before; w.Width = width; w.UpdateLayout(); }
    }

    /// <summary>The pause dialog lists what each length leaves out. It is only rendered and never confirmed.</summary>
    static void CheckPausePreview(MainWindow w, Snapshot sandbox)
    {
        var now = new DateTimeOffset(new DateTime(2028, 1, 10, 23, 10, 0, DateTimeKind.Local));
        Schedule At(int hour, int minute, ActionKind action) => new() { Start = DateOnly.FromDateTime(now.LocalDateTime), Time = new(hour, minute),
            Enabled = true, Action = action, Name = korean ? "안내 화면" : "Lobby display" };
        Schedule[] rules = [At(23, 30, ActionKind.MonitorOff), At(0, 0, ActionKind.MonitorOn), At(7, 10, ActionKind.MonitorOn), At(8, 0, ActionKind.Notice),
            At(1, 0, ActionKind.MonitorOff) with { Trigger = Trigger.Hotkey, Hotkey = "Ctrl.Alt.M" }];
        var view = sandbox with { Now = now, Started = now.AddDays(-1), Diagnostics = null,
            Data = sandbox.Data with { Paused = false, Until = null, Settings = new Preferences(), Rules = rules } };
        var moment = now;
        var picker = new PausePicker(view, () => moment);
        if (picker.Length.SelectedIndex != 0 || picker.Confirmed() != null || picker.Preview is not { Runs.Length: 4, Conditional: 1 } ||
            !picker.Text.Contains(T("외 {0}건", 1))) throw new Exception("Open-ended pause preview: " + picker.Text);
        picker.Length.SelectedIndex = 2;
        // Midnight belongs to the pause because the service resumes after it.
        if (picker.Preview.Runs.Length != 2 || picker.Confirmed() != new DateTimeOffset(now.LocalDateTime.Date.AddDays(1)))
            throw new Exception("Pause until the end of today: " + picker.Text);
        picker.Length.SelectedIndex = 1;
        if (picker.Preview.Runs.Length != 2 || picker.Confirmed() != now.AddHours(1)) throw new Exception("One-hour pause preview: " + picker.Text);
        // A dialog left open past the listed end still pauses for the chosen length.
        moment = now.AddHours(2);
        if (picker.Confirmed() != moment.AddHours(1)) throw new Exception("A stale pause end would be refused by the service");
        moment = now;
        var dialog = Dialogs.Create(w, T("모두 일시 중지"), T("예약, 전원 작업, 단축키와 반복 입력을 중지합니다.\n이미 전달된 요청은 취소하지 못할 수 있습니다."),
            T("중지"), T("돌아가기"), DialogTone.Question, picker, 510);
        InspectWorkday(dialog, "pause", () => picker.Preview.Runs.Length == 2);
        var until = now.AddMinutes(15);
        var editing = new PausePicker(view with { Data = view.Data with { Paused = true, Until = until } }, () => moment);
        var change = editing.CreateDialog(w);
        moment = now.AddMinutes(2);
        if (editing.Confirmed() != until.AddHours(1) || editing.ActionLabel != T("중지 기간 변경"))
            throw new Exception("Extension must start from the existing resume time");
        InspectWorkday(change, "extend-pause", () => editing.Preview.Runs.Length == 2);
        editing.Length.SelectedIndex = editing.Length.Items.Count - 1;
        if (editing.Confirmed() != null || editing.ActionLabel != T("자동 재개 취소") ||
            System.Windows.Automation.AutomationProperties.GetName(change.PrimaryButton) != T("자동 재개 취소") ||
            change.CancelButton?.IsCancel != true)
            throw new Exception("Automatic resume cancellation must differ from closing the dialog");
    }

    /// <summary>Browsing languages saves nothing and rebuilds nothing. Apply is never pressed here because it writes the user's preference.</summary>
    static void CheckLanguageChoice(MainWindow w)
    {
        int current = w.LanguageBox.SelectedIndex, windows = Application.Current.Windows.Count;
        string language = I18n.Language;
        double width = w.Width;
        if (w.ApplyLanguage.Visibility == Visibility.Visible) throw new Exception("Apply shown for the current language");
        try
        {
            for (int i = 0; i < w.LanguageBox.Items.Count; i++)
            {
                w.LanguageBox.SelectedIndex = i;
                bool offered = w.ApplyLanguage.Visibility == Visibility.Visible;
                if (offered != (i != current)) throw new Exception("Apply does not follow the language choice");
            }
            w.LanguageBox.SelectedIndex = current == 1 ? 2 : 1;
            foreach (double size in new[] { 560.0, 760.0 })
            {
                w.Width = size;
                w.UpdateLayout();
                if (!w.ApplyLanguage.IsVisible || !w.ApplyLanguage.Focusable ||
                    w.ApplyLanguage.TranslatePoint(new Point(w.ApplyLanguage.ActualWidth, 0), w.Scroll).X > w.Scroll.ViewportWidth + 0.5)
                    throw new Exception($"Apply is hidden or clipped at {size}");
            }
            if (I18n.Language != language || Application.Current.Windows.Count != windows || !w.IsVisible)
                throw new Exception("Browsing languages changed the language or reopened the window");
        }
        finally { w.Width = width; w.LanguageBox.SelectedIndex = current; w.UpdateLayout(); }
        Console.WriteLine("PASS language list browsing saves nothing and offers Apply only for another language");
    }
}
