using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using WinAutoTask.Core;
using static WinAutoTask.Core.I18n;

namespace WinAutoTask.Desktop;

/// <summary>Only the rows that changed, plus the final on/off state. A choice never edits the input draft.</summary>
internal sealed class EditReview : StackPanel
{
    readonly EditMerge merge;
    readonly Snapshot current;
    readonly Grid table = new();
    readonly Dictionary<EditPart, TextBlock> results = [];
    readonly TextBlock impact = new() { TextWrapping = TextWrapping.Wrap, FontWeight = FontWeights.SemiBold };
    EditPart mine, theirs;
    internal FluentDialog Dialog { get; }
    internal Schedule? Result { get; private set; }
    internal EditPreview? Preview { get; private set; }
    internal bool Timing { get; }
    internal bool Reopen { get; private set; }

    internal EditReview(Window? owner, Snapshot before, Snapshot current, EditMerge merge)
    {
        this.merge = merge;
        this.current = current;
        Timing = EditDrafts.TimingChanged(before, current);
        string title = merge.Deleted ? T("편집하는 동안 예약이 삭제됐습니다") :
            Timing ? T("자동화 재개 시각이 바뀌었습니다") : T("편집하는 동안 예약이 바뀌었습니다");
        string message = merge.Deleted ? T("삭제된 예약은 그대로 두고 편집 내용을 꺼진 새 예약으로 추가할 수 있습니다.") :
            merge.Conflicts != 0 ? T("같은 항목을 서로 다르게 바꿨습니다. 각 항목에 저장할 값을 선택하세요.") :
            T("내가 바꾼 항목만 현재 예약에 반영합니다.");
        if (Timing) message += "\n" + T("자동화 상태") + " · " + Status(before.Data) + " → " + Status(current.Data);
        if (merge.Current is { } r) message = r.Name + " · " + r.When + " · " + EditPreview.ActionText(r) + "\n" + message;
        Dialog = Dialogs.Create(owner, title, message, T("저장"), T("계속 편집"), DialogTone.Warning, this, 700);
        // A long comparison must be scrollable from the keyboard even if there are no radio buttons.
        if (Parent is FrameworkElement { Parent: ScrollViewer scroll })
        {
            scroll.Focusable = scroll.IsTabStop = true;
            AutomationProperties.SetName(scroll, title);
        }

        foreach (int weight in new[] { 19, 26, 26, 29 })
            table.ColumnDefinitions.Add(new() { Width = new(weight, GridUnitType.Star) });
        Children.Add(table);
        Row(T("항목"), T("편집 시작"), T("현재 예약"), T("저장 결과"));
        var visible = merge.MineChanged | merge.Outside | EditPart.Enabled;
        if (merge.Deleted || merge.Before == null) visible |= EditPart.Name | EditPart.Condition | EditPart.Action;
        foreach (var part in Enum.GetValues<EditPart>())
        {
            if ((visible & part) == 0) continue;
            string name = Label(part);
            bool conflict = merge.Conflicts.HasFlag(part);
            string label = merge.MineChanged.HasFlag(part) && !conflict ? name + "\n" + T("내 변경") : name;
            results[part] = Row(label, Value(part, merge.Before), Value(part, merge.Current), "");
            if (!conflict) continue;
            var choices = new StackPanel { Margin = new(6, 2, 6, 8) };
            RadioButton Choice(bool useMine, string text)
            {
                var button = new RadioButton { Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap },
                    MinHeight = 32, HorizontalContentAlignment = HorizontalAlignment.Stretch };
                AutomationProperties.SetName(button, name + " · " + text);
                button.Checked += (_, _) =>
                {
                    mine = useMine ? mine | part : mine & ~part;
                    theirs = useMine ? theirs & ~part : theirs | part;
                    Update();
                };
                return button;
            }
            choices.Children.Add(Choice(false, T("현재 예약") + " · " + Value(part, merge.Current)));
            choices.Children.Add(Choice(true, T("내 변경") + " · " + Value(part, merge.Mine)));
            Grid.SetRow(choices, table.RowDefinitions.Count);
            table.RowDefinitions.Add(new() { Height = GridLength.Auto });
            Grid.SetColumnSpan(choices, 4);
            table.Children.Add(choices);
        }
        if (merge.Before?.SkipUntil != null || merge.Current?.SkipUntil != null)
            results[EditPart.None] = Row(T("건너뛰기"), Skip(merge.Before), Skip(merge.Current), "");

        var note = new Border { Child = impact, Padding = new(12), Margin = new(0, 12, 0, 0), CornerRadius = new(6) };
        note.SetResourceReference(Border.BackgroundProperty, "Tint");
        AutomationProperties.SetLiveSetting(impact, AutomationLiveSetting.Polite);
        Children.Add(note);
        Update();
    }

    static string Status(State s) => !s.Paused ? T("실행 중") :
        s.Until is { } end ? T("중지 중 · {0}까지", EditPreview.At(end)) : T("직접 재개할 때까지");
    static string Skip(Schedule? r) => r?.SkipUntil is { } end ? T("{0}까지", EditPreview.At(end)) : T("없음");
    static string Label(EditPart part) => part switch
    {
        EditPart.Name => T("이름"), EditPart.Action => T("동작"), EditPart.Condition => T("반복 조건"),
        EditPart.Time => T("시각"), EditPart.Dates => T("날짜"), EditPart.Enabled => T("사용"), _ => T("건너뛰기")
    };
    static string Dates(Schedule r) => r.Dates.Length == 0 ? T("없음") :
        (r.OnlyDates ? T("지정일만") : T("지정일 제외")) + " · " + r.Dates.Replace(",", ", ");
    string Value(EditPart part, Schedule? r)
    {
        if (r == null) return merge.Deleted ? T("삭제됨") : "—";
        return part switch
        {
            EditPart.Name => r.Name, EditPart.Enabled => Ui.OnOff(r.Enabled), EditPart.Action => EditPreview.ActionText(r),
            EditPart.Time => r.Time.ToString(r.Time.Second == 0 ? "HH:mm" : "HH:mm:ss", Ui.Culture),
            EditPart.Dates => Dates(r), EditPart.None => Skip(r),
            _ => Korean.TriggerName(r.Trigger) + " · " + (r.Calendar ? r.Start.ToString("yyyy-MM-dd", Ui.Culture) : r.When) +
                (r.Trigger == WinAutoTask.Core.Trigger.Weekly && !merge.WholeCondition ? " · " + Korean.Week(r.Days) : "") +
                (r.Trigger == WinAutoTask.Core.Trigger.EveryNDays && !merge.WholeCondition ? " · " + T("{0}일마다", r.Interval) : "") +
                (merge.WholeCondition && r.Calendar ? "\n" + r.When + (r.Dates.Length > 0 ? "\n" + Dates(r) : "") : "")
        };
    }

    TextBlock Row(string label, string before, string now, string result)
    {
        int row = table.RowDefinitions.Count;
        table.RowDefinitions.Add(new() { Height = GridLength.Auto });
        TextBlock Cell(int column, string text, string heading)
        {
            var value = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center,
                FontWeight = column is 0 or 3 ? FontWeights.SemiBold : FontWeights.Normal };
            value.SetResourceReference(TextBlock.ForegroundProperty, column == 3 ? "Blue" : row == 0 ? "Muted" : "Ink");
            if (row != 0 && column != 0) AutomationProperties.SetName(value, label + " · " + heading + " · " + text);
            var cell = new Border { Child = value, Padding = new(6, 9, 6, 9), BorderThickness = new(0, 0, 0, 1) };
            cell.SetResourceReference(Border.BorderBrushProperty, "Line");
            if (column == 3) cell.SetResourceReference(Border.BackgroundProperty, "Tint");
            Grid.SetColumn(cell, column);
            Grid.SetRow(cell, row);
            table.Children.Add(cell);
            return value;
        }
        Cell(0, label, "");
        Cell(1, before, T("편집 시작"));
        Cell(2, now, T("현재 예약"));
        return Cell(3, result, T("저장 결과"));
    }

    void Update()
    {
        Result = merge.Resolve(mine, theirs);
        var partial = Result ?? merge.Resolve(mine, merge.Conflicts & ~mine)!;
        foreach (var (part, cell) in results)
        {
            cell.Text = (merge.Conflicts & ~(mine | theirs) & part) != 0 ? T("선택 필요") : Value(part, partial);
            AutomationProperties.SetName(cell, Label(part) + " · " + T("저장 결과") + " · " + cell.Text);
        }
        Dialog.PrimaryButton.IsEnabled = Result != null;
        string action = T("저장");
        string summary = T("겹치는 항목을 모두 선택해야 저장할 수 있습니다.");
        if (Result is { } r)
        {
            Preview = EditPreview.Create(current, r, Timing);
            var error = WinAutoTask.Core.Validation.PreviewError(EditMerge.Replace(current.Data, r), current.Data.Settings, current.Data);
            Reopen = error != null || Preview.Expired || Preview.RecoveryBlocked || !merge.Deleted &&
                (r.Enabled && !ScheduleChanges.CanQuickEnable(r) || r.Display != null && !DisplayTargets.Approved(current.Data.VerifiedDisplays, r.Display));
            action = r == merge.Current ? T("현재 예약 유지") : Reopen ? T("편집 열기") :
                merge.Deleted ? T("새 예약 검토") : EditConfirmation.Required(merge.Current, r) ? T("실행 전 확인") :
                merge.Changes(r) switch
                {
                    EditPart.Name => T("이름만 저장"), EditPart.Time => T("시각만 저장"),
                    EditPart.Action => T("동작만 저장"), _ => T("변경 사항 저장")
                };
            summary = (error == null ? "" : error + "\n") + Preview.Text;
        }
        Dialogs.Rename(Dialog.PrimaryButton, action);
        impact.Text = summary;
        AutomationProperties.SetHelpText(Dialog.PrimaryButton, summary);
        if (UIElementAutomationPeer.FromElement(impact) is { } peer) peer.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }
}

/// <summary>A separate, unchecked confirmation for a specific result. No consent is carried across a retry.</summary>
internal static class EditConfirmation
{
    internal static bool Required(Schedule? current, Schedule result) =>
        ChangedDisplay(current, result) ||
        NeedsConfirmation(current, result);

    static bool ChangedDisplay(Schedule? current, Schedule result) =>
        current is { Monitor: true, Enabled: true, Calendar: true } && current != result with { Name = current.Name };

    static bool NeedsConfirmation(Schedule? current, Schedule result) =>
        result.Enabled && (current?.Enabled == false || result.Trigger == WinAutoTask.Core.Trigger.Hotkey &&
            (current == null || current.Trigger != result.Trigger || current.Hotkey != result.Hotkey ||
                current.Action != result.Action || current.Display != result.Display)) ||
        current?.SkipUntil != null && result.SkipUntil == null;

    internal static bool Ask(Window owner, Schedule? current, Schedule result, EditPreview preview, bool deleted)
    {
        if (preview.RecoveryBlocked)
        {
            Dialogs.Info(owner, preview.Text, T("자동 켜기 시각 미확인"));
            return false;
        }
        if (!deleted && !preview.ReviewRecovery && !NeedsConfirmation(current, result)) return true;
        bool enabling = current?.Enabled == false && result.Enabled;
        string title = deleted ? T("꺼진 새 예약 추가") : enabling ? T("예약 켜기 확인") : T("예약 확인");
        string body = result.Name + "\n" + result.When + " · " + EditPreview.ActionText(result) + "\n" + preview.Text;
        if (current?.SkipUntil != null && result.SkipUntil == null) body += "\n" + T("건너뛰기 해제");
        string label = preview.ReviewRecovery ? T("대상 화면과 변경 후 켜기 시각을 확인했습니다. 필요하면 화면을 직접 켭니다.") :
            deleted ? T("삭제된 예약과 별개로 꺼진 새 예약을 추가합니다.") :
            enabling ? T("이 동작과 대상, 실행 조건으로 예약을 켭니다.") : T("동작과 대상, 실행 조건을 확인했습니다.");
        var check = new CheckBox { Content = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap } };
        AutomationProperties.SetName(check, label);
        return Dialogs.Confirm(owner, title, body, check, deleted ? T("꺼진 새 예약 추가") :
            enabling ? T("켜고 저장") : T("저장"), cancel: T("계속 편집"));
    }
}
