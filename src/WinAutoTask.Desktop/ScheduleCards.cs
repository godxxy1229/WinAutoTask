using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using WinAutoTask.Core;
using static WinAutoTask.Core.I18n;
using Trigger = WinAutoTask.Core.Trigger;

namespace WinAutoTask.Desktop;

// The default table view can be explicitly sorted by the user. Keep a separate view
// over the same row objects so this never reorders the time-first cards.
public partial class MainWindow
{
    ListCollectionView? cardView;
    bool CardsActive => CardsMode.IsChecked == true;
    bool preferTable;
    void LeaveTimeline()
    {
        if (Timeline.IsChecked == true) (preferTable ? TableMode : CardsMode).IsChecked = true;
    }

    void ScheduleModeChanged(object sender, RoutedEventArgs e)
    {
        if (!ready) return;
        if (Timeline.IsChecked != true) preferTable = TableMode.IsChecked == true;
        MoreActions.IsChecked = false;
        Note("");
        if (index == 1) ShowList();
        Scroll.ScrollToTop();
    }

    void UpdateViews(int count)
    {
        bool cards = CardsActive, table = TableMode.IsChecked == true;
        MoreActions.Visibility = VisibleIf(cards);
        Actions.Visibility = VisibleIf(table || cards && MoreActions.IsChecked == true);
        bool empty = HasData && count == 0;
        bool none = vm?.Rules.Length == 0;
        CardEmpty.Visibility = VisibleIf(empty);
        ClearFilters.Visibility = VisibleIf(empty && !none && Filtered);
        CardEmpty.Text = !empty ? "" : none ? T("등록된 예약이 없습니다.") : Filtered ? T("검색 결과가 없습니다.") : T("실행 예정 없음");
        TablePanel.Visibility = VisibleIf(!cards && count > 0);
        RuleCards.Visibility = VisibleIf(cards && count > 0);
        if (cards && index == 1)
            RuleCards.ItemsSource ??= cardView ??= new ListCollectionView(schedules);
        else RuleCards.ItemsSource = null;
    }

    void ResetScheduleFilters()
    {
        LeaveTimeline();
        SearchOptions.IsChecked = false;
        Search.Clear();
        RuleFilter.SelectedIndex = 0;
        MoreActions.IsChecked = false;
    }

    void ClearFiltersClick(object sender, RoutedEventArgs e)
    {
        Search.Clear();
        RuleFilter.SelectedIndex = 0;
        Search.Focus();
    }

    void OpenApproval(object sender, RoutedEventArgs e)
    {
        if (!CanEdit || model == null || sender is not Button button) return;
        var id = button.DataContext switch
        {
            ShortRow today => today.ApprovalRule,
            RuleRow row => row.ApprovalRule,
            _ => null
        };
        if (model.Data.Rules.FirstOrDefault(r => r.Id == id) is { Enabled: true } rule &&
            Readiness.Of(rule, model) == RunBlock.Screen) Edit(rule, false);
    }

    void ShowTools(object sender, RoutedEventArgs e)
    {
        if (!ready) return;
        Actions.Visibility = VisibleIf(TableMode.IsChecked == true || CardsActive && MoreActions.IsChecked == true);
    }

    void SearchOptionsChanged(object sender, RoutedEventArgs e)
    {
        if (!ready) return;
        bool show = SearchOptions.IsChecked == true;
        Filters.Visibility = VisibleIf(show);
        if (show) Search.Focus();
        else { Search.Clear(); RuleFilter.SelectedIndex = 0; }
    }

    void OpenCard(object sender, RoutedEventArgs e)
    {
        if (working || sender is not Button { DataContext: RuleRow row }) return;
        if (CanEdit) Edit(row.Rule, false);
        else Info(row.CardName, T("예약"));
    }

    void OpenCardMenu(object sender, RoutedEventArgs e) => CardMenu((FrameworkElement)sender, PlacementMode.Bottom);
    void CardContextMenu(object sender, ContextMenuEventArgs e)
    {
        e.Handled = true;
        CardMenu((FrameworkElement)sender, e.CursorLeft < 0 ? PlacementMode.Bottom : PlacementMode.MousePoint);
    }

    void CardMenu(FrameworkElement target, PlacementMode placement)
    {
        if (BuildCardMenu(target, placement) is { } menu) menu.IsOpen = true;
    }

    internal ContextMenu? BuildCardMenu(FrameworkElement target, PlacementMode placement)
    {
        if (!CanEdit || target.DataContext is not RuleRow row) return null;
        var menu = new ContextMenu { PlacementTarget = target, Placement = placement };
        void Add(string text, Action action)
        {
            var item = new MenuItem { Header = text };
            item.Click += (_, _) =>
            {
                if (CanEdit && CardsActive && schedules.Contains(row)) action();
            };
            menu.Items.Add(item);
        }
        Add(T("편집"), () => Edit(row.Rule, false));
        Add(T("복제"), () => Edit(row.Rule, true));
        if (CanManageSkip(row.Rule, model?.Now))
        {
            menu.Items.Add(new Separator());
            if (row.Rule.SkipUntil > model?.Now) Add(T("건너뛰기 취소"), () => ClearSkip(row.Rule));
            else Add(T("이번 실행만 건너뛰기"), () => QuickSkip(row.Rule));
            if (row.Rule.Enabled) Add(T("오늘 또는 지정 시각까지…"), () => SkipOptions(row.Rule));
            menu.Items.Add(new Separator());
        }
        Add(T("삭제"), () => DeleteSchedules([row.Rule]));
        if (row.LastChange.Length > 0)
        {
            menu.Items.Add(new Separator());
            menu.Items.Add(new MenuItem { Header = row.LastChange, IsEnabled = false, FontSize = 12 });
        }
        return menu;
    }

    void RevealCard(RuleRow row, bool focus = false)
    {
        RuleCards.UpdateLayout();
        // A card outside the visible rows is built first.
        int position = RuleCards.Items.IndexOf(row);
        if (position >= 0 && RuleCards.ItemContainerGenerator.ContainerFromIndex(position) == null)
            Descendant<CardPanel>(RuleCards)?.BringIndexIntoViewPublic(position);
        if (RuleCards.ItemContainerGenerator.ContainerFromItem(row) is FrameworkElement item)
        {
            item.BringIntoView();
            if (focus) Descendant<Button>(item)?.Focus();
        }
    }
}

public sealed record WeekDay(string Label, bool Included);

public sealed partial class RuleRow
{
    public bool ShowDays => Rule.Trigger == Trigger.Weekly && Rule.Days != 127;
    public string CardTime => Rule.Calendar ? Rule.Time.ToString(Rule.Time.Second == 0 ? "HH:mm" : "HH:mm:ss", Ui.Culture)
        : Rule.Trigger == Trigger.Hotkey ? Rule.When : T("{0}분", Rule.Minutes);
    public string Frequency => Rule.Trigger switch
    {
        Trigger.Once => Rule.Start.ToString("yyyy-MM-dd", Ui.Culture),
        Trigger.EveryNDays => T("{0}일마다", Rule.Interval),
        Trigger.Weekly => Korean.Week(Rule.Days),
        _ => Korean.TriggerName(Rule.Trigger)
    };
    public string CardDetail
    {
        get
        {
            string action = Rule.Name.Trim() == Rule.Label ? "" : Rule.Label;
            string day = !Rule.Calendar || !Rule.Enabled || ForecastHold.Length > 0 || ForecastIncomplete ? "" : Date is { } due
                ? DateText.Local(due, thisYear, "MM.dd (ddd)", compact: Detail.Length > 0) : T("실행 예정 없음");
            if (Detail.Length > 0) return Detail + (day.Length == 0 ? "" : "  ·  " + day);
            return action.Length == 0 ? day : day.Length == 0 ? action : day + "  ·  " + action;
        }
    }
    public string CardName => (Rule.Name == Rule.Label ? "" : Rule.Name + ", ") + $"{Rule.Label}, {Rule.When}, {Status}" +
        (Detail.Length > 0 ? ", " + Detail : "") + (Date != null ? ", " + SlotText : "") +
        (NextOn.Length > 0 ? ", " + NextOn : "") + (LastChange.Length > 0 ? ", " + LastChange : "");
    public WeekDay[] WeekDays => !ShowDays ? [] : Enumerable.Range(0, 7)
        .Select(i => new WeekDay(Ui.Day(i), (Rule.Days & (1 << i)) != 0)).ToArray();
}
