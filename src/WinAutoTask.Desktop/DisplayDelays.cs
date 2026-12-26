using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using WinAutoTask.Core;
using static WinAutoTask.Core.I18n;

namespace WinAutoTask.Desktop;

// Home shortcut for working late. Postpones only today's display-off runs and saves them as ordinary
// temporary skips, so the service deadline check and the per-schedule skip cancel still apply. A cancel here puts back
// only what the shortcut changed.
public partial class MainWindow
{
    /// <summary>Shows the shortcut only when a display-off run is left today, a delay is running or a skip of unknown origin could be one.</summary>
    void ShowDelayLink()
    {
        if (DelayOff == null || index != 0) return;
        string text = "";
        // A monitor-only recovery or a protected mode rejects display schedule edits, so the shortcut stays hidden there.
        if (CanEdit && model is { ClockHold: false } s && s.Diagnostics?.Mode is null or "Normal")
        {
            var active = DisplayDelay.Active(s.Data, s.Now);
            if (active.Length > 0)
            {
                var end = active.Max(r => r.SkipUntil!.Value);
                text = T("모니터 끄기 {0}까지 미룸 · 변경", Ui.Local(end, end.ToLocalTime().Date == s.Now.ToLocalTime().Date ? "HH:mm" : "MM.dd HH:mm"));
            }
            else if (DelayPicker.FirstReady(s) is { } first)
                text = T("모니터 끄기 {0} · 오늘만 미루기", Ui.Local(first.Due, "HH:mm"));
            else if (DisplayDelay.Unknown(s.Data, s.Now) is { Length: > 0 } held)
                text = T("건너뛴 모니터 끄기 {0}건 · 변경", held.Length);
        }
        bool changed = DelayOffText.Text != text;
        DelayOffText.Text = text;
        DelayOff.Visibility = VisibleIf(text.Length > 0);
        AutomationProperties.SetName(DelayOff, text);
        if (changed && text.Length > 0 && index == 0 && AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged))
            UIElementAutomationPeer.CreatePeerForElement(DelayOffText)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    async void DelayOffClick(object sender, RoutedEventArgs e)
    {
        if (!CanEdit || model is not { } s) return;
        var picker = new DelayPicker(s);
        if (!picker.CreateDialog(this).Ask() || !picker.Ready) return;
        var end = picker.Through;
        var cancel = picker.Cancelling ? picker.Picked : null;
        Request? Review(Snapshot view)
        {
            var now = EditNow;
            return DisplayDelay.Confirm(s, now > view.Now ? view with { Now = now } : view, TimeZoneInfo.Local, end, cancel);
        }
        if (model is not { } current || Review(current) is not { } request)
        { Info(T("예정 시각이 지났습니다. 일정을 다시 확인하세요.")); return; }
        bool stale = false;
        // Only rebuild the plan if a pending read finished while Change waited to send the save.
        await Change(request, exactVersion: true, stillReviewed: latest =>
        {
            stale = request.Until <= EditNow || !ReferenceEquals(latest, current) && Review(latest) == null;
            return !stale;
        });
        if (stale) Info(T("예정 시각이 지났습니다. 일정을 다시 확인하세요."));
    }
}

/// <summary>
/// End time for today's display-off runs and a preview of exactly which runs are left out. Cancelling covers the runs
/// postponed here. When only skips of unknown origin are running, the operator picks them one by one.
/// </summary>
internal sealed class DelayPicker : StackPanel
{
    readonly Snapshot snapshot;
    readonly Schedule[] active, others;
    readonly ClockField hours = new() { Width = 72 }, minutes = new() { Width = 72 };
    readonly StackPanel time = new() { Orientation = Orientation.Horizontal, Margin = new(0, 2, 0, 4) };
    readonly RadioButton delay = new() { Margin = new(0, 0, 0, 6) }, cancel = new() { Margin = new(0, 0, 0, 6) };
    readonly TextBlock summary = new() { TextWrapping = TextWrapping.Wrap, Margin = new(0, 10, 0, 0) };
    readonly TextBlock note = new() { TextWrapping = TextWrapping.Wrap, Margin = new(0, 8, 0, 0), FontSize = 12 };
    readonly List<CheckBox> picks = [];
    readonly ScrollViewer list = new() { MaxHeight = 168, Margin = new(28, 0, 0, 0), Focusable = false,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
    internal DateTimeOffset? Through { get; private set; }
    internal bool Ready { get; private set; }
    internal bool Cancelling => cancel.IsChecked == true;
    /// <summary>Skips of unknown origin that the operator ticked. Empty while a delay from Home is running.</summary>
    internal Guid[] Picked => [.. picks.Where(p => p.IsChecked == true).Select(p => (Guid)p.Tag)];
    internal IReadOnlyList<CheckBox> Picks => picks;
    internal Action? Changed;
    /// <summary>What the primary button does with the current choice.</summary>
    internal string ActionLabel => !Cancelling ? T("모니터 끄기 미루기") : active.Length > 0 ? T("미루기 취소") : T("건너뛰기 취소");

    internal static Occurrence? FirstReady(Snapshot snapshot) =>
        DisplayDelay.Today(snapshot, TimeZoneInfo.Local) is [var first, ..] ? first : null;

    internal DelayPicker(Snapshot snapshot)
    {
        this.snapshot = snapshot;
        Language = Ui.Xml;
        active = DisplayDelay.Active(snapshot.Data, snapshot.Now);
        others = DisplayDelay.Others(snapshot.Data, snapshot.Now);
        // Default to the next full hour after the running delay or after the first display-off run left today. 21:00 and 21:25 give 22:00.
        var first = FirstReady(snapshot)?.Due ?? default;
        var local = (active.Length > 0 ? active.Max(r => r.SkipUntil!.Value) : first == default ? snapshot.Now : first).ToLocalTime().DateTime;
        var start = local.Date.AddHours(local.Hour + 1);
        minutes.Configure(T("분"), 60, start.Minute, null);
        hours.Configure(T("시"), 24, start.Hour, minutes);
        time.Children.Add(new TextBlock { Text = T("종료 시각"), VerticalAlignment = VerticalAlignment.Center, Margin = new(0, 0, 12, 0) });
        time.Children.Add(hours);
        time.Children.Add(new TextBlock { Text = ":", FontSize = 28, VerticalAlignment = VerticalAlignment.Center });
        time.Children.Add(minutes);
        var unknown = active.Length > 0 ? [] : DisplayDelay.Unknown(snapshot.Data, snapshot.Now);
        if (active.Length + unknown.Length > 0)
        {
            delay.Content = T("종료 시각까지 미루기");
            cancel.Content = new TextBlock { TextWrapping = TextWrapping.Wrap,
                Text = active.Length > 0 ? T("미루기 취소 · 다음 예약부터 다시 끕니다") : T("건너뛰기를 취소할 예약 선택") };
            var choices = new StackPanel();
            foreach (var r in unknown)
            {
                string text = r.Name + "  ·  " + r.When + "\n" + T("{0}까지 건너뜀", Day(r.SkipUntil!.Value));
                var pick = new CheckBox { Tag = r.Id, Margin = new(0, 2, 8, 4), Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap } };
                AutomationProperties.SetName(pick, text);
                pick.Checked += (_, _) => Refresh();
                pick.Unchecked += (_, _) => Refresh();
                picks.Add(pick);
                choices.Children.Add(pick);
            }
            list.Content = choices;
            // With nothing left to postpone today, the only useful choice is which skips to cancel.
            (active.Length == 0 && first == default ? cancel : delay).IsChecked = true;
            delay.Checked += (_, _) => Refresh();
            cancel.Checked += (_, _) => Refresh();
            Children.Add(delay);
        }
        Children.Add(time);
        if (cancel.Content != null) Children.Add(cancel);
        if (picks.Count > 0) Children.Add(list);
        Children.Add(summary);
        Children.Add(note);
        note.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        AutomationProperties.SetLiveSetting(summary, AutomationLiveSetting.Polite);
        hours.Changed = minutes.Changed = Refresh;
        Refresh();
    }

    /// <summary>The primary button always names the current choice, because one of the choices is itself a cancel.</summary>
    internal FluentDialog CreateDialog(Window? owner)
    {
        var dialog = Dialogs.Create(owner, T("모니터 끄기 미루기"), T("선택한 시각까지 모니터 끄기만 건너뜁니다."), ActionLabel, T("돌아가기"),
            DialogTone.Question, this, 480);
        Changed = () => { dialog.PrimaryButton.IsEnabled = Ready; Dialogs.Rename(dialog.PrimaryButton, ActionLabel); };
        Changed();
        return dialog;
    }

    void Refresh()
    {
        var now = snapshot.Now;
        var zone = TimeZoneInfo.Local;
        time.IsEnabled = !Cancelling;
        list.Visibility = Cancelling ? Visibility.Visible : Visibility.Collapsed;
        note.Text = Cancelling ? T("지난 예약은 실행하지 않습니다.") : T("다른 예약은 유지됩니다. 종료 시각에 따로 끄지 않습니다.");
        if (Cancelling)
        {
            var plan = DisplayDelay.Cancel(snapshot.Data, now, Picked);
            Through = null;
            Ready = plan.Changed > 0;
            // A schedule that was already skipped before the delay goes back to that skip.
            int earlier = active.Length == 0 ? 0 : plan.Rules.Where((r, i) => r != snapshot.Data.Rules[i] && r.SkipUntil > now).Count();
            summary.Text = active.Length == 0
                ? Ready ? T("선택한 {0}건의 건너뛰기를 취소합니다.", plan.Changed) : T("취소할 예약을 선택하세요.")
                : T("이번에 미룬 {0}건을 되돌립니다.", plan.Changed) +
                    (earlier > 0 ? "\n" + T("그중 {0}건은 미루기 전의 건너뛰기로 돌아갑니다.", earlier) : "") +
                    (others.Length > 0 ? "\n" + T("따로 건너뛰었거나 나중에 수정한 {0}건은 유지합니다.", others.Length) : "");
        }
        else
        {
            Through = hours.Number is { } h && minutes.Number is { } m ? DisplayDelay.EndAt(new(h, m), now, zone) : null;
            var plan = Through is { } end ? DisplayDelay.Create(snapshot, end, zone) : null;
            Ready = plan is { Changed: > 0 };
            summary.Text = plan == null ? T("미래의 유효한 날짜와 시각을 입력하세요.") : Describe(plan, Through!.Value);
        }
        summary.SetResourceReference(TextBlock.ForegroundProperty, Ready ? "Ink" : "Alert");
        if (Window.GetWindow(this) is FluentDialog { IsLoaded: true } window) window.SizeToContent = SizeToContent.Height;
        Changed?.Invoke();
    }

    static string Day(DateTimeOffset at) => Ui.Local(at, "MM.dd (ddd) HH:mm");

    /// <summary>Distinct run times with their schedule names, then the first display-off that runs again.</summary>
    static string Describe(DisplayDelay plan, DateTimeOffset end)
    {
        if (plan.Skipped.Length == 0) return T("{0}까지 건너뛸 모니터 끄기가 없습니다.", Day(end));
        if (plan.Changed == 0) return T("이미 {0}까지 미뤘습니다.", Day(end));
        var runs = plan.Skipped.GroupBy(o => o.Due).ToArray();
        var lines = runs.Take(5).Select(g => Ui.Local(g.Key, g.Key.Second == 0 ? "HH:mm" : "HH:mm:ss") + "   " +
            string.Join(", ", g.Select(o => o.Rule.Name).Distinct()));
        string text = T("{0}까지 모니터 끄기 {1}회를 건너뜁니다.", Day(end), runs.Length) + "\n" + string.Join("\n", lines) +
            (runs.Length > 5 ? "\n" + T("외 {0}건", runs.Length - 5) : "");
        return text + "\n" + (plan.Following is { } next
            ? T("다음 모니터 끄기 · {0} · {1}", Day(next.Due), next.Rule.Name) : T("이후 예정된 모니터 끄기가 없습니다."));
    }
}
