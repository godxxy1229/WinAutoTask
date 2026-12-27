using Microsoft.Win32;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using WinAutoTask.Core;
using WinAutoTask.Windows;
using static WinAutoTask.Core.I18n;
namespace WinAutoTask.Desktop;

public partial class MainWindow
{
    void Info(string text, string? title = null) => Dialogs.Info(this, text, title);
    /// <summary>Named action confirmation. Cancel has focus first and Escape cancels.</summary>
    bool Confirm(string title, string text, string action, DialogTone tone = DialogTone.Warning, string? cancel = null) =>
        Dialogs.Ask(this, title, text, action, tone, cancel);
    // Hooks are only active in the isolated offscreen test application.
    bool Testing => demo && Application.Current is App { OffscreenCheck: true };
    internal Func<Editor, bool?>? ShowEditor { get; set; }
    internal Func<ImportReview, bool?>? ShowImport { get; set; }
    internal Func<string?>? PickImportFile { get; set; }
    internal Func<string?>? PickExportFile { get; set; }
    internal Func<Request, Task<Response>>? ReadService { get; set; }
    internal Func<Request, Task<Response>>? SendService { get; set; }
    async Task<Response> Send(Request request) =>
        (await (Testing && SendService is { } hook ? hook(request) : Transport.Call(request, demo, 12000))).Localized();

    // Once an edit has been handed off, the operator can still request a stop
    // during the write or its read-back. Never expose Resume in this path.
    bool savingConfiguration;
    bool CanStopWhileSaving => savingConfiguration && working && !stopping && !sendingPause && !pausing &&
        HasData && model is { CanEdit: true, Data.Paused: false, PauseSavePending: false };
    /// <summary>
    /// Recovery has its own service permissions, even if there are no readable schedules.
    /// A pause sent from an open dialog raises the version of the settings. When it was the only change, an edit confirmed
    /// in that dialog moves along with it. The service still refuses the edit after any other change. A resume never moves along.
    /// </summary>
    async Task<bool> Change(Request request, bool exactVersion = false, Func<Snapshot, bool>? stillReviewed = null)
    {
        bool Allowed() => connected && model?.CanEdit == true && (request.Op switch
        {
            Operation.Reconcile => true,
            Operation.Restore => model.Diagnostics?.CanRestore == true && BackupList.SelectedItem as string == request.BackupName,
            Operation.AcceptClock => vm is { Writable: true } && model.ClockHold,
            _ => vm is { Writable: true } && !model.ClockHold
        });
        if (working || !Allowed()) return false;
        long version = request.Version < 0 ? viewVersion : request.Version;
        working = true; Controls();
        bool ok = false;
        string? message = null;
        try
        {
            await stopTask;
            // Drain the current read before sending. Navigation during the write
            // joins the post-write read and cannot put the old version back.
            changing = true;
            if (activeRead is { } active) await active.Done.Task;
            if (!CanRefresh || !Allowed() || stopping) return false;
            if (stillReviewed != null && (model == null || !stillReviewed(model))) return false;
            if (!exactVersion && pauseStep is { } step && step.From == version &&
                request.Op is Operation.Save or Operation.Settings or Operation.Replace or Operation.VerifyDisplay or Operation.RevokeDisplay) version = step.To;
            if (request.Op != Operation.Reconcile && version != viewVersion)
            {
                message = T("설정이 변경됐습니다. 새로 고친 뒤 다시 시도하세요.");
                return false;
            }
            savingConfiguration = request.Op is Operation.Save or Operation.Settings or Operation.Replace;
            if (savingConfiguration) SetPauseAction();
            var reply = await Send(request with { Version = version });
            if (reply.Error != null) message = reply.Error;
            else
            {
                ok = true;
                if (request.Op == Operation.Restore)
                    message = reply.Alert ?? T("백업을 복원했습니다. 예약을 검토한 뒤 필요한 예약을 켜세요.");
            }
        }
        catch (Exception) { message = T("처리 결과를 확인하지 못했습니다. 현재 상태를 다시 확인하세요."); }
        finally
        {
            changing = false;
            await Refresh(true);
            savingConfiguration = false;
            working = false; Controls();
            if (message != null && CanRefresh) Info(message);
        }
        return ok;
    }
    void InstallHelp(object sender, RoutedEventArgs e) => Info(
        T("모의 예약과 실제 서비스는 분리됩니다.\n\n실제 사용은 이 PC의 아키텍처(x64 또는 Arm64)에 맞는 WinAutoTask 설치 파일이나 오프라인 설치 파일을 실행하세요. 설치가 끝나면 시작 메뉴에서 WinAutoTask를 여세요.\n\n모의 설정을 옮기려면 설정에서 JSON으로 내보낸 뒤 실제 모드에서 가져오세요."), T("설치 안내"));
    async void KeepPausedClick(object sender, RoutedEventArgs e)
    {
        if (CanPause && model?.Data is { Paused: true, Until: not null })
            await ConfirmStayPaused(vm!.TimedPauseNotice);
    }
    /// <summary>
    /// Replaces the end of a timed pause with one request, so automation never resumes in between. A new end is sent only for
    /// the state that was shown, and the service checks that version again. A pause without an end is always accepted.
    /// </summary>
    async void ChangePauseClick(object sender, RoutedEventArgs e)
    {
        if (pausing || !CanPause || vm?.LimitedResume == true || model is not { Data: { Paused: true, Until: not null } } s) return;
        pausing = true;
        try { await ChoosePause(s); }
        finally { pausing = false; }
    }
    async void PauseClick(object sender, RoutedEventArgs e)
    {
        if (CanStopWhileSaving)
        {
            if (Confirm(T("모두 일시 중지"), T("저장 결과를 기다리는 중입니다. 직접 재개할 때까지 모든 예약을 중지합니다."),
                T("직접 재개할 때까지 중지"), DialogTone.Question, T("돌아가기"))) PauseNow();
            return;
        }
        if (CanOverridePending) { await ConfirmStayPaused(vm!.ProtectionDetail); return; }
        if (vm?.SavePending == true && CanAct) { await Refresh(); return; }
        if (!CanPause || model == null) return;
        // The button does what its label says. The tray never comes here because it names pause or resume itself.
        // Resuming with no schedule turned on is allowed. The preview says exactly what will happen next.
        if (vm!.ProtectiveStop) await ConfirmStayPaused(vm.ProtectionDetail);
        else if (!model.Data.Paused) await PauseWithPicker();
        else if (CanEdit) await ResumeWithPreview();
    }
    async void LeaveMonitorClick(object sender, RoutedEventArgs e)
    {
        if (CanEdit && model?.Diagnostics?.Mode == "MonitorOnly")
            await ResumeWithPreview(leavingMonitorOnly: true);
    }
    async void AcceptClockClick(object sender, RoutedEventArgs e)
    {
        if (!CanAct || vm is not { Writable: true } || model is not { ClockHold: true } s) return;
        var ok = new CheckBox { Content = new TextBlock { Text = T("Windows 시각과 시간대가 올바른지 확인했습니다."), TextWrapping = TextWrapping.Wrap } };
        if (!Dialogs.Confirm(this, T("현재 시각 수락"),
            T("현재 시스템 시각 {0}을 기준으로 예약을 다시 계산합니다.\n시각이 잘못된 상태에서 수락하면 예약이 의도하지 않은 시각에 실행될 수 있습니다.", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", Ui.Culture)),
            ok, T("수락"))) return;
        await Change(new(Operation.AcceptClock) { Version = s.Data.Version });
    }
    async void RestoreClick(object sender, RoutedEventArgs e)
    {
        if (!CanRestore || model is not { } s || BackupList.SelectedItem is not string name) return;
        var ok = new CheckBox { Content = new TextBlock { Text = T("현재 예약, 설정, 실행 기록이 백업 내용으로 바뀌는 것을 확인했습니다."), TextWrapping = TextWrapping.Wrap } };
        if (!Dialogs.Confirm(this, T("백업 복원"),
            T("{0}\n\n예약, 설정, 기록이 교체되고 장비 승인이 초기화됩니다. 자동화는 중지됩니다. 이전 실행 여부를 확인할 수 없으면 모든 예약을 끕니다.", name), ok, T("복원"), tone: DialogTone.Danger)) return;
        await Change(new(Operation.Restore) { BackupName = name, Version = s.Data.Version });
    }
    void AddClick(object sender, RoutedEventArgs e) => Edit(null, false);
    void EditClick(object sender, RoutedEventArgs e)
    {
        if (TableMode.IsChecked == true && List.SelectedItem is RuleRow row && Selected.Length == 1) Edit(row.Rule, false);
        else Info(T("편집할 예약 한 건을 선택하세요."));
    }
    /// <summary>Double-click edits the row under the pointer. Clicks on a switch, a header or a scroll bar never open the editor.</summary>
    void ListDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || TableMode.IsChecked != true) return;
        for (var d = e.OriginalSource as DependencyObject; d != null && d != List;
             d = d is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d))
        {
            if (d is ToggleButton or ScrollBar or DataGridColumnHeader) return;
            if (d is DataGridRow { Item: RuleRow row }) { e.Handled = true; if (CanEdit) Edit(row.Rule, false); return; }
        }
    }
    void CopyClick(object sender, RoutedEventArgs e)
    {
        if (List.SelectedItem is RuleRow row && Selected.Length == 1) Edit(row.Rule, true); else Info(T("복제할 예약 한 건을 선택하세요."));
    }
    // Deterministic modal boundary checks in the offscreen application.
    internal Func<DateTimeOffset>? EditClock { get; set; }
    DateTimeOffset EditNow => Testing && EditClock is { } clock ? clock() : DateTimeOffset.Now;
    /// <summary>Opens the editor. With enabling set, the schedule is opened turned on and the editor asks for explicit confirmation.</summary>
    async void Edit(Schedule? rule, bool copy, bool enabling = false)
    {
        if (editing || !CanEdit || model == null) return;
        var original = model.Data;
        bool fresh = rule == null || copy;
        if (!fresh && !original.Rules.Contains(rule!))
        {
            Info(T("설정이 변경됐습니다. 새로 고친 뒤 다시 시도하세요."));
            return;
        }
        if (copy && rule != null) rule = rule with { Id = Guid.NewGuid(), Name = T("{0} 복사본", rule.Name[..Math.Min(58, rule.Name.Length)]), Enabled = false, Revision = 0, SkipUntil = null, Delay = null };
        editing = true; Controls();
        try { await EditUntilSaved(rule, model, fresh, enabling); }
        finally { editing = false; Controls(); }
    }
    /// <summary>
    /// Keep the input and its basis together, including after a cancelled review, a refused save or a lost connection.
    /// Only a reviewed result can move to a different basis. A stricter pause alone needs no review.
    /// </summary>
    async Task EditUntilSaved(Schedule? rule, Snapshot view, bool fresh, bool enabling)
    {
        var original = view.Data;
        bool draft = false;
        Schedule? pendingCopy = null;
        while (true)
        {
            var dialog = new Editor(rule, view.Data, demo, enabling, view.DisplayId, view.Started, Testing ? EditClock : null, view)
                { Owner = this, Unsaved = draft };
            var initial = dialog.Read();
            bool? shown;
            try
            {
                if (Application.Current is not App { Contrast: true }) EditorShade.Visibility = Visibility.Visible;
                shown = Testing && ShowEditor is { } hook ? hook(dialog) : dialog.ShowDialog();
            }
            finally { EditorShade.Visibility = Visibility.Collapsed; }
            if (shown != true || dialog.Saved is not { } edited) return;
            if (rule is { Revision: > 0 }) edited = EditMerge.Intent(rule, initial, edited);
            rule = edited;
            enabling &= edited.Enabled;
            draft = true;
            await stopTask;
            await Refresh(true);
            if (!CanRefresh) return;
            if (!CanEdit || model is not { } latest)
            {
                Info(T("저장하지 않았습니다. 편집 내용은 다시 열어 둡니다. 서비스 연결과 운영자 권한을 확인한 뒤 다시 저장하세요."));
                continue;
            }
            var before = view.Data.Rules.FirstOrDefault(r => r.Id == edited.Id);
            var current = latest.Data.Rules.FirstOrDefault(r => r.Id == edited.Id);
            // If both the reply and the immediate read failed, look for the already submitted copy
            // before issuing a different identity. Never create a second copy on a retry.
            if (pendingCopy != null && latest.Data.Rules.Any(r => r.Id == pendingCopy.Id))
            {
                var retry = ScheduleChanges.Portable(edited) with { Id = pendingCopy.Id, Revision = 0, Enabled = false };
                if (EditDrafts.Stored(retry, latest.Data)) return;
                // The deleted original occupied this slot. Keep the submitted values as the merge
                // baseline so later edits to the stored copy still go through conflict review.
                view = view with { Data = view.Data with { Rules = EditMerge.Replace(view.Data, pendingCopy, edited.Id) } };
                rule = retry;
                pendingCopy = null;
                enabling = false;
                continue;
            }
            bool deleted = before != null && current == null;
            bool timing = EditDrafts.TimingChanged(view, latest);
            EditPreview? preview = null;
            if (!EditDrafts.SameBasis(view, latest))
            {
                if (before == null && current != null)
                {
                    // A new ID may already exist after a lost reply. Never overwrite it.
                    if (EditDrafts.Stored(edited, latest.Data)) return;
                    Info(T("예약 ID가 중복되거나 비어 있습니다."));
                    rule = edited with { Id = Guid.NewGuid(), Enabled = false, Revision = 0 };
                    continue;
                }
                if (before == current && !timing)
                {
                    Info(T("편집하는 동안 다른 설정이나 상태가 바뀌어 저장하지 않았습니다. 편집 내용은 다시 열어 둡니다. 확인한 뒤 다시 저장하세요."));
                    view = latest;
                    continue;
                }
                var review = new EditReview(this, view, latest, new(before, current, edited));
                if (!review.Dialog.Ask() || review.Result is not { } result) continue;
                if (result == current) return;
                if (review.Reopen)
                {
                    // Invalid combinations and sensitive actions need the real editor and fresh consent.
                    if (!deleted) { view = latest; rule = result; enabling &= result.Enabled; }
                    continue;
                }
                edited = result;
                preview = review.Preview;
            }
            if (deleted || EditConfirmation.Required(current, edited))
            {
                preview ??= EditPreview.Create(latest, edited, timing);
                if (!EditConfirmation.Ask(this, current, edited, preview, deleted)) continue;
            }
            if (preview != null)
            {
                await stopTask;
                await Refresh(true);
                if (!CanRefresh) return;
                if (!CanEdit || model == null || !preview.StillCurrent(latest, model, edited, timing))
                {
                    Info(T("확인하는 동안 시각이나 설정이 바뀌어 저장하지 않았습니다. 편집 내용을 다시 확인하세요."));
                    continue;
                }
            }
            var deadline = preview?.Deadline ?? EditPreview.Next(edited, latest.Now, latest);
            if (edited.Enabled && edited.Calendar && (preview?.Expired == true || deadline == null))
            {
                Info(T("미래의 시각을 선택하세요."));
                continue;
            }
            var request = new Request(Operation.Save) { Version = latest.Data.Version,
                Rules = EditMerge.Replace(latest.Data, edited), Until = deadline };
            bool saved = await Change(request, exactVersion: true) ||
                connected && model != null && EditDrafts.Stored(edited, model.Data);
            if (!CanRefresh) return;
            if (!saved)
            {
                if (deleted) pendingCopy = edited;
                if (!deleted) { view = latest; rule = edited; enabling &= edited.Enabled; }
                continue;
            }
            // Saved first. If the approval fails, the schedule is held and still never controls other screens.
            if (!deleted && dialog.ApproveScreen is { } screen && edited.Display == screen && model != null &&
                model.Data.Version == latest.Data.Version + 1 && model.DisplayId == latest.DisplayId && EditDrafts.Stored(edited, model.Data))
                await Change(new(Operation.VerifyDisplay) { DisplayId = DisplayTargets.Approval(screen), Version = model.Data.Version }, exactVersion: true);
            fresh |= deleted;
            if (original.Rules.Length == 0 && original.Paused)
            {
                ResetScheduleFilters();
                SelectPage(0);
                Scroll.ScrollToTop();
                return;
            }
            if (enabling) return; // A switch never replaces an unrelated multi-selection.
            // New schedules and copies clear the filters so the result is visible. Edits keep the user's view.
            if (fresh) { ResetScheduleFilters(); }
            SelectPage(1); ShowList();
            var row = List.Items.OfType<RuleRow>().FirstOrDefault(r => r.Rule.Id == edited.Id);
            if (row != null && CardsActive) RevealCard(row, focus: true);
            else if (row != null) { List.SelectedItems.Clear(); List.SelectedItem = row; List.ScrollIntoView(row); }
            return;
        }
    }
    /// <summary>
    /// One row switch. Turning off always saves at once. Turning on asks Core: a quick-enable schedule saves at once,
    /// a schedule that needs review opens the editor with explicit confirmation, and an overlap offers the editor.
    /// The switch shows the requested state while the save runs and returns to the saved state on any failure.
    /// </summary>
    async void SwitchClick(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox box || box.DataContext is not RuleRow row) return;
        e.Handled = true;
        bool want = box.IsChecked == true;
        var id = row.Rule.Id;
        void Settle()
        {
            // The container could have been recycled while the service was busy.
            if (box.DataContext != row) return;
            bool confirmed = model?.Data.Rules.FirstOrDefault(r => r.Id == id)?.Enabled ?? row.Rule.Enabled;
            if (box.IsChecked == confirmed) return;
            box.SetCurrentValue(ToggleButton.IsCheckedProperty, confirmed);
            Motion.Check(box);
        }
        if (!CanEdit || model == null || Timeline.IsChecked == true) { Settle(); return; }
        var s = model.Data;
        if (s.Rules.FirstOrDefault(r => r.Id == id) is not { } rule || rule.Enabled == want) { Settle(); return; }
        bool focused = box.IsKeyboardFocused;
        bool keyboard = InputManager.Current.MostRecentInputDevice is KeyboardDevice;
        int position = CardsActive ? schedules.IndexOf(row) : List.Items.IndexOf(row);
        Request request;
        if (want)
        {
            var now = EditNow;
            var plan = ScheduleChanges.Enable(s, [id], now, TimeZoneInfo.Local, model);
            if (plan.Changed == 0)
            {
                Settle();
                if (plan.Conflicts > 0 && plan.Review == 0)
                {
                    bool noRun = EditPreview.NoRun(rule, now, model) &&
                        !s.Rules.Any(r => r.Enabled && Planner.SameTarget(rule, r) && Planner.Overlap(rule, r));
                    if (noRun && EditPreview.SkipHidesLastRun(rule, now, model)) { ClearSkip(rule); return; }
                    if (Confirm(noRun ? T("다음 실행 없음") : T("예약 겹침"), T("{0}\n편집 화면에서 예약을 수정할까요?", plan.FirstConflict!), T("편집 열기"), DialogTone.Question)) Edit(rule, false, true);
                }
                else Edit(rule, false, true);
                return;
            }
            request = EditPreview.EnableRequest(s, plan, now, model);
        }
        else request = new(Operation.Save) { Rules = s.Rules.Select(r => r.Id == id ? r with { Enabled = false } : r).ToArray(), Version = s.Version };
        bool ok = await Change(request);
        if (!ok || !connected) Settle();
        // A slow reply must not take focus from another control the user has since moved to.
        if (focused && (keyboard || List.Items.Contains(row)) && index == 1 && CanEdit && Timeline.IsChecked != true &&
            (Keyboard.FocusedElement == box && box.DataContext == row ||
             Keyboard.FocusedElement == List || Keyboard.FocusedElement is null || Keyboard.FocusedElement == this))
            FocusSwitch(id, position);
    }
    void SwitchCellFocused(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is DataGridCell cell && e.NewFocus == cell && Descendant<ScheduleSwitch>(cell) is { IsEnabled: true } toggle)
            toggle.Focus();
    }
    void FocusSwitch(Guid id, int position)
    {
        if (CardsActive)
        {
            if (schedules.Count == 0) { SearchOptions.Focus(); return; }
            var card = schedules.FirstOrDefault(r => r.Rule.Id == id) ?? schedules[Math.Clamp(position, 0, schedules.Count - 1)];
            RevealCard(card);
            if (RuleCards.ItemContainerGenerator.ContainerFromItem(card) is FrameworkElement tile)
                Descendant<ScheduleSwitch>(tile)?.Focus();
            return;
        }
        if (List.Items.Count == 0) { SearchOptions.Focus(); return; }
        var item = List.Items.OfType<RuleRow>().FirstOrDefault(r => r.Rule.Id == id) ??
            (RuleRow)List.Items[Math.Clamp(position, 0, List.Items.Count - 1)];
        if (List.ItemContainerGenerator.ContainerFromItem(item) == null)
            List.ScrollIntoView(item);
        List.UpdateLayout();
        if (List.ItemContainerGenerator.ContainerFromItem(item) is DataGridRow container && Descendant<CheckBox>(container) is { } toggle) toggle.Focus();
    }
    static TChild? Descendant<TChild>(DependencyObject parent) where TChild : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is TChild hit) return hit;
            if (Descendant<TChild>(child) is { } deep) return deep;
        }
        return null;
    }
    void Note(string text, State? before = null)
    {
        ChangeNote.Text = text;
        NoteBar.Visibility = VisibleIf(text.Length > 0);
        RememberUndo(before);
    }
    static string Names(IEnumerable<Schedule> rules, int max = 8)
    {
        var all = rules.ToArray();
        return string.Join("\n", all.Take(max).Select(r => "·  " + r.Name + "  ·  " + r.Label + "  ·  " + r.When)) +
            (all.Length > max ? "\n" + T("외 {0}건", all.Length - max) : "");
    }
    void EnableClick(object sender, RoutedEventArgs e) => ChangeEnabled(Displayed, true, Filtered ? T("검색 결과 켜기") : T("전체 켜기"));
    void DisableClick(object sender, RoutedEventArgs e) => ChangeEnabled(Displayed, false, Filtered ? T("검색 결과 끄기") : T("전체 끄기"));
    void SelectedOnClick(object sender, RoutedEventArgs e) => ChangeEnabled(Selected, true, T("선택한 예약 켜기"));
    void SelectedOffClick(object sender, RoutedEventArgs e) => ChangeEnabled(Selected, false, T("선택한 예약 끄기"));
    /// <summary>
    /// Turns the given schedules on or off. Scope is the displayed rows or the selection, never hidden rows.
    /// Turning on goes through Core: schedules that need review or overlap are skipped and listed.
    /// Nothing here pauses or resumes automation.
    /// </summary>
    async void ChangeEnabled(Schedule[] scope, bool enable, string title)
    {
        if (!CanEdit || model == null || Timeline.IsChecked == true) return;
        var s = model.Data;
        // Keep the original selection and version. A changed first run requires a fresh
        // decision even if the same number of schedules can still be enabled.
        for (int round = 0; round < 3; round++)
        {
            if (ReviewBulk(s, scope, enable, title, EditNow, round > 0) is not { } review) return;
            if (review.Request.Until is not { } due || due > EditNow)
            {
                if (await Change(review.Request)) { Note(review.Done, s); return; }
                // The deadline may have passed in transit. Never replay a failed request.
                if (review.Request.Until is not { } limit || limit > EditNow) return;
            }
            if (!CanEdit || model?.Data.Version != s.Version) { Info(T("설정이 변경됐습니다. 새로 고친 뒤 다시 시도하세요.")); return; }
        }
        Info(T("예정 시각이 지났습니다. 일정을 다시 확인하세요."));
    }

    (Request Request, string Done)? ReviewBulk(State s, Schedule[] scope, bool enable, string title, DateTimeOffset now, bool recalculated)
    {
        var saved = s.Rules.ToDictionary(r => r.Id);
        var targets = scope.Select(r => saved.GetValueOrDefault(r.Id)).OfType<Schedule>().Where(r => r.Enabled != enable).ToArray();
        if (targets.Length == 0) { Note(enable ? T("대상 예약이 이미 모두 켜져 있습니다.") : T("대상 예약이 이미 모두 꺼져 있습니다.")); return null; }
        Request request;
        Schedule[] changed;
        string notice = recalculated ? T("확인하는 동안 시각이나 설정이 바뀌어 다시 계산했습니다.") + "\n\n" : "";
        string skipped = "", caution = "";
        int review = 0, conflicts = 0, noRun = 0;
        if (enable)
        {
            var plan = ScheduleChanges.Enable(s, targets.Select(r => r.Id), now, TimeZoneInfo.Local, model);
            var after = plan.Rules.ToDictionary(r => r.Id);
            changed = targets.Where(r => after.GetValueOrDefault(r.Id)?.Enabled == true).ToArray();
            List<Schedule> needsReview = [], expired = [], held = [], blocked = [];
            foreach (var rule in targets)
            {
                if (after[rule.Id].Enabled) continue;
                if (!ScheduleChanges.CanQuickEnable(rule)) needsReview.Add(rule);
                else if (EditPreview.SkipHidesLastRun(rule, now, model)) held.Add(rule);
                else if (EditPreview.NoRun(rule, now, model)) expired.Add(rule);
                else blocked.Add(rule);
            }
            noRun = expired.Count + held.Count;
            review = needsReview.Count; conflicts = blocked.Count;
            List<string> lines = [];
            if (expired.Count > 0) lines.Add(T("다음 실행 없음 · {0}건", expired.Count) + "\n" + Names(expired, 5));
            if (held.Count > 0) lines.Add(T("건너뛰기로 남은 실행이 없습니다. 예약 목록에서 ‘건너뛰기 취소’를 선택하세요.") + "\n" + Names(held, 5));
            if (review > 0) lines.Add(T("개별 확인이 필요해 건너뜀 {0}건 · 편집 화면에서 확인한 뒤 켜세요.", review) + "\n" + Names(needsReview, 5));
            if (conflicts > 0) lines.Add(T("충돌 또는 설정 문제로 건너뜀 {0}건", conflicts) + "\n" + Names(blocked, 5));
            skipped = string.Join("\n\n", lines);
            if (changed.Length == 0) { Info(notice + T("바로 켤 수 있는 예약이 없습니다.") + (skipped.Length > 0 ? "\n\n" + skipped : "")); return null; }
            request = EditPreview.EnableRequest(s, plan, now, model);
        }
        else
        {
            changed = targets;
            var ids = targets.Select(r => r.Id).ToHashSet();
            request = new(Operation.Save) { Rules = s.Rules.Select(r => ids.Contains(r.Id) ? r with { Enabled = false } : r).ToArray(), Version = s.Version };
            // One schedule is restored by its own switch. The "in use" filter hides schedules that are already off, and
            // turning everything back on needs that filter cleared, so they count when the whole filtered list is turned off.
            bool hidden = RuleFilter.SelectedIndex == 1 && targets.Length == schedules.Count && vm != null;
            var impact = targets.Length < 2 ? new TurnOffImpact(0, 0) : TurnOffImpact.Create(
                hidden ? vm!.Filter(Search.Text, 0, false).Select(r => r.Rule) :
                scope.Select(r => saved.GetValueOrDefault(r.Id)).OfType<Schedule>());
            if (impact.Lossy)
            {
                List<string> lines = [];
                if (!s.Paused && targets.Length == s.Rules.Count(r => r.Enabled)) lines.Add(T("잠시 멈추려면 ‘모두 일시 중지’를 사용하세요."));
                lines.Add(T("다시 모두 켜도 지금 상태로 돌아가지 않습니다."));
                if (impact.AlreadyOff > 0) lines.Add(T("지금 꺼져 있는 예약 {0}건도 함께 켜집니다.", impact.AlreadyOff));
                if (impact.Review > 0) lines.Add(T("개별 확인이 필요한 예약 {0}건은 꺼진 채 남습니다.", impact.Review));
                caution = string.Join("\n", lines);
            }
        }
        string timing = "";
        if (enable && request.Until is { } first)
        {
            var ready = model?.Started.AddSeconds(s.Settings.StartWait) ?? now;
            if (first < ready)
            {
                // Keep the earlier review deadline. It is not the first executable run.
                var ids = changed.Select(r => r.Id).ToHashSet();
                var affected = request.Rules!.Where(r => ids.Contains(r.Id)).ToArray();
                var missed = affected.Where(r => EditPreview.Next(r, now, model) == first).ToArray();
                var next = ResumePreview.Create(affected, now, TimeZoneInfo.Local, ready, model).First;
                timing = "\n" + T("시작 대기로 {0} 실행을 건너뜁니다.", DateText.Upcoming(first, now)) +
                    " · " + string.Join(", ", missed.Select(r => r.Label).Distinct().Take(3));
                if (next is { } run)
                {
                    timing += "\n" + T("첫 실행 가능 시각 · {0}", DateText.Upcoming(run.Due, now)) + " · " + run.Rule.Label;
                    if (run.Rule.Action == ActionKind.MonitorOff)
                        timing += "\n" + DateText.DisplayOn(DisplayOnPlan.After(run.Rule, run.Due, request.Rules!,
                            TimeZoneInfo.Local, model), now);
                }
                else timing += "\n" + T("다음 실행 없음");
            }
            else timing = "\n" + T("첫 예정 시각 · {0}", DateText.Upcoming(first, now));
        }
        string body = notice + (enable ? T("예약 {0}건을 켭니다.", changed.Length) : T("예약 {0}건을 끕니다.", changed.Length)) +
            timing + "\n" + Names(changed) +
            (skipped.Length > 0 ? "\n\n" + skipped : "");
        bool running = !s.Paused;
        var note = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            FontWeight = enable && running || caution.Length > 0 ? FontWeights.SemiBold : FontWeights.Normal,
            Text = enable ? running ? T("자동화가 실행 중입니다. 켜진 예약은 적용 직후 실행될 수 있습니다.") : T("자동화는 일시 중지 상태로 유지됩니다. 이 작업으로 재개되지 않습니다.") :
                (caution.Length > 0 ? caution + "\n" : "") + T("이미 전달된 요청은 취소하지 못할 수 있습니다.")
        };
        note.SetResourceReference(TextBlock.ForegroundProperty, enable && running || caution.Length > 0 ? "Alert" : "Muted");
        if (!Dialogs.Confirm(this, title, body, note, enable ? T("켜기") : T("끄기"), 560, enable && running ? DialogTone.Warning : DialogTone.Question)) return null;
        string done = enable ? T("예약 {0}건을 켰습니다.", changed.Length) : T("예약 {0}건을 껐습니다.", changed.Length);
        if (noRun > 0) done += "  ·  " + T("다음 실행 없음 · {0}건", noRun);
        return (request, done + (review + conflicts > 0 ? "  ·  " + T("건너뜀 · 개별 확인 {0}건 · 충돌 등 {1}건", review, conflicts) : ""));
    }
    void DeleteClick(object sender, RoutedEventArgs e) => DeleteSchedules(Selected);
    async void DeleteSchedules(Schedule[] selected)
    {
        if (!CanEdit || model == null) return;
        var s = model.Data;
        if (selected.Length == 0) { Info(T("목록에서 예약을 먼저 선택하세요.")); return; }
        var ids = selected.Select(r => r.Id).ToHashSet();
        int position = CardsActive ? schedules.ToList().FindIndex(r => ids.Contains(r.Rule.Id)) : -1;
        var question = T("선택한 예약 {0}건을 삭제합니다.\n\n{1}", ids.Count, Names(selected, 10));
        if (ids.Count >= 2)
            question += "\n\n" + T("삭제할 예약을 담은 백업 1개를 24시간 보호합니다. 필요한 경우 이전 백업을 교체합니다.");
        if (!Confirm(T("예약 삭제"), question, T("삭제"), DialogTone.Danger)) return;
        if (await Change(new(Operation.Save) { Rules = s.Rules.Where(r => !ids.Contains(r.Id)).ToArray(), Version = s.Version }))
        {
            Note(T("예약 {0}건을 삭제했습니다.", ids.Count), s);
            if (position >= 0 && CardsActive && index == 1 && CanEdit)
            {
                if (schedules.Count > 0) RevealCard(schedules[Math.Min(position, schedules.Count - 1)], focus: true);
                else NewRule.Focus();
            }
        }
    }
    async void ClearScreenApprovals(object sender, RoutedEventArgs e)
    {
        if (!CanEdit || model is not { } s || !DisplayTargets.Approvals(s.Data.VerifiedDisplays).Any()) return;
        if (!Confirm(T("화면별 승인 해제"), T("선택한 화면만 제어하는 예약은 다시 승인할 때까지 실행되지 않습니다. 전체 장비 검증 기록은 유지됩니다."), T("검증 해제"))) return;
        await Change(new(Operation.RevokeDisplay) { DisplayId = DisplayTargets.ClearScreens, Version = s.Data.Version });
    }
    async void VerifyDisplay(object sender, RoutedEventArgs e)
    {
        if (!CanEdit || model == null || demo || model.DisplayId == "") return;
        var s = model;
        bool revoke = s.Data.VerifiedDisplays.Contains(s.DisplayId);
        if (revoke && DisplayTargets.Approvals(s.Data.VerifiedDisplays).Any() &&
            !Confirm(T("검증 해제"), T("무인 제어와 화면별 승인을 모두 해제합니다."), T("검증 해제"))) return;
        if (!revoke)
        {
            var ok = new CheckBox { Content = new TextBlock { Text = T("로그인 전 및 잠금 중 모든 화면에서 왕복 시험을 마쳤습니다."), TextWrapping = TextWrapping.Wrap } };
            if (!Dialogs.Confirm(this, T("무인 화면 제어 승인"),
                T("장비 구성 {0}\n\n이 설정은 하드웨어 시험 결과를 기록합니다. 자동 검증하지 않습니다.\nDDC/CI D6 모드 04와 01을 사용합니다. 일부 화면은 꺼진 뒤 원격으로 켤 수 없습니다.\n각 상태별 10회 이상 실제 장비 시험을 완료한 경우에만 승인하세요.", s.DisplayId[..Math.Min(12, s.DisplayId.Length)]),
                ok, T("승인"))) return;
        }
        await Change(new(revoke ? Operation.RevokeDisplay : Operation.VerifyDisplay) { DisplayId = s.DisplayId, Version = s.Data.Version });
    }
    /// <summary>Manual and automatic backups share one verified snapshot, so a new backup replaces the previous one.</summary>
    async void BackupClick(object sender, RoutedEventArgs e)
    {
        if (!CanEdit || model == null) return;
        if (model.Diagnostics?.LastBackup is { } b &&
            !Confirm(T("기존 백업 대체"), T("새 백업이 {0}에 만든 기존 백업을 대체합니다.\n백업에는 예약, 설정, 실행 기록이 들어 있습니다. 계속하시겠습니까?", Ui.Local(b, "yyyy-MM-dd HH:mm")), T("백업 만들기"))) return;
        if (await Change(new(Operation.Backup))) Info(T("로컬 데이터 폴더에 검증된 백업을 저장했습니다."));
    }
    /// <summary>Exports every schedule and the program settings, read fresh from the service.</summary>
    async void ExportClick(object sender, RoutedEventArgs e)
    {
        if (!CanEdit || model == null) return;
        long version = model.Data.Version;
        var picker = Testing ? PickExportFile : null;
        string? path = picker?.Invoke();
        if (picker == null)
        {
            var dialog = new SaveFileDialog { Filter = T("WinAutoTask 설정") + "|*.json", FileName = "WinAutoTask-" + DateTime.Today.ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture) };
            if (dialog.ShowDialog(this) == true) path = dialog.FileName;
        }
        if (path == null || !CanRefresh || working) return;
        // The picker runs a nested message loop. Recheck the operator and the configuration
        // after it closes, before touching the destination, even if polling has just succeeded.
        working = true;
        Controls();
        try
        {
            await Refresh();
            if (!CanRefresh) return;
            if (!connected || vm is not { Writable: true } || model is not { ClockHold: false } view)
            { Info(T("현재 설정을 읽지 못했습니다. 다시 시도하세요.")); return; }
            var data = view.Data;
            if (data.Version != version) { Info(T("설정이 변경됐습니다. 새로 고친 뒤 다시 시도하세요.")); return; }
            var output = new Configuration(1, data.Settings, data.Rules.Select(ScheduleChanges.Portable).ToArray());
            await ExportFile.WriteAsync(path, JsonSerializer.Serialize(output, new JsonSerializerOptions(Json.Options) { WriteIndented = true }));
            Info(T("예약 {0}건과 프로그램 설정을 내보냈습니다. 이 파일에는 경로, 키 조합, 알림 문구가 포함될 수 있습니다.", data.Rules.Length));
        }
        catch (Exception) { Info(T("저장 권한과 경로를 확인하세요.")); }
        finally { working = false; Controls(); }
    }
    static string ImportProblem(Exception ex)
    {
        string generic = T("파일 크기(1 MiB), 형식 버전, 인코딩 또는 읽기 권한을 확인하세요.");
        return ex is InvalidDataException && ex.Message.Length > 0 && ex.Message != new InvalidDataException().Message ? ex.Message : generic;
    }
    // Check the length through the same handle used to read. Bound the second
    // read too, even if the file was replaced while the preview was open.
    internal static async Task<byte[]> ReadImport(string path)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (stream.Length > 1048576) throw new InvalidDataException(T("1 MiB 이하 파일만 가져올 수 있습니다."));
        var data = new byte[checked((int)stream.Length)];
        await stream.ReadExactlyAsync(data);
        return data;
    }

    /// <summary>
    /// Reads TXT or JSON, shows the review window and saves exactly the previewed result as one versioned save.
    /// The file must be unchanged between preview and apply.
    /// </summary>
    async void ImportClick(object sender, RoutedEventArgs e)
    {
        if (!CanEdit || model == null) return;
        var basis = model;
        var state = basis.Data;
        var picker = Testing ? PickImportFile : null;
        string? path = picker?.Invoke();
        if (picker == null)
        {
            var file = new OpenFileDialog { Filter = T("기존 설정 및 WinAutoTask") + "|*.txt;*.json" };
            if (file.ShowDialog(this) == true) path = file.FileName;
        }
        if (path == null) return;
        try
        {
            string alt = Path.Combine(Path.GetDirectoryName(path)!, "a.txt");
            if (path.EndsWith(".txt", StringComparison.OrdinalIgnoreCase) && File.Exists(alt)
                && !path.Equals(alt, StringComparison.OrdinalIgnoreCase) &&
                !Confirm(T("가져올 파일 확인"), T("이 폴더에는 원본이 우선 읽는 a.txt도 있습니다. 지금 선택한 파일만 읽을까요?"), T("선택한 파일만 읽기"), DialogTone.Question)) return;
            byte[] data = await ReadImport(path);
            string text;
            try { text = Migration.Decode(data); }
            catch (DecoderFallbackException) { if (!Confirm(T("문자 인코딩"), T("UTF-8로 읽을 수 없습니다. CP949로 다시 읽을까요?"), T("CP949로 읽기"), DialogTone.Question)) return; text = Migration.Decode(data, true); }
            bool isJson = path.EndsWith(".json", StringComparison.OrdinalIgnoreCase);
            var today = DateOnly.FromDateTime(DateTime.Today);
            var plan = await Task.Run(() => isJson ? ScheduleChanges.FromJson(text) : Migration.Parse(text, state.Settings, today));
            if (!CanRefresh || !CanEdit || model?.Data.Version != state.Version)
            {
                if (CanRefresh) Info(T("설정이 변경됐습니다. 새로 고친 뒤 다시 시도하세요."));
                return;
            }
            var review = new ImportReview(state, plan, isJson, Path.GetFileName(path), demo, basis.DisplayId, basis: basis) { Owner = this };
            bool? shown = Testing && ShowImport is { } hook ? hook(review) : review.ShowDialog();
            if (shown != true || review.Result is not { Error: null } preview) return;
            var check = await ReadImport(path);
            if (!data.AsSpan().SequenceEqual(check)) { Info(T("파일이 변경되었습니다. 다시 선택하세요.")); return; }
            if (preview.Request is not { } request) { Info(T("선택된 변경 사항이 없습니다.")); return; }
            bool changed = false;
            if (!await Change(request, exactVersion: true, stillReviewed: current =>
                {
                    changed = !review.SameForecast(current);
                    return !changed;
                }))
            {
                if (changed) Info(T("미리 보기 결과가 바뀌었습니다. 내용을 다시 확인하세요."));
                return;
            }
            int deferred = preview.Rows.Count(r => r.HeldOff || r.Recovery?.Kind == DisplayImpactKind.Limit);
            string held = deferred > 0 ? "  ·  " + T("끄기 보류 {0}건", deferred) : "";
            if (request.Op == Operation.Settings)
            {
                ShowNote(T("설정 {0}건 변경", review.SettingDifferences.Count) + "  ·  " + T("예약 순서와 기존 백업을 유지합니다."));
                return;
            }
            ResetScheduleFilters();
            if (preview.Replacement is { } replacement)
            {
                SelectPage(1); ShowList();
                Note(T("교체 전 백업을 저장했습니다. 예약 {0}건을 확인한 뒤 자동화를 재개하세요.", replacement.Length) + held);
                return;
            }
            int on = preview.Added.Count(r => r.Enabled);
            TableMode.IsChecked = true;
            SelectPage(1); ShowList();
            // Keep existing schedules out of the selection for bulk actions on new rows.
            var ids = preview.Added.Select(r => r.Id).ToHashSet();
            List.SelectedItems.Clear();
            foreach (var row in List.Items.OfType<RuleRow>().Where(r => ids.Contains(r.Rule.Id))) List.SelectedItems.Add(row);
            if (List.SelectedItem != null) List.ScrollIntoView(List.SelectedItem);
            int adjusted = preview.Starts.Count(s => s.Selected);
            Note(T("가져오기를 마쳤습니다. 예약 {0}건 추가 · 켜짐 {1}건 · 꺼짐 {2}건", preview.Added.Length, on, preview.Added.Length - on) + held +
                (adjusted > 0 ? "  ·  " + T("기존 켜기 시작일 {0}건 변경", adjusted) : "") +
                (request.Settings != null ? "  ·  " + T("설정 {0}건 변경", review.SettingDifferences.Count) : ""));
        }
        catch (Exception ex) { Info(ImportProblem(ex)); }
    }
}
static class Dialogs
{
    /// <summary>UI check hook. When set, confirmations and notices return its answer instead of opening a window.</summary>
    static Func<string, bool>? testAnswer;
    internal static Func<string, bool>? Answer
    {
        get => Application.Current is App { OffscreenCheck: true } ? testAnswer : null;
        set => testAnswer = value;
    }
    static Func<FluentDialog, bool?>? testPresent;
    /// <summary>
    /// Offscreen capture hook. When set, every dialog is built for real and handed to it instead of ShowDialog.
    /// Return true to confirm. A CheckBox input must still be ticked. <see cref="Answer"/> takes precedence.
    /// </summary>
    internal static Func<FluentDialog, bool?>? Present
    {
        get => Application.Current is App { OffscreenCheck: true } ? testPresent : null;
        set => testPresent = value;
    }
    /// <summary>Builds a dialog without showing it. Use it to render or inspect the real window.</summary>
    internal static FluentDialog Create(Window? owner, string title, string message, string action, string? cancel = null,
        DialogTone tone = DialogTone.Info, FrameworkElement? input = null, double width = 480) =>
        new(owner, title, message, action, cancel, tone, input, width);
    /// <summary>One-button notice. Enter, Space and Escape close it.</summary>
    public static void Info(Window owner, string message, string? title = null)
    {
        if (Answer is { } answer) { answer(message); return; }
        Create(owner, title ?? "WinAutoTask", message, T("확인")).Ask();
    }
    /// <summary>Confirmation with a named action. Cancel has focus first.</summary>
    public static bool Ask(Window owner, string title, string message, string action, DialogTone tone = DialogTone.Warning, string? cancel = null)
    {
        if (Answer is { } answer) return answer(title + "\n" + message);
        return Create(owner, title, message, action, cancel ?? T("취소"), tone).Ask();
    }
    /// <summary>Modal confirmation with an input. A CheckBox input must be ticked before the action button is enabled.</summary>
    public static bool Confirm(Window owner, string title, string message, FrameworkElement? input, string action, double width = 510,
        DialogTone tone = DialogTone.Warning, string? cancel = null, string? summary = null)
    {
        if (Answer is { } answer) return answer(title + "\n" + message);
        return Create(owner, title, message, action, cancel ?? T("취소"), tone, input, width).WithSummary(summary).Ask();
    }
    /// <summary>Renames a dialog button when the choice in the dialog changes what it does.</summary>
    internal static void Rename(Button button, string label)
    {
        if (button.Content is TextBlock text) text.Text = label;
        AutomationProperties.SetName(button, label);
    }
}
