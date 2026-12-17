using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using Microsoft.Win32;
using Validation = WinAutoTask.Core.Validation;
using WinAutoTask.Core;
using Trigger = WinAutoTask.Core.Trigger;
using static WinAutoTask.Core.I18n;

namespace WinAutoTask.Desktop;

public partial class Editor : Window
{
    readonly Schedule source;
    readonly State state;
    readonly bool demo;
    readonly bool old;
    readonly CheckBox[] checks = new CheckBox[7];
    bool updating = true;
    public Schedule? Saved { get; private set; }
    static Visibility V(bool yes) => yes ? Visibility.Visible : Visibility.Collapsed;
    ActionKind Action => (ActionKind)Kind.SelectedIndex;
    Trigger Condition => (Trigger)Repeat.SelectedIndex;
    readonly bool enabling;
    /// <param name="enabling">Opened from a switch or bulk action to turn on a schedule that needs review. The schedule starts turned on and needs explicit confirmation.</param>
    public Editor(Schedule? r, State state, bool demo, bool enabling = false)
    {
        this.state = state; this.demo = demo; old = r?.Revision > 0; this.enabling = enabling && r != null;
        Language = Ui.Xml;
        InitializeComponent();
        Width = Math.Min(Width, SystemParameters.WorkArea.Width); Height = Math.Min(Height, SystemParameters.WorkArea.Height);
        Title = this.enabling ? T("예약 켜기 확인") : old ? T("예약 편집") : T("새 예약");
        EnableNotice.Visibility = V(this.enabling);
        var t = DateTime.Now.AddMinutes(10);
        source = r == null ? new Schedule { Name = Korean.ActionName(ActionKind.MonitorOff), Time = new TimeOnly(t.Hour, t.Minute), Enabled = true } :
            this.enabling ? r with { Enabled = true } : r;
        RuleName.Text = source.Name;
        Kind.ItemsSource = Enum.GetValues<ActionKind>().Select(Korean.ActionName).ToArray();
        Kind.SelectedIndex = (int)source.Action;
        Repeat.ItemsSource = Enum.GetValues<Trigger>().Select(Korean.TriggerName).ToArray();
        Repeat.SelectedIndex = (int)source.Trigger;
        Value.Text = source.Value; Admin.IsChecked = source.Elevated; Force.IsChecked = source.Force;
        Warn.IsChecked = source.Warn; EnabledBox.IsChecked = source.Enabled;
        for (int i = 0; i < 7; i++)
        {
            checks[i] = new CheckBox { Content = Ui.Day(i), IsChecked = (source.Days & (1 << i)) != 0, MinWidth = 55, Width = 62, Margin = new Thickness(0, 0, 4, 0) };
            Days.Children.Add(checks[i]);
        }
        Day.SelectedDate = source.Start.ToDateTime(TimeOnly.MinValue);
        foreach (var b in new[] { Hour, Minute, Second }) b.ItemsSource = Enumerable.Range(0, b == Hour ? 24 : 60).Select(i => i.ToString("00", Ui.Culture)).ToArray();
        Hour.SelectedIndex = source.Time.Hour; Minute.SelectedIndex = source.Time.Minute; Second.SelectedIndex = source.Time.Second;
        InitExtra();
        Kind.SelectionChanged += (_, _) =>
        {
            if (Enum.GetValues<ActionKind>().Any(k => RuleName.Text == Korean.ActionName(k))) RuleName.Text = Korean.ActionName(Action);
            Value.Text = Action == ActionKind.Volume ? "50" : Action == ActionKind.RandomShutdown ? "30" : "";
            Warn.IsChecked = true; Admin.IsChecked = false; Force.IsChecked = false;
        };
        Repeat.SelectionChanged += (_, _) => InitExtra();
        AddHandler(Selector.SelectionChangedEvent, new SelectionChangedEventHandler((_, _) => Update()));
        AddHandler(TextBoxBase.TextChangedEvent, new TextChangedEventHandler((_, _) => Update()));
        AddHandler(ButtonBase.ClickEvent, new RoutedEventHandler((_, e) => { if (e.OriginalSource is CheckBox) Update(e.OriginalSource == Consent); }));
        Day.SelectedDateChanged += (_, _) => Update();
        updating = false; Update();
        var original = Read();
        Closing += (_, e) =>
        {
            if (Saved == null && Read() != original &&
                !Dialogs.Ask(this, T("편집 취소"), T("저장하지 않은 편집 내용을 버릴까요?"), T("버리기"), DialogTone.Warning, T("계속 편집"))) e.Cancel = true;
        };
        Loaded += (_, _) =>
        {
            Motion.Dialog(this);
            if (this.enabling && Consent.Visibility == Visibility.Visible) { Consent.BringIntoView(); Consent.Focus(); return; }
            RuleName.Focus(); RuleName.SelectAll();
        };
    }
    void InitExtra() => ExtraValue.Text = Condition switch
    {
        Trigger.Hotkey => source.Hotkey,
        Trigger.EveryNDays => source.Interval.ToString(Ui.Culture),
        _ => source.Minutes.ToString(Ui.Culture)
    };
    bool FileKind => Action is ActionKind.Sound or ActionKind.Launch or ActionKind.CloseApp or ActionKind.RestartApp;
    Schedule Read()
    {
        int days = 0; for (int i = 0; i < 7; i++) if (checks[i].IsChecked == true) days |= 1 << i;
        int.TryParse(ExtraValue.Text, out int n);
        return source with
        {
            Name = RuleName.Text.Trim(),
            Action = Action,
            Trigger = Condition,
            Enabled = EnabledBox.IsChecked == true,
            Start = DateOnly.FromDateTime(Day.SelectedDate ?? DateTime.Today),
            Time = new TimeOnly(Hour.SelectedIndex, Minute.SelectedIndex, Second.SelectedIndex),
            Days = Condition == Trigger.Weekly ? days : 127,
            Interval = Condition == Trigger.EveryNDays ? n : 1,
            Minutes = Condition is Trigger.AfterBoot or Trigger.Idle ? n : 90,
            Hotkey = Condition == Trigger.Hotkey ? ExtraValue.Text.Trim() : "",
            Value = Parameter.Visibility == Visibility.Visible ? Value.Text.Trim() : "",
            Warn = Warn.IsChecked == true,
            Elevated = Admin.Visibility == Visibility.Visible && Admin.IsChecked == true,
            Force = Force.Visibility == Visibility.Visible && Force.IsChecked == true
        };
    }
    /// <summary>Schedules that need explicit confirmation before they run. Includes everything Core will not quick-enable.</summary>
    static bool Risk(Schedule r) => !ScheduleChanges.CanQuickEnable(r);
    void Update(bool accept = false)
    {
        if (updating) return;
        updating = true;
        try
        {
            ParamLabel.Text = Action switch
            {
                ActionKind.Volume => T("음량 (0~100)"),
                ActionKind.Sound => T("로컬 WAV 파일"),
                ActionKind.Notice => T("알림 문구"),
                ActionKind.Keys => T("키 조합 / 횟수 / 간격(초)   예) Ctrl.C/3/1"),
                ActionKind.Click => T("화면 좌표   예) 120.300"),
                ActionKind.RandomShutdown => T("지연 상한 (분)"),
                _ => FileKind ? T("프로그램 전체 경로") : ""
            };
            Parameter.Visibility = V(ParamLabel.Text != ""); Browse.Visibility = V(FileKind);
            Admin.Visibility = V(Action is ActionKind.Launch or ActionKind.RestartApp);
            Force.Visibility = V(Action is ActionKind.CloseApp or ActionKind.RestartApp);
            Days.Visibility = V(Condition == Trigger.Weekly);
            TimeFields.Visibility = CalendarDate.Visibility = V(Condition is Trigger.Weekly or Trigger.Once or Trigger.EveryNDays);
            ExtraLabel.Text = Condition switch { Trigger.Hotkey => T("단축키   예) Ctrl+Alt+M"), Trigger.EveryNDays => T("반복 간격 (일)"), _ => T("경과 시간 (분)") };
            Extra.Visibility = V(Condition is not (Trigger.Weekly or Trigger.Once));
            var r = Read();
            Warn.Visibility = V(r.Power);
            Consent.Visibility = V(r.Enabled && Risk(r));
            if (!accept) Consent.IsChecked = false;
            Help.Text = r.Monitor ? T("모든 모니터 대상 · 미검증 장비의 로그인 전 및 잠금 제어는 건너뜁니다.") :
                r.Power ? (r.Warn ? T("예약 시각에 경고를 시작합니다. 60초 후 실행하며 1회 연기할 수 있습니다.") : T("취소 창 없이 실행합니다. 저장하지 않은 작업이 손실될 수 있습니다.")) :
                r.Action == ActionKind.Wake ? T("PC 깨우기와 화면 켜기는 별도입니다.") : r.Action is ActionKind.Click or ActionKind.Keys ? T("현재 활성 화면에 전달됩니다. 잠금 상태에서는 건너뜁니다.") : "";
            Summary.Text = r.When + "  ·  " + r.Label + (demo ? "  ·  " + T("모의") : "");
            var error = Validation.All([.. state.Rules.Where(x => x.Id != r.Id), r], state.Settings);
            if (r.Calendar && Day.SelectedDate == null) error = T("시작 날짜를 입력하세요.");
            var next = error == null ? Planner.Next(r, DateTimeOffset.Now, TimeZoneInfo.Local, 3).ToArray() : [];
            Preview.Text = r.Calendar ? (next.Length == 0 ? T("다음 실행 없음") : T("다음 실행  {0}", string.Join("   /   ", next.Select(o => Ui.Local(o.Due, "MM.dd(ddd) HH:mm:ss"))))) :
                T("조건을 충족할 때 실행됩니다.");
            if (error == null && r.Calendar && next.Length == 0 && r.Enabled) error = T("미래의 시각을 선택하세요.");
            if (error == null && Consent.Visibility == Visibility.Visible && Consent.IsChecked != true) error = T("동작을 확인한 후 체크해 주세요.");
            Error.Text = error ?? "";
            Save.IsEnabled = error == null;
        }
        finally { updating = false; }
    }
    void FindFile(object sender, RoutedEventArgs e)
    {
        var file = new OpenFileDialog { Filter = Action == ActionKind.Sound ? "WAV|*.wav" : T("프로그램") + "|*.exe" };
        if (file.ShowDialog(this) == true) Value.Text = file.FileName;
    }
    void KeyPressed(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.S && Keyboard.Modifiers == ModifierKeys.Control) { e.Handled = true; Commit(sender, e); }
    }
    void Commit(object sender, RoutedEventArgs e)
    {
        Update(true); if (!Save.IsEnabled) return;
        var r = Read();
        // Real schedules with a risky action use the danger style. Demo schedules only warn.
        if (r.Enabled && Risk(r) && !Dialogs.Ask(this, T("예약 확인"),
            r.When + " · " + r.Label + "\n" + (demo ? T("모의 모드입니다.") : T("실제로 실행되는 예약입니다.")),
            T("저장"), demo ? DialogTone.Warning : DialogTone.Danger)) return;
        Saved = r; DialogResult = true;
    }
}
