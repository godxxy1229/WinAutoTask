using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using WinAutoTask.Core;
using static WinAutoTask.Core.I18n;

namespace WinAutoTask.Desktop;

// Home shortcut for working late. Postpones only today's display-off runs and saves them as ordinary
// temporary skips, so the service deadline check and the per-schedule skip cancel still apply.
public partial class MainWindow
{
    /// <summary>Shows the shortcut only when a display-off run is left today or a display-off skip is running.</summary>
    void ShowDelayLink()
    {
        if (DelayOff == null) return;
        string text = "";
        // A monitor-only recovery or a protected mode rejects display schedule edits, so the shortcut stays hidden there.
        if (CanEdit && model is { ClockHold: false } s && s.Diagnostics?.Mode is null or "Normal")
        {
            var active = DisplayDelay.Active(s.Data, s.Now);
            var today = DisplayDelay.Today(s.Data, s.Now, TimeZoneInfo.Local);
            if (active.Length > 0)
            {
                var end = active.Max(r => r.SkipUntil!.Value);
                text = T("모니터 끄기 {0}까지 미룸 · 변경", Ui.Local(end, end.ToLocalTime().Date == s.Now.ToLocalTime().Date ? "HH:mm" : "MM.dd HH:mm"));
            }
            else if (today.Length > 0) text = T("모니터 끄기 {0} · 오늘만 미루기", Ui.Local(today[0].Due, "HH:mm"));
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
        var dialog = Dialogs.Create(this, T("모니터 끄기 미루기"), T("선택한 시각까지 모니터 끄기만 건너뜁니다."), T("적용"), T("취소"),
            DialogTone.Question, picker, 480);
        picker.Changed = () => dialog.PrimaryButton.IsEnabled = picker.Ready;
        picker.Changed();
        if (!dialog.Ask() || !picker.Ready) return;
        // Recompute against the moment of confirmation. A run that started meanwhile is never skipped after the fact.
        var now = DateTimeOffset.Now;
        var plan = picker.Cancelling ? DisplayDelay.Cancel(s.Data, now)
            : picker.Through is { } through ? DisplayDelay.Create(s.Data, now, through, TimeZoneInfo.Local).AsSkip() : null;
        if (plan is not { Changed: > 0 } || plan.Skipped.Any(o => o.Due <= now))
        { Info(T("예정 시각이 지났습니다. 일정을 다시 확인하세요.")); return; }
        await Change(new(Operation.Save) { Rules = plan.Rules, Version = s.Data.Version,
            Until = picker.Cancelling ? null : plan.Skipped[0].Due });
    }
}

/// <summary>End time for today's display-off runs and a preview of exactly which runs are left out.</summary>
internal sealed class DelayPicker : StackPanel
{
    readonly Snapshot snapshot;
    readonly ClockField hours = new() { Width = 72 }, minutes = new() { Width = 72 };
    readonly StackPanel time = new() { Orientation = Orientation.Horizontal, Margin = new(0, 2, 0, 4) };
    readonly RadioButton delay = new() { Margin = new(0, 0, 0, 6) }, cancel = new() { Margin = new(0, 0, 0, 6) };
    readonly TextBlock summary = new() { TextWrapping = TextWrapping.Wrap, Margin = new(0, 10, 0, 0) };
    readonly TextBlock note = new() { TextWrapping = TextWrapping.Wrap, Margin = new(0, 8, 0, 0), FontSize = 12 };
    internal DateTimeOffset? Through { get; private set; }
    internal bool Ready { get; private set; }
    internal bool Cancelling => cancel.IsChecked == true;
    internal Action? Changed;

    internal DelayPicker(Snapshot snapshot)
    {
        this.snapshot = snapshot;
        Language = Ui.Xml;
        var zone = TimeZoneInfo.Local;
        // Default to the next full hour after the first display-off run left today. 21:00 and 21:25 give 22:00.
        var first = DisplayDelay.Today(snapshot.Data, snapshot.Now, zone).Select(o => o.Due).FirstOrDefault();
        var local = (first == default ? snapshot.Now : first).ToLocalTime().DateTime;
        var start = local.Date.AddHours(local.Hour + 1);
        minutes.Configure(T("분"), 60, start.Minute, null);
        hours.Configure(T("시"), 24, start.Hour, minutes);
        time.Children.Add(new TextBlock { Text = T("종료 시각"), VerticalAlignment = VerticalAlignment.Center, Margin = new(0, 0, 12, 0) });
        time.Children.Add(hours);
        time.Children.Add(new TextBlock { Text = ":", FontSize = 28, VerticalAlignment = VerticalAlignment.Center });
        time.Children.Add(minutes);
        if (DisplayDelay.Active(snapshot.Data, snapshot.Now).Length > 0)
        {
            delay.Content = T("종료 시각까지 미루기");
            cancel.Content = new TextBlock { Text = T("미루기 취소 · 다음 예약부터 다시 끕니다"), TextWrapping = TextWrapping.Wrap };
            delay.IsChecked = true;
            delay.Checked += (_, _) => Refresh();
            cancel.Checked += (_, _) => Refresh();
            Children.Add(delay);
        }
        Children.Add(time);
        if (cancel.Content != null) Children.Add(cancel);
        Children.Add(summary);
        Children.Add(note);
        note.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        note.Text = T("모니터 켜기와 다른 예약은 그대로 실행합니다. 종료 시각에 따로 끄지 않습니다.");
        AutomationProperties.SetLiveSetting(summary, AutomationLiveSetting.Polite);
        hours.Changed = minutes.Changed = Refresh;
        Refresh();
    }

    void Refresh()
    {
        var now = snapshot.Now;
        var zone = TimeZoneInfo.Local;
        time.IsEnabled = !Cancelling;
        if (Cancelling)
        {
            var plan = DisplayDelay.Cancel(snapshot.Data, now);
            Through = null;
            Ready = plan.Changed > 0;
            summary.Text = T("모니터 끄기 예약 {0}건의 건너뛰기를 취소합니다. 지난 예약은 실행하지 않습니다.", plan.Changed);
        }
        else
        {
            Through = hours.Number is { } h && minutes.Number is { } m ? DisplayDelay.EndAt(new(h, m), now, zone) : null;
            var plan = Through is { } end ? DisplayDelay.Create(snapshot.Data, now, end, zone) : null;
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
        if (plan.Changed == 0) return T("{0}까지 건너뛸 모니터 끄기가 없습니다.", Day(end));
        var runs = plan.Skipped.GroupBy(o => o.Due).ToArray();
        var lines = runs.Take(5).Select(g => Ui.Local(g.Key, g.Key.Second == 0 ? "HH:mm" : "HH:mm:ss") + "   " +
            string.Join(", ", g.Select(o => o.Rule.Name).Distinct()));
        string text = T("{0}까지 모니터 끄기 {1}회를 건너뜁니다.", Day(end), runs.Length) + "\n" + string.Join("\n", lines) +
            (runs.Length > 5 ? "\n" + T("외 {0}건", runs.Length - 5) : "");
        return text + "\n" + (plan.Following is { } next
            ? T("다음 모니터 끄기 · {0} · {1}", Day(next.Due), next.Rule.Name) : T("이후 예정된 모니터 끄기가 없습니다."));
    }
}
