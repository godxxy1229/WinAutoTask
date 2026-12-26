using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using WinAutoTask.Core;
using static WinAutoTask.Core.I18n;

namespace WinAutoTask.Desktop;

/// <summary>
/// Optional 30-second practice. The switches change one <see cref="Practice"/> value in memory and closing the dialog drops
/// it. It is never given the service connection, the snapshot or the demo engine.
/// </summary>
public partial class PracticeView : UserControl
{
    // The card height holds the longest result, so the buttons stay under the pointer from step to step.
    const double TwoColumns = 600, CardHeight = 292;
    bool updating;
    Button? close;
    internal Practice State { get; private set; } = new();

    public PracticeView()
    {
        InitializeComponent();
        Clock.Text = State.Rule.Time.ToString("HH:mm", Ui.Culture);
        Detail.Text = Korean.Week(State.Rule.Days) + " · " + State.Rule.Label;
        Render();
    }

    internal FluentDialog CreateDialog(Window? owner)
    {
        var dialog = Dialogs.Create(owner, T("오전 9시에 화면이 켜질까요?"),
            T("모의 연습입니다. 지금은 월요일 08:50이라고 가정합니다. 실제 예약과 PC 상태는 바뀌지 않습니다."), T("연습 닫기"), input: this, width: 780);
        close = dialog.PrimaryButton;
        // A notice starts on its close button. The practice starts on its first step.
        dialog.ContentRendered += (_, _) => ResumeButton.Focus();
        Render();
        return dialog;
    }

    void SwitchChanged(object sender, RoutedEventArgs e)
    {
        if (!updating) Show(new(EnabledSwitch.IsChecked == true, State.Paused, LockSwitch.IsChecked == true));
    }
    void ResumeClick(object sender, RoutedEventArgs e) => Show(State with { Paused = !State.Paused, Ran = false });
    void RunClick(object sender, RoutedEventArgs e)
    {
        if (State.Ran)
        {
            Show(new());
            ResumeButton.Focus();
            SetupCard.BringIntoView();
            return;
        }
        Show(State with { Ran = true });
        ResultCard.BringIntoView();
    }
    internal void Show(Practice next)
    {
        State = next;
        Render();
        if (IsLoaded) UIElementAutomationPeer.FromElement(OutcomeText)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    void Render()
    {
        bool ran = State.Ran, finished = ran && State.Outcome == PracticeOutcome.Requested;
        updating = true;
        EnabledSwitch.IsChecked = State.Enabled;
        LockSwitch.IsChecked = State.Locked;
        updating = false;
        PauseState.Text = State.Paused ? T("일시 중지") : T("실행 중");
        LockState.Text = State.Locked ? T("잠긴 상태") : T("잠금 해제 상태");
        Dialogs.Rename(ResumeButton, State.Paused ? T("자동화 재개") : T("모두 일시 중지"));
        Dialogs.Rename(RunButton, ran ? T("다시 연습") : T("09:00 결과 보기"));
        ResultTitle.Text = ran ? T("모의 실행 결과") : T("실행 미리보기");
        var (outcome, why, lesson, hint) = State.Outcome switch
        {
            PracticeOutcome.Off => (ran ? T("실행하지 않음") : T("실행 대상이 아닙니다"),
                T("예약이 꺼져 있습니다. 전체 자동화를 재개해도 꺼진 예약은 실행되지 않습니다."),
                T("예약 스위치를 켜 보세요."), T("이 스위치는 예약 한 건에만 적용됩니다.")),
            PracticeOutcome.Paused => (ran ? T("일시 중지로 건너뜀") : T("실행하지 않고 건너뜁니다"),
                T("전체 자동화가 중지되어 있습니다. 09:00 전에 재개하면 이 예약도 실행 대상이 됩니다."),
                T("‘자동화 재개’를 눌러 보세요."), T("중지 중에 지나간 예약은 다시 실행하지 않습니다. 실제로 재개하면 켜진 예약이 모두 실행 대상이 됩니다.")),
            PracticeOutcome.Locked => (ran ? T("PC 잠금으로 건너뜀") : T("실행하지 않고 건너뜁니다"),
                T("이 PC가 잠긴 상태에서도 화면을 제어할 수 있는지 확인되지 않았습니다."),
                T("PC 잠금을 꺼 보세요."), T("연습 값만 바뀝니다. 실제 PC의 잠금은 그대로입니다.")),
            _ => (ran ? T("연습 완료") : T("화면 켜기 모의 실행"),
                ran ? T("실제 모니터에는 명령을 보내지 않았습니다.") : T("예약과 전체 자동화가 켜져 있고 PC가 잠겨 있지 않습니다."),
                ran ? T("다음 단계") : T("‘09:00 결과 보기’를 눌러 보세요."),
                ran ? T("실제 예약은 홈에서 만들고 ‘자동화 재개’로 시작합니다.") : T("PC 잠금을 켜면 결과가 어떻게 달라지는지도 확인할 수 있습니다."))
        };
        OutcomeText.Text = outcome; WhyText.Text = why; LessonText.Text = lesson; HintText.Text = hint;
        AutomationProperties.SetHelpText(ResumeButton, T("연습 값만 바뀝니다. 실제 예약은 바뀌지 않습니다."));
        AutomationProperties.SetHelpText(RunButton, ran ? T("연습을 처음부터 다시 시작합니다.") : outcome + " " + why);
        // The live region reads the reason together with the result.
        AutomationProperties.SetName(OutcomeText, (ran && !finished ? ResultTitle.Text + " · " : "") + outcome + " " + why);
        // The explanation above already says why. Show only the corresponding History label here.
        RecordText.Text = State.Record is { } record ? T("기록 예시") + " · " + Label(record) : T("실행 기록에 남지 않습니다.");
        RecordText.Visibility = ran ? Visibility.Visible : Visibility.Collapsed;

        var (ink, fill, mark) = State.Outcome switch
        {
            PracticeOutcome.Off => ("Muted", "Canvas", "M58,38 H82"),
            PracticeOutcome.Paused => ("Alert", "Hint", "M62,28 V48 M78,28 V48"),
            PracticeOutcome.Locked => ("Alert", "Hint", "M58,36 H82 V53 H58 Z M63,36 V29 A7,7 0 0 1 77,29 V36"),
            _ => ("Good", "Tint", "M55,38 L66,49 86,27")
        };
        MarkShape.Data = Geometry.Parse(mark);
        ScreenShape.SetResourceReference(Shape.StrokeProperty, ink);
        MarkShape.SetResourceReference(Shape.StrokeProperty, ink);
        OutcomeText.SetResourceReference(TextBlock.ForegroundProperty, ink);
        Stage.SetResourceReference(Border.BackgroundProperty, fill);

        // One accent button at a time. It is the next step of the lesson.
        Paint(ResumeButton, State.Outcome == PracticeOutcome.Paused);
        Paint(RunButton, State.Outcome == PracticeOutcome.Requested && !ran);
        if (close != null) Paint(close, finished);
    }
    /// <summary>The same result text as in History.</summary>
    static string Label(Result record) =>
        Dashboard.ResultOf(new(Practice.Now, Practice.Now, Guid.Empty, ActionKind.MonitorOn, record.Status, T(record.Reason), record.Sent, false));
    static void Paint(Button button, bool accent)
    {
        button.SetResourceReference(BackgroundProperty, accent ? "Blue" : "Card");
        button.SetResourceReference(BorderBrushProperty, accent ? "Blue" : "Line");
        button.SetResourceReference(ForegroundProperty, accent ? "Card" : "Ink");
    }

    void Reflow(object sender, SizeChangedEventArgs e)
    {
        bool wide = ActualWidth >= TwoColumns;
        Grid.SetColumnSpan(SetupCard, wide ? 1 : 2);
        Grid.SetColumnSpan(ResultCard, wide ? 1 : 2);
        Grid.SetColumn(ResultCard, wide ? 1 : 0);
        Grid.SetRow(ResultCard, wide ? 0 : 1);
        SetupCard.Margin = new Thickness(0, 0, wide ? 6 : 0, 0);
        SetupCard.MinHeight = wide ? CardHeight : 0;
        ResultCard.Margin = wide ? new Thickness(6, 0, 0, 0) : new Thickness(0, 12, 0, 0);
        DockPanel.SetDock(RunButton, wide ? Dock.Right : Dock.Bottom);
        RunButton.Margin = wide ? new Thickness(16, 0, 0, 0) : new Thickness(0, 10, 0, 0);
    }
}

public partial class MainWindow
{
    /// <summary>Needs neither a connection nor editor rights, because the practice only uses its own made-up values.</summary>
    void PracticeClick(object sender, RoutedEventArgs e)
    {
        if (!DialogOpen) new PracticeView().CreateDialog(this).Ask();
    }
}
