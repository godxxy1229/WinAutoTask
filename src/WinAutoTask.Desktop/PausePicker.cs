using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using WinAutoTask.Core;
using static WinAutoTask.Core.I18n;

namespace WinAutoTask.Desktop;

/// <summary>Pause length and the runs it leaves out. The default choice and the number of clicks stay the same.</summary>
internal sealed class PausePicker : StackPanel
{
    const int Listed = 3;
    readonly Snapshot snapshot;
    readonly Func<DateTimeOffset> clock;
    readonly TextBlock summary = new() { TextWrapping = TextWrapping.Wrap, Margin = new(0, 12, 0, 0), FontWeight = FontWeights.SemiBold };
    readonly TextBlock details = new() { TextWrapping = TextWrapping.Wrap, Margin = new(0, 6, 0, 0) };
    // Keeps the listed end close to the moment of confirmation while the dialog stays open.
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(20) };
    internal ComboBox Length { get; } = new() { MinHeight = 32 };
    internal PausePreview Preview { get; private set; } = new([], 0);
    internal string Text => summary.Text + "\n" + details.Text;
    DateTimeOffset? until;

    internal PausePicker(Snapshot snapshot, Func<DateTimeOffset>? clock = null)
    {
        this.snapshot = snapshot;
        this.clock = clock ?? (() => DateTimeOffset.Now);
        Length.ItemsSource = new[] { T("직접 재개할 때까지"), T("1시간"), T("오늘까지") };
        Length.SelectedIndex = 0;
        AutomationProperties.SetName(Length, T("중지 기간"));
        AutomationProperties.SetLiveSetting(summary, AutomationLiveSetting.Polite);
        Children.Add(Length); Children.Add(summary); Children.Add(details);
        Length.SelectionChanged += (_, _) => Refresh();
        timer.Tick += (_, _) => Refresh();
        Loaded += (_, _) => timer.Start();
        Unloaded += (_, _) => timer.Stop();
        Refresh();
    }

    DateTimeOffset? End(DateTimeOffset now) => Length.SelectedIndex switch
    {
        1 => now.AddHours(1),
        2 => new DateTimeOffset(DateTime.SpecifyKind(now.LocalDateTime.Date.AddDays(1), DateTimeKind.Local)),
        _ => null
    };

    /// <summary>The previewed end. It is calculated again only when it is about to pass, so a pause is never refused for a stale time.</summary>
    internal DateTimeOffset? Confirmed()
    {
        var now = clock();
        return (until is { } end && end <= now.AddMinutes(1) ? End(now) : until)?.ToUniversalTime();
    }

    void Refresh()
    {
        var now = clock();
        until = End(now);
        Preview = PausePreview.Create(snapshot, now, until, TimeZoneInfo.Local);
        string At(DateTimeOffset at, bool seconds = false) =>
            Ui.Local(at, (at.LocalDateTime.Date == now.LocalDateTime.Date ? "" : "MM.dd (ddd) ") + (seconds && at.Second != 0 ? "HH:mm:ss" : "HH:mm"));
        int count = Preview.Runs.Length;
        string head = until is { } end
            ? count == 0 ? T("{0}까지 건너뛸 예약이 없습니다.", At(end)) : T("{0}까지 {1}건을 건너뜁니다.", At(end), count)
            : count == 0 ? T("다음 24시간에 건너뛸 예약이 없습니다.") : T("다음 24시간에 {0}건을 건너뜁니다.", count);
        var lines = Preview.Runs.Take(Listed).Select(o => "·  " + At(o.Due, true) + "  " + o.Rule.Label +
            (o.Rule.Name.Trim() == o.Rule.Label ? "" : " · " + o.Rule.Name)).ToList();
        if (count > Listed) lines.Add(T("외 {0}건", count - Listed));
        if (count > 0) lines.Add(T("건너뛴 예약은 재개한 뒤에도 실행하지 않습니다."));
        if (Preview.Conditional > 0) lines.Add(T("단축키·유휴 등 조건 예약 {0}건도 중지합니다.", Preview.Conditional));
        string body = string.Join("\n", lines);
        if (summary.Text == head && details.Text == body) return;
        summary.Text = head;
        details.Text = body;
        details.Visibility = body.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (Window.GetWindow(this) is FluentDialog { IsLoaded: true } window) window.SizeToContent = SizeToContent.Height;
    }
}
