using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using WinAutoTask.Core;
using WinAutoTask.Desktop;
using static WinAutoTask.Core.I18n;

namespace WinAutoTask.UiChecks;

partial class Program
{
    // Run from the offscreen STA in either language. Both hooks are present
    // before Loaded, so this window never starts or contacts even a demo service.
    static async Task CheckQueue()
    {
        var now = new DateTimeOffset(new DateTime(2028, 1, 10, 8, 0, 0, DateTimeKind.Local));
        var day = DateOnly.FromDateTime(now.LocalDateTime);
        var display = new Schedule { Name = korean ? "로비 화면" : "Lobby display", Enabled = true, Start = day, Time = new(10, 0),
            Action = ActionKind.MonitorOff, Days = 127 };
        var notice = display with { Id = Guid.NewGuid(), Name = korean ? "오전 안내" : "Morning announcement",
            Action = ActionKind.Notice, Value = "Ready", Time = new(9, 30) };
        var state = new State { Version = 10, Paused = false, Rules = [notice, display] };
        var diag = new Diagnostics("Normal", "", 600, 610, 0, 0, 0, 0, now, [], 0, false);
        var entry = new Entry(now, now, display.Id, display.Action, Outcome.Success, korean ? "모의 실행 완료" : "Simulation complete", true, true);
        var running = new Snapshot(state, now.AddMinutes(-10), now, true, true, true, [], [entry], "", 0, null,
            Diagnostics: diag, Attention: new(0, 0, 0)) { HasMoreHistory = false };
        var paused = running with { Data = state with { Paused = true } };
        var timed = paused with { Data = paused.Data with { Until = now.AddHours(1) } };
        var current = running;
        List<Request> sent = [];
        var answer = Dialogs.Answer;
        var w = new MainWindow(true, 0)
        {
            ShowInTaskbar = false, ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -20000, Top = -20000,
            ReadService = _ => Task.FromResult(new Response(View: current)),
            SendService = r => { sent.Add(r); return Task.FromResult(new Response()); }
        };
        void Page(int i) => ((RadioButton)w.NavBar.Children[i]).IsChecked = true;
        async Task Supply(Snapshot snapshot)
        {
            current = snapshot;
            await w.SetSessionLocked(false);
            await w.SetSessionLocked(true);
            w.UpdateLayout();
        }
        try
        {
            Dialogs.Answer = _ => false;
            w.Show();
            await Until(() => w.Connected, 3000, "Injected snapshot not loaded");
            await w.SetSessionLocked(true);
            var protection = paused with { AutoMonitorOnRecovery = true, PendingResumeAt = timed.Data.Until,
                Diagnostics = diag with { Mode = "Protected" }, Storage = new(2 << 20, 1 << 20, 123) };
            await Supply(protection);
            if (!w.Pause.IsEnabled || w.Pause.Content as string != T("복구 후에도 중지") ||
                w.NextAction.Tag as string != "protect" || !w.NextDetail.Text.Contains("09:00") ||
                w.StateLineText.Contains(T("직접 재개할 때까지")) || !w.BackupInfo.Text.Contains("123"))
                throw new Exception("Storage protection looks like a saved pause or hides the old timer");
            CheckLanguage(w, "protected stop");
            Capture(w, "storage-protected");
            if (w.Scroll.PanningMode != PanningMode.VerticalOnly || !w.RecoveryInfo.Text.Contains(T("지금은 복원할 수 없습니다.")) ||
                w.RestoreButton.IsEnabled || w.RestoreAdvice.Visibility == Visibility.Visible)
                throw new Exception("Unusable restore or missing main-page panning");
            await Supply(protection with { Diagnostics = protection.Diagnostics! with { Backups = ["fixture"] } });
            if (!w.RecoveryInfo.Text.Contains(T("지금은 복원할 수 없습니다.")) || w.RestoreButton.IsEnabled)
                throw new Exception("A listed backup granted permission to restore");
            await Supply(protection with { Diagnostics = protection.Diagnostics! with { CanRestore = true } });
            if (!w.RecoveryInfo.Text.Contains(T("지금은 복원할 수 없습니다.")) || w.RestoreButton.IsEnabled)
                throw new Exception("Restore promised without a backup");
            await Supply(protection with { Diagnostics = protection.Diagnostics! with { Backups = ["fixture"], CanRestore = true } });
            if (!w.RestoreButton.IsEnabled || w.RestoreAdvice.Visibility != Visibility.Visible)
                throw new Exception("Authorized restore disappeared");
            await Supply(protection);
            Press(w, "NextAction");
            if (sent.Count != 0) throw new Exception("Dismissal sent a pause");
            var pending = protection with { PauseSavePending = true, AutoMonitorOnRecovery = false };
            string message = "";
            Dialogs.Answer = text => { message = text; return true; };
            w.SendService = r => { sent.Add(r); current = pending; return Task.FromResult(new Response("저장소 응답 대기")); };
            w.NavigateTo(4);
            await Until(() => w.NextAction.Tag as string == "check-pause", 3000, "Tray mistook a protective hold for a saved pause");
            if (sent is not [{ Op: Operation.Pause, Until: null }] || !message.Contains("09:00") ||
                !w.StateLineText.Contains("09:00") || w.StateLineText.Contains(T("직접 재개할 때까지")) || w.NewRule.IsEnabled)
                throw new Exception("Pending cancellation was reported as saved");
            CheckLanguage(w, "pause pending");
            w.NavigateTo(6);
            current = paused;
            Press(w, "NextAction");
            if (sent.Count != 1 || w.StateLineText != T("중지 중 · 직접 재개할 때까지"))
                throw new Exception("Checking a pending pause wrote state or missed successful persistence");
            w.NavigateTo(4);
            if (!w.EventNote.IsVisible) throw new Exception("Missing tray confirmation");
            await Supply(protection with { CanEdit = false });
            if (w.EventNote.IsVisible || w.Pause.IsEnabled || w.BackupInfo.Text.Contains("MiB") || w.BackupInfo.Text.Contains("123"))
                throw new Exception("Operator-only action or storage details leaked");
            var requested = pending with { RequestedResumeAt = now.AddMinutes(30), CanOverridePending = true };
            await Supply(requested);
            var stop = T("직접 재개할 때까지 중지");
            if (!w.Pause.IsEnabled || w.Pause.Content as string != stop || w.NextAction.Tag as string != "check-pause" ||
                new[] { w.NextDetail.Text, w.RecoveryInfo.Text, w.StateLineText }.Any(t => !t.Contains("08:30") || !t.Contains("09:00")) ||
                !w.NextDetail.Text.Contains(T("저장소가 복구되면 요청한 시각에 더 일찍 재개될 수 있습니다.")))
                throw new Exception("Pending timer obscured the requested time, previous timer or earlier recovery");
            await CheckQueueDialog(w.NextDetail.Text);
            sent.Clear();
            Press(w, "NextAction");
            w.NavigateTo(6);
            if (sent.Count != 0) throw new Exception("Status check or tray resume changed a pending stop");
            var width = w.Width;
            w.Width = 560;
            w.UpdateLayout();
            if (w.StayPaused.Content as string != stop || !w.StayPaused.IsVisible ||
                w.StateText.TextWrapping != TextWrapping.Wrap ||
                new FrameworkElement[] { w.StayPaused, w.NextAction, w.StateLine }.Any(el =>
                    el.TranslatePoint(new Point(el.ActualWidth, 0), w.Scroll).X > w.Scroll.ViewportWidth + 1))
                throw new Exception("Narrow Home clipped the pending deadlines or actions");
            CheckLanguage(w, "pending timer");
            message = "";
            Dialogs.Answer = text => { message = text; return false; };
            Press(w, "Pause");
            if (!message.Contains(stop) || !message.Contains("08:30") || !message.Contains("09:00"))
                throw new Exception("Rail override skipped confirmation or hid a deadline");
            Press(w, "StayPaused");
            if (sent.Count != 0) throw new Exception("Cancelled timer override sent a stop");
            Dialogs.Answer = text => { message = text; return true; };
            current = requested with { CanOverridePending = false };
            Press(w, "StayPaused");
            if (sent.Count != 0 || w.StayPaused.IsVisible || w.Pause.Content as string != T("저장 상태 다시 확인"))
                throw new Exception("Lost override grant was ignored at preflight");
            await Supply(requested with { CanEdit = false });
            Press(w, "Pause");
            if (w.StayPaused.IsVisible || sent.Count != 0) throw new Exception("Read-only user overrode a timer");
            await Supply(requested);
            w.NavigateTo(4);
            if (sent is not [{ Op: Operation.Pause, Until: null }] || w.NextAction.Tag as string != "check-pause" ||
                w.Pause.Content as string != T("저장 상태 다시 확인") || w.StateLineText.Contains("08:30"))
                throw new Exception("Tray did not replace the requested deadline with a pending indefinite pause");
            w.Width = width;
            w.UpdateLayout();
            var restricted = timed with { MonitorOnlyAfterResume = true, Storage = new(null, null, 17),
                Diagnostics = diag with { Backups = ["fixture"] } };
            await Supply(restricted);
            if (w.NextTime.Text != "10:00" || !w.StateLineText.Contains(T("재개 후 모니터 전용")) ||
                !w.KeepPaused.IsEnabled || w.ChangePause.IsEnabled || w.BackupInfo.Text.Contains("MiB") ||
                !w.BackupInfo.Text.Contains(T("마지막 성공한 백업 {0:N0}ms 소요", 17)))
                throw new Exception("Incorrect forecast for a restricted timer or partial storage metrics");
            var read = w.ReadService;
            w.ReadService = _ => Task.FromException<Response>(new TimeoutException());
            await Supply(restricted);
            if (w.Connected || w.NextHeading.Text != T("다음 예약") || w.NextTime.Text != "—" ||
                w.RecoveryCard.Visibility == Visibility.Visible || w.RecoveryInfo.Text.Length > 0 ||
                w.BackupList.Items.Count > 0 || w.RestoreButton.IsEnabled || w.BackupPolicy.Visibility == Visibility.Visible ||
                w.BackupInfo.Text != T("백업 목록을 확인할 수 없습니다.") || w.LastDiagnostics.Visibility != Visibility.Visible ||
                !w.LastDiagnostics.Text.Contains(':') || w.Metrics.Visibility != Visibility.Visible)
                throw new Exception("Disconnected view retained advice, a timer or undated metrics");
            w.ReadService = read;
            await Supply(restricted);
            if (w.LastDiagnostics.Visibility == Visibility.Visible || w.RecoveryCard.Visibility != Visibility.Visible ||
                w.NextHeading.Text != T("재개 후 첫 예약") || w.BackupList.SelectedItem as string != "fixture")
                throw new Exception("Reconnect did not refresh diagnostics at the same settings version");
            var claimed = new Dashboard(running with { ClaimedSlots = [new(notice.Id, [day.DayNumber]), new(display.Id, [], true)] });
            if (claimed.Today.Length != 0 || claimed.First?.Due.LocalDateTime.Date != day.AddDays(1).ToDateTime(default) ||
                claimed.Filter("", 0, false).Single(r => r.Rule.Id == display.Id).Date != null)
                throw new Exception("Claimed or incomplete slots reappeared");
            var on = display with { Id = Guid.NewGuid(), Action = ActionKind.MonitorOn, Time = new(10, 5) };
            var unknown = running with { ClaimedSlots = [new(notice.Id, [], true), new(display.Id, [], true)] };
            await Supply(unknown);
            if (!w.Warning.IsVisible || !w.WarningText.Text.Contains(T("이전 실행 기록이 많아 일부 예약의 다음 시각과 전원 작업을 확인할 수 없습니다.")) ||
                w.NextName.Text != T("다음 시각 미확인") || !w.HomeEmpty.IsVisible || w.EmptySub.IsVisible ||
                w.EmptyTitle.Text == T("오늘 남은 일정이 없습니다"))
                throw new Exception("An incomplete ledger appeared to rule out upcoming runs");
            CheckLanguage(w, "unknown forecast");
            Page(1);
            var row = w.List.Items.OfType<RuleRow>().First(r => r.Rule.Id == notice.Id);
            if (row.Next != T("다음 시각 미확인") || row.ForecastDetail.Contains(T("실행 예정 없음")))
                throw new Exception("A missing forecast became an empty schedule");
            w.Timeline.IsChecked = true;
            if (w.CardEmpty.Text != T("다음 시각 미확인")) throw new Exception("Timeline promised no runs");
            w.CardsMode.IsChecked = true;
            Page(0);
            await Supply(running with { Data = state with { Rules = [display, on] }, ClaimedSlots = [new(on.Id, [], true)] });
            if (w.NextHeading.Text != T("확인된 다음 예약") || w.NextTime.Text != "10:00" ||
                !w.NextName.Text.Contains(T("자동 켜기 시각 미확인")))
                throw new Exception("A partial display forecast was shown as definitive");
            await Supply(restricted);
            if (w.Warning.IsVisible || w.EmptySub.Visibility != Visibility.Visible)
                throw new Exception("Incomplete forecast persisted after a complete response");
            var pair = new Dashboard(timed with
            {
                Data = timed.Data with { Rules = [notice, display, on] }, MonitorOnlyAfterResume = true,
                ClaimedSlots = [new(on.Id, [day.DayNumber])]
            });
            if (pair.First is not { } off || off.Rule.Id != display.Id || !pair.DisplayOnNote(off).Contains(T("내일 {0}", "10:05")))
                throw new Exception("Restricted forecast reused a claimed on slot");
            var offline = new Dashboard(running with { Demo = false, AgentOnline = false,
                ClaimedSlots = [new(notice.Id, [day.DayNumber])] });
            if (offline.Next?.Detail.Contains("10:00") != true) throw new Exception("Tray warning named the claimed 09:30 run");

            // Permissions changed while the pause confirmation was open.
            sent.Clear();
            current = timed with { CanEdit = false };
            Press(w, "KeepPaused");
            if (sent.Count != 0 || w.Pause.IsEnabled) throw new Exception("Stale permission authorized a pause");
            await Supply(timed);
            w.ReadService = _ => Task.FromException<Response>(new TimeoutException());
            Press(w, "KeepPaused");
            if (w.Connected || sent.Count != 0 || !message.Contains(T("중지 여부를 확인할 수 없습니다.")))
                throw new Exception("Lost preflight allowed a write or claimed success");
            w.ReadService = read;
            var full = running with { History = [.. Enumerable.Repeat(entry, 50)] };
            await Supply(full);
            if (!w.IncidentClear.IsVisible || w.IncidentClear.Text.Contains("500")) throw new Exception("Complete rollup marked truncated");
            await Supply(full with { HistoryTruncated = true });
            if (!w.IncidentClear.Text.Contains("500")) throw new Exception("Unbounded all-clear on Home");
            Page(2);
            if (w.Log.Items.Count != 50 || w.NextPage.IsEnabled) throw new Exception("A full final page offered an empty page");
            await Supply(full with { HasMoreHistory = true });
            Press(w, "NextPage");
            if (w.PageNumber.Text != T("{0} 페이지", 2)) throw new Exception("Missing second page");
            current = running with { History = [], HistoryTruncated = true };
            w.HistoryFilter.SelectedIndex = 5;
            if (!w.NoIncidents.IsVisible || !w.NoIncidents.Text.Contains("500") || w.PreviousPage.IsEnabled)
                throw new Exception("Attention view lost its cutoff or page reset");
            CheckLanguage(w, "limited review");
            Press(w, "ClearHistoryFilter");
            if (w.HistoryFilter.SelectedIndex != 0) throw new Exception("Empty history cannot clear its filter");
            w.HistoryFilter.SelectedIndex = 4;
            current = full.Legacy();
            Page(0);
            Page(2);
            if (w.HistoryFilter.SelectedIndex != 4 || !w.NextPage.IsEnabled) throw new Exception("History tab or legacy paging changed");
            Page(0);
            Press(w, "ViewHistory");
            if (w.HistoryFilter.SelectedIndex != 0 || w.PreviousPage.IsEnabled) throw new Exception("Home link retained a filter");
            await Supply(running with { Issues = ["저장소 응답 대기"] });
            await CheckQueueWrite(w, running, entry);
            await CheckQueueBurst(w, running, entry);
            await CheckQueueSaveStop(w, running);
        }
        finally { Dialogs.Answer = answer; w.Close(); }
    }

    // Simulate an accepted edit whose reply is delayed. The stop must reach
    // the service before the reply and must not unlock the unfinished edit.
    static async Task CheckQueueSaveStop(MainWindow w, Snapshot view)
    {
        var saved = new TaskCompletionSource<Response>(TaskCreationOptions.RunContinuationsAsynchronously);
        List<Request> sent = [];
        w.ReadService = _ => Task.FromResult(new Response(View: view));
        w.SendService = request =>
        {
            sent.Add(request);
            if (request is { Op: Operation.Save, Rules: { } rules })
            {
                view = view with { Data = view.Data with { Rules = rules, Version = 11 } };
                return saved.Task;
            }
            if (request.Op == Operation.Pause)
                view = view with { Data = view.Data with { Paused = true, Version = 12 } };
            return Task.FromResult(new Response());
        };
        w.EditClock = () => view.Now;
        w.ShowEditor = editor =>
        {
            editor.WindowStartupLocation = WindowStartupLocation.Manual;
            editor.Left = editor.Top = -20000;
            editor.ShowInTaskbar = editor.ShowActivated = false;
            editor.Show();
            try
            {
                editor.EnabledBox.IsChecked = false;
                editor.RuleName.Text = "Saving";
                // The non-modal test window cannot set DialogResult.
                try { editor.Commit(editor, new()); } catch (InvalidOperationException) when (editor.Saved != null) { }
                return editor.Saved != null;
            }
            finally { editor.Close(); }
        };
        ((RadioButton)w.NavBar.Children[0]).IsChecked = true;
        try
        {
            Press(w, "NewRule");
            if (sent is not [{ Op: Operation.Save }] || !w.Pause.IsEnabled || w.NavBar.IsEnabled || w.Scroll.IsEnabled)
                throw new Exception("Editor save did not leave only the rail stop available");
            Dialogs.Answer = _ => false;
            Press(w, "Pause");
            if (sent.Count != 1) throw new Exception("Dismissing the stop interrupted a save");
            Dialogs.Answer = _ => true;
            Press(w, "Pause");
            if (sent is not [{ Op: Operation.Save }, { Op: Operation.Pause, Until: null, Version: 11 }] ||
                w.Pause.IsEnabled || w.NavBar.IsEnabled || w.Scroll.IsEnabled)
                throw new Exception("A stop waited for a slow save, used the old version or unlocked the editor");
        }
        finally { saved.TrySetResult(new()); }
        await Until(() => w.NavBar.IsEnabled && w.Scroll.IsEnabled && w.Pause.IsEnabled, 3000, "Save never settled after a stop");
        if (sent.Count != 2 || w.Pause.Content as string != T("자동화 재개") ||
            !w.List.Items.OfType<RuleRow>().Any(row => row.Rule.Name == "Saving"))
            throw new Exception("The delayed save reply undid the stop or lost the saved draft");
    }

    // Measure client space directly, including a title summary and a long wait
    // notice. No window is opened and the test does not change the work area.
    static async Task CheckQueueDialog(string notice)
    {
        var dialog = Dialogs.Create(null, T("자동화 재개"), string.Join("\n", Enumerable.Repeat(notice, 10)),
            T("재개"), T("취소"), DialogTone.Warning).WithSummary(T("전원 작업 {0}건", 5) + " · " + T("자동 켜기 없음 {0}건", 3));
        var root = (Grid)dialog.Content;
        var body = root.Children.OfType<ScrollViewer>().Single();
        var heading = root.Children.OfType<DockPanel>().Single();
        var margin = heading.Margin;
        WaitingStrip.Set(dialog, notice, T("직접 재개할 때까지 중지"));
        var strip = WaitingStrip.Find(dialog)!;
        foreach (var size in new Size[] { new(464, 220), new(324, 180), new(520, 480), new(324, 180) })
        {
            root.Measure(size);
            root.Arrange(new Rect(size));
            root.UpdateLayout();
            await Dispatcher.Yield(DispatcherPriority.Background);
            if (body.ViewportHeight < 48 || body.ScrollableHeight <= 0 || strip.Text != notice || strip.Offer == null ||
                dialog.CancelButton?.IsCancel != true || heading.ActualHeight <= 0 ||
                dialog.PrimaryButton.TranslatePoint(default, root).Y + dialog.PrimaryButton.ActualHeight > size.Height)
                throw new Exception($"Waiting strip displaced the dialog body or footer at {size}, viewport {body.ViewportHeight}");
        }
        WaitingStrip.Set(dialog, null);
        if (WaitingStrip.Find(dialog) != null || heading.Margin != margin || root.RowDefinitions.Count != 3)
            throw new Exception("Removing a waiting strip left the dialog in its compact layout");
        dialog.Close();
    }

    static async Task CheckQueueWrite(MainWindow w, Snapshot running, Entry entry)
    {
        var initial = new TaskCompletionSource<Response>(TaskCreationOptions.RunContinuationsAsynchronously);
        var write = new TaskCompletionSource<Response>(TaskCreationOptions.RunContinuationsAsynchronously);
        var after = new TaskCompletionSource<Response>(TaskCreationOptions.RunContinuationsAsynchronously);
        List<Request> requests = [];
        w.ReadService = r => { requests.Add(r); return requests.Count == 1 ? initial.Task : after.Task; };
        w.SendService = r => { requests.Add(r); return write.Task; };
        w.HistoryFilter.SelectedIndex = 1;
        Press(w, "Retry");
        w.HistoryFilter.SelectedIndex = 2;
        if (requests.Count != 1 || w.Pause.IsEnabled) throw new Exception("Write raced the active query");
        initial.SetResult(new(View: running));
        await Until(() => requests.Count > 1, 3000, "Reconciliation stalled");
        w.HistoryFilter.SelectedIndex = 3;
        if (requests is not [{ Op: Operation.Read }, { Op: Operation.Reconcile }] || w.Log.Items.Count > 0)
            throw new Exception("Obsolete rows or reads during the write");
        write.SetResult(new());
        await Until(() => requests.Count > 2, 3000, "Post-write refresh missing");
        if (requests[2].Filter != Outcome.Skipped || w.Pause.IsEnabled)
            throw new Exception("Controls or filter stale during post-write refresh");
        after.SetResult(new(View: running with { History = [entry with { Status = Outcome.Skipped }] }));
        await Until(() => w.Pause.IsEnabled && w.Log.Items.Count == 1, 3000, "Post-write refresh lost");
        if (requests.Count != 3 || w.Log.Items[0] is not Entry { Status: Outcome.Skipped })
            throw new Exception("Write did not merge queued navigation");
    }

    static async Task CheckQueueBurst(MainWindow w, Snapshot running, Entry entry)
    {
        List<(Request Request, TaskCompletionSource<Response> Reply)> reads = [];
        List<Request> sends = [];
        var sent = new TaskCompletionSource<Response>(TaskCreationOptions.RunContinuationsAsynchronously);
        w.ReadService = r =>
        {
            var result = new TaskCompletionSource<Response>(TaskCreationOptions.RunContinuationsAsynchronously);
            reads.Add((r, result));
            return result.Task;
        };
        w.SendService = r => { sends.Add(r); return sent.Task; };
        foreach (int i in new[] { 1, 2, 3, 2, 3, 2, 3, 1, 2 }) w.HistoryFilter.SelectedIndex = i;
        Press(w, "Pause");
        if (reads.Count != 1 || sends.Count != 0 || w.Log.Items.Count != 0 || w.StateLineText != PauseReport.Sending.Text)
            throw new Exception("Burst was not coalesced, old rows remained or the pause was not announced");
        reads[0].Reply.SetResult(new(View: running));
        await Until(() => reads.Count == 2, 3000, "Preflight missing");
        if (w.Log.Items.Count != 0 || reads[1].Request.Filter != Outcome.Failed) throw new Exception("A stale success reached the failure filter");
        w.HistoryFilter.SelectedIndex = 3;
        w.HistoryFilter.SelectedIndex = 2;
        var fresh = running with { Data = running.Data with { Version = 11 }, History = [entry with { Status = Outcome.Failed }] };
        reads[1].Reply.SetResult(new(View: fresh));
        await Until(() => sends.Count > 0, 3000, "Stop was queued behind obsolete reads");
        if (reads.Count != 2 || sends is not [{ Op: Operation.Pause, Version: 11, Until: null }] || w.Log.Items.Count > 0)
            throw new Exception("Revalidation was skipped, overtaken or rendered after a filter round trip");
        w.HistoryFilter.SelectedIndex = 4;
        sent.SetResult(new());
        await Until(() => reads.Count == 3, 3000, "Pause read-back missing");
        if (w.Pause.IsEnabled || reads[2].Request.Filter != Outcome.Unconfirmed) throw new Exception("Write exposed stale actions");
        w.HistoryFilter.SelectedIndex = 1;
        var paused = fresh with { Data = fresh.Data with { Paused = true, Version = 12 } };
        reads[2].Reply.SetResult(new(View: paused));
        await Until(() => reads.Count == 4, 3000, "Lost navigation during read-back");
        if (w.Log.Items.Count != 0 || reads[3].Request.Filter != Outcome.Success) throw new Exception("Stale read-back reached the log");
        reads[3].Reply.SetResult(new(View: paused with { History = [entry] }));
        await Until(() => w.Log.Items.Count == 1, 3000, "Latest filter was not rendered");
        if (reads.Count != 4 || w.Log.Items[0] is not Entry { Status: Outcome.Success } ||
            w.StateLineText != T("중지 중 · 직접 재개할 때까지")) throw new Exception("Lost latest result or pause confirmation");
    }
}
