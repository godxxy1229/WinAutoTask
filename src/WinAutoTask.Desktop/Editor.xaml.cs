using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;
using Validation = WinAutoTask.Core.Validation;
using WinAutoTask.Core;
using Trigger = WinAutoTask.Core.Trigger;
using ClickTarget = WinAutoTask.Windows.ClickTarget;
using Screens = WinAutoTask.Windows.Screens;
using static WinAutoTask.Core.I18n;

namespace WinAutoTask.Desktop;

public partial class Editor : Window
{
    readonly Schedule source;
    readonly State state;
    readonly bool demo;
    readonly bool old;
    readonly string? displayId;
    readonly DateTimeOffset? readyAt;
    readonly Snapshot? basis;
    readonly Func<DateTimeOffset>? clock;
    readonly CheckBox[] checks = new CheckBox[7];
    bool updating = true;
    public Schedule? Saved { get; private set; }
    /// <summary>Opened again with input that was never stored. Closing then asks even when nothing was changed since.</summary>
    internal bool Unsaved { get; init; }
    /// <summary>A screen the operator approved while saving. The caller records it after the schedule is saved.</summary>
    public string? ApproveScreen { get; private set; }
    sealed record ScreenOption(string? Id, string Text) { public override string ToString() => Text; }
    Screens.ScreenChoice[] screens = [];
    /// <summary>The coordinate an operator confirmed as a physical pixel. Any other coordinate needs its own confirmation.</summary>
    string? confirmedClick;
    /// <summary>UI check hook. Reads the layout only and never moves the cursor.</summary>
    internal static Func<ClickTarget.Area[]?> ReadScreens = ClickTarget.Survey;
    static Visibility V(bool yes) => yes ? Visibility.Visible : Visibility.Collapsed;
    ActionKind Action => (ActionKind)Kind.SelectedIndex;
    Trigger Condition => (Trigger)Repeat.SelectedIndex;
    readonly bool enabling;
    /// <param name="enabling">Opened from a switch or bulk action to turn on a schedule that needs review. The schedule starts turned on and needs explicit confirmation.</param>
    /// <param name="displayId">Snapshot.DisplayId, used only to say whether unattended use is approved. Null when unknown.</param>
    public Editor(Schedule? r, State state, bool demo, bool enabling = false, string? displayId = null)
        : this(r, state, demo, enabling, displayId, null) { }

    internal Editor(Schedule? r, State state, bool demo, bool enabling, string? displayId,
        DateTimeOffset? started, Func<DateTimeOffset>? clock = null, Snapshot? basis = null)
    {
        this.basis = basis;
        this.clock = clock;
        readyAt = started?.AddSeconds(state.Settings.StartWait);
        this.state = state; this.demo = demo; this.displayId = displayId; old = r?.Revision > 0; this.enabling = enabling && r != null;
        // A copy is a new schedule. The mark of a running Home delay and a confirmed click position belong to the original.
        if (r?.Revision == 0) r = r with { Delay = null, PhysicalClick = false };
        // Reopening after a cancelled confirmation or failed save needs fresh consent for the stored draft.
        if (r is { RequiresReview: false } && state.Rules.Any(saved => saved.Id == r.Id && saved.RequiresReview))
            r = r with { RequiresReview = true };
        Language = Ui.Xml;
        InitializeComponent();
        // Date pickers format and parse with their own Language. Set it before any date is assigned.
        foreach (var picker in new[] { Day, AddFrom, AddTo }) picker.Language = Ui.Xml;
        Width = Math.Min(Width, SystemParameters.WorkArea.Width);
        MaxHeight = SystemParameters.WorkArea.Height - 12;
        Title = this.enabling ? T("예약 켜기 확인") : old ? T("예약 편집") : T("새 예약");
        DemoBadge.Visibility = V(demo);
        EnableNotice.Visibility = V(this.enabling);
        var t = (clock?.Invoke().LocalDateTime ?? DateTime.Now).AddMinutes(10);
        source = r == null ? new Schedule { Name = Korean.ActionName(ActionKind.MonitorOff), Time = new TimeOnly(t.Hour, t.Minute), Enabled = true } :
            this.enabling ? r with { Enabled = true } : r;
        confirmedClick = source.PhysicalClick ? source.Value : null;
        RuleName.Text = source.Name;
        Kind.ItemsSource = Enum.GetValues<ActionKind>().Select(Korean.ActionName).ToArray();
        Kind.SelectedIndex = (int)source.Action;
        Repeat.ItemsSource = Enum.GetValues<Trigger>().Select(Korean.TriggerName).ToArray();
        Repeat.SelectedIndex = (int)source.Trigger;
        Value.Text = source.Value; Admin.IsChecked = source.Elevated; Force.IsChecked = source.Force;
        Warn.IsChecked = source.Warn; EnabledBox.IsChecked = source.Enabled;
        for (int i = 0; i < 7; i++)
        {
            checks[i] = new CheckBox { Content = Ui.Day(i), IsChecked = (source.Days & (1 << i)) != 0, Style = (Style)FindResource("DayButton") };
            AutomationProperties.SetName(checks[i], Ui.Culture.DateTimeFormat.GetDayName((DayOfWeek)((i + 1) % 7)));
            Days.Children.Add(checks[i]);
        }
        Day.SelectedDate = source.Start.ToDateTime(TimeOnly.MinValue);
        Hour.Configure(T("시"), 24, source.Time.Hour, Minute);
        Minute.Configure(T("분"), 60, source.Time.Minute, Second);
        Second.Configure(T("초"), 60, source.Time.Second, null);
        foreach (var field in new[] { Hour, Minute, Second })
        {
            field.Changed = () => Update();
            field.PasteTime = SetClock;
        }
        InitDates();
        InitExtra();
        InitScreens();
        Kind.SelectionChanged += (_, _) =>
        {
            updating = true;
            if (Enum.GetValues<ActionKind>().Any(k => RuleName.Text == Korean.ActionName(k))) RuleName.Text = Korean.ActionName(Action);
            Value.Text = Action == ActionKind.Volume ? "50" : Action == ActionKind.RandomShutdown ? "30" : "";
            Warn.IsChecked = true; Admin.IsChecked = false; Force.IsChecked = false;
            updating = false;
            Update();
        };
        Repeat.SelectionChanged += (_, _) => { InitExtra(); Update(); };
        ScreenTarget.PreviewMouseWheel += ScreenSelection.ScrollPage;
        ScreenTarget.SelectionChanged += (_, _) => Update();
        foreach (var box in new[] { RuleName, Value, ExtraValue }) box.TextChanged += (_, _) => Update();
        foreach (var box in checks.Concat([Admin, Warn, Force, EnabledBox, Consent]))
        {
            box.Checked += OptionChanged;
            box.Unchecked += OptionChanged;
        }
        Day.SelectedDateChanged += (_, _) => Update();
        Day.AddHandler(TextBoxBase.TextChangedEvent, new TextChangedEventHandler((_, _) => Update()), true);
        Day.DateValidationError += (_, _) => Day.SelectedDate = null;
        updating = false; Update();
        var original = Read();
        Closing += (_, e) =>
        {
            var draft = Read();
            // A date picked in the exception list but not added yet is an unsaved edit too.
            if (Saved == null && (Unsaved || draft != original || (draft.Calendar && (!ValidClock || DraftDate == null || PendingDates))) &&
                !Dialogs.Ask(this, T("편집 취소"), T("저장하지 않은 편집 내용을 버릴까요?"), T("버리기"), DialogTone.Warning, T("계속 편집"))) e.Cancel = true;
        };
        var refresh = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        refresh.Tick += (_, _) => Update(true);
        Closed += (_, _) => refresh.Stop();
        Loaded += (_, _) =>
        {
            refresh.Start();
            DialogPlacement.Fit(this);
            SizeChanged += (_, _) => DialogPlacement.Fit(this);
            DpiChanged += (_, _) => Dispatcher.InvokeAsync(() => DialogPlacement.Fit(this));
            Motion.Dialog(this);
            if (this.enabling && Consent.Visibility == Visibility.Visible) Consent.Focus();
            else if (source.Calendar) Hour.Digits.Focus();
            else { ExtraValue.Focus(); ExtraValue.SelectAll(); }
        };
    }
    void DragHeader(object sender, MouseButtonEventArgs e)
    {
        if (!EnabledBox.IsMouseOver && e.LeftButton == MouseButtonState.Pressed)
        {
            DragMove();
            DialogPlacement.Fit(this);
        }
    }
    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.Property == MaxHeightProperty && ReviewSummary != null) ShowReviewSummary();
    }
    void ShowReviewSummary() => ReviewSummary.Visibility = V(MaxHeight < 680 || Consent.Visibility == Visibility.Visible);
    void OptionChanged(object sender, RoutedEventArgs e) => Update(sender == Consent);
    // DatePicker.SelectedDate lags behind typed input until focus leaves its text box.
    DateOnly? DraftDate
    {
        get
        {
            if (Day.Template?.FindName("PART_TextBox", Day) is DatePickerTextBox input)
                return DateOnly.TryParse(input.Text, Ui.Culture, out var date) ? date : null;
            return Day.SelectedDate is DateTime selected ? DateOnly.FromDateTime(selected) : null;
        }
    }
    bool ValidClock => Hour.Number.HasValue && Minute.Number.HasValue && Second.Number.HasValue;
    void SetClock(TimeOnly time)
    {
        updating = true;
        Hour.Set(time.Hour); Minute.Set(time.Minute); Second.Set(time.Second);
        updating = false;
        Update();
    }
    void SelectDays(object sender, RoutedEventArgs e)
    {
        int mask = sender == Daily ? 127 : sender == Weekdays ? 31 : 96;
        if (Read().Days == mask) return;
        updating = true;
        for (int i = 0; i < checks.Length; i++)
        {
            bool on = (mask & (1 << i)) != 0;
            if (checks[i].IsChecked == on) continue;
            checks[i].IsChecked = on;
            Motion.Check(checks[i]);
        }
        updating = false;
        Update();
    }
    void InitExtra() => ExtraValue.Text = Condition switch
    {
        Trigger.Hotkey => source.Hotkey,
        Trigger.EveryNDays => source.Interval.ToString(Ui.Culture),
        _ => source.Minutes.ToString(Ui.Culture)
    };
    bool FileKind => Action is ActionKind.Sound or ActionKind.Launch or ActionKind.CloseApp or ActionKind.RestartApp;
    bool MonitorKind => Action is ActionKind.MonitorOn or ActionKind.MonitorOff;
    /// <summary>Lists screens once when the editor opens. Reading EDID sends nothing to a screen.</summary>
    void InitScreens()
    {
        screens = Application.Current is App { OffscreenCheck: true } ? [] : Screens.Choices();
        var options = new List<ScreenOption> { new(null, T("모든 화면 (기본)")) };
        options.AddRange(screens.Select(s => new ScreenOption(s.Id, ScreenText(s))));
        // A saved screen that is not connected stays selected. It is never replaced by every screen.
        if (source.Display is { } saved && options.All(o => o.Id != saved))
            options.Add(new(saved, T("저장된 화면 · 지금 연결되지 않음") + " · " + saved));
        ScreenTarget.ItemsSource = options;
        ScreenTarget.SelectedItem = options.First(o => o.Id == source.Display);
        ScreenTarget.IsEnabled = options.Count > 1;
    }
    string ScreenText(Screens.ScreenChoice s) => ScreenText(s, state.VerifiedDisplays);
    internal static string ScreenText(Screens.ScreenChoice s, string[] approvals)
    {
        string name = s.Model.Length > 0 ? s.Model : T("이름 없는 화면");
        if (s.Primary) name = T("{0} · 주 화면", name);
        return T("{0} · {1}×{2} · 위치 {3}, {4}", name, s.Width, s.Height, s.Left, s.Top) + "  ·  " +
            (DisplayTargets.Approved(approvals, s.Id) ? T("승인됨") : T("승인 필요"));
    }
    static string LockedDisplay => T("PC가 잠겨 있거나 로그인 전이면 건너뜁니다. 잠금 중에도 쓰려면 직접 시험한 뒤 설정의 ‘장비 검증 기록’에서 승인하세요.");
    /// <summary>One line per open point of the target. Whether a chosen screen can be used at all, while locked, and how the target comes back on.</summary>
    string ScreenNotes(Schedule r, DisplayReadiness check, DateTimeOffset now)
    {
        List<string> lines = [];
        if (r.Display != null)
        {
            lines.Add(check.Screen switch
            {
                ScreenCheck.Missing => T("지정 화면 확인 필요") + " · " + T("이 화면이 지금 연결되어 있지 않습니다. 연결되지 않은 동안 이 예약은 건너뜁니다."),
                ScreenCheck.Unapproved => T("지정 화면 확인 필요") + " · " + T("저장할 때 이 PC에서 직접 확인한 결과를 승인해야 실행됩니다."),
                _ => T("이 PC에서 승인된 화면입니다.")
            });
            if (check.Unattended && !demo) lines.Add(LockedDisplay);
        }
        if (check.OnPlan is { } plan)
        {
            if (plan.Incomplete) lines.Add(T("자동 켜기 시각 미확인"));
            else if (check.Held || ResumePreview.Uncertain(state, now, basis))
                lines.Add(T("자동 켜기 시각 미확인"));
            else if (plan is { Automatic: null, OrderUnknown: false, Hotkey: false, AfterBoot: false, Idle: false })
                lines.Add(plan.Disabled ? T("다시 켜는 예약이 꺼져 있습니다. 예약 목록에서 켜지 않으면 화면을 직접 켜야 할 수 있습니다.") :
                    check.EveryScreen ? T("모든 화면을 다시 켜는 예약이 없습니다. ‘모니터 켜기’ 예약도 추가하세요. 없으면 화면을 직접 켜야 할 수 있습니다.") :
                    T("이 화면을 다시 켜는 예약이 없습니다. 꺼진 뒤 직접 켜야 할 수 있습니다."));
            else lines.Add(DateText.DisplayOn(plan, now));
        }
        return string.Join("\n", lines);
    }
    /// <summary>
    /// Target and time of a new schedule that turns screens off today or tomorrow. Empty while nothing would run.
    /// </summary>
    string SoonText(Schedule r, DisplayReadiness check, DateTimeOffset now, Occurrence[] next)
    {
        if (old || state.Paused || !r.Enabled || r.Action != ActionKind.MonitorOff || check.Screen == ScreenCheck.Missing || next.Length == 0) return "";
        int days = (next[0].Due.ToLocalTime().Date - now.ToLocalTime().Date).Days;
        string time = Ui.Local(next[0].Due, r.Time.Second == 0 ? "HH:mm" : "HH:mm:ss");
        return (days, check.EveryScreen) switch
        {
            (0, true) => T("오늘 {0}에 모든 화면을 끕니다", time),
            (1, true) => T("내일 {0}에 모든 화면을 끕니다", time),
            (0, false) => T("오늘 {0}에 선택한 화면을 끕니다", time),
            (1, false) => T("내일 {0}에 선택한 화면을 끕니다", time),
            _ => ""
        };
    }
    /// <summary>The draft as it would be saved. Calendar rules are dropped for non-calendar triggers.</summary>
    internal Schedule Read()
    {
        int days = 0; for (int i = 0; i < 7; i++) if (checks[i].IsChecked == true) days |= 1 << i;
        int.TryParse(ExtraValue.Text, out int n);
        // Calendar rules belong to date-based triggers only. The draft keeps them while another trigger is selected.
        bool calendar = Condition is Trigger.Weekly or Trigger.EveryNDays or Trigger.Once;
        return source with
        {
            Name = RuleName.Text.Trim(),
            Action = Action,
            Trigger = Condition,
            Enabled = EnabledBox.IsChecked == true,
            Start = DraftDate ?? source.Start,
            Time = ValidClock ? new TimeOnly(Hour.Number!.Value, Minute.Number!.Value, Second.Number!.Value) : source.Time,
            Days = Condition == Trigger.Weekly ? days : 127,
            Interval = Condition == Trigger.EveryNDays ? n : 1,
            Minutes = Condition is Trigger.AfterBoot or Trigger.Idle ? n : 90,
            Hotkey = Condition == Trigger.Hotkey ? ExtraValue.Text.Trim() : "",
            Value = Parameter.Visibility == Visibility.Visible ? Value.Text.Trim() : "",
            Warn = Warn.IsChecked == true,
            Elevated = Admin.Visibility == Visibility.Visible && Admin.IsChecked == true,
            Force = Force.Visibility == Visibility.Visible && Force.IsChecked == true,
            PhysicalClick = Action == ActionKind.Click && Value.Text.Trim() == confirmedClick,
            Dates = calendar ? DatesText() : "",
            OnlyDates = calendar && OnlyMode.IsChecked == true,
            SkipUntil = calendar ? source.SkipUntil : null,
            Delay = calendar ? source.Delay : null,
            Display = MonitorKind ? ScreenTarget.SelectedItem is ScreenOption screen ? screen.Id : source.Display : null
        };
    }
    /// <summary>Schedules that need explicit confirmation before they run. Includes everything Core will not quick-enable.</summary>
    static bool Risk(Schedule r) => !ScheduleChanges.CanQuickEnable(r);

    // Preview the result of consent. Read() must retain the flag until Commit finishes confirmation.
    static Schedule AfterReview(Schedule r) => r.Enabled && r.RequiresReview ? r with { RequiresReview = false } : r;
    /// <summary>What a click coordinate means, and what stands in its way on the screens connected now.</summary>
    string ClickNotes(Schedule r)
    {
        List<string> lines = [T("주 화면의 왼쪽 위를 0.0으로 하는 실제 픽셀 위치를 클릭합니다. 배율은 적용하지 않습니다. 잠금 상태에서는 건너뜁니다.")];
        if (ClickTarget.Parse(r.Value) is not { } point || ReadScreens() is not { } areas) return lines[0];
        if (ClickTarget.Refusal(point, r.PhysicalClick, areas) == AgentMessages.ClickScale)
        {
            lines.Add(T("배율이 다른 화면의 좌표입니다. 실제 픽셀 위치를 확인하고 저장해야 실행됩니다."));
            // A saved coordinate may have been chosen for the scaled position. Show where that was.
            if (old && r.Value == source.Value && ClickTarget.Earlier(point, areas) is { } before)
                lines.Add(T("이전 버전 기준으로는 실제 픽셀 {0}.{1} 근처입니다.", before.X, before.Y));
        }
        if (ClickTarget.Refusal(point, true, areas) != null) lines.Add(T("지금 연결된 화면 밖의 좌표입니다. 이 배치에서는 건너뜁니다."));
        return string.Join("\n", lines);
    }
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
                ActionKind.Click => T("화면 좌표 (실제 픽셀)   예) 120.300"),
                ActionKind.RandomShutdown => T("지연 상한 (분)"),
                _ => FileKind ? T("프로그램 전체 경로") : ""
            };
            Parameter.Visibility = V(ParamLabel.Text != ""); Browse.Visibility = V(FileKind);
            Admin.Visibility = V(Action is ActionKind.Launch or ActionKind.RestartApp);
            Force.Visibility = V(Action is ActionKind.CloseApp or ActionKind.RestartApp);
            ScreenPanel.Visibility = V(MonitorKind);
            Weekly.Visibility = V(Condition == Trigger.Weekly);
            TimeFields.Visibility = CalendarDate.Visibility = V(Condition is Trigger.Weekly or Trigger.Once or Trigger.EveryNDays);
            ExtraLabel.Text = Condition switch { Trigger.Hotkey => T("단축키   예) Ctrl+Alt+M"), Trigger.EveryNDays => T("반복 간격 (일)"), _ => T("경과 시간 (분)") };
            Extra.Visibility = V(Condition is not (Trigger.Weekly or Trigger.Once));
            var r = Read();
            Daily.Tag = r.Days == 127 ? "Selected" : null;
            Weekdays.Tag = r.Days == 31 ? "Selected" : null;
            Weekend.Tag = r.Days == 96 ? "Selected" : null;
            Warn.Visibility = V(r.Power);
            Consent.Visibility = V(r.Enabled && Risk(r));
            if (!accept) Consent.IsChecked = false;
            var now = clock?.Invoke() ?? DateTimeOffset.Now;
            var after = ResumePreview.CalendarAfter(state, now, readyAt ?? basis?.Started.AddSeconds(state.Settings.StartWait));
            var check = DisplayReadiness.Check(r, EditMerge.Replace(state, r), state.VerifiedDisplays, [.. screens.Select(s => s.Id)],
                displayId, after, TimeZoneInfo.Local, basis);
            ScreenHint.Text = ScreenNotes(r, check, now);
            ScreenHint.SetResourceReference(TextBlock.ForegroundProperty, check.Held || check.NoWayOn ? "Alert" : "Muted");
            ScreenHint.Visibility = V(ScreenHint.Text.Length > 0);
            Help.Text = r.Monitor ? r.Display != null ?
                T("선택한 화면에만 모니터 제어 신호(DDC/CI)를 보냅니다. 화면을 확인할 수 없으면 실행을 보류하며 모든 화면으로 대체하지 않습니다.") :
                check.Unattended && !demo ? T("모든 모니터에 적용됩니다.") + " " + LockedDisplay :
                T("모든 모니터에 적용 · 잠금·로그인 전에는 검증된 장비만 제어합니다.") :
                r.Power ? (r.Warn ? T("예약 시각에 경고를 시작합니다. 60초 후 실행하며 1회 연기할 수 있습니다.") : T("취소 창 없이 실행합니다. 저장하지 않은 작업이 손실될 수 있습니다.")) :
                r.Action == ActionKind.Wake ? T("PC 깨우기와 화면 켜기는 별도입니다.") : r.Action == ActionKind.Click ? ClickNotes(r) :
                r.Action == ActionKind.Keys ? T("현재 활성 화면에 전달됩니다. 잠금 상태에서는 건너뜁니다.") : "";
            // Clicks and key presses already say so above, and a display has its own line about approval.
            if (check.SkippedWhileLocked && !r.Monitor && r.Action is not (ActionKind.Click or ActionKind.Keys))
                Help.Text = (Help.Text + "\n" + T("PC가 잠겨 있거나 로그아웃되어 있으면 건너뜁니다.")).TrimStart();
            Help.Visibility = V(Help.Text.Length > 0);
            var error = Validation.All([.. state.Rules.Where(x => x.Id != r.Id), AfterReview(r)], state.Settings);
            if (CheckDates(r) is { } dateError) error = dateError;
            if (r.Trigger == Trigger.Weekly && r.Days == 0) error = T("요일을 하나 이상 선택하세요.");
            if (r.Calendar && DraftDate == null) error = T("시작 날짜를 입력하세요.");
            if (r.Calendar && !ValidClock) error = T("시는 00~23, 분과 초는 00~59로 입력하세요.");
            ReviewSummary.Text = error == null ? r.Label + "   ·   " + r.When + (r.Dates.Length > 0 ? "   ·   " + DateSummary() : "") : r.Label;
            ShowReviewSummary();
            var next = r.Calendar && error == null ? Planner.Available(basis, r, now, TimeZoneInfo.Local, 3).ToArray() : [];
            // Keep the raw slots for validation and for explaining date exceptions. A run in
            // the service start delay is still a valid schedule, but cannot be the next run.
            bool waiting = r.Enabled && next.Length > 0 && next[0].Due <= after;
            var eligible = waiting ? Planner.Available(basis, r, after, TimeZoneInfo.Local, 3).ToArray() : next;
            if (error == null && r.Action == ActionKind.RandomShutdown)
            {
                Help.Text = EditPreview.RandomDelay(r, eligible.Length > 0 ? eligible[0].Due : null);
                if (check.SkippedWhileLocked) Help.Text += "\n" + T("PC가 잠겨 있거나 로그아웃되어 있으면 건너뜁니다.");
            }
            if (error == null)
            {
                var changes = DisplayRecovery.ForEdit(state, r, now, TimeZoneInfo.Local, basis, readyAt);
                var visible = changes.Where(c => c.Kind != DisplayImpactKind.NoOn || c.PreviousOff != null).ToArray();
                string note = EditPreview.RecoveryText(state, r, visible, now, basis);
                if (note.Length > 0)
                {
                    var target = r.Monitor ? ScreenHint : Help;
                    target.Text = (target.Text + "\n" + note).TrimStart();
                    target.Visibility = Visibility.Visible;
                    target.SetResourceReference(TextBlock.ForegroundProperty,
                        changes.Any(c => c.Kind != DisplayImpactKind.Scheduled) || check.Held || check.NoWayOn ? "Alert" : "Muted");
                }
                if (changes.Any(c => c.Unverified)) error = T("자동 켜기를 확인할 수 없습니다. 예약 또는 날짜 범위를 조정한 후 다시 확인하세요.");
            }
            ShowPreview(r, now, eligible);
            ShowSkipped(r, now, next, error == null);
            if (error == null && r.Calendar && next.Length == 0 && r.Enabled) error = NoRunReason(r, now);
            // A picked but unadded exception date blocks saving. The preview still shows the list as it stands.
            if (error == null && r.Calendar && PendingDates) error = T("고른 날짜를 추가하거나 입력란을 비우세요.");
            Error.Text = error ?? "";
            Error.Visibility = V(error != null);
            SoonNotice.Text = error != null ? "" : !waiting ? SoonText(r, check, now, eligible) :
                state.Paused && next[0].Due <= state.Until ? T("일시 중지로 {0} 실행을 건너뜁니다.", EditPreview.At(next[0].Due)) :
                EditPreview.StartWaitNotice(now, next[0].Due, eligible.Length > 0 ? eligible[0].Due : null, after.AddTicks(1));
            SoonNotice.Visibility = V(SoonNotice.Text.Length > 0);
            AutomationProperties.SetHelpText(Save, ((error ?? SoonNotice.Text) + "\n" + ScreenHint.Text).Trim());
            Save.IsEnabled = error == null && (Consent.Visibility != Visibility.Visible || Consent.IsChecked == true);
        }
        finally { updating = false; }
    }
    void ShowPreview(Schedule rule, DateTimeOffset now, Occurrence[] next)
    {
        string status = !rule.Enabled ? T("예약이 꺼져 있어 실행되지 않습니다.") :
            state.Paused ? EditPreview.ForecastNote(state, now, basis) : "";
        PreviewPanel.Visibility = V(rule.Calendar || status != "");
        PausedHint.Text = status;
        PausedHint.Visibility = V(status != "");
        PreviewLine.Visibility = V(rule.Calendar);
        Following.Visibility = V(next.Length > 1);
        if (next.Length == 0)
        {
            Preview.Text = T("다음 실행 없음");
            return;
        }
        string Format(Occurrence item)
        {
            var date = item.Due.ToLocalTime().Year == now.Year ? Ui.Local(item.Due, "MM.dd (ddd)") :
                Ui.Local(item.Due, "yyyy-MM-dd (ddd)");
            return date + " " + Ui.Local(item.Due, rule.Time.Second == 0 ? "HH:mm" : "HH:mm:ss");
        }
        var remaining = next[0].Due - now;
        string lead = status != "" ? T("예상 시각") : T("다음 시각");
        string eta = status != "" || remaining.TotalDays >= 1 ? "" :
            "  ·  " + (remaining.TotalMinutes < 1 ? T("1분 이내") :
            remaining.Hours > 0 ? T("{0}시간 {1}분 후", remaining.Hours, remaining.Minutes) : T("{0}분 후", remaining.Minutes));
        Preview.Text = lead + "  " + Format(next[0]) + eta;
        Following.Text = string.Join("    ·    ", next.Skip(1).Select(Format));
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
    internal void Commit(object sender, RoutedEventArgs e)
    {
        Update(true); if (!Save.IsEnabled) return;
        var r = Read();
        // Flush date and single-digit fields even for Ctrl+S. Never save a different value.
        Save.Focus();
        Update(true);
        if (!Save.IsEnabled || Read() != r) return;
        // A connected screen chosen for the first time needs the operator's own test on this PC. Declining keeps the editor open.
        if (r.Display is { } screen && screens.FirstOrDefault(s => s.Id == screen) is { } choice &&
            !DisplayTargets.Approved(state.VerifiedDisplays, screen))
        {
            var ok = new CheckBox { Content = new TextBlock { Text = T("이 PC에서 선택한 화면만 꺼지고 다시 켜지는 것을 직접 확인했습니다."), TextWrapping = TextWrapping.Wrap } };
            if (!Dialogs.Confirm(this, T("지정 화면 제어 승인"),
                T("{0}\n\n이 승인은 직접 시험한 결과를 기록하며 자동으로 검증하지 않습니다.\n선택한 화면에만 DDC/CI D6 모드 04와 01을 보냅니다. 일부 화면은 꺼진 뒤 원격으로 켤 수 없습니다.\n다른 화면이 함께 꺼지면 승인하지 마세요.", ScreenText(choice)),
                ok, T("승인"))) return;
            Update(true);
            if (!Save.IsEnabled || Read() != r) return;
            ApproveScreen = screen;
        }
        // Real schedules with a risky action use the danger style. Demo schedules only warn.
        if (r.Enabled && Risk(r))
        {
            string body = r.When + " · " + r.Label + (r.Dates.Length > 0 ? " · " + DateSummary() : "") + "\n" +
                (demo ? T("모의 모드입니다.") : T("실제로 실행되는 예약입니다."));
            var tone = demo ? DialogTone.Warning : DialogTone.Danger;
            if (r is { Action: ActionKind.Click, PhysicalClick: false })
            {
                // The only place that marks a click as confirmed. The mark is tied to this coordinate, see Read.
                var seen = new CheckBox { Content = new TextBlock { Text = T("이 PC에서 클릭할 실제 픽셀 위치가 {0}임을 확인했습니다.", r.Value), TextWrapping = TextWrapping.Wrap } };
                if (!Dialogs.Confirm(this, T("예약 확인"), body + "\n\n" + ClickNotes(r), seen, T("저장"), tone: tone)) return;
                confirmedClick = r.Value;
                r = r with { PhysicalClick = true };
            }
            else if (!Dialogs.Ask(this, T("예약 확인"), body, T("저장"), tone)) return;
            // A one-time occurrence can expire while the confirmation dialog is open.
            Update(true);
            if (!Save.IsEnabled || Read() != r) return;
        }
        r = AfterReview(r);
        // An unchanged record keeps its revision and with it a running Home delay. Any edit makes the skip a separate one.
        Saved = state.Rules.Contains(r) ? r : r with { Delay = null };
        DialogResult = true;
    }
}
