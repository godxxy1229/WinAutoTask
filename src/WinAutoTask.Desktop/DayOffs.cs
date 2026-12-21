using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using WinAutoTask.Core;
using static WinAutoTask.Core.I18n;

namespace WinAutoTask.Desktop;

// Days off for several selected schedules. One offline preview, one save with the previewed version and the usual undo.
public partial class MainWindow
{
    bool dayOffWired;

    /// <summary>Follows the list selection without another hook in the shared toolbar code.</summary>
    void DayOffLoaded(object sender, RoutedEventArgs e)
    {
        if (dayOffWired) return;
        dayOffWired = true;
        List.SelectionChanged += (_, _) => ShowDayOffButton();
        ShowDayOffButton();
    }

    void ShowDayOffButton()
    {
        if (DayOffButton == null) return;
        int dated = Selected.Count(r => r.Calendar);
        DayOffButton.Visibility = VisibleIf(dated > 0);
        AutomationProperties.SetHelpText(DayOffButton, T("선택한 날짜 기반 예약 {0}건이 대상입니다.", dated));
    }

    async void DayOffClick(object sender, RoutedEventArgs e)
    {
        if (!CanEdit || model is not { } s || Selected is not { Length: > 0 } picked) return;
        var picker = new DayOffPicker(s, [.. picked.Select(r => r.Id)]);
        var dialog = Dialogs.Create(this, T("휴무일 지정"), T("선택한 예약 {0}건에 같은 휴무일을 지정합니다. 켜짐 상태는 바뀌지 않습니다.", picked.Length),
            T("적용"), T("취소"), DialogTone.Question, picker, 540);
        picker.Changed = () => dialog.PrimaryButton.IsEnabled = picker.Plan is { Applied: > 0, Error: null };
        picker.Changed();
        if (!dialog.Ask() || picker.Plan is not { Applied: > 0, Error: null } plan) return;
        // The service rejects the save when another change came first, so nothing is applied in part.
        if (await Change(new(Operation.Save) { Version = s.Data.Version, Rules = plan.Rules }))
            Note(T("예약 {0}건에 휴무일을 지정했습니다.", plan.Applied), s.Data);
    }
}

/// <summary>A day or a range of days off and the per-schedule result. Nothing is written until the dialog is confirmed.</summary>
internal sealed class DayOffPicker : StackPanel
{
    readonly Snapshot snapshot;
    readonly Guid[] ids;
    readonly DatePicker from = new() { Width = 160, Margin = new(0, 4, 8, 4) }, to = new() { Width = 160, Margin = new(8, 4, 0, 4) };
    readonly CheckBox review = new() { Margin = new(0, 10, 0, 0), Visibility = Visibility.Collapsed };
    readonly TextBlock summary = new() { TextWrapping = TextWrapping.Wrap, Margin = new(0, 10, 0, 0), FontWeight = FontWeights.SemiBold };
    readonly TextBlock details = new() { TextWrapping = TextWrapping.Wrap, Margin = new(0, 6, 0, 0) };
    internal DayOffPlan? Plan { get; private set; }
    internal Action? Changed;

    internal DayOffPicker(Snapshot snapshot, Guid[] ids)
    {
        this.snapshot = snapshot;
        this.ids = ids;
        Language = from.Language = to.Language = Ui.Xml;
        var today = snapshot.Now.ToLocalTime().Date;
        foreach (var picker in new[] { from, to })
        {
            picker.DisplayDateStart = today;
            picker.DisplayDateEnd = new DateTime(2099, 12, 31);
            picker.SelectedDateChanged += (_, _) => Refresh();
            picker.AddHandler(TextBoxBase.TextChangedEvent, new TextChangedEventHandler((_, _) => Refresh()), true);
            picker.DateValidationError += (_, e) => e.ThrowException = false;
        }
        AutomationProperties.SetName(from, T("휴무일"));
        AutomationProperties.SetName(to, T("마지막 휴무일"));
        from.SelectedDate = today.AddDays(1);
        var range = new WrapPanel();
        range.Children.Add(from);
        range.Children.Add(new TextBlock { Text = "~", VerticalAlignment = VerticalAlignment.Center });
        range.Children.Add(to);
        var hint = new TextBlock { Text = T("연휴는 마지막 날까지 입력하세요. 하루만 쉬면 비워 두세요."), TextWrapping = TextWrapping.Wrap, FontSize = 12 };
        hint.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        Children.Add(range);
        Children.Add(hint);
        Children.Add(summary);
        Children.Add(details);
        Children.Add(review);
        AutomationProperties.SetLiveSetting(summary, AutomationLiveSetting.Polite);
        review.Checked += (_, _) => Refresh();
        review.Unchecked += (_, _) => Refresh();
        Refresh();
    }

    // DatePicker.SelectedDate lags behind typed text until the field loses focus.
    static DateOnly? Picked(DatePicker picker, out bool typed)
    {
        string text = picker.Template?.FindName("PART_TextBox", picker) is DatePickerTextBox box ? box.Text.Trim()
            : picker.SelectedDate is DateTime d ? d.ToString("d", Ui.Culture) : "";
        typed = text.Length > 0;
        return DateOnly.TryParse(text, Ui.Culture, out var day) ? day : null;
    }

    void Refresh()
    {
        DateOnly? start = Picked(from, out bool hasStart), end = Picked(to, out bool hasEnd);
        var days = new SortedSet<DateOnly>();
        string? problem = !hasStart && !hasEnd ? T("휴무일을 선택하세요.")
            : hasStart && start == null || hasEnd && end == null ? T("날짜를 확인하세요.")
            : DateList.Add(days, (start ?? end)!.Value, (end ?? start)!.Value);
        Plan = problem == null ? DayOffPlan.Create(snapshot.Data, ids, days, snapshot.Now, TimeZoneInfo.Local, review.IsChecked == true) : null;
        int reviews = Plan?.Count(DayOffStatus.Review) ?? 0;
        review.Visibility = reviews > 0 ? Visibility.Visible : Visibility.Collapsed;
        review.Content = new TextBlock { Text = T("검토 필요 {0}건도 적용", reviews), TextWrapping = TextWrapping.Wrap };
        if (Plan == null)
        {
            summary.Text = problem ?? "";
            details.Text = "";
        }
        else
        {
            summary.Text = Plan.Error ?? (Plan.Applied > 0 ? T("예약 {0}건이 바뀝니다.", Plan.Applied) : T("바뀌는 예약이 없습니다."));
            details.Text = Breakdown(Plan, days);
        }
        summary.SetResourceReference(TextBlock.ForegroundProperty, Plan is { Applied: > 0, Error: null } ? "Ink" : "Alert");
        if (Window.GetWindow(this) is FluentDialog { IsLoaded: true } window) window.SizeToContent = SizeToContent.Height;
        Changed?.Invoke();
    }

    /// <summary>Counts by kind first, then one line per schedule. Review items say what they remove.</summary>
    static string Breakdown(DayOffPlan plan, SortedSet<DateOnly> days)
    {
        var items = plan.Items;
        int only = items.Count(i => i.Before.OnlyDates && i.Status != DayOffStatus.Blocked);
        int already = items.Count(i => i.Status == DayOffStatus.Unchanged && !i.Before.OnlyDates && i.Already.Length > 0);
        int outside = items.Count(i => i.Status == DayOffStatus.Unchanged && !i.Before.OnlyDates && i.Already.Length == 0);
        int review = plan.Count(DayOffStatus.Review), blocked = plan.Count(DayOffStatus.Blocked);
        var counts = new List<string>();
        void Add(int n, string text) { if (n > 0) counts.Add(text); }
        Add(plan.Count(DayOffStatus.Change), T("추가 {0}건", plan.Count(DayOffStatus.Change)));
        Add(already, T("이미 제외 {0}건", already));
        Add(outside, T("실행일 아님 {0}건", outside));
        Add(only, T("지정한 날에만 실행 {0}건", only));
        Add(review, T("검토 필요 {0}건", review));
        Add(blocked, T("적용 불가 {0}건", blocked));
        string range = days.Count == 1 ? Editor.DateLabel(days.Min) : T("{0}일", days.Count) + " · " +
            Editor.DateLabel(days.Min) + " ~ " + Editor.DateLabel(days.Max);
        var lines = items.OrderBy(i => i.Status switch { DayOffStatus.Review => 0, DayOffStatus.Blocked => 1, DayOffStatus.Change => 2, _ => 3 })
            .Take(8).Select(i => "·  " + i.Before.Name + "  —  " + Status(i));
        return range + "\n" + string.Join("  ·  ", counts) + "\n" + string.Join("\n", lines) +
            (items.Length > 8 ? "\n" + T("외 {0}건", items.Length - 8) : "");
    }

    static string Status(DayOffItem i) => i.Status switch
    {
        DayOffStatus.Change => T("{0}일 추가", i.Added.Length),
        DayOffStatus.Review or DayOffStatus.Blocked => i.Reason ?? "",
        _ when i.Before.OnlyDates => T("지정한 날에만 실행 · 변경 없음"),
        _ when i.Already.Length > 0 => T("이미 제외됨"),
        _ => T("실행하지 않는 날")
    };
}
