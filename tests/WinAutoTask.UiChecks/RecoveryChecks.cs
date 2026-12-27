using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using WinAutoTask.Core;
using WinAutoTask.Desktop;
using static WinAutoTask.Core.I18n;
using Trigger = WinAutoTask.Core.Trigger;

namespace WinAutoTask.UiChecks;

partial class Program
{
    static void CheckRecoveryForecast()
    {
        var now = new DateTimeOffset(new DateTime(2028, 1, 10, 7, 50, 0, DateTimeKind.Local));
        var day = DateOnly.FromDateTime(now.LocalDateTime);
        var on = new Schedule { Enabled = true, Action = ActionKind.MonitorOn, Time = new(8, 0), Start = day };
        var off = on with { Id = Guid.NewGuid(), Time = new(8, 1), Action = ActionKind.MonitorOff };
        var state = new State { Paused = true, Until = now.AddMinutes(10), Rules = [on, off] };
        var view = new Snapshot(state, now, now, false, true, true, [], [], "", 0, null);
        var model = new Dashboard(view);
        var rows = model.Filter("", 0, false);
        var timeline = model.Filter("", 0, true);
        string tomorrow = T("내일 {0}", "08:00");
        if (model.First is not { } first || first.Rule != off || rows[1].Date != first.Due ||
            rows[0].Date != now.AddDays(1).AddMinutes(10) || !rows[1].NextOn.Contains(tomorrow) ||
            !rows[1].CardName.Contains(tomorrow) || !model.DisplayOnNote(first).Contains(tomorrow) ||
            timeline[0].Status != T("건너뜀 예정") || timeline[1].NextOn != rows[1].NextOn ||
            model.Today[0].Status != timeline[0].Status || !model.Today[1].Detail.Contains(tomorrow))
            throw new Exception("Home, cards and timeline disagree at the exact pause cutoff");
        var delayed = new Dashboard(view with { Data = state with { Settings = new(StartWait: 660) } });
        if (delayed.First?.Due != first.Due || delayed.Filter("", 0, false)[1].Date != first.Due ||
            delayed.Today[1].Status != T("재개 후 예정")) throw new Exception("Excluded the exact startup boundary");
        var unknown = new Dashboard(view with { ClaimedSlots = [new(on.Id, [], true)] });
        if (unknown.Filter("", 0, false)[1].NextOn != T("자동 켜기 시각 미확인") ||
            !unknown.DisplayOnNote(first).Contains(T("자동 켜기 시각 미확인"))) throw new Exception("Incomplete forecast is definitive");
        var panel = on with { Display = "0123456789ABCDEF" };
        var isolated = new Dashboard(view with { Data = state with { Rules = [off, panel] } });
        if (isolated.Filter("", 0, false)[1].NextOn != T("다음 자동 켜기 없음")) throw new Exception("Borrowed a different panel's on slot");
        var once = on with { Trigger = Trigger.Once };
        var missed = new Dashboard(view with { Data = state with { Rules = [once] } });
        if (missed.First != null || missed.Filter("", 0, false).Single().Date != null) throw new Exception("Missed run revived at resume");
        foreach (var (seconds, reason, expected) in new (int, string?, string)[]
        {
            (0, null, Readiness.Checking), (15, null, Readiness.Checking), (16, null, Readiness.PendingHold),
            (0, Readiness.TrayHold, Readiness.TrayHold), (20, Readiness.CancelHold, Readiness.CancelHold),
            (20, Readiness.SchedulerHold, Readiness.SchedulerHold)
        })
        {
            var held = new Dashboard(view with { Now = state.Until!.Value.AddSeconds(seconds), ResumeHoldReason = reason });
            if (held.Hold != expected || held.First != null || held.Timed || held.HoldLabel.Contains(T("직접 재개할 때까지")) ||
                held.Filter("", 0, false).Any(r => r.Date != null || r.NextOn.Length != 0 || r.Next != held.PauseStatus) ||
                held.Today.Single().Status != held.PauseStatus)
                throw new Exception("Overdue pause forecast: " + expected);
        }
        Console.WriteLine("PASS pause, startup, screen and incomplete forecast boundaries");
    }

    static async Task CheckRunReview(MainWindow w, Snapshot view, Func<Snapshot, Task> supply)
    {
        Entry Record(ActionKind kind, string reason, Outcome status = Outcome.Unconfirmed) =>
            new(view.Now, view.Now, Guid.NewGuid(), kind, status, reason, status != Outcome.Skipped, false);
        var canceled = Record(ActionKind.RestartApp, "cancel", Outcome.Skipped) with { Intentional = true };
        var power = canceled with { Kind = ActionKind.Shutdown };
        Entry[] history = [canceled, Record(ActionKind.Keys, "target", Outcome.Skipped), Record(ActionKind.Click, "cancel_pending"),
            Record(ActionKind.RestartApp, "restart_canceled"), Record(ActionKind.Keys, "input_partial"),
            Record(ActionKind.CloseApp, "close_partial"), Record(ActionKind.Launch, "delivery_unknown"), power];
        await supply(view with { History = history, Attention = new(0, 2, 5) });
        var recent = w.Recent.Items.OfType<ShortRow>().ToArray();
        if (!recent[0].Detail.Contains(T("재실행 승인 취소 · 기존 앱 상태 확인")))
            throw new Exception("Partial restart was presented as an intentional skip");
        if (recent[1].Status != T("확인 필요") || !recent[1].Fault ||
            !recent[1].Detail.Contains(T("입력 중단 · 전송 범위 미확인")) || !recent[1].AccessibleName.Contains(T("확인 필요")))
            throw new Exception("Home presented interrupted legacy keys as a safe skip");
        Press(w, "IncidentLink");
        if (w.HistoryFilter.SelectedIndex != 5) throw new Exception("Incident filter was not selected");
        for (int i = 0; i < history.Length; i++)
        {
            w.Log.SelectedIndex = i;
            w.UpdateLayout();
            if (w.Log.SelectedItem is not Entry e || (w.RunAdvice.Text.Length == 0) != (i == history.Length - 1) ||
                i < 3 && RunReview.Delivery(e) != T("대상 전달 미확인") ||
                i == history.Length - 1 && (Dashboard.ResultOf(e) != power.Result || RunReview.Delivery(e) != power.Delivery))
                throw new Exception("Wrong partial action guidance for " + history[i].Reason);
            if (!w.RunAction.IsVisible || w.RunAction.Text != e.Label || w.RunAction.TextWrapping != TextWrapping.Wrap ||
                w.RunAction.TextTrimming != TextTrimming.None)
                throw new Exception("History detail lost the selected action name");
            if (i == 1)
            {
                var result = w.Log.Columns.Single(c => c.SortMemberPath == "Status").GetCellContent(e) as TextBlock;
                if (e.Status != Outcome.Skipped || result?.Text != T("확인 필요") || result.Text != recent[1].Status)
                    throw new Exception("Legacy key result differs between Home and History");
                foreach (var other in new[] { e with { Demo = true }, e with { Reason = T(AgentMessages.Cancel) }, e with { Kind = ActionKind.Click } })
                    if (Dashboard.ResultOf(other) != other.Result || RunReview.Advice(other).Length != 0)
                        throw new Exception("Unrelated skip reclassified as interrupted keys");
            }
            CheckLanguage(w, "run advice");
        }
        w.Log.SelectedIndex = -1;
        w.UpdateLayout();
        if (w.RunAction.Text.Length > 0) throw new Exception("Stale action name after clearing selection");
        w.Log.SelectedIndex = 0;
        Capture(w, "recovery-history");
    }

    // All reads and commands are replaced before Loaded. This window never uses the installed app or a sandbox.
    static async Task CheckRecoveryScreen()
    {
        var now = new DateTimeOffset(new DateTime(2028, 1, 10, 13, 50, 8, DateTimeKind.Local));
        var notice = new Schedule { Name = "Lobby", Enabled = true, Action = ActionKind.Notice, Start = DateOnly.FromDateTime(now.Date), Time = new(14, 0) };
        var display = notice with { Id = Guid.NewGuid(), Name = "Display", Action = ActionKind.MonitorOff, Time = new(14, 30) };
        var state = new State { Paused = false, Version = 41, Rules = [notice, display], VerifiedDisplays = ["fixture"] };
        var online = new Snapshot(state, now.AddMinutes(-6), now, false, true, true, [], [], "fixture", 2, null,
            LastAgentResponse: now.AddSeconds(-1));
        var quiet = online with { AgentOnline = false, LastAgentResponse = null };
        var current = online;
        bool failed = false, running = false;
        string? error = null;
        int reads = 0, session = 3;
        HealthNotice? health = null;
        var sent = new List<Request>();
        var answer = Dialogs.Answer;
        var w = new MainWindow(true, 0)
        {
            ShowInTaskbar = false, ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -20000, Top = -20000, Width = 1060, Height = 850,
            ReadService = request =>
            {
                reads++;
                if (request.Op != Operation.Read) throw new Exception("Unexpected recovery read");
                return failed ? Task.FromException<Response>(new TimeoutException()) :
                    Task.FromResult(error == null ? new Response(View: current) : new Response(error));
            },
            SendService = request => { sent.Add(request); return Task.FromResult(new Response()); },
            ReadHealth = () => (health, running, session)
        };
        w.PlatformInfo.Visibility = Visibility.Collapsed;
        w.InstallInfo.Text = "Fixture";
        void Page(int page) => ((RadioButton)w.NavBar.Children[page]).IsChecked = true;
        async Task Supply(Snapshot snapshot)
        {
            current = snapshot;
            await w.SetSessionLocked(true);
            await w.SetSessionLocked(false);
            await w.SetSessionLocked(true);
            w.UpdateLayout();
        }
        void Compact(string text, string full)
        {
            w.UpdateLayout();
            var status = w.CompactStatus;
            var left = status.TranslatePoint(new Point(), w).X;
            if (!status.IsVisible || w.RailStatus.IsVisible || status.Text != text ||
                !AutomationProperties.GetName(status).Contains(full) || left < -1 ||
                left + status.ActualWidth > w.RailWidth.ActualWidth + 1 || status.ActualHeight <= 0)
                throw new Exception($"Compact status: expected '{text}', got '{status.Text}', name '{AutomationProperties.GetName(status)}', " +
                    $"visible {status.IsVisible}, x {left}, width {status.ActualWidth}/{w.RailWidth.ActualWidth}, height {status.ActualHeight}");
        }
        void Verify(string name)
        {
            CheckLanguage(w, name);
            CheckBanner(w, name);
            if (!w.DemoBar.IsVisible || !w.DemoLabel.Text.Contains(T("모의")) ||
                !AutomationProperties.GetName(w.DemoBar).Contains(T("모의 모드")) || w.DemoLabel.ActualWidth > w.DemoBar.ActualWidth)
                throw new Exception("Demo label lost at " + w.Width);
            foreach (var element in new FrameworkElement[] { w.NextAction, w.StateLine, w.TrayStatus, w.AutoStatus, w.ServiceStatus, w.RefreshStatus, w.Retry })
            {
                if (!element.IsVisible) continue;
                var pos = element.TranslatePoint(new Point(), w.Scroll);
                if (pos.X < -1 || pos.X + element.ActualWidth > w.Scroll.ViewportWidth + 1)
                    throw new Exception($"{name}: clipped {element.Name} at {w.Width}");
                if (element is TextBlock text && !AutomationProperties.GetName(text).Contains(text.Text))
                    throw new Exception($"{name}: status lost accessible label");
            }
            Capture(w, "recovery-" + name);
        }
        try
        {
            Dialogs.Answer = _ => false;
            w.Show();
            await Until(() => w.Connected, 3000, "Mock recovery window failed to load");
            Page(3);
            w.Delay.Text = "012";
            if (!w.SettingsDirty || !w.SavePrefs.IsEnabled || !w.ConfigInfo.Text.Contains(T("연결됨")))
                throw new Exception("Missing settings draft or response");
            string stamp = w.ServiceTime.Text;
            failed = true;
            var t = DateTimeOffset.Now.ToUnixTimeSeconds();
            health = new(t, RecoveryState.Retrying, 5, t - 60, t + 3540, 3);
            await Supply(online);
            if (w.Connected || w.SavePrefs.IsEnabled || w.Delay.Text != "012" || !w.SettingsDirty || w.Verify.IsVisible ||
                w.ClearScreens.IsVisible || !w.WarningText.Text.Contains(T("서비스 시작 {0}회 실패", 5)) ||
                new[] { w.ConfigInfo.Text, w.DisplayInfo.Text }.Any(line => line.Contains(T("연결됨")) ||
                    !line.Contains(T("현재 미확인")) || !line.Contains(stamp[^8..])))
                throw new Exception("Disconnect lost edits or retained undated settings: " + w.ConfigInfo.Text);
            Verify("settings-offline");
            Page(0);
            Verify("retry");
            running = true;
            Press(w, "RefreshStatus");
            if (w.ServiceStatus.Text != T("실행 중 · 응답 없음") || w.Connected || w.NextTime.Text != "—" ||
                w.AutoStatus.Text != T("현재 미확인") || w.TrayStatus.Text != T("현재 미확인") ||
                w.WarningText.Text.Contains(T("서비스 시작 {0}회 실패", 5))) throw new Exception("Windows running implied a response");
            Verify("windows-running");
            if (w.CompactStatus.Text != T("응답 없음")) throw new Exception("Windows running implied an online compact status");
            running = false;
            failed = false;
            error = "권한 없음";
            await Supply(online);
            if (w.ServiceStatus.Text != T("오류 응답") || w.Connected || w.AutoStatus.Text != T("현재 미확인") ||
                !w.ServiceTime.Text.Contains(':')) throw new Exception("Rejected response implied a valid status");
            error = null;
            health = null;
            var paused = quiet with { Data = state with { Paused = true } };
            await Supply(paused);
            if (w.AutoStatus.Text != T("일시 중지") || w.TrayStatus.Text != T("첫 응답 미확인") ||
                w.ServiceStatus.Text != T("연결됨") || w.NextAction.Tag as string != "review" ||
                w.NextTime.Text != "—" || !w.ResponseDetail.Text.Contains(T("직접 재개할 때까지")))
                throw new Exception("Service recovery changed pause or tray state");
            Verify("paused");
            w.Width = 540;
            Compact(T("일시 중지"), T("일시 중지"));
            Verify("paused-narrow");
            Page(3);
            await Supply(paused with { Data = paused.Data with { Settings = new(StartWait: 25) } });
            if (!w.SettingsDirty || w.Delay.Text != "012" || w.SavePrefs.IsEnabled || !w.TakeLatest.IsVisible)
                throw new Exception("Same-version conflicting settings were silently accepted");
            await Supply(paused with { Data = paused.Data with { Settings = new(EarlyNotice: true) } });
            if (w.Delay.Text != "012" || !w.SettingsDirty || !w.SavePrefs.IsEnabled || w.EarlyNotice.IsChecked != true)
                throw new Exception("Unrelated edits failed to merge");
            Press(w, "DiscardPrefs");
            var saved = w.DraftSettings;
            w.Delay.Text = "017";
            failed = true;
            await Supply(paused);
            Compact(T("오프라인"), T("연결 끊김"));
            if (w.Prefs.IsEnabled || w.Delay.IsEnabled || w.SavePrefs.IsEnabled || w.TakeLatest.IsEnabled ||
                !w.SettingsDirty || !w.DiscardPrefs.IsTabStop)
                throw new Exception("Offline settings must allow only local discard");
            int beforeDiscard = reads;
            Press(w, "DiscardPrefs");
            if (w.SettingsDirty || w.DraftSettings != saved || w.DiscardPrefs.IsVisible || w.DraftNote.IsVisible ||
                reads != beforeDiscard || sent.Count != 0 || w.SavePrefs.IsEnabled)
                throw new Exception("Offline discard did not restore the last saved copy locally");
            failed = false;
            await Supply(paused);
            if (w.SettingsDirty || !w.Prefs.IsEnabled || w.SavePrefs.IsEnabled || w.DraftSettings != SettingsForm.Of(paused.Data))
                throw new Exception("Discarded draft returned after reconnect");
            Page(0);
            await Supply(quiet with { LastAgentResponse = now.AddSeconds(-4), AgentLocked = true });
            Compact(T("확인 필요"), T("확인 필요"));
            w.Width = 1060;
            w.UpdateLayout();
            if (w.CompactStatus.IsVisible || !w.RailStatus.IsVisible || !w.RailStatus.Text.Contains(T("확인 필요")))
                throw new Exception("Wide rail lost its connection warning");
            if (w.TrayStatus.Text != T("응답 지연") || !w.TrayInfo.Text.Contains("13:50:04") ||
                w.NextAction.Tag as string != "tray-check" || !w.NextName.Text.Contains(T("트레이 응답 필요")) ||
                w.Upcoming.Items.OfType<ShortRow>().Select(r => r.Status).ToArray() is not [var blocked, var ready] ||
                blocked != T("트레이 응답 필요") || ready != T("대기")) throw new Exception("Stale tray misclassified");
            Verify("delayed");
            int before = reads;
            Press(w, "NextAction");
            if (reads != before + 1 || sent.Count != 0) throw new Exception("Refresh issued a command");
            await Supply(online with { AgentLocked = true });
            if (w.TrayStatus.Text != T("연결됨 · PC 잠김") || w.NextAction.Tag as string != "locked" ||
                !w.NextName.Text.Contains(T("잠금 해제 필요"))) throw new Exception("Lock did not block a notice");
            Verify("locked");
            Press(w, "NextAction");
            await Supply(quiet);
            Press(w, "NextAction");
            if (w.NextAction.Tag as string != "tray") throw new Exception("Canceled start changed the status");
            Dialogs.Answer = _ => true;
            Press(w, "NextAction");
            await Supply(quiet);
            if (w.NextAction.Tag as string != "tray-check" || w.TrayStatus.Text != T("시작 요청됨 · 응답 대기"))
                throw new Exception("Lost start request or offered duplicate start");
            Press(w, "NextAction");
            health = new(t, ElevatedSession: 3);
            session = 4;
            await Supply(quiet);
            if (w.NextAction.Tag as string == "tray-rights") throw new Exception("Wrong session elevation");
            session = 3;
            await Supply(quiet);
            if (w.NextAction.Tag as string != "tray-rights" || !w.ResponseDetail.Text.Contains("13"))
                throw new Exception("Elevation advice missing");
            Verify("rights");
            await Supply(online with { Data = state with { Paused = true, Until = now }, ResumeHoldReason = Readiness.TrayHold });
            if (w.TrayStatus.Text != T("연결됨") || w.AutoStatus.Text != T("자동 재개 보류") ||
                !w.ResponseDetail.Text.Contains(T("트레이 중지 확인 대기")) || w.NextTime.Text != "—" || w.DelayOff.IsVisible)
                throw new Exception("Online tray acknowledged a pause by implication");
            Verify("hold");
            try
            {
                var app = (App)Application.Current;
                app.ApplyPalette(true, false);
                Verify("dark");
                w.Width = 540;
                w.Height = 430;
                app.ApplyPalette(false, true);
                if (Motion.Enabled) throw new Exception("High contrast enabled animations");
                Compact(T("재개 보류"), T("자동 재개 보류"));
                Verify("contrast");
            }
            finally
            {
                w.Width = 1060;
                w.Height = 850;
                ((App)Application.Current).ApplyPalette(false, false);
            }
            Dialogs.Answer = _ => false;
            Press(w, "Pause");
            if (sent.Count != 0) throw new Exception("Recovery or canceled resume changed the service");
            await Supply(online);
            if (w.AutoStatus.Text != T("사용 중") || w.NextStepCard.IsVisible || w.NextTime.Text != "14:00")
                throw new Exception("Usable response did not clear stale recovery advice");
            Verify("ready");
            Page(1);
            var on = display with { Id = Guid.NewGuid(), Action = ActionKind.MonitorOn, Time = new(7, 30), Name = "Display on" };
            var timed = state with { Rules = [display, on, notice], Paused = true, Until = now.AddMinutes(12) };
            await Supply(online with { Data = timed });
            string next = T("내일 {0}", "07:30");
            var card = w.RuleCards.Items.OfType<RuleRow>().Single(r => r.Rule.Id == display.Id);
            if (!card.NextOn.Contains(next) || !w.NextName.Text.Contains(next) ||
                !w.Upcoming.Items.OfType<ShortRow>().Single(r => r.Name == display.Name).Detail.Contains(next))
                throw new Exception("Home and schedule cards disagree about the next display on");
            Verify("cards");
            w.TableMode.IsChecked = true;
            Verify("list");
            w.Timeline.IsChecked = true;
            Verify("timeline");
            if (!w.Track.Children.OfType<Button>().Any(b => AutomationProperties.GetName(b).Contains(next)))
                throw new Exception("No accessible next-on marker");
            Page(0);
            await CheckRunReview(w, online, Supply);
            if (sent.Count != 0) throw new Exception("Reading history issued a command");
            Console.WriteLine("PASS recovery states, timestamps, draft, access, tray and read-only checks" + suffix);
        }
        finally
        {
            Dialogs.Answer = answer;
            if (w.SettingsDirty) w.Delay.Text = "0";
            w.Close();
        }
    }
}
