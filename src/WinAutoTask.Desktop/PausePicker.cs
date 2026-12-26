using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using WinAutoTask.Core;
using static WinAutoTask.Core.I18n;

namespace WinAutoTask.Desktop;

/// <summary>
/// Pause length and the runs it leaves out. While a timed pause is in place, the same picker changes its end.
/// An extension counts from the current end. A pause without an end is not changed here, so it never gains a timer.
/// </summary>
internal sealed class PausePicker : StackPanel
{
    sealed record Choice(string Label, Func<DateTimeOffset, DateTimeOffset?> End, bool Today = false);
    const int Listed = 3;
    // The service refuses an end further ahead than this.
    static readonly TimeSpan Limit = TimeSpan.FromDays(2);
    readonly Snapshot snapshot;
    readonly Func<DateTimeOffset> clock;
    readonly DateTimeOffset? current;
    // The service refuses an automatic resume while it protects the schedules, so only a pause without an end is offered.
    readonly bool guarded;
    readonly Choice[] choices;
    readonly TextBlock summary = new() { TextWrapping = TextWrapping.Wrap, Margin = new(0, 12, 0, 0), FontWeight = FontWeights.SemiBold };
    readonly TextBlock details = new() { TextWrapping = TextWrapping.Wrap, Margin = new(0, 6, 0, 0) };
    // Keeps the listed end close to the moment of confirmation while the dialog stays open.
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(20) };
    internal ComboBox Length { get; } = new() { MinHeight = 32 };
    internal PausePreview Preview { get; private set; } = new([], 0);
    internal string Text => summary.Text + "\n" + details.Text;
    DateTimeOffset? until;
    DateTimeOffset? selectedMidnight;
    Action? changed;
    /// <summary>What the primary button does with the current choice while a timed pause is changed.</summary>
    internal string ActionLabel => until == null ? T("자동 재개 취소") : T("중지 기간 변경");
    internal string SelectedLabel => choices[Length.SelectedIndex].Label;
    /// <summary>
    /// Selects the same length again after the dialog had to be shown with a newer state. A length that would now bring the
    /// planned resume forward is only kept when it was chosen to do that. Otherwise the default stays.
    /// </summary>
    internal void Select(string? label, bool shorten = false)
    {
        int at = Array.FindIndex(choices, c => c.Label == label);
        if (at >= 0 && (shorten || current is not { } planned || choices[at].End(clock()) is not { } end || end >= planned)) Length.SelectedIndex = at;
    }

    internal PausePicker(Snapshot snapshot, Func<DateTimeOffset>? clock = null)
    {
        this.snapshot = snapshot;
        this.clock = clock ?? (() => DateTimeOffset.Now);
        current = snapshot.Data.Paused ? snapshot.Data.Until : null;
        guarded = snapshot.ClockHold || snapshot.Diagnostics?.Mode is not (null or "Normal");
        var now = this.clock();
        choices = Choices(now);
        Length.ItemsSource = choices.Select(c => c.Label).ToArray();
        // Never starts on a choice that brings the planned resume forward.
        Length.SelectedIndex = Array.FindIndex(choices, c => c.End(now) is not { } end || end > current);
        AutomationProperties.SetName(Length, T("중지 기간"));
        AutomationProperties.SetLiveSetting(summary, AutomationLiveSetting.Polite);
        Children.Add(Length); Children.Add(summary); Children.Add(details);
        Length.SelectionChanged += (_, _) => { selectedMidnight = null; Refresh(); };
        timer.Tick += (_, _) => Refresh();
        Loaded += (_, _) => timer.Start();
        Unloaded += (_, _) => timer.Stop();
        Refresh();
    }

    Choice[] Choices(DateTimeOffset now)
    {
        static DateTimeOffset Midnight(DateTimeOffset at) => new(DateTime.SpecifyKind(at.LocalDateTime.Date.AddDays(1), DateTimeKind.Local));
        Choice manual = new(T("직접 재개할 때까지"), _ => null), today = new(T("오늘까지"), at => Midnight(at), Today: true);
        if (guarded) return [manual];
        if (current is not { } end) return [manual, new(T("1시간"), at => at.AddHours(1)), today];
        List<Choice> list = [];
        var longer = end.AddHours(1);
        if (end > now && longer <= now + Limit) list.Add(new(T("1시간 연장"), _ => longer));
        // Past its end, or to shorten a long pause, an hour counts from now.
        if (end <= now || end > now.AddHours(1)) list.Add(new(T("지금부터 1시간"), at => at.AddHours(1)));
        if (end != Midnight(now)) list.Add(today);
        return [.. list, manual];
    }
    DateTimeOffset? End(DateTimeOffset now) => choices[Length.SelectedIndex].End(now);
    static string At(DateTimeOffset at, DateTimeOffset now, bool seconds = false) =>
        DateText.Local(at, now.LocalDateTime.Year, (at.LocalDateTime.Date == now.LocalDateTime.Date ? "" : "MM.dd (ddd) ") +
            (seconds && at.Second != 0 ? "HH:mm:ss" : "HH:mm"));

    /// <summary>Changes the timed pause in place. The primary button names the current choice.</summary>
    internal FluentDialog CreateDialog(Window? owner, string? notice = null)
    {
        string state = current is { } end && end > snapshot.Now ? T("중지 중 · {0}까지", At(end, snapshot.Now)) : new Dashboard(snapshot).HoldLabel;
        var dialog = Dialogs.Create(owner, T("중지 기간 변경"), (notice == null ? "" : notice + "\n\n") + state + "\n" + T("자동화를 재개하지 않고 중지 기간만 바꿉니다."),
            ActionLabel, T("돌아가기"), DialogTone.Question, this, 510);
        changed = () => Dialogs.Rename(dialog.PrimaryButton, ActionLabel);
        return dialog;
    }

    internal static string ExpiredNotice => T("선택한 날짜가 바뀌었습니다. 새 종료 시각과 건너뛸 예약을 다시 확인하세요.");
    // Check again after the final state read. A timer tick can update the preview but can
    // never give consent for another day. Null is reserved for a deliberate manual pause.
    internal bool NeedsReview(DateTimeOffset now) => selectedMidnight is { } end && (until != end || End(now) != end);

    /// <summary>Only a relative duration can roll forward. Today and an extension have fixed ends.</summary>
    internal DateTimeOffset? Confirmed()
    {
        if (selectedMidnight is { } midnight) return midnight.ToUniversalTime();
        var now = clock();
        return (until is { } end && end <= now.AddMinutes(1) ? End(now) : until)?.ToUniversalTime();
    }

    internal void Refresh()
    {
        var now = clock();
        until = End(now);
        if (choices[Length.SelectedIndex].Today) selectedMidnight ??= until;
        changed?.Invoke();
        Preview = PausePreview.Create(snapshot, now, until, TimeZoneInfo.Local);
        string Run(Occurrence o) => At(o.Due, now, true) + "  " + o.Rule.Label + (o.Rule.Name.Trim() == o.Rule.Label ? "" : " · " + o.Rule.Name);
        int count = Preview.Runs.Length;
        string head = until is { } end
            ? count == 0 ? T("{0}까지 건너뛸 예약이 없습니다.", At(end, now)) : T("{0}까지 {1}건을 건너뜁니다.", At(end, now), count)
            : count == 0 ? T("다음 24시간에 건너뛸 예약이 없습니다.") : T("다음 24시간에 {0}건을 건너뜁니다.", count);
        // A change always names the planned end and what replaces it, whichever choice led there.
        if (current is { } planned)
            head = (until is { } next ? T("자동 재개 {0} → {1}", At(planned, now), At(next, now))
                : T("{0} 자동 재개를 취소하고 직접 재개할 때까지 중지합니다.", At(planned, now))) + "\n" + head;
        if (NeedsReview(now)) head = ExpiredNotice + "\n" + head;
        var lines = Preview.Runs.Take(Listed).Select(o => "·  " + Run(o)).ToList();
        if (count > Listed) lines.Add(T("외 {0}건", count - Listed));
        if (count > 0) lines.Add(T("건너뛴 예약은 재개한 뒤에도 실행하지 않습니다."));
        if (Preview.Conditional > 0) lines.Add(T("단축키·유휴 등 조건 예약 {0}건도 중지합니다.", Preview.Conditional));
        if (guarded) lines.Add(T("보호 중에는 자동 재개를 설정할 수 없습니다."));
        // A new end also changes what runs first afterwards, which matters most when the pause gets shorter.
        if (current != null && until != null && new Dashboard(snapshot with { Now = now, Data = snapshot.Data with { Until = until } }).First is { } first)
            lines.Add(T("재개 후 첫 예약") + " · " + Run(first));
        string body = string.Join("\n", lines);
        if (summary.Text == head && details.Text == body) return;
        summary.Text = head;
        details.Text = body;
        details.Visibility = body.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (Window.GetWindow(this) is FluentDialog { IsLoaded: true } window) window.SizeToContent = SizeToContent.Height;
    }
}
