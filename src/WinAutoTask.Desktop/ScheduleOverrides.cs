using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using WinAutoTask.Core;
using static WinAutoTask.Core.I18n;

namespace WinAutoTask.Desktop;

public partial class MainWindow
{
    // One local undo. No timer or second copy of the profile on disk. A remote
    // edit, a pause, or an unconfirmed save invalidates the operation.
    sealed record UndoState(long Version, long Expires, Schedule[] Rules);
    UndoState? undo;

    void RememberUndo(State? before)
    {
        undo = before != null && viewVersion == before.Version + 1 && index == 1 && CanEdit
            ? new(viewVersion, Environment.TickCount64 + 60000, before.Rules) : null;
        UpdateUndo();
    }
    void UpdateUndo()
    {
        if (!connected || model?.CanEdit != true || undo is { } step &&
            (step.Version != model.Data.Version || step.Expires < Environment.TickCount64)) undo = null;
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
            T("복구"))) return;
        if (rules.Any(r => r.Enabled && !ScheduleChanges.CanQuickEnable(r) && current.TryGetValue(r.Id, out var saved) &&
            saved.SkipUntil > model.Now && (r.SkipUntil == null || r.SkipUntil < saved.SkipUntil)) &&
            !Confirm(T("건너뛰기 취소"), T("다음 예약부터 다시 실행합니다. 지난 예약은 실행하지 않습니다."), T("건너뛰기 취소"))) return;
        UpdateUndo();
        if (undo != step) return;
        if (await Change(new(Operation.Save) { Version = step.Version, Rules = rules }))
            Note(review > 0 ? T("변경을 취소했습니다. 개별 확인이 필요한 예약 {0}건은 꺼져 있습니다.", review) : T("변경을 취소했습니다."));
    }

    void ListSkip(object sender, RoutedEventArgs e)
    {
        if (Selected is [var rule]) SkipOptions(rule, true);
    }
    async void QuickSkip(Schedule rule)
    {
        if (!CanEdit || model is not { } snapshot) return;
        var plan = SkipPlan.Create(snapshot.Data, rule.Id, snapshot.Now, TimeZoneInfo.Local);
        if (plan.Skipped is not [var item]) { Info(T("건너뛸 예정이 없습니다.")); return; }
        if (!Confirm(T("이번 실행만 건너뛰기"), T("{0}\n{1} 실행만 건너뜁니다.", rule.Name, Ui.Local(item.Due, "yyyy-MM-dd HH:mm:ss")), T("건너뛰기"), DialogTone.Question)) return;
        await ApplySkip(snapshot.Data, plan, false);
    }
    async void ClearSkip(Schedule rule)
    {
        if (!CanEdit || model is not { } s || !Confirm(T("건너뛰기 취소"), T("‘{0}’의 다음 예약부터 다시 실행합니다. 지난 예약은 실행하지 않습니다.", rule.Name), T("건너뛰기 취소"))) return;
        await ApplySkip(s.Data, SkipPlan.Create(s.Data, rule.Id, s.Now, TimeZoneInfo.Local, clear: true), true);
    }
    async void SkipOptions(Schedule rule, bool fromList = false)
    {
        if (!CanEdit || model is not { } s) return;
        var picker = new SkipPicker(s, rule, fromList);
        var dialog = Dialogs.Create(this, T("건너뛰기"), rule.Name + "  ·  " + rule.When, T("적용"), T("취소"),
            DialogTone.Question, picker, 510);
        picker.Changed = () => dialog.PrimaryButton.IsEnabled = picker.Plan is { Changed: > 0 };
        picker.Changed();
        if (!dialog.Ask() || picker.Plan is not { Changed: > 0 } plan) return;
        await ApplySkip(s.Data, plan, picker.Clearing);
    }
    async Task ApplySkip(State state, SkipPlan plan, bool clearing)
    {
        if (plan.Changed == 0 || plan.Skipped.Any(o => o.Due <= DateTimeOffset.Now))
        { Info(T("예정 시각이 지났습니다. 일정을 다시 확인하세요.")); return; }
        // The service rechecks this deadline while it holds the scheduler lock.
        if (await Change(new(Operation.Save) { Rules = plan.Rules, Version = state.Version,
            Until = clearing ? null : plan.Skipped[0].Due }))
            Note(clearing ? T("건너뛰기를 취소했습니다.") : T("예약 {0}건에 건너뛰기를 적용했습니다.", plan.Changed), state);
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
    readonly WrapPanel end = new() { Margin = new(0, 6, 0, 2) };
    internal SkipPlan? Plan { get; private set; }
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
        var suggested = Planner.Next(rule, snapshot.Now, TimeZoneInfo.Local).FirstOrDefault();
        var local = suggested.Rule == null || suggested.Due.Year > 2099 ? now.AddHours(1) : suggested.Due.LocalDateTime.AddHours(1);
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
        Children.Add(mode); Children.Add(end); Children.Add(group); Children.Add(summary);
        hours.Changed = minutes.Changed = Refresh;
        date.SelectedDateChanged += (_, _) => Refresh();
        date.DateValidationError += (_, e) => { e.ThrowException = false; date.SelectedDate = null; };
        mode.SelectionChanged += (_, _) => Refresh();
        group.Checked += (_, _) => Refresh();
        group.Unchecked += (_, _) => Refresh();
        Refresh();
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
            2 when date.SelectedDate is { } d && hours.Number is { } h && minutes.Number is { } m =>
                Planner.Resolve(DateOnly.FromDateTime(d), new TimeOnly(h, m), zone),
            _ => null
        };
        bool invalid = mode.SelectedIndex is 1 or 2 && (through == null || through <= now);
        Plan = invalid ? null : SkipPlan.Create(snapshot.Data, rule.Id, now, zone, through,
            group.IsEnabled && group.IsChecked == true, Clearing);
        summary.Text = invalid ? T("미래의 유효한 날짜와 시각을 입력하세요.") :
            Plan is not { Changed: > 0 } ? T("건너뛸 예정이 없습니다.") :
            Clearing ? T("다음 예약부터 다시 실행합니다. 지난 예약은 실행하지 않습니다.") :
            T("대상 {0}건 · {1}까지", Plan.Changed, Ui.Local(through ?? Plan.Skipped[0].Due, "yyyy-MM-dd HH:mm:ss")) +
            "\n" + string.Join("\n", Plan.Skipped.Take(4).Select(o => Ui.Local(o.Due, "MM.dd HH:mm:ss") + "   " + o.Rule.Name)) +
            (Plan.Changed > 4 ? "\n" + T("외 {0}건", Plan.Changed - 4) : "");
        summary.SetResourceReference(TextBlock.ForegroundProperty, Plan is { Changed: > 0 } ? "Ink" : "Alert");
        if (Window.GetWindow(this) is FluentDialog { IsLoaded: true } window) window.SizeToContent = SizeToContent.Height;
        Changed?.Invoke();
    }
}
