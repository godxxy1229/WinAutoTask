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
        for (int round = 0; round < 3; round++)
        {
            if (!picker.CreateDialog(this, round > 0).Ask() || picker.Plan is not { Applied: > 0, Error: null } plan) return;
            if (model is not { } latest || latest.Data.Version != s.Data.Version) return;
            if (!picker.StillCurrent(latest, OverrideTime(latest)))
            {
                picker.Recalculate(OverrideTime(latest), latest);
                continue;
            }
            if (await SaveOverride(s.Data.Version, plan.Rules, plan.Deadline, reopenOnExpiry: true))
            {
                NoteOverride(T("예약 {0}건에 휴무일을 지정했습니다.", plan.Applied), s.Data, plan.Deadline);
                if (undo != null) AutomationProperties.SetHelpText(UndoButton, T("방금 지정한 휴무일을 되돌립니다."));
                return;
            }
            // Preserve the selection, never its consent. Only an expired review can reopen.
            if (!CanEdit || model is not { } current || current.Data.Version != s.Data.Version || plan.Deadline is not { } due) return;
            var now = OverrideTime(current);
            if (due > now) return;
            picker.Recalculate(now, current);
        }
        Info(T("예정 시각이 지났습니다. 일정을 다시 확인하세요."));
    }
}

/// <summary>A day or a range of days off and the per-schedule result. Nothing is written until the dialog is confirmed.</summary>
internal sealed class DayOffPicker : StackPanel
{
    Snapshot basis;
    DateTimeOffset now;
    (DateOnly Start, DateOnly End, bool Reviewed)? rendered;
    readonly Guid[] ids;
    readonly DatePicker from = new() { Width = 160, Margin = new(0, 4, 8, 4) }, to = new() { Width = 160, Margin = new(8, 4, 0, 4) };
    readonly CheckBox review = new() { Margin = new(0, 10, 0, 0), Visibility = Visibility.Collapsed };
    readonly CheckBox delay = new() { Margin = new(0, 10, 0, 0), Visibility = Visibility.Collapsed };
    readonly TextBlock impact = new() { TextWrapping = TextWrapping.Wrap };
    readonly Border card = new() { Padding = new(12), Margin = new(0, 10, 0, 2), CornerRadius = new(6) };
    readonly TextBlock summary = new() { TextWrapping = TextWrapping.Wrap, Margin = new(0, 10, 0, 0), FontWeight = FontWeights.SemiBold };
    readonly TextBlock details = new() { TextWrapping = TextWrapping.Wrap, Margin = new(0, 6, 0, 0) };
    internal DayOffPlan? Plan { get; private set; }
    internal Action? Changed;

    internal DayOffPicker(Snapshot snapshot, Guid[] ids)
    {
        basis = snapshot;
        now = snapshot.Now;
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
        var content = new StackPanel();
        content.Children.Add(impact);
        content.Children.Add(delay);
        card.Child = content;
        card.SetResourceReference(Border.BackgroundProperty, "Tint");
        Children.Add(card);
        Children.Add(details);
        Children.Add(review);
        string label = T("휴무 기간에 화면을 켜지 않고 변경된 시각에 켜도록 예약합니다.");
        delay.Content = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap };
        AutomationProperties.SetName(delay, label);
        AutomationProperties.SetLiveSetting(impact, AutomationLiveSetting.Polite);
        delay.Click += (_, _) => Refresh();
        AutomationProperties.SetLiveSetting(summary, AutomationLiveSetting.Polite);
        review.Checked += (_, _) => Refresh();
        review.Unchecked += (_, _) => Refresh();
        Refresh();
    }

    internal FluentDialog CreateDialog(Window? owner, bool recalculated = false)
    {
        var message = (recalculated ? T("확인하는 동안 시각이나 설정이 바뀌어 다시 계산했습니다.") + "\n" : "") +
            T("선택한 예약 {0}건에 같은 휴무일을 지정합니다. 켜짐 상태는 바뀌지 않습니다.", ids.Length);
        var dialog = Dialogs.Create(owner, T("휴무일 지정"), message,
            T("적용"), T("취소"), DialogTone.Question, this, 610);
        if (Parent is FrameworkElement { Parent: ScrollViewer scroll })
        {
            scroll.Focusable = scroll.IsTabStop = true;
            AutomationProperties.SetName(scroll, T("휴무일 지정"));
        }
        Changed = () =>
        {
            dialog.PrimaryButton.IsEnabled = Plan is { Applied: > 0, Error: null };
            AutomationProperties.SetHelpText(dialog.PrimaryButton, (summary.Text + "\n" + impact.Text).TrimEnd());
        };
        Changed();
        return dialog;
    }

    internal bool StillCurrent(Snapshot view, DateTimeOffset at)
    {
        if (Plan == null || rendered is not { } range || !EditDrafts.SameBasis(basis, view) ||
            basis.Data.Paused != view.Data.Paused || basis.Data.Until != view.Data.Until) return false;
        var days = Enumerable.Range(0, range.End.DayNumber - range.Start.DayNumber + 1).Select(range.Start.AddDays);
        var fresh = DayOffPlan.Create(view with { Now = at }, ids, days, TimeZoneInfo.Local, range.Reviewed, delay.IsChecked == true);
        return fresh.Error == null && fresh.Deadline == Plan.Deadline && fresh.Rules.SequenceEqual(Plan.Rules) &&
            fresh.Recovery.SequenceEqual(Plan.Recovery) && (!range.Reviewed || fresh.SameReview(Plan));
    }

    internal void Recalculate(DateTimeOffset at, Snapshot? current = null)
    {
        basis = current ?? basis;
        now = at;
        rendered = null;
        Changed = null;
        delay.IsChecked = false;
        if (review.IsChecked == true) review.IsChecked = false;
        else Refresh();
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
        // TextChanged and SelectedDateChanged can describe the same range. Validate and
        // measure the full saved profile only once per distinct range and consent state.
        bool approved = review.IsChecked == true;
        if (problem == null && rendered == (days.Min, days.Max, approved) &&
            delay.IsChecked == (Plan is { NeedsDelayReview: true, Error: null })) return;
        bool sameRange = rendered is { } old && old.Start == days.Min && old.End == days.Max;
        if (problem != null || !sameRange || rendered?.Reviewed != approved) delay.IsChecked = false;
        var next = problem == null && (!approved || sameRange)
            ? DayOffPlan.Create(basis with { Now = now }, ids, days, TimeZoneInfo.Local, approved, delay.IsChecked == true) : null;
        if (approved && next?.SameReview(Plan) != true)
        {
            // Unchecked refreshes once with ordinary changes only. Never expose the old
            // consent on a new plan, even while a typed date is incomplete.
            review.IsChecked = false;
            return;
        }
        rendered = problem == null ? (days.Min, days.Max, approved) : null;
        Plan = next;
        delay.Visibility = Plan?.NeedsDelayReview == true ? Visibility.Visible : Visibility.Collapsed;
        var changes = Plan?.Recovery ?? [];
        var notes = changes.Where(c => Plan?.Error?.Contains(c.Describe(TimeZoneInfo.Local), StringComparison.Ordinal) != true);
        impact.Text = string.Join("\n\n", notes.Select(c => c.Describe(TimeZoneInfo.Local)));
        if (changes.Length > 0)
            impact.Text = (impact.Text + "\n" + EditPreview.ForecastNote(basis.Data, now, basis)).Trim();
        impact.SetResourceReference(TextBlock.ForegroundProperty, changes.Any(c => c.Kind != DisplayImpactKind.Scheduled) ? "Alert" : "Ink");
        card.Visibility = changes.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        int reviews = Plan?.Count(DayOffStatus.Review) ?? 0;
        review.Visibility = reviews > 0 ? Visibility.Visible : Visibility.Collapsed;
        string label = T("검토 필요 {0}건도 적용", reviews);
        review.Content = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap };
        AutomationProperties.SetName(review, label);
        if (Plan == null)
        {
            summary.Text = problem ?? "";
            details.Text = "";
        }
        else
        {
            summary.Text = Plan.Error ?? (Plan.Applied > 0 ? T("예약 {0}건이 바뀝니다.", Plan.Applied) :
                reviews > 0 ? T("제외할 실행을 검토한 뒤 아래 확인란을 선택하세요.") : T("바뀌는 예약이 없습니다."));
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
        int listed = Math.Max(8, review);
        var lines = items.OrderBy(i => i.Status switch { DayOffStatus.Review => 0, DayOffStatus.Blocked => 1, DayOffStatus.Change => 2, _ => 3 })
            .Take(listed).Select(i => "·  " + i.Before.Name + "  —  " + Status(i));
        return range + "\n" + string.Join("  ·  ", counts) + "\n" + string.Join("\n", lines) +
            (items.Length > listed ? "\n" + T("외 {0}건", items.Length - listed) : "");
    }

    static string Status(DayOffItem i) => i.Status switch
    {
        DayOffStatus.Change => T("{0}일 추가", i.Added.Length),
        DayOffStatus.Review => i.Before.Label + " · " + i.Before.Time.ToString("HH:mm:ss", Ui.Culture) + " · " + i.Reason,
        DayOffStatus.Blocked => i.Reason ?? "",
        _ when i.Before.OnlyDates => T("지정한 날에만 실행 · 변경 없음"),
        _ when i.Already.Length > 0 => T("이미 제외됨"),
        _ => T("실행하지 않는 날")
    };
}
