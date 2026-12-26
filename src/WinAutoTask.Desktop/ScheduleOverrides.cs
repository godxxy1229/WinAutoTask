using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using WinAutoTask.Core;
using static WinAutoTask.Core.I18n;

namespace WinAutoTask.Desktop;

public partial class MainWindow
{
    // One local undo without a second copy of the profile on disk. A remote
    // edit, a pause, or an unconfirmed save invalidates the operation.
    sealed record UndoState(long Version, long Expires, Schedule[] Rules, DateTimeOffset? Until = null);
    UndoState? undo;
    readonly System.Windows.Threading.DispatcherTimer undoTimer = new();
    /// <summary>How long an undo is offered. Only the offscreen checks shorten it.</summary>
    internal int UndoMilliseconds { get; set; } = 60000;

    DateTimeOffset OverrideTime(Snapshot view)
    {
        var now = EditNow;
        return now > view.Now ? now : view.Now;
    }

    // Check both clocks again after any queued read. The service checks Until during the save.
    async Task<bool> SaveOverride(long version, Schedule[] rules, DateTimeOffset? deadline, bool reopenOnExpiry = false)
    {
        bool expired = false;
        bool InTime(Snapshot latest)
        {
            expired = deadline is { } due && due <= OverrideTime(latest);
            return !expired;
        }
        if (model is not { } current) return false;
        var request = new Request(Operation.Save) { Version = version, Rules = rules, Until = deadline };
        if (InTime(current) && await Change(request, stillReviewed: InTime)) return true;
        if (expired && !reopenOnExpiry) Info(T("예정 시각이 지났습니다. 일정을 다시 확인하세요."));
        return false;
    }

    // Once the first changed run is due, restoring the old list would only reverse part of the decision.
    void NoteOverride(string text, State before, DateTimeOffset? deadline)
    {
        Note(text, before);
        if (undo == null || model == null || deadline is not { } due) return;
        undo = undo with { Until = due };
        var left = due - OverrideTime(model);
        if (left <= TimeSpan.Zero) UpdateUndo();
        else if (left < undoTimer.Interval) undoTimer.Interval = left + TimeSpan.FromMilliseconds(50);
    }

    void RememberUndo(State? before)
    {
        undoTimer.Stop();
        UndoButton.ClearValue(AutomationProperties.HelpTextProperty);
        undo = before != null && viewVersion == before.Version + 1 && index == 1 && CanEdit
            ? new(viewVersion, Environment.TickCount64 + UndoMilliseconds, before.Rules) : null;
        UpdateUndo();
        // Keep only the latest snapshot. A pending delay per edit would retain every
        // version of the rule list for a minute during repeated changes.
        if (undo != null)
        {
            undoTimer.Interval = TimeSpan.FromMilliseconds(UndoMilliseconds + 50);
            undoTimer.Start();
        }
    }
    void UpdateUndo()
    {
        if (undo is { } step && (!HasData || model?.CanEdit != true ||
            step.Version != model.Data.Version || step.Expires <= Environment.TickCount64 ||
            step.Until is { } due && due <= OverrideTime(model)))
        {
            // The message goes with its button. Note() replaces the undo first, so a newer message is never closed here.
            undo = null;
            undoTimer.Stop();
            ChangeNote.Text = "";
            NoteBar.Visibility = Visibility.Collapsed;
        }
        UndoButton.Visibility = VisibleIf(undo != null);
        UndoButton.IsEnabled = CanEdit;
        // Controls() runs this after every refresh, connection change and save. The Home delay link and the
        // day-off button follow the same state without another call in the shared window code.
        ShowDelayLink();
        ShowDayOffButton();
    }
    async void UndoClick(object sender, RoutedEventArgs e)
    {
        UpdateUndo();
        if (!CanEdit || undo is not { } step || model == null) return;
        var current = model.Data.Rules.ToDictionary(r => r.Id);
        int review = 0;
        var rules = step.Rules.Select(old =>
        {
            bool active = current.TryGetValue(old.Id, out var saved) && saved.Enabled;
            // Deleting or disabling a sensitive task must not create a path to
            // enable it without confirming it in the editor.
            if (old.Enabled && !active && !ScheduleChanges.CanQuickEnable(old))
            {
                review++;
                return old with { Enabled = false };
            }
            // A Home delay that was still valid before the undone change can be cancelled again afterwards.
            return DisplayDelay.Revert(old, saved);
        }).ToArray();
        if (review > 0 && !Confirm(T("실행 취소"), T("개별 확인이 필요한 예약 {0}건은 꺼진 상태로 복구합니다. 편집에서 다시 켜세요.", review),
            T("복구"), cancel: T("돌아가기"))) return;
        if (rules.Any(r => r.Enabled && !ScheduleChanges.CanQuickEnable(r) && current.TryGetValue(r.Id, out var saved) &&
            saved.SkipUntil > model.Now && (r.SkipUntil == null || r.SkipUntil < saved.SkipUntil)) &&
            !Confirm(T("건너뛰기 취소"), T("다음 예약부터 다시 실행합니다. 지난 예약은 실행하지 않습니다."), T("건너뛰기 취소"),
                cancel: T("돌아가기"))) return;
        UpdateUndo();
        if (undo != step) return;
        if (await SaveOverride(step.Version, rules, step.Until))
            Note(review > 0 ? T("변경을 취소했습니다. 개별 확인이 필요한 예약 {0}건은 꺼져 있습니다.", review) : T("변경을 취소했습니다."));
    }

    void ListSkip(object sender, RoutedEventArgs e)
    {
        if (Selected is not [var rule]) return;
        if (rule.Enabled) SkipOptions(rule, true);
        else ClearSkip(rule);
    }

    // A disabled schedule can only have its skip removed. It cannot acquire a new one.
    internal static bool CanManageSkip(Schedule rule, DateTimeOffset? now) =>
        rule.Calendar && (rule.Enabled || rule.SkipUntil > now);

    void ShowSkipButton(Schedule[] picked)
    {
        SkipButton.Visibility = VisibleIf(picked is [var rule] && CanManageSkip(rule, model?.Now));
        SkipButton.Content = picked is [{ Enabled: false }] ? T("건너뛰기 취소") : T("건너뛰기");
    }
    async void QuickSkip(Schedule rule)
    {
        if (!CanEdit || model is not { } snapshot) return;
        var plan = SkipPlan.Create(snapshot, rule.Id, TimeZoneInfo.Local);
        if (plan.Skipped is not [var item]) { Info(T("건너뛸 예정이 없습니다.")); return; }
        string after = SkipPicker.After(plan.Preview(snapshot, TimeZoneInfo.Local), snapshot.Now.LocalDateTime.Year);
        if (!Confirm(T("이번 실행만 건너뛰기"), T("{0}\n{1} 실행만 건너뜁니다.", rule.Name, Ui.Local(item.Due, "yyyy-MM-dd HH:mm:ss")) + "\n" + after,
            T("건너뛰기"), DialogTone.Question, T("돌아가기"))) return;
        await ApplySkip(snapshot, plan);
    }
    async void ClearSkip(Schedule rule)
    {
        if (!CanEdit || model is not { } s || !s.Data.Rules.Contains(rule) || !(rule.SkipUntil > s.Now)) return;
        string message = rule.Enabled ? T("‘{0}’의 다음 예약부터 다시 실행합니다. 지난 예약은 실행하지 않습니다.", rule.Name) :
            T("‘{0}’의 건너뛰기만 취소합니다. 예약은 꺼진 상태로 유지됩니다.", rule.Name);
        if (!Confirm(T("건너뛰기 취소"), message, T("건너뛰기 취소"), cancel: T("돌아가기"))) return;
        await ApplySkip(s, SkipPlan.Create(s, rule.Id, TimeZoneInfo.Local, clear: true), rule);
    }
    async void SkipOptions(Schedule rule, bool fromList = false)
    {
        if (!CanEdit || model is not { } s || !s.Data.Rules.Contains(rule)) return;
        var picker = new SkipPicker(s, rule, fromList);
        if (!picker.Dialog(this).Ask() || picker.Plan is not { Changed: > 0 } plan) return;
        await ApplySkip(s, plan, picker.Clearing ? rule : null);
    }
    async Task ApplySkip(Snapshot view, SkipPlan plan, Schedule? clearing = null)
    {
        // A clear has no newly skipped slots. Bound it by the first run it gives back,
        // or by the original skip's end if the skip covers no remaining run.
        DateTimeOffset? deadline = clearing?.SkipUntil;
        if (clearing == null) deadline = plan.Skipped.Length > 0 ? plan.Skipped[0].Due : null;
        else if (SkipPlan.Next(view, clearing with { SkipUntil = null }, TimeZoneInfo.Local) is { } next && next.Due < deadline)
            deadline = next.Due;
        if (plan.Changed == 0 || deadline == null)
        { Info(T("예정 시각이 지났습니다. 일정을 다시 확인하세요.")); return; }
        if (await SaveOverride(view.Data.Version, plan.Rules, deadline))
            NoteOverride(clearing != null ? T("건너뛰기를 취소했습니다.") : T("예약 {0}건에 건너뛰기를 적용했습니다.", plan.Changed),
                view.Data, deadline);
    }
}

/// <summary>A bounded local preview. Nothing is written until the dialog is confirmed.</summary>
internal sealed class SkipPicker : StackPanel
{
    readonly Snapshot snapshot;
    readonly Schedule rule;
    readonly ComboBox mode = new();
    readonly CheckBox group = new() { Margin = new(0, 8, 0, 2) };
    readonly DatePicker date = new() { Width = 160, VerticalAlignment = VerticalAlignment.Center, Margin = new(0, 4, 12, 4) };
    readonly ClockField hours = new() { Width = 72 }, minutes = new() { Width = 72 };
    readonly TextBlock summary = new() { TextWrapping = TextWrapping.Wrap, Margin = new(0, 10, 0, 0) };
    readonly TextBlock warning = new() { TextWrapping = TextWrapping.Wrap, FontWeight = FontWeights.SemiBold, Margin = new(0, 6, 0, 2) };
    readonly WrapPanel end = new() { Margin = new(0, 6, 0, 2) };
    internal SkipPlan? Plan { get; private set; }
    /// <summary>Null while nothing is skipped and while a skip is being cancelled.</summary>
    internal SkipPreview? Preview { get; private set; }
    internal string Text => summary.Text;
    internal string Warning => warning.Text;
    internal bool Clearing => mode.SelectedIndex == 3;
    internal Action? Changed;

    internal SkipPicker(Snapshot snapshot, Schedule rule, bool fromList)
    {
        this.snapshot = snapshot;
        this.rule = rule;
        var now = snapshot.Now.LocalDateTime;
        Language = date.Language = Ui.Xml;
        mode.Items.Add(T("이번 실행만 건너뛰기"));
        mode.Items.Add(T("오늘 남은 실행 건너뛰기"));
        mode.Items.Add(T("지정 시각까지 건너뛰기"));
        if (rule.SkipUntil > snapshot.Now) mode.Items.Add(T("건너뛰기 취소"));
        mode.SelectedIndex = fromList ? mode.Items.Count == 4 ? 3 : 0 : 1;
        AutomationProperties.SetName(mode, T("건너뛰기 기간"));
        AutomationProperties.SetName(date, T("종료 날짜"));
        AutomationProperties.SetLiveSetting(summary, AutomationLiveSetting.Polite);
        AutomationProperties.SetLiveSetting(warning, AutomationLiveSetting.Polite);
        warning.SetResourceReference(TextBlock.ForegroundProperty, "Alert");
        var suggested = SkipPlan.Next(snapshot, rule, TimeZoneInfo.Local);
        var local = suggested is { Due.Year: <= 2099 } next ? next.Due.LocalDateTime.AddHours(1) : now.AddHours(1);
        date.DisplayDateStart = now.Date;
        date.DisplayDateEnd = new DateTime(2099, 12, 31);
        date.SelectedDate = local.Year <= 2099 ? local.Date : now.Date;
        minutes.Configure(T("분"), 60, local.Minute, null);
        hours.Configure(T("시"), 24, local.Hour, minutes);
        // Let the complete time wrap below the date on a narrow or scaled display.
        var time = new StackPanel { Orientation = Orientation.Horizontal };
        time.Children.Add(hours);
        time.Children.Add(new TextBlock { Text = ":", FontSize = 28, VerticalAlignment = VerticalAlignment.Center });
        time.Children.Add(minutes);
        end.Children.Add(date); end.Children.Add(time);
        group.Content = new TextBlock { Text = T("같은 기간의 모든 모니터 끄기 예약에 적용"), TextWrapping = TextWrapping.Wrap };
        group.Visibility = rule.Action == ActionKind.MonitorOff ? Visibility.Visible : Visibility.Collapsed;
        // The warning sits right under the end date, so it stays in view when the dialog is short.
        Children.Add(mode); Children.Add(end); Children.Add(warning); Children.Add(group); Children.Add(summary);
        hours.Changed = minutes.Changed = Refresh;
        date.SelectedDateChanged += (_, _) => Refresh();
        date.DateValidationError += (_, e) => { e.ThrowException = false; date.SelectedDate = null; };
        mode.SelectionChanged += (_, _) => Refresh();
        group.Checked += (_, _) => Refresh();
        group.Unchecked += (_, _) => Refresh();
        Refresh();
    }

    /// <summary>The dialog around this picker. The action button names a cancelled skip, so the other button only goes back.</summary>
    internal FluentDialog Dialog(Window? owner)
    {
        var dialog = Dialogs.Create(owner, T("건너뛰기"), rule.Name + "  ·  " + rule.When, T("적용"), T("돌아가기"),
            DialogTone.Question, this, 510);
        Changed = () =>
        {
            Dialogs.Rename(dialog.PrimaryButton, Clearing ? T("건너뛰기 취소") : T("적용"));
            AutomationProperties.SetHelpText(dialog.PrimaryButton, Warning);
            dialog.PrimaryButton.IsEnabled = Plan is { Changed: > 0 };
        };
        Changed();
        return dialog;
    }

    void Refresh()
    {
        bool custom = mode.SelectedIndex == 2;
        end.Visibility = custom ? Visibility.Visible : Visibility.Collapsed;
        group.IsEnabled = mode.SelectedIndex is 1 or 2;
        group.Visibility = rule.Action == ActionKind.MonitorOff && group.IsEnabled ? Visibility.Visible : Visibility.Collapsed;
        var now = snapshot.Now;
        var zone = TimeZoneInfo.Local;
        DateTimeOffset? through = mode.SelectedIndex switch
        {
            1 => Planner.Resolve(DateOnly.FromDateTime(now.LocalDateTime), new TimeOnly(23, 59, 59), zone),
            2 when date.SelectedDate is { Year: <= 2099 } d && hours.Number is { } h && minutes.Number is { } m =>
                Planner.Resolve(DateOnly.FromDateTime(d), new TimeOnly(h, m), zone),
            _ => null
        };
        bool invalid = mode.SelectedIndex is 1 or 2 && (through == null || through <= now);
        Plan = invalid ? null : SkipPlan.Create(snapshot, rule.Id, zone, through,
            group.IsEnabled && group.IsChecked == true, Clearing);
        Preview = Plan is { Changed: > 0 } plan && !Clearing ? plan.Preview(snapshot, zone, through) : null;
        warning.Text = Preview is { Long: true } ? T("일주일 넘게 건너뜁니다. 종료 날짜와 연도를 확인하세요.") : "";
        warning.Visibility = warning.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        summary.Text = invalid ? T("미래의 유효한 날짜와 시각을 입력하세요.") :
            Plan is not { Changed: > 0 } ? T("건너뛸 예정이 없습니다.") :
            Preview is not { } preview ? T("다음 예약부터 다시 실행합니다. 지난 예약은 실행하지 않습니다.") :
            Describe(Plan.Changed, preview, through ?? Plan.Skipped[0].Due, now.LocalDateTime.Year);
        summary.SetResourceReference(TextBlock.ForegroundProperty, Plan is { Changed: > 0 } ? "Ink" : "Alert");
        if (Window.GetWindow(this) is FluentDialog { IsLoaded: true } window) window.SizeToContent = SizeToContent.Height;
        Changed?.Invoke();
    }

    static string Describe(int schedules, SkipPreview preview, DateTimeOffset end, int year)
    {
        int more = preview.Runs - preview.First.Length;
        return T("대상 {0}건 · {1}까지", schedules, Ui.Local(end, "yyyy-MM-dd (ddd) HH:mm:ss")) + "\n" +
            T("건너뛸 실행 {0:N0}회", preview.Runs) + "\n" +
            string.Join("\n", preview.First.Select(o => DateText.Local(o.Due, year, "MM.dd HH:mm:ss") + "   " + o.Rule.Name)) +
            (more > 0 ? "\n" + T("외 {0}건", more.ToString("N0", Ui.Culture)) : "") + "\n" + After(preview, year);
    }

    /// <summary>When the skipped schedules run again.</summary>
    internal static string After(SkipPreview preview, int year) => preview.Next is { } next
        ? T("건너뛴 뒤 다음 실행 · {0} · {1}", DateText.Local(next.Due, year, "MM.dd (ddd) HH:mm:ss"), next.Rule.Name)
        : T("건너뛴 뒤 예정된 실행이 없습니다.");
}
