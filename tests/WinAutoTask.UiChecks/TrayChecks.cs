using System.IO;
using System.Windows;
using System.Windows.Controls;
using WinAutoTask.Core;
using WinAutoTask.Desktop;
using WinAutoTask.Windows;
using static WinAutoTask.Core.I18n;

namespace WinAutoTask.UiChecks;

partial class Program
{
    // Injected replies only. Lock throttling must not hold up an explicit request from the tray.
    static async Task CheckTimedTray(MainWindow w, Snapshot installed, Action<Snapshot> supply, List<Request> sent)
    {
        var timed = installed with { BeforeInstall = null, Data = installed.Data with { Until = installed.Now.AddHours(1) } };
        supply(timed);
        sent.Clear();
        await w.SetSessionLocked(true);
        int asked = 0;
        string message = "";
        Dialogs.Present = dialog =>
        {
            if (dialog.Title != T("자동 재개 취소") || dialog.CancelButton?.IsCancel != true ||
                System.Windows.Automation.AutomationProperties.GetName(dialog.PrimaryButton) != T("직접 재개할 때까지 중지"))
                throw new Exception("The timed pause has no safe way to keep or cancel the timer");
            message = MessageOf(dialog);
            return ++asked == 2;
        };
        w.NavigateTo(4);
        await Until(() => asked == 1, 3000, "Timed pause was treated as an open-ended pause");
        if (!message.Contains(T("오늘 {0}", "18:30")) || !korean && Hangul(message) || sent.Count != 0 || !w.KeepPaused.IsVisible)
            throw new Exception("Cancelling must keep the existing deadline: " + message);
        w.NavigateTo(4);
        await Until(() => asked == 2 && !w.KeepPaused.IsVisible, 3000, "The timer was not cancelled");
        if (sent is not [{ Op: Operation.Pause, Until: null }]) throw new Exception("Tray pause must never resume");
        var overdue = timed with { Now = timed.Now.AddHours(2), ResumeHoldReason = Readiness.SchedulerHold };
        if (new Dashboard(overdue).TimedPauseNotice.Contains("18:30")) throw new Exception("An expired pause promises a past time");
    }

    /// <summary>Interruptions seen by the window, the first-time duplicate warning and the split between an unknown panel and a fault.</summary>
    static void CheckLinkAndLegacy()
    {
        var now = new DateTimeOffset(new DateTime(2028, 1, 10, 9, 0, 0, DateTimeKind.Local));
        var link = new LinkHistory(() => now);
        link.Failed();
        if (link.Outages.Count != 0) throw new Exception("A slow start was recorded as an interruption");
        string none = link.Details;
        link.Answered();
        now = now.AddSeconds(3); link.Failed();
        now = now.AddSeconds(3); link.Failed();
        if (link.Outages.Count != 1 || !link.Down || link.Summary.Length != 0 || link.Details == none) throw new Exception("One interruption must be one record");
        string down = link.Details;
        now = now.AddSeconds(9); link.Answered();
        if (link.Down || !link.Summary.Contains(T("{0}초", 12)) || !link.Details.Contains("09:00:03") || !link.Details.Contains("09:00:15"))
            throw new Exception("Recovery is missing: " + link.Summary + " / " + link.Details);
        if (!korean && Hangul(none + down + link.Summary + link.Details)) throw new Exception("Untranslated connection text");
        now = now.AddMinutes(-5);
        if (link.Summary.Length != 0) throw new Exception("A clock change shows a recovery from the future");
        now = now.AddMinutes(20);
        if (link.Summary.Length != 0 || link.Outages.Count != 1) throw new Exception("An old recovery stays on Home or left the diagnostics");
        for (int i = 0; i < 4; i++) { link.Failed(); link.Answered(); }
        if (link.Outages.Count != LinkHistory.Kept) throw new Exception("Connection history is not bounded");

        string file = Path.Combine(output, Guid.NewGuid().ToString("N"), "legacy");
        try
        {
            bool running = false;
            var notice = new LegacyNotice(() => running, file);
            if (notice.Check()) throw new Exception("Duplicate warning without the original program");
            running = true;
            if (!notice.Check() || notice.Done) throw new Exception("Missing duplicate warning");
            if (!notice.Acknowledge() || notice.Check() || new LegacyNotice(() => true, file).Check()) throw new Exception("Duplicate warning came back");
            if (new LegacyNotice(() => throw new InvalidOperationException(), file + "2").Check()) throw new Exception("An unreadable process list warned");
        }
        finally { if (Directory.Exists(Path.GetDirectoryName(file))) Directory.Delete(Path.GetDirectoryName(file)!, true); }

        Entry Run(Outcome status, string reason, bool sent = true) => new(now, now, Guid.NewGuid(), ActionKind.MonitorOff, status, T(reason), sent, false);
        Snapshot View(params Entry[] runs) => new(new State(), now.AddDays(-2), now, false, true, true, [], runs, "", 0, null);
        var normal = Run(Outcome.Unconfirmed, AgentMessages.Panel);
        var late = Run(Outcome.Unconfirmed, AgentMessages.PanelTimeout);
        var failed = Run(Outcome.Failed, AgentMessages.PanelFailed);
        var rows = new Dashboard(View(normal, late, failed)).Recent;
        if (rows[0].Status != T("화면 상태 미확인") || rows[1].Status != T("결과 미확인") || rows[2].Status != failed.Result ||
            rows[0].Fault || rows[1].Fault || !rows[2].Fault) throw new Exception("Unknown panel and faults look the same: " + string.Join(" | ", rows.Select(r => r.Status)));
        if (!new Dashboard(View(normal, late, failed)).ScreenNote.Contains('1') || new Dashboard(View(late, failed)).ScreenNote.Length != 0 ||
            new Dashboard(View(normal with { At = now.AddDays(-2) })).ScreenNote.Length != 0 ||
            !new Dashboard(View([.. Enumerable.Repeat(normal, 50)])).ScreenNote.Contains("50+")) throw new Exception("Wrong count of display requests");
        Console.WriteLine("PASS connection interruptions, first-time duplicate warning and unknown panel separate from faults");
    }

    /// <summary>
    /// Tray requests against an open editor: announced at once, one confirmation after closing, input kept, repeated clicks,
    /// state changes from outside and no resume from a pause request. Confirmations are cancelled, so nothing is resumed here.
    /// </summary>
    static async Task CheckTrayRequests(MainWindow w, Func<Request, Task<Response>> send)
    {
        async Task<Snapshot> Read() => (await send(new(Operation.Read))).View!;
        async Task Set(bool pause)
        {
            var s = await Read();
            if (s.Data.Paused != pause) await send(new(pause ? Operation.Pause : Operation.Resume) { Version = s.Data.Version });
        }
        async Task Shown(bool paused) => await Until(() => w.Pause.IsEnabled &&
            w.Pause.Content as string == (paused ? T("자동화 재개") : T("모두 일시 중지")), 8000, "Window did not show the new state");
        const string typed = "Unsaved input";
        Editor Open(State state)
        {
            var editor = new Editor(null, state, true) { Owner = w, WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -20000, Top = -20000, ShowActivated = false, ShowInTaskbar = false };
            editor.Show();
            editor.RuleName.Text = typed;
            return editor;
        }
        var start = await Read();
        var asked = new List<string>();
        Editor? open = null;
        bool discard = true;
        CheckPauseReports();
        try
        {
            w.Width = 1000;
            await send(new(Operation.Pause) { Version = start.Data.Version });
            await send(new(Operation.Save) { Version = (await Read()).Data.Version, Rules = [new() { Enabled = true, Name = korean ? "안내" : "Notice",
                Action = ActionKind.Notice, Value = "Demo", Start = DateOnly.FromDateTime(DateTime.Today.AddDays(3)) }] });
            await Set(false);
            await Shown(false);
            // The editor protects changed input with its own question. Every other dialog is counted and cancelled.
            Dialogs.Present = dialog =>
            {
                if (dialog.Title == T("편집 취소")) return discard;
                asked.Add(dialog.Title);
                return false;
            };

            // Three clicks while editing. One request waits, the editor says so and nothing is asked or changed yet.
            open = Open((await Read()).Data);
            int rows = ((Grid)((Border)open.Content).Child).RowDefinitions.Count;
            for (int i = 0; i < 3; i++) w.NavigateTo(4);
            string text = WaitingStrip.Find(open)?.Text ?? "";
            if (w.Waiting != TrayIntent.Pause || !text.StartsWith(T("아직 중지되지 않았습니다."), StringComparison.Ordinal) || w.StateLineText != text)
                throw new Exception("The waiting pause is not announced: " + text + " / " + w.StateLineText);
            if (WaitingStrip.Find(open)?.Offer?.Content as string != T("지금 모두 중지")) throw new Exception("The waiting pause cannot be sent from the editor");
            CheckLanguage(open, "waiting pause");
            Capture(open, "waiting-pause");
            await Task.Delay(700);
            if (asked.Count != 0 || (await Read()).Data.Paused) throw new Exception("A waiting pause acted behind the editor");
            if (open.RuleName.Text != typed || open.Save.TranslatePoint(new Point(0, open.Save.ActualHeight), open).Y > open.ActualHeight + 1)
                throw new Exception("The notice changed the input or pushed the buttons out");
            discard = false;
            open.Close();
            await Task.Delay(700);
            if (!open.IsVisible || open.RuleName.Text != typed || w.Waiting != TrayIntent.Pause || asked.Count != 0)
                throw new Exception("Keeping the editor open lost the input or the waiting request");
            discard = true;
            open.Close();
            await Until(() => asked.Count > 0, 5000, "The pause request was lost when the editor closed");
            await Task.Delay(900);
            if (asked is not [var title] || title != T("모두 일시 중지") || w.Waiting != null || (await Read()).Data.Paused)
                throw new Exception("Expected one pause confirmation: " + string.Join(" | ", asked));

            // Paused from outside while the editor is open. The request is settled and never becomes a resume.
            asked.Clear();
            open = Open((await Read()).Data);
            w.NavigateTo(4);
            await Set(true);
            await Until(() => w.Waiting == null, 8000, "A settled request keeps waiting");
            if (WaitingStrip.Find(open) != null || ((Grid)((Border)open.Content).Child).RowDefinitions.Count != rows || open.RuleName.Text != typed)
                throw new Exception("The notice was not removed cleanly");
            open.Close();
            await Task.Delay(900);
            if (asked.Count != 0 || !(await Read()).Data.Paused) throw new Exception("A pause request turned into " + string.Join(" | ", asked));

            // The tray still showed the running state. The pause request must not offer a resume.
            await Shown(true);
            w.NavigateTo(4);
            await Until(() => w.EventNote.IsVisible, 5000, "No answer for a pause that is already in place");
            if (asked.Count != 0 || w.EventNoteText.Text != T("중지 중 · 직접 재개할 때까지")) throw new Exception("A pause request offered a resume");
            CheckLanguage(w, "tray note");

            // Resume asks once, then the latest of two different requests wins.
            w.NavigateTo(6);
            await Until(() => asked.Count > 0, 5000, "Resume request ignored");
            await Task.Delay(600);
            if (asked is not [var resume] || resume != T("자동화 재개") || !(await Read()).Data.Paused) throw new Exception("Expected one resume confirmation");
            asked.Clear();
            open = Open((await Read()).Data);
            w.NavigateTo(4);
            w.NavigateTo(6);
            if (w.Waiting != TrayIntent.Resume || WaitingStrip.Find(open)?.Text.StartsWith(T("아직 중지되지 않았습니다."), StringComparison.Ordinal) != false)
                throw new Exception("The latest request does not replace the earlier one");
            if (WaitingStrip.Find(open)?.Offer != null) throw new Exception("A waiting resume must not offer an immediate action");
            await Set(false);
            await Until(() => w.Waiting == null, 8000, "Resume kept waiting after an outside resume");
            open.Close();
            await Task.Delay(700);
            if (asked.Count != 0) throw new Exception("An outside resume still asked");
            w.NavigateTo(6);
            await Until(() => w.EventNoteText.Text == T("자동화가 일시 중지되어 있지 않습니다.") && w.EventNote.IsVisible, 5000, "No answer for a needless resume");
            if (asked.Count != 0 || (await Read()).Data.Paused) throw new Exception("A resume request offered a pause");

            await CheckPauseNow(w, send, asked, Open);
            await CheckPauseSurvives(w, send, asked);

            // Duplicate automation card. The acknowledgement goes to a file of this check only.
            string file = Path.Combine(output, Guid.NewGuid().ToString("N"));
            var own = w.Legacy;
            try
            {
                w.Legacy = new LegacyNotice(() => true, file);
                w.ShowLegacy(true);
                foreach (double width in new[] { 560.0, 1000.0 })
                {
                    w.Width = width;
                    w.UpdateLayout();
                    if (!w.LegacyConfirm.IsVisible || w.LegacyConfirm.TranslatePoint(new Point(w.LegacyConfirm.ActualWidth, 0), w.Scroll).X > w.Scroll.ViewportWidth + 0.5)
                        throw new Exception("Duplicate warning is clipped at " + width);
                }
                CheckLanguage(w, "duplicate warning");
                Capture(w, "legacy");
                Press(w, "LegacyConfirm");
                if (w.LegacyCard.IsVisible || !File.Exists(file)) throw new Exception("Duplicate warning was not acknowledged");
            }
            finally { w.Legacy = own; File.Delete(file); }
            Console.WriteLine("PASS tray requests: announced in the editor, one confirmation, input kept, outside changes, pause never resumes, latest wins");
        }
        finally
        {
            discard = true;
            if (open is { IsVisible: true }) open.Close();
            Dialogs.Present = null;
            await Set(true);
            await send(new(Operation.Save) { Version = (await Read()).Data.Version, Rules = start.Data.Rules });
            await Shown(true);
        }
    }

    /// <summary>
    /// Closing the window never drops a waiting pause, and a confirmed pause is either sent or reported as not sent.
    /// Starts and ends with automation running.
    /// </summary>
    static async Task CheckPauseSurvives(MainWindow w, Func<Request, Task<Response>> send, List<string> asked)
    {
        async Task<Snapshot> Read() => (await send(new(Operation.Read))).View!;
        var before = Dialogs.Present;
        string pauseTitle = T("모두 일시 중지"), message = "";
        async Task Asked(string where)
        {
            await Until(() => asked.Count > 0, 6000, "The pause was lost " + where);
            await Task.Delay(700);
            if (!w.IsVisible || asked is not [var one] || one != pauseTitle || w.Waiting != null || (await Read()).Data.Paused)
                throw new Exception($"Expected an open window and one confirmation {where}: " + string.Join(" | ", asked));
            asked.Clear();
        }
        try
        {
            // The close box while a pause waits.
            asked.Clear();
            w.NavigateTo(4);
            w.Close();
            await Asked("after the close box");

            // The pause arrives while the window asks about unsaved settings, and the user picks Don't save.
            ((RadioButton)w.NavBar.Children[3]).IsChecked = true;
            await Until(() => w.Prefs.IsEnabled && !w.SettingsDirty, 7000, "Settings page did not open clean");
            Press(w.RecoverMonitor);
            if (!w.SettingsDirty) throw new Exception("No draft to discard");
            bool drafted = false;
            Dialogs.Present = dialog =>
            {
                if (dialog.Title != T("저장하지 않은 설정")) return before!(dialog);
                drafted = true;
                w.NavigateTo(4);
                var drop = ((Panel)dialog.PrimaryButton.Parent).Children.OfType<Button>().Single(b =>
                    System.Windows.Automation.AutomationProperties.GetName(b) == T("저장 안 함"));
                drop.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent, drop));
                return false;
            };
            w.Close();
            await Until(() => drafted, 3000, "Did not show the settings draft question");
            await Asked("after Don't save");
            if (!drafted || w.SettingsDirty) throw new Exception("The settings draft was not discarded");

            // Reads fail while the confirmation is open and the user accepts.
            async Task Accept(Action inside, bool paused, string part, string where)
            {
                message = "";
                bool confirmed = false;
                Dialogs.Present = dialog =>
                {
                    if (dialog.Title == pauseTitle) { inside(); return confirmed = true; }
                    message = MessageOf(dialog);
                    return true;
                };
                w.NavigateTo(4);
                await Until(() => confirmed && (paused ? w.StateLineText.Length > 0 && w.Connected : message.Length > 0), 9000, "No result " + where);
                w.ReadService = null;
                await Task.Delay(300);
                // Without a connection nothing says whether automation is paused.
                if ((await Read()).Data.Paused != paused || part.Length > 0 != message.Contains(T("중지 여부를 확인할 수 없습니다.")) || !message.Contains(part) ||
                    !korean && Hangul(message)) throw new Exception($"Wrong result {where}: {message}");
                await Until(() => w.Connected && w.Pause.IsEnabled, 8000, "Window did not reconnect " + where);
            }
            void Fail()
            {
                w.ReadService = _ => Task.FromException<Response>(new TimeoutException());
                PumpUntil(() => !w.Connected, "The failed read was not noticed");
            }
            async Task Resume()
            {
                await send(new(Operation.Resume) { Version = (await Read()).Data.Version });
                await Until(() => w.Pause.IsEnabled && w.Pause.Content as string == pauseTitle, 8000, "Automation did not return to the running state");
            }
            static void EditOutside(string value) => Outside(s => new(Operation.Save) { Rules = [s.Rules[0] with { Value = value }] });
            await Accept(Fail, false, T("중지 요청을 보내지 않았습니다. 서비스 연결과 운영자 권한을 확인한 뒤 다시 시도하세요."), "while the service stays unavailable");
            // A pause without an end is sent whatever changed meanwhile.
            await Accept(() => EditOutside("Changed"), true, "", "after an outside edit");
            if ((await Read()).Data is not { Until: null, Rules: [{ Value: "Changed" }] }) throw new Exception("The pause replaced the outside edit or got an end");
            await Resume();

            // A timed pause resumes by itself, so it is shown again with the new state and the same length.
            async Task<int> Timed(Action inside, string where)
            {
                int shown = 0;
                message = "";
                Dialogs.Present = dialog =>
                {
                    message = MessageOf(dialog);
                    if (dialog.Input is not PausePicker picker) return true;
                    if (++shown == 1) { picker.Length.SelectedIndex = 1; inside(); }
                    else if (picker.SelectedLabel != T("1시간")) throw new Exception("The chosen length was lost " + where);
                    return true;
                };
                w.NavigateTo(4);
                await Until(() => shown > 0 && w.Pause.IsEnabled && w.Pause.Content as string == T("자동화 재개"), 9000, "No timed pause " + where);
                await Task.Delay(300);
                return shown;
            }
            if (await Timed(() => EditOutside("Again"), "after an outside edit") != 2 || (await Read()).Data.Until == null ||
                !message.StartsWith(T("확인하는 동안 설정이나 상태가 바뀌었습니다. 새 종료 시각과 건너뛸 예약을 다시 확인하세요."), StringComparison.Ordinal))
                throw new Exception("A changed timed pause was not shown again: " + message);

            // Changing the end while someone else extends it. The same length is shown again and counts from the new end.
            var planned = (await Read()).Data.Until!.Value;
            int changes = 0;
            Dialogs.Present = dialog =>
            {
                message = MessageOf(dialog);
                if (dialog.Input is not PausePicker picker) return true;
                if (++changes == 1)
                {
                    picker.Select(T("1시간 연장"));
                    Outside(_ => new(Operation.Pause) { Until = planned.AddHours(1) });
                }
                else if (picker.SelectedLabel != T("1시간 연장")) throw new Exception("The chosen length was lost while changing a pause");
                return true;
            };
            await Until(() => w.ChangePause.IsVisible && w.ChangePause.IsEnabled, 8000, "The timed pause cannot be changed");
            Press(w, "ChangePause");
            await Until(() => changes == 2 && w.Pause.IsEnabled, 9000, "The changed pause was not shown again");
            await Task.Delay(500);
            if ((await Read()).Data.Until != planned.AddHours(2)) throw new Exception("The extension does not count from the new end: " + message);
            await Resume();
            if (await Timed(() => Outside(_ => new(Operation.Pause)), "after an outside pause") != 1 || (await Read()).Data.Until != null ||
                message != T("확인하는 동안 다른 곳에서 중지 상태를 바꿨습니다. 기존 중지를 그대로 두었습니다."))
                throw new Exception("A timed pause shortened another one: " + message);
            await Resume();
            await Accept(() => { Fail(); w.ReadService = null; }, true, "", "after the service came back");
            await Resume();
            asked.Clear();
            Console.WriteLine("PASS a waiting pause survives closing and Don't save, and a confirmed pause is sent or reported");
        }
        finally { w.ReadService = null; Dialogs.Present = before; }
    }

    /// <summary>The largest list builds only the cards near the visible part, keeps order and focus, and gives the rest back.</summary>
    static async Task CheckManyCards(MainWindow w, Func<Request, Task<Response>> send)
    {
        async Task<Snapshot> Read() => (await send(new(Operation.Read))).View!;
        const int count = 256;
        var start = await Read();
        // This stress loop deliberately occupies the dispatcher. The isolated test
        // service exits after 12 s without a client, so send health reads off-thread.
        using var pulse = new PeriodicTimer(TimeSpan.FromSeconds(4));
        var alive = Task.Run(async () =>
        {
            while (await pulse.WaitForNextTickAsync())
            {
                var reply = await Transport.Call(new(Operation.Health), demo: true);
                if (reply.Error != null) throw new Exception("Sandbox health check failed");
            }
        });
        var rules = Enumerable.Range(0, count).Select(i => new Schedule { Name = $"{(korean ? "예약" : "Schedule")} {i + 1}", Action = ActionKind.Notice,
            Value = "Demo", Time = new(i * 5 / 60, i * 5 % 60), Enabled = true }).ToArray();
        try
        {
            w.Width = 1100;
            await send(new(Operation.Save) { Version = start.Data.Version, Rules = rules });
            ((RadioButton)w.NavBar.Children[1]).IsChecked = true;
            w.CardsMode.IsChecked = true;
            await Until(() => w.RuleCards.Items.Count == count, 9000, "Cards did not load");
            await Task.Delay(300);
            w.UpdateLayout();
            var panel = Child<CardPanel>(w.RuleCards) ?? throw new Exception("Card panel missing");
            void Settle() { for (int i = 0; i < 4; i++) { w.UpdateLayout(); w.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Loaded); } }
            void Check(string where)
            {
                Settle();
                if (panel.Built is 0 or > 48) throw new Exception($"{panel.Built} cards built {where}");
                int columns = Math.Clamp((int)(panel.ActualWidth / 348), 1, 4);
                double bottom = 0, top = double.MaxValue;
                for (int i = 0; i < count; i++)
                {
                    if (w.RuleCards.ItemContainerGenerator.ContainerFromIndex(i) is not FrameworkElement card) continue;
                    var at = card.TranslatePoint(new Point(), panel);
                    if (((RuleRow)w.RuleCards.Items[i]).Rule.Id != rules[i].Id || Math.Abs(at.X - i % columns * card.ActualWidth) > 2 ||
                        Math.Abs(at.Y - i / columns * card.ActualHeight) > 2) throw new Exception($"Card {i} is out of place {where}: {at}");
                    double y = card.TranslatePoint(new Point(), w.Scroll).Y;
                    if (y + card.ActualHeight > 0 && y < w.Scroll.ViewportHeight) { top = Math.Min(top, y); bottom = Math.Max(bottom, y + card.ActualHeight); }
                }
                double end = panel.TranslatePoint(new Point(0, panel.ActualHeight), w.Scroll).Y, begin = panel.TranslatePoint(new Point(), w.Scroll).Y;
                if (top > Math.Max(0, begin) + 2 || bottom < Math.Min(w.Scroll.ViewportHeight, end) - 2) throw new Exception($"Empty space between cards {where}: {top} to {bottom}");
            }
            Check("at the top");
            Capture(w, "cards-256");
            foreach (double part in new[] { .37, 1, .62, 0 })
            {
                w.Scroll.ScrollToVerticalOffset(w.Scroll.ScrollableHeight * part);
                Check("at " + part);
            }
            foreach (double width in new[] { 560.0, 1400.0, 1100.0 }) { w.Width = width; Check("at width " + width); }
            panel.BringIndexIntoViewPublic(count - 1);
            Check("after revealing the last card");
            if (w.RuleCards.ItemContainerGenerator.ContainerFromIndex(count - 1) is not FrameworkElement last ||
                last.TranslatePoint(new Point(), w.Scroll).Y is var lastTop && (lastTop < -1 || lastTop + last.ActualHeight > w.Scroll.ViewportHeight + 40))
                throw new Exception("The last card was not revealed");
            // A switch on a card that was built later works like the first ones and moves nothing.
            AccessibleToggle(Child<ScheduleSwitch>(CardFor(w.RuleCards, rules[^1].Id))!);
            await Until(() => w.RuleCards.Tag is true && !((RuleRow)w.RuleCards.Items[count - 1]).Rule.Enabled, 9000, "Late card switch did not save");
            Check("after a save");
            w.Search.Text = rules[200].Name;
            Settle();
            if (w.RuleCards.Items.Count != 1 || panel.Built != 1) throw new Exception("Filtered cards were not rebuilt");
            w.Search.Clear();
            Check("after a filter");

            GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
            long before = GC.GetTotalMemory(true);
            var clock = System.Diagnostics.Stopwatch.StartNew();
            double slowest = 0;
            for (int i = 0; i < 20; i++)
            {
                double from = clock.Elapsed.TotalMilliseconds;
                (i % 2 == 0 ? w.Timeline : w.CardsMode).IsChecked = true;
                Settle();
                slowest = Math.Max(slowest, clock.Elapsed.TotalMilliseconds - from);
            }
            double average = clock.Elapsed.TotalMilliseconds / 20;
            Check("after 20 view changes");
            GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
            double grown = (GC.GetTotalMemory(true) - before) / 1048576.0;
            if (grown > 24) throw new Exception($"View changes kept {grown:F1} MiB");
            Console.WriteLine($"PASS {count} cards: {panel.Built} built, order, reflow, late switch, filter. 20 view changes average {average:F0} ms, slowest {slowest:F0} ms, kept {grown:F1} MiB");
        }
        finally
        {
            pulse.Dispose();
            await alive;
            w.Search.Clear();
            w.CardsMode.IsChecked = true;
            w.Width = 1100;
            await send(new(Operation.Save) { Version = (await Read()).Data.Version, Rules = start.Data.Rules });
            await Until(() => w.RuleCards.Items.Count == start.Data.Rules.Length, 9000, "Cards of this check stayed");
            ((RadioButton)w.NavBar.Children[0]).IsChecked = true;
        }
    }
}
