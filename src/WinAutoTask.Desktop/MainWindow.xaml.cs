using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;
using WinAutoTask.Core;
using WinAutoTask.Windows;
using static WinAutoTask.Core.I18n;

namespace WinAutoTask.Desktop;

public partial class MainWindow : Window
{
    readonly bool demo;
    readonly DispatcherTimer timer = new();
    Snapshot? model;
    Dashboard? vm;
    bool connected, working, ready, reopening;
    bool sessionLocked;
    int page, index, initial;
    Guid? stepRule;
    DateTimeOffset? last;
    long configVersion = -1, viewVersion = -1;
    readonly System.Collections.ObjectModel.ObservableCollection<RuleRow> schedules = [];
    bool updatingRows;
    static readonly string Version = typeof(MainWindow).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "";
    /// <summary>True after the latest service read succeeded. Used by the hidden UI checks.</summary>
    public bool Connected => connected && model != null;
    public MainWindow(bool demo, int command)
    {
        this.demo = demo; initial = command; waiting = IntentOf(command);
        Language = Ui.Xml;
        InitializeComponent();
        foreach (var grid in new[] { List, Log })
            foreach (var col in grid.Columns.OfType<DataGridTextColumn>())
                col.ElementStyle = (Style)FindResource("GridText");
        if (demo) Title = T("WinAutoTask (모의)");
        DemoBar.Visibility = VisibleIf(demo);
        ResetLanguageChoice();
        Width = Math.Min(Width, SystemParameters.WorkArea.Width); Height = Math.Min(Height, SystemParameters.WorkArea.Height);
        SizeChanged += (_, _) => Layout();
        Loaded += LoadedUi;
        undoTimer.Tick += (_, _) => UpdateUndo();
        intentTimer.Tick += (_, _) => IntentTick();
        Closed += (_, _) =>
        {
            ready = false;
            RunReads();
            if (!Testing) SystemEvents.SessionSwitch -= SessionChanged;
            timer.Stop(); undoTimer.Stop(); intentTimer.Stop(); undo = null;
        };
        Closing += ClosingWithDraft;
        // Only passive reads slow down. Tray requests and their confirmations have their own path.
        timer.Tick += async (_, _) =>
        {
            if (working || refreshing) return;
            await RefreshDisplay();
        };
        StateChanged += async (_, _) =>
        {
            timer.Interval = RefreshInterval;
            if (ready && model != null && !sessionLocked && WindowState != WindowState.Minimized && !working && !openingIntent) await RefreshDisplay();
        };
        SetConnected(false, T("연결 중"), true);
    }
    internal TimeSpan RefreshInterval => TimeSpan.FromSeconds(sessionLocked || WindowState == WindowState.Minimized ? 30 : 3);
    void SessionChanged(object sender, SessionSwitchEventArgs e)
    {
        if (e.Reason is SessionSwitchReason.SessionLock or SessionSwitchReason.SessionUnlock)
            Dispatcher.InvokeAsync(() => SetSessionLocked(e.Reason == SessionSwitchReason.SessionLock));
    }
    internal async Task SetSessionLocked(bool locked)
    {
        if (!CanRefresh || sessionLocked == locked) return;
        sessionLocked = locked;
        timer.Interval = RefreshInterval;
        // A read already in flight may still show the lock. Refresh serializes the follow-up behind it.
        if (!locked) await RefreshDisplay();
    }
    static Visibility VisibleIf(bool yes) => yes ? Visibility.Visible : Visibility.Collapsed;
    static void Bind<TRow>(ItemsControl control, TRow[] rows)
    {
        if (control.ItemsSource is not TRow[] old || !old.SequenceEqual(rows)) control.ItemsSource = rows;
    }
    void Layout()
    {
        bool small = ActualWidth < 900;
        NewRule.Content = ActualWidth < 680 ? "＋" : T("＋  예약 추가");
        CompactStatus.Visibility = VisibleIf(small);
        RailWidth.Width = new GridLength(small ? 68 : 188);
        RailStatus.Visibility = VisibleIf(!small);
        if (demo) DemoLabel.Text = small ? T("모의") : T("모의 모드 · 설치 안내");
        foreach (RadioButton nav in NavBar.Children)
        {
            nav.Content = small ? "" : nav.ToolTip;
            AutomationProperties.SetName(nav, nav.ToolTip.ToString()!);
        }
        MarkSettingsNav();
        bool stack = ActualWidth < 790;
        for (int i = 0; i < StatusCards.Children.Count; i++)
        {
            var card = StatusCards.Children[i];
            Grid.SetColumn(card, stack ? 0 : i);
            Grid.SetColumnSpan(card, stack ? 3 : 1);
            Grid.SetRow(card, stack ? i : 0);
        }
        DockPanel.SetDock(Retry, small ? Dock.Bottom : Dock.Right);
        DockPanel.SetDock(RefreshStatus, small ? Dock.Bottom : Dock.Right);
        Retry.Margin = RefreshStatus.Margin = small ? new Thickness(0, 10, 0, 0) : new Thickness(10, 0, 0, 0);
        Metrics.Columns = ActualWidth < 790 ? 2 : 4;
        DockPanel.SetDock(NextButtons, small ? Dock.Bottom : Dock.Right);
        NextButtons.Margin = small ? new Thickness(0, 10, 0, 0) : new Thickness(14, 0, 0, 0);
        ShowStayPaused();
    }
    static int PageOf(int command) => command switch { 1 => 2, 2 => 1, 3 => 3, 5 => 4, _ => 0 };
    async void LoadedUi(object sender, RoutedEventArgs e)
    {
        ready = true; Layout(); SelectPage(PageOf(initial));
        if (!Testing) SystemEvents.SessionSwitch += SessionChanged;
        timer.Interval = RefreshInterval;
        if (demo && !(Testing && ReadService != null)) await StartSandbox();
        await Refresh(true);
        if (!CanRefresh) return;
        timer.Start();
        if (waiting != null) ContinueIntent();
        else if (initial == 2) NavigateTo(initial);
    }
    async Task StartSandbox()
    {
        try { await Transport.Call(new(Operation.Health), true, 350); return; } catch (Exception) { }
        if (!CanRefresh) return;
        try
        {
            using var p = Process.Start(new ProcessStartInfo(Transport.Sibling("Service"), "--sandbox")
            { CreateNoWindow = true, UseShellExecute = false, WorkingDirectory = AppContext.BaseDirectory });
            // Poll briefly so a cold sandbox start shows data on the first read.
            for (int i = 0; i < 20; i++)
            {
                await Task.Delay(150);
                if (!CanRefresh) return;
                try { await Transport.Call(new(Operation.Health), true, 300); return; } catch (Exception) { }
            }
        }
        catch (Exception) { if (CanRefresh) SetConnected(false, T("같은 폴더에 모의 엔진이 필요합니다.")); }
    }
    public void NavigateTo(int command)
    {
        if (IntentOf(command) is { } wanted) { Follow(wanted); return; }
        if (!ready) { initial = command; return; }
        if (DialogOpen) { TopDialog()?.Activate(); return; }
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        if (command == 1) { OpenHistory(0); return; }
        SelectPage(PageOf(command));
        if (command == 2 && !CanEdit)
        {
            Info(!connected ? T("서비스에 연결된 후 다시 시도하세요.") : T("현재 작업 상태와 운영자 권한을 확인하세요."));
            return;
        }
        if (command == 2 && CanEdit) AddClick(this, new());
    }
    void SelectPage(int i) => ((RadioButton)NavBar.Children[i]).IsChecked = true;
    void ChangePage(object sender, RoutedEventArgs e)
    {
        int previous = index;
        index = NavBar.Children.IndexOf((RadioButton)sender);
        StackPanel[] panels = [Home, Rules, History, Settings, DiagPage];
        for (int i = 0; i < panels.Length; i++) panels[i].Visibility = VisibleIf(i == index);
        PageTitle.Text = ((RadioButton)sender).ToolTip.ToString();
        HeaderButtons(); Scroll.ScrollToTop();
        if (previous != index && model != null)
            Motion.Navigate(panels[index], (RadioButton)NavBar.Children[previous], (RadioButton)sender);
        if (index == 2) LoadingHistory();
        if (previous != index) HideNote();
        if (index == 3) ShowInstallation();
        else ResetLanguageChoice();
        if (index != 1) { Note(""); MoreActions.IsChecked = false; RuleCards.ItemsSource = null; }
        else ShowList(); // Display the last snapshot while waiting for a fresh service response.
        if (!openingIntent && (model != null || refreshing)) _ = RefreshDisplay();
    }
    void GoRules(object sender, RoutedEventArgs e)
    {
        ResetScheduleFilters();
        SelectPage(1);
        (preferTable ? TableMode : CardsMode).Focus();
        Announce(ListHelp.IsVisible ? ListHelp : CardEmpty);
    }
    /// <summary>Opens the 24-hour view without a leftover search, so every run counted on Home is listed.</summary>
    void ShowAllToday(object sender, RoutedEventArgs e)
    {
        ResetScheduleFilters();
        SelectPage(1);
        Timeline.IsChecked = true;
        Timeline.Focus();
    }
    void GoHistory(object sender, RoutedEventArgs e) => OpenHistory(0);
    void OpenIncidents(object sender, RoutedEventArgs e) => OpenHistory(5);
    void OpenHistory(int filter)
    {
        if (index == 2 && HistoryFilter.SelectedIndex == filter) { LoadPage(0); return; }
        page = 0;
        HistoryFilter.SelectedIndex = filter;
        SelectPage(2);
    }
    internal void ShowIncidents(Incidents? totals, bool limited = false)
    {
        List<string> counts = [];
        if (totals is { Failed: > 0 }) counts.Add(T("실패 {0}건", totals.Failed));
        if (totals is { Skipped: > 0 }) counts.Add(T("예기치 않은 건너뜀 {0}건", totals.Skipped));
        if (totals is { Unknown: > 0 }) counts.Add(T("결과 미확인 {0}건", totals.Unknown));
        IncidentLink.Visibility = VisibleIf(counts.Count > 0);
        IncidentText.Text = counts.Count == 0 ? "" : limited
            ? T("최근 24시간 중 최대 500건 · {0}   ›", string.Join("  ·  ", counts))
            : T("최근 24시간 · {0}   ›", string.Join("  ·  ", counts));
        // No fault is a different statement from an unknown screen state, so each has its own line.
        IncidentClear.Text = limited ? T("최근 24시간 중 최대 500건 안에 확인할 오류 없음") : T("최근 24시간 · 확인할 오류 없음");
        IncidentClear.Visibility = VisibleIf(totals != null && counts.Count == 0);
    }
    bool CanAct => connected && model != null && !working && !stopping;
    bool HasData => connected && vm is { Unavailable: false };
    bool CanPause => HasData && model?.CanEdit == true && !working && !stopping && vm?.SavePending == false;
    bool CanOverridePending => CanAct && vm?.MayOverridePending == true;
    bool CanEdit => CanAct && vm is { Writable: true } && model?.ClockHold == false;
    bool CanRestore => CanAct && model is { CanEdit: true, Diagnostics.CanRestore: true } && BackupList.SelectedItem is string;
    // The narrow rail shows only an icon. Keep the named override beside the
    // read-only status check so a touch user can distinguish the two actions.
    void ShowStayPaused()
    {
        bool replace = CompactStatus.Visibility == Visibility.Visible && vm?.MayOverridePending == true;
        StayPaused.Visibility = VisibleIf(HasData && (replace || vm?.InstallReview == true));
        StayPaused.Content = replace ? T("직접 재개할 때까지 중지") : T("중지 유지");
    }
    /// <summary>With no schedules the first-schedule card owns the create action, so Home hides the header copy of it.
    /// Pause stays available whenever schedules exist or the service reports a problem.</summary>
    void HeaderButtons()
    {
        bool missing = vm?.Unavailable == true;
        Rules.Visibility = ScheduleTools.Visibility = VisibleIf(index == 1 && HasData);
        History.Visibility = VisibleIf(index == 2 && !missing);
        Prefs.Visibility = VisibleIf(!missing);
        KeepPaused.Visibility = VisibleIf(HasData && model is { CanEdit: true, PauseSavePending: false, Data: { Paused: true, Until: not null } });
        bool none = HasData && model?.Data.Rules.Length == 0;
        NewRule.Visibility = VisibleIf(!missing && (index == 1 || index == 0 && !none));
        bool homeStep = index == 0 && NextStepCard.Visibility == Visibility.Visible;
        bool reconcile = connected && model?.CanEdit == true;
        Retry.Visibility = CheckTasks.Visibility = CheckRecoveryTasks.Visibility = VisibleIf(reconcile);
        RefreshStatus.Visibility = VisibleIf(!reconcile && (!homeStep || NextAction.Tag as string != "access"));
        bool resumeOnCard = homeStep && NextAction.Tag as string == "resume";
        Pause.Visibility = VisibleIf(!missing && !resumeOnCard && (!none || model is { } s &&
            (!s.Data.Paused || s.Data.Until != null || s.PauseSavePending || s.AutoMonitorOnRecovery ||
             s.Issues.Any(i => i != T("Windows 예약 대조 중")) || s.ClockHold || s.Diagnostics is { Mode: not "Normal" })));
    }
    void Controls()
    {
        UpdateUndo();
        if (vm?.Hold != null) DelayOff.Visibility = Visibility.Collapsed;
        StayPaused.IsEnabled = CanPause || CanOverridePending;
        KeepPaused.IsEnabled = CanPause;
        ChangePause.IsEnabled = CanPause && vm?.LimitedResume != true;
        SetPauseAction();
        NewRule.IsEnabled = Actions.IsEnabled = Prefs.IsEnabled = DataActions.IsEnabled = EmptyActions.IsEnabled = CanEdit;
        // Row switches share the toolbar guard: connected, editor rights and no change in flight.
        Upcoming.Tag = List.Tag = CanEdit;
        RuleCards.Tag = CanEdit;
        BulkButtons();
        // Starting the tray, checking permissions again and opening the list do not need editor rights.
        NextAction.IsEnabled = NextAction.Tag switch
        {
            "resume" or "enable" or "screen" => CanEdit,
            "protect" => CanPause,
            _ => CanAct
        };
        NextSecondary.IsEnabled = HasData && !working;
        RefreshStatus.IsEnabled = RefreshDiagnostics.IsEnabled = !working;
        Retry.IsEnabled = CheckTasks.IsEnabled = CheckRecoveryTasks.IsEnabled = CanAct && model?.CanEdit == true;
        Verify.IsEnabled = CanEdit && !demo && model?.DisplayId.Length > 0;
        ClearScreens.IsEnabled = CanEdit;
        LeaveMonitor.IsEnabled = DiagBackup.IsEnabled = CanEdit;
        ClockButton.IsEnabled = CanAct && vm is { Writable: true } && model?.ClockHold == true;
        RestoreButton.IsEnabled = CanRestore;
        BackupList.IsEnabled = CanAct && model is { CanEdit: true, Diagnostics.Backups.Length: > 0 };
        LanguageBox.IsEnabled = ApplyLanguage.IsEnabled = !working && !editing;
        // Guard the draft between closing the editor and finishing its save.
        // An in-flight save can still enable the rail's indefinite stop.
        NavBar.IsEnabled = Scroll.IsEnabled = DemoBar.IsEnabled = !editing;
        if (editing && !working) Pause.IsEnabled = false;
        ShowDraftState();
    }
    void SetCompactStatus(string text, string full)
    {
        // Keep the changing reply timestamp in the tooltip, outside the live name.
        if (CompactStatus.Text == text && AutomationProperties.GetName(CompactStatus) == full) return;
        CompactStatus.Text = text;
        AutomationProperties.SetName(CompactStatus, full);
        Announce(CompactStatus);
    }
    void SetConnected(bool online, string? text = null, bool connecting = false, DateTimeOffset? errorReply = null)
    {
        bool change = connected != online;
        connected = online; Controls();
        string message = text ?? "";
        if (!online)
        {
            HideNote();
            string previous = last is { } prior ? T("마지막 상태 조회 {0}", Ui.Local(prior, "yyyy-MM-dd HH:mm:ss")) : "";
            string unknown = T("현재 미확인");
            SetStatus(TrayStatus, T("트레이 응답"), unknown);
            SetStatus(AutoStatus, T("자동화"), unknown);
            NextName.Text = unknown;
            TrayInfo.Text = CountInfo.Text = T("최신 상태 조회 필요");
            AutoStatus.SetResourceReference(ForegroundProperty, "Alert");
            TrayStatus.SetResourceReference(ForegroundProperty, "Alert");
            Runtime.Text = LinkInfo.Text = "";
            NextTime.Text = "—";
            NextHeading.Text = T("다음 예약");
            LinkInfo.Visibility = Visibility.Collapsed;
            bool running = false;
            if (!connecting && errorReply == null) message = WithHealth(message, out running);
            RailStatus.Text = connecting ? T("연결 중") : errorReply != null ? T("오류 응답") :
                running ? T("실행 중 · 응답 없음") : T("연결 끊김");
            SetStatus(ServiceStatus, T("서비스 응답"), RailStatus.Text);
            ServiceTime.Text = errorReply is { } error ? T("응답 {0}", Ui.Local(error, "yyyy-MM-dd HH:mm:ss")) : previous;
            if (running) Runtime.Text = T("서비스 실행 확인 {0}", Ui.Local(DateTimeOffset.Now, "HH:mm:ss"));
            RailStatus.SetResourceReference(ForegroundProperty, "Alert");
            RailStatus.ToolTip = CompactStatus.ToolTip = RailStatus.Text;
            CompactStatus.SetResourceReference(ForegroundProperty, "Alert");
            SetCompactStatus(connecting ? T("확인 중") : errorReply != null ? RailStatus.Text :
                running ? T("응답 없음") : T("오프라인"), RailStatus.Text);
            ServiceStatus.SetResourceReference(ForegroundProperty, "Alert");
            HomeEmpty.Visibility = Onboarding.Visibility = NextStepCard.Visibility = Visibility.Collapsed;
            StatusCards.Visibility = Visibility.Visible;
            Summary.Visibility = Visibility.Collapsed;
            NextTitle.Text = NextDetail.Text = "";
            NextAction.Tag = NextAction.Content = null;
            AutomationProperties.SetHelpText(NextAction, "");
            stepRule = null;
            TodayCard.Visibility = RecentCard.Visibility = Visibility.Collapsed;
            Upcoming.ItemsSource = null; Recent.ItemsSource = null;
            ClearHistory();
            List.IsEnabled = Log.IsEnabled = false;
            ModeText.Text = ServiceStatus.Text; ModeBadge.SetResourceReference(Border.BackgroundProperty, "Hint");
            ModeText.SetResourceReference(TextBlock.ForegroundProperty, "Alert");
            // Retain only dated measurements. A previous restore target or recovery
            // instruction is no longer authoritative, even if the version is unchanged.
            RecoveryCard.Visibility = LeaveMonitor.Visibility = ClockButton.Visibility = Visibility.Collapsed;
            RecoveryInfo.Text = "";
            BackupList.ItemsSource = null;
            BackupInfo.Text = T("백업 목록을 확인할 수 없습니다.");
            BackupPolicy.Visibility = RestoreAdvice.Visibility = Visibility.Collapsed;
            LastDiagnostics.Text = last is { } stamp ? T("마지막 진단 응답 {0}", stamp.ToString("yyyy-MM-dd HH:mm:ss", Ui.Culture)) : "";
            LastDiagnostics.Visibility = Metrics.Visibility = UptimeInfo.Visibility = VisibleIf(last != null && model?.Diagnostics != null);
            UpdateResumeHold(null);
            ModeDetail.Text = message;
            ResponseDetail.Text = string.Join(" · ", new[] { running ? Runtime.Text : ServiceStatus.Text, ServiceTime.Text,
                T("트레이") + " · " + unknown, T("자동화") + " · " + unknown }.Where(x => x.Length > 0));
            ConfigInfo.Text = (demo ? T("모의 모드") + " · " : "") + T("현재 미확인") +
                (previous.Length > 0 ? "\n" + previous : "");
            DisplayInfo.Text = ConfigInfo.Text;
            ClearScreens.Visibility = Verify.Visibility = Visibility.Collapsed;
            ClearScreens.Content = Verify.Content = "";
        }
        else List.IsEnabled = Log.IsEnabled = true;
        HeaderButtons();
        Warning.Visibility = VisibleIf(message.Length > 0);
        bool announce = change || WarningText.Text != message;
        WarningText.Text = message;
        if (announce && UIElementAutomationPeer.FromElement(WarningText) is { } peer) peer.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        UpdateStateLine();
    }
    bool CanRefresh => ready && !reopening && !Dispatcher.HasShutdownStarted && !Dispatcher.HasShutdownFinished;
    async Task ReadSnapshot(ReadBatch batch, long number)
    {
        bool answered = false;
        try
        {
            int tab = index, resultFilter = tab == 2 ? HistoryFilter.SelectedIndex : 0;
            var read = new Request(Operation.Read) { Page = tab == 2 ? page : 0, AttentionOnly = resultFilter == 5,
                Filter = resultFilter is > 0 and <= 4 ? (Outcome)(resultFilter - 1) : null };
            var response = await (Testing && ReadService is { } hook ? hook(read) : Transport.Call(read, demo));
            if (!CanRefresh) return;
            var received = DateTimeOffset.Now;
            answered = true;
            link.Answered();
            if (batch.Purpose == ReadPurpose.Display && number != requestedReads && !changing) return;
            var reply = response.Localized();
            ShowLink();
            if (reply.Error == T("권한 없음"))
            {
                SetConnected(false, T("서비스가 요청을 거부했습니다. 앱과 서비스 버전을 확인하고 상태를 새로 고치세요."), errorReply: received);
                return;
            }
            if (reply.Error is { } reason) { SetConnected(false, reason, errorReply: received); return; }
            if (reply.View is not { } s) { SetConnected(false, T("응답에서 최신 상태를 읽지 못했습니다."), errorReply: received); return; }
            bool changed = model?.Data.Version != s.Data.Version || vm?.Unavailable != Dashboard.MissingData(s);
            model = s; vm = new(s); last = received; reads = number;
            var d = s.Diagnostics;
            // The banner carries real faults only. Tray and permission states become the Home next step.
            var step = vm.Next;
            var tray = TrayHealth(s, vm.Tray, ref step);
            var warnings = vm.Warnings;
            SetConnected(true, string.Join("\n", warnings));
            UpdateResumeHold(s);
            var (caution, compact) = vm.ConnectionWarning(step, warnings.Length > 0);
            string suffix = caution.Length == 0 ? "" : " · " + caution;
            string service = s.Demo ? T("모의 엔진") : T("연결됨");
            SetStatus(ServiceStatus, T("서비스 응답"), service + (vm.Held ? " · " + T("실행 차단") : ""));
            ServiceTime.Text = T("응답 {0}", Ui.Local(received, "HH:mm:ss"));
            ServiceStatus.SetResourceReference(ForegroundProperty, vm.Held ? "Alert" : "Good");
            SetStatus(TrayStatus, T("트레이 응답"), tray.Status);
            TrayInfo.Text = tray.Detail;
            TrayStatus.SetResourceReference(ForegroundProperty, s.Demo ? "Ink" : s.AgentOnline && !s.AgentLocked ? "Good" : "Alert");
            // Normal reconciliation belongs in the fixed rail, not above the grid.
            string rail = vm.CheckingWindows && suffix.Length == 0 ? T("Windows 예약 대조 중") : (demo ? T("모의 모드") : T("서비스 연결됨")) + suffix;
            RailStatus.Text = "●  " + rail;
            RailStatus.SetResourceReference(ForegroundProperty, suffix.Length > 0 ? "Alert" : "Muted");
            CompactStatus.SetResourceReference(ForegroundProperty, suffix.Length > 0 ? "Alert" : vm.CheckingWindows ? "Blue" : "Good");
            RailStatus.ToolTip = CompactStatus.ToolTip = rail + "\n" + T("마지막 응답 {0}", last.Value.ToString("HH:mm:ss", Ui.Culture));
            SetCompactStatus(compact.Length > 0 ? compact : vm.CheckingWindows ? T("확인 중") : T("온라인"), rail);
            Runtime.Text = vm.Uptime;
            LinkInfo.Text = link.Summary;
            LinkInfo.Visibility = VisibleIf(LinkInfo.Text.Length > 0);
            CheckLegacy();
            ExpireNote();
            bool monitorOnly = d?.Mode == "MonitorOnly", needsOperator = d?.Mode is "NeedsOperator" or "Protected" or "Recovering";
            SetStatus(AutoStatus, T("자동화"), vm.SavePending ? T("중지 저장 확인 필요") : vm.Unavailable ? T("현재 미확인") : s.ClockHold ? T("시각 확인 필요") :
                vm.ProtectiveStop ? T("저장소 보호") : needsOperator ? ModeName(d!.Mode) : s.Data.Paused ? vm.PauseStatus :
                monitorOnly ? T("모니터 전용") : T("사용 중"));
            int enabled = vm.Enabled;
            bool none = s.Data.Rules.Length == 0;
            // A clean install is paused with nothing to run. That is shown as a calm status.
            AutoStatus.SetResourceReference(ForegroundProperty, s.Data.Paused && enabled > 0 || vm.Held || monitorOnly ? "Alert" : "Ink");
            CountInfo.Text = vm.Unavailable ? "" : vm.SavePending || vm.ProtectiveStop ?
                step?.Key is "protect" or "check-pause" ? vm.ProtectionSummary : vm.ProtectionDetail :
                vm.Timed ? vm.ResumeLabel : s.Data.Paused ? vm.Hold != null ? vm.HoldCause :
                s.Data.Until != null ? vm.TimedPauseNotice : T("직접 재개할 때까지") :
                monitorOnly ? T("모니터 예약만 실행합니다.") : T("예약 {0}건 중 {1}건 켜짐", s.Data.Rules.Length, enabled);
            var first = needsOperator ? null : vm.First;
            NextHeading.Text = vm.ForecastIncomplete && first != null ? T("확인된 다음 예약") :
                vm.Timed ? T("재개 후 첫 예약") : T("다음 예약");
            NextTime.Text = !first.HasValue ? "—" : Ui.Local(first.Value.Due, first.Value.Due.Second == 0 ? "HH:mm" : "HH:mm:ss");
            NextName.Text = vm.Unavailable || vm.SavePending || vm.ProtectiveStop ? T("확인할 수 없음") : s.ClockHold ? T("시각 변경으로 실행 차단 중") : s.Data.Paused && !vm.Timed ? T("중지 중에는 실행하지 않습니다.") :
                needsOperator ? ModeName(d!.Mode) : first is { } o ? DateText.Local(o.Due, vm.Now.Year, "MM.dd (ddd)") + " · " + o.Rule.Name + vm.DisplayOnNote(o) :
                vm.ForecastIncomplete ? T("다음 시각 미확인") : step?.Key == "screen" ? T("화면 승인 필요") :
                enabled > 0 ? T("조건 대기 또는 일정 만료") : T("실행 예정 없음");
            if (first is { } planned && Dashboard.Requirement(Readiness.Of(planned.Rule, s)) is { Length: > 0 } need)
                NextName.Text += "\n" + need;
            stepRule = step?.Rule;
            NextStepCard.Visibility = VisibleIf(step != null);
            NextAction.Tag = step?.Key;
            ShowStayPaused();
            NextSecondary.Visibility = VisibleIf(step?.Key == "resume" && !vm.InstallReview);
            if (step != null)
            {
                bool newStep = NextTitle.Text != step.Title;
                NextTitle.Text = step.Title; NextDetail.Text = step.Detail;
                if (newStep) Announce(NextTitle);
                NextAction.Content = step.Action;
                AutomationProperties.SetHelpText(NextAction, step.Detail);
                NextGlyph.Text = step.Key switch { "tray" or "tray-check" or "tray-rights" or "screen" => "\uE7F4", "access" or "locked" or "check-pause" => "\uE72E",
                    "protect" => "\uE769", "resume" => "\uE768", _ => "\uE8FD" };
            }
            // No schedules: one first-schedule card replaces the empty summary and today cards.
            bool onboarding = none && s.CanEdit && !vm.Held && !vm.InstallReview;
            Onboarding.Visibility = VisibleIf(onboarding);
            StatusCards.Visibility = VisibleIf(!onboarding || s.Data.Until != null);
            FirstPause.Visibility = VisibleIf(onboarding && s.Data.Paused && s.Data.Until == null);
            Summary.Visibility = VisibleIf(!vm.Unavailable && (!none || vm.Held || s.Data.Paused && s.Data.Until != null));
            TodayCard.Visibility = VisibleIf(!vm.Unavailable && !none);
            HeaderButtons();
            var today = vm.Today;
            HomeEmpty.Visibility = VisibleIf(!vm.Unavailable && today.Length == 0);
            EmptyTitle.Text = vm.ForecastIncomplete ? T("오늘 남은 일정을 확인할 수 없습니다.") : T("오늘 남은 일정이 없습니다");
            EmptySub.Visibility = VisibleIf(!vm.ForecastIncomplete);
            Bind(Upcoming, today);
            MoreToday.Visibility = VisibleIf(vm.MoreToday > 0);
            MoreToday.Content = vm.MoreToday > 0 ? T("외 {0}건 보기", vm.MoreToday) : "";
            // A command still needs its fresh state if the user navigated during the
            // read. Its history, even after a filter A → B → A, belongs to the old query.
            if (tab == index && number == requestedReads)
            {
                if (tab == 2 && read.Page == page && resultFilter == HistoryFilter.SelectedIndex)
                    ShowHistory(s, resultFilter);
                if (tab == 0)
                {
                    RecentCard.Visibility = VisibleIf(!vm.Unavailable && s.History.Length > 0);
                    ShowIncidents(vm.Unavailable ? null : s.Attention, s.HistoryTruncated || s.HasMoreHistory == null);
                    Bind(Recent, vm.Recent);
                    ScreenInfo.Text = vm.ScreenNote;
                    ScreenInfo.Visibility = VisibleIf(ScreenInfo.Text.Length > 0);
                }
            }
            if (index == 1 || batch.Force || changed) ShowList();
            ResponseDetail.Text = T("서비스 응답") + " · " + service + " · " + Ui.Local(received, "yyyy-MM-dd HH:mm:ss") +
                "\n" + T("트레이 응답") + " · " + tray.Status + " · " + tray.Detail + (tray.Advice.Length == 0 ? "" : "\n" + tray.Advice) +
                "\n" + T("자동화") + " · " + AutoStatus.Text + (CountInfo.Text.Length > 0 ? " · " + CountInfo.Text : "");
            ConfigInfo.Text = (demo ? T("모의 모드  ·  실제 서비스는 변경하지 않음") + "\n" : "") +
                ResponseDetail.Text + (Version.Length > 0 ? "  ·  v" + Version : "");
            bool verified = s.Data.VerifiedDisplays.Contains(s.DisplayId);
            Verify.Visibility = VisibleIf(!vm.Unavailable);
            Verify.Content = verified ? T("검증 해제") : T("장비 검증 기록");
            int approved = DisplayTargets.Approvals(s.Data.VerifiedDisplays).Count();
            ClearScreens.Visibility = VisibleIf(!vm.Unavailable && approved > 0 && s.CanEdit);
            ClearScreens.Content = T("화면별 승인 해제 ({0}대)", approved);
            DisplayInfo.Text = vm.Unavailable ? T("확인할 수 없음") : T("Windows 활성 예약   {0}", s.ExternalCount < 0 ? T("확인 실패") : T("{0}개", s.ExternalCount)) + "\n" +
                T("로그인 후   화면 전원 요청 지원 · 실제 패널 상태는 별도 확인") + "\n" +
                T("로그인 전 · 잠금   {0}", demo ? T("모의 모드에서 사용 안 함") :
                    !s.CanEdit ? T("운영자만 장비 승인 상태를 확인할 수 있음") : verified ? T("현장 왕복 시험 확인됨") :
                    s.DisplayId.Length == 0 ? T("서비스에서 장비를 찾지 못함") : T("확인 안 됨 · 무인 실행 차단"));
            // A clean settings page follows the service. A draft survives page changes, refreshes and failed saves.
            if (!vm.Unavailable) SyncSettings(s);
            ShowDiagnostics(s);
            viewVersion = s.Data.Version;
            Controls();
        }
        catch (Exception)
        {
            if (!CanRefresh) return;
            // A problem while showing a received answer is not an interruption.
            if (!answered) link.Failed();
            if (!answered && batch.Purpose == ReadPurpose.Display && number != requestedReads && !changing) return;
            ShowLink();
            if (answered) SetConnected(false, T("응답에서 최신 상태를 읽지 못했습니다."), errorReply: DateTimeOffset.Now);
            else SetConnected(false);
        }
    }
    LinkHistory link = new();
    void ShowLink() => LinkDetail.Text = link.Details;
    static string ModeName(string mode) => mode switch
    {
        "Normal" => T("정상"),
        "Recovering" => T("복구 중"),
        "MonitorOnly" => T("모니터 전용"),
        "Protected" => T("보호 모드"),
        "NeedsOperator" => T("운영자 확인 필요"),
        _ => mode
    };
    void ShowDiagnostics(Snapshot s)
    {
        var d = s.Diagnostics;
        bool missing = vm?.Unavailable == true;
        bool limited = vm?.LimitedResume == true;
        bool pending = s.PauseSavePending;
        bool restorable = s.CanEdit && d is { CanRestore: true, Backups.Length: > 0 };
        LastDiagnostics.Visibility = Visibility.Collapsed;
        BackupPolicy.Visibility = VisibleIf(d != null);
        RestoreAdvice.Visibility = VisibleIf(restorable);
        RecoveryCard.Visibility = VisibleIf(missing || s.ClockHold || limited || pending || d is { Mode: not "Normal" });
        Metrics.Visibility = UptimeInfo.Visibility = VisibleIf(d != null);
        LeaveMonitor.Visibility = VisibleIf(!missing && d?.Mode == "MonitorOnly");
        ClockButton.Visibility = VisibleIf(!missing && s.ClockHold);
        if (d == null)
        {
            ModeText.Text = T("정보 없음");
            ModeDetail.Text = T("이 서비스 버전은 진단 정보를 제공하지 않습니다.");
            RecoveryInfo.Text = pending ? vm!.ProtectionDetail : missing ? T("저장소에 다시 연결되면 예약과 설정을 표시합니다.") :
                s.ClockHold ? T("시스템 시각이 크게 바뀌어 실행을 보류했습니다. 현재 시각이 올바른 경우에만 수락하세요.") :
                limited ? vm!.RestrictionDetail : T("복구가 필요한 문제가 없습니다.");
            BackupInfo.Text = T("백업 목록을 확인할 수 없습니다.") + StorageLine(s);
            BackupList.ItemsSource = null;
            return;
        }
        bool normal = d.Mode == "Normal" && !s.ClockHold && !missing && !limited && !pending;
        ModeText.Text = pending ? T("중지 저장 확인 필요") : missing && d.Mode == "Normal" ? T("운영자 확인 필요") :
            limited && d.Mode == "Normal" ? T("재개 후 모니터 전용") : ModeName(d.Mode);
        ModeBadge.SetResourceReference(Border.BackgroundProperty, normal ? "Tint" : "Hint");
        ModeText.SetResourceReference(TextBlock.ForegroundProperty, normal ? "Good" : "Alert");
        ModeDetail.Text = normal ? "" : d.Detail;
        CpuValue.Text = d.CpuPercent.ToString("0.0", Ui.Culture) + " %";
        MemoryValue.Text = (d.PrivateBytes / 1048576.0).ToString("0.0", Ui.Culture) + " MiB";
        HandleValue.Text = d.Handles.ToString("N0", Ui.Culture);
        ThreadValue.Text = d.Threads.ToString("N0", Ui.Culture);
        UptimeInfo.Text = T("서비스 실행 시간   {0}", Ui.Span(d.UptimeSeconds)) + "\n" + T("Windows 실행 시간   {0}", Ui.Span(d.SystemUptimeSeconds)) + "\n" +
            T("최근 비정상 종료   {0}건", d.RecentFailures) +
            (d.LastRecovery is { } service ? "\n" + T("마지막 자동 복구   {0}", Ui.Local(service, "yyyy-MM-dd HH:mm")) : "") +
            (d.LastDisplayRecovery is { } display ? "\n" + T("마지막 모니터 복구 요청   {0}", Ui.Local(display, "yyyy-MM-dd HH:mm")) : "");
        RecoveryInfo.Text = pending ? vm!.ProtectionDetail : missing ? T("저장소에 다시 연결되면 예약과 설정을 표시합니다.") :
            s.ClockHold ? T("시스템 시각이 크게 바뀌어 실행을 보류했습니다. 현재 시각이 올바른 경우에만 수락하세요.") :
            limited && d.Mode == "Normal" ? vm!.RestrictionDetail : d.Mode switch
        {
            "Recovering" => T("서비스가 자동으로 복구하는 중입니다. 잠시 후 다시 확인하세요."),
            "MonitorOnly" => T("복구 후 모니터 예약만 실행하고 있습니다. 원인을 확인한 뒤 정상 실행으로 복귀하세요. 일시 중지는 별도로 사용할 수 있습니다."),
            "Protected" when restorable => T("데이터를 보호하기 위해 변경을 제한하고 있습니다. 아래 백업에서 복원할 수 있습니다."),
            "Protected" => T("데이터를 보호하기 위해 변경을 제한하고 있습니다.") + " " + T("지금은 복원할 수 없습니다."),
            "NeedsOperator" => T("운영자 확인이 필요합니다. 기록과 위 안내를 확인한 뒤 조치하세요."),
            _ => T("복구가 필요한 문제가 없습니다.")
        };
        // Read-only users receive no backup list, so the count is shown to operators only.
        BackupInfo.Text = (d.LastBackup is { } b ? T("마지막 백업 {0}", Ui.Local(b, "yyyy-MM-dd HH:mm")) +
            (s.CanEdit ? "  ·  " + T("보관 중 {0}개", d.Backups.Length) : "") :
            (s.CanEdit ? T("보관 중 {0}개", d.Backups.Length) : T("아직 백업이 없습니다.")) + (!normal || d.Backups.Length > 0 ? "" : "  ·  " + T("서비스 시작 약 5분 뒤에 첫 백업을 만듭니다."))) +
            (!s.CanEdit || d.CanRestore || d.Backups.Length == 0 ? "" : "  ·  " +
                (normal && !s.Data.Paused ? T("복원하려면 먼저 자동화를 일시 중지하세요.") : T("지금은 복원할 수 없습니다.")));
        if (s.CanEdit && d.BackupRuleCount is int count) BackupInfo.Text += "  ·  " + T("백업에 예약 {0}건", count);
        BackupInfo.Text += StorageLine(s);
        if (!s.CanEdit) BackupList.ItemsSource = null;
        else if (BackupList.ItemsSource is not string[] old || !old.SequenceEqual(d.Backups))
        {
            var keep = BackupList.SelectedItem as string;
            BackupList.ItemsSource = d.Backups;
            BackupList.SelectedItem = keep != null && d.Backups.Contains(keep) ? keep : d.Backups.FirstOrDefault();
        }
    }
    static string StorageLine(Snapshot s)
    {
        if (!s.CanEdit || s.Storage is not { } storage) return "";
        List<string> sizes = [];
        if (storage.DatabaseBytes is long db && db >= 0) sizes.Add(T("데이터베이스 {0:N1} MiB", db / 1048576.0));
        if (storage.BackupBytes is long backup && backup >= 0) sizes.Add(T("백업 {0:N1} MiB", backup / 1048576.0));
        if (storage.BackupMilliseconds is long ms && ms >= 0) sizes.Add(T("마지막 성공한 백업 {0:N0}ms 소요", ms));
        return sizes.Count > 0 ? "\n" + string.Join("  ·  ", sizes) : "";
    }
    HashSet<Guid>? beforeTimeline;
    void ShowList()
    {
        if (vm == null || !connected) return;
        bool timeline = Timeline.IsChecked == true;
        var rows = vm.Filter(Search.Text, RuleFilter.SelectedIndex, timeline);
        TimeCard.Visibility = VisibleIf(timeline && vm.Rules.Length > 0);
        // The timeline lists occurrences. It has no switches, no bulk changes and no selection actions.
        if (OccurrenceColumn.Visibility != VisibleIf(timeline))
        {
            foreach (var column in List.Columns) column.Visibility = VisibleIf((column == OccurrenceColumn) == timeline);
            List.HeadersVisibility = timeline ? DataGridHeadersVisibility.None : DataGridHeadersVisibility.Column;
            List.RowHeight = timeline ? 64 : 46;
        }
        // A long timeline scrolls inside its own list, so only the visible rows are built.
        double tall = !timeline ? 480 : rows.Length > CardPanel.BuildAll ? 640 : double.PositiveInfinity;
        if (List.MaxHeight != tall) List.MaxHeight = tall;
        BulkGroup.Visibility = VisibleIf(!timeline);
        List.CanUserSortColumns = !timeline;
        updatingRows = true;
        try
        {
            if (timeline)
            {
                beforeTimeline ??= Selected.Select(r => r.Id).ToHashSet();
                if (List.ItemsSource is not RuleRow[] old || old.Length != rows.Length ||
                    !old.Zip(rows).All(pair => pair.First.Rule == pair.Second.Rule &&
                        pair.First.Date == pair.Second.Date && pair.First.Status == pair.Second.Status && pair.First.NextOn == pair.Second.NextOn))
                    List.ItemsSource = rows;
                DrawTimeline((RuleRow[])List.ItemsSource);
            }
            else
            {
                SyncRows(rows);
                if (List.ItemsSource != schedules)
                {
                    List.ItemsSource = schedules;
                    if (List.Items.CanChangeLiveSorting) List.Items.IsLiveSorting = true;
                    if (beforeTimeline is { Count: > 0 })
                        foreach (var row in schedules.Where(r => beforeTimeline.Contains(r.Rule.Id)))
                            List.SelectedItems.Add(row);
                    beforeTimeline = null;
                }
            }
        }
        finally { updatingRows = false; }
        UpdateViews(rows.Length);
        if (timeline && vm.ForecastIncomplete && rows.Length == 0) CardEmpty.Text = T("다음 시각 미확인");
        BulkButtons();
        ListHelp.Visibility = VisibleIf(!timeline && rows.Length > 0);
        if (timeline || rows.Length == 0) ListHelp.Text = "";
        else
        {
            int on = rows.Count(r => r.Rule.Enabled);
            ListHelp.Text = (Filtered ? T("검색 결과 {0}건 · 켜짐 {1}건 · 꺼짐 {2}건", rows.Length, on, rows.Length - on) : T("전체 {0}건 · 켜짐 {1}건 · 꺼짐 {2}건", rows.Length, on, rows.Length - on));
        }
    }
    // Diff in stored display order without resetting the grid view or its header sort.
    void SyncRows(RuleRow[] rows)
    {
        var ids = rows.Select(x => x.Rule.Id).ToHashSet();
        for (int i = schedules.Count - 1; i >= 0; --i)
            if (!ids.Contains(schedules[i].Rule.Id)) schedules.RemoveAt(i);
        for (int i = 0; i < rows.Length; ++i)
        {
            var next = rows[i];
            if (i == schedules.Count) { schedules.Add(next); continue; }
            if (schedules[i].Rule.Id != next.Rule.Id)
            {
                int j = i + 1;
                while (j < schedules.Count && schedules[j].Rule.Id != next.Rule.Id) ++j;
                if (j == schedules.Count) { schedules.Insert(i, next); continue; }
                schedules.Move(j, i);
            }
            schedules[i].Update(next);
        }
    }
    bool Filtered => Search.Text.Trim().Length > 0 || RuleFilter.SelectedIndex > 0;
    /// <summary>Schedules in the current list, after search and status filter. Bulk changes never touch hidden rows.</summary>
    Schedule[] Displayed => Timeline.IsChecked == true ? [] : schedules.Select(r => r.Rule).ToArray();
    /// <summary>Selected schedules with their current saved state.</summary>
    Schedule[] Selected => List.SelectedItems.OfType<RuleRow>().Select(r => r.Rule).DistinctBy(r => r.Id).ToArray();
    void BulkButtons()
    {
        var shown = Displayed;
        int on = shown.Count(r => r.Enabled);
        BulkOn.Content = Filtered ? T("검색 결과 켜기") : T("전체 켜기");
        BulkOff.Content = Filtered ? T("검색 결과 끄기") : T("전체 끄기");
        BulkOn.IsEnabled = CanEdit && on < shown.Length;
        BulkOff.IsEnabled = CanEdit && on > 0;
        AutomationProperties.SetHelpText(BulkOn, T("표시된 예약 중 꺼진 {0}건이 대상입니다.", shown.Length - on));
        AutomationProperties.SetHelpText(BulkOff, T("표시된 예약 중 켜진 {0}건이 대상입니다.", on));
        var picked = Selected;
        ShowSkipButton(picked);
        LastChangeLabel.Text = picked.Length == 1 && List.SelectedItem is RuleRow row
            ? string.Join("  ·  ", new[] { row.Detail, row.NextOn, row.LastChange }.Where(s => s.Length > 0)) : "";
        LastChangeLabel.Visibility = VisibleIf(TableMode.IsChecked == true && LastChangeLabel.Text.Length > 0);
        SelectionGroup.Visibility = VisibleIf(picked.Length > 0 && TableMode.IsChecked == true);
        SelectionLabel.Text = T("선택 {0}건", picked.Length);
        EditButton.IsEnabled = CopyButton.IsEnabled = picked.Length == 1;
        SelectedOn.Visibility = VisibleIf(SelectedOn.IsEnabled = picked.Any(r => !r.Enabled));
        SelectedOff.Visibility = VisibleIf(SelectedOff.IsEnabled = picked.Any(r => r.Enabled));
    }
    void ListSelectionChanged(object sender, SelectionChangedEventArgs e) { if (ready && !updatingRows) BulkButtons(); }
    void RowFeedback(object sender, RoutedEventArgs e)
    {
        if (ready && !updatingRows && sender is DataGridCell cell && (List.IsMouseOver || List.IsKeyboardFocusWithin))
            Motion.Select(cell);
    }
    void TrackSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (ready && Timeline.IsChecked == true && List.ItemsSource is RuleRow[] rows) DrawTimeline(rows);
    }
    RuleRow[]? drawnTimeline;
    double drawnWidth;
    long drawnMinute;
    void DrawTimeline(RuleRow[] rows)
    {
        if (vm == null || Track.ActualWidth < 100) return;
        double width = Track.ActualWidth - 52;
        var from = vm.Now;
        // Keep keyboard focus and open tooltips across the three-second snapshot refresh.
        long minute = from.UtcTicks / TimeSpan.TicksPerMinute;
        TrackTitle.Text = vm.ForecastIncomplete ? T("다음 24시간 · 확인된 일정 {0}건", rows.Length) : T("다음 24시간   ·   {0}건", rows.Length);
        if (rows == drawnTimeline && width == drawnWidth && minute == drawnMinute) return;
        (drawnTimeline, drawnWidth, drawnMinute) = (rows, width, minute);
        Track.Children.Clear();
        void Place(FrameworkElement el, double x, double y)
        {
            Canvas.SetLeft(el, 26 + x); Canvas.SetTop(el, y); Track.Children.Add(el);
        }
        const double axis = 30;
        var line = new Border { Height = 2, Width = width, CornerRadius = new(1) };
        line.SetResourceReference(BackgroundProperty, "Line");
        Place(line, 0, axis - line.Height / 2);
        int step = width >= 620 ? 3 : 6;
        for (int h = 0; h <= 24; h += step)
        {
            double x = h * width / 24;
            var tick = new Border { Width = 1, Height = 14 };
            tick.SetResourceReference(BackgroundProperty, "Muted");
            Place(tick, x, axis - tick.Height / 2);
            var text = new TextBlock
            {
                Text = h == 0 ? T("지금") : Ui.Local(from.AddHours(h), "HH:mm"),
                Width = 52,
                TextAlignment = TextAlignment.Center,
                FontSize = 12
            };
            text.SetResourceReference(ForegroundProperty, "Muted");
            Place(text, x - 26, 45);
        }
        var groups = TimelineLayout.Group(rows, from, width);
        double hitWidth = TimelineLayout.HitWidth(width);
        TrackHint.Visibility = VisibleIf(groups.Count < rows.Length);
        foreach (var group in groups)
        {
            var entries = rows[group.Start..group.End];
            bool power = entries.Any(x => x.Rule.Power);
            bool skipped = entries.All(x => x.Status != T("대기") && x.Status != T("재개 후 예정"));
            int count = entries.Length;
            string label = string.Join("\n", entries.Take(5).Select(r => r.SlotText + "  " + r.Rule.Name +
                (r.Rule.Name == r.Rule.Label ? "" : " · " + r.Rule.Label) + "  ·  " + r.Status +
                (r.NextOn.Length > 0 ? " · " + r.NextOn : "")));
            if (count > 5) label += "\n" + T("외 {0}건", count - 5);
            double size = count > 1 ? Math.Min(26, hitWidth - 2) : 22;
            var mark = new Border { CornerRadius = new(power ? 5 : size / 2), Width = size, Height = size,
                BorderThickness = new(count > 1 && !power ? 0 : 2), UseLayoutRounding = false };
            var accent = skipped ? "Muted" : power ? "Alert" : "Blue";
            mark.SetResourceReference(BorderBrushProperty, accent);
            mark.SetResourceReference(BackgroundProperty, power ? skipped ? "Card" : "Hint" : count > 1 ? accent : skipped ? "Card" : "Tint");
            if (!power && count == 1)
            {
                // A font's bullet sits on its baseline. Center a geometric dot in the ring instead.
                var dot = new System.Windows.Shapes.Ellipse { Width = 6, Height = 6,
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
                dot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, accent);
                mark.Child = dot;
            }
            else
            {
                var content = new TextBlock
                {
                    Text = count > 1 ? count.ToString(Ui.Culture) : "!",
                    FontSize = count > 99 ? 10 : 13,
                    FontWeight = FontWeights.SemiBold,
                    VerticalAlignment = VerticalAlignment.Center,
                    HorizontalAlignment = HorizontalAlignment.Center
                };
                content.SetResourceReference(ForegroundProperty, power ? accent : "Card");
                mark.Child = content;
            }
            var button = new Button { Style = (Style)FindResource("TimelineButton"), Content = mark, Width = hitWidth,
                ToolTip = new TextBlock { Text = label, MaxWidth = 360, TextWrapping = TextWrapping.Wrap } };
            AutomationProperties.SetName(button, T("{0}건", count) + "  " + label);
            button.Click += (_, _) => HighlightOccurrences(entries);
            Place(button, group.Center - button.Width / 2, axis - button.Height / 2);
        }
    }
    void HighlightOccurrences(RuleRow[] entries)
    {
        if (Timeline.IsChecked != true || !List.Items.Contains(entries[0])) return;
        updatingRows = true;
        try
        {
            List.SelectedItems.Clear();
            foreach (var row in entries) List.SelectedItems.Add(row);
        }
        finally { updatingRows = false; }
        List.ScrollIntoView(entries[0]);
        if (List.ItemContainerGenerator.ContainerFromItem(entries[0]) is DataGridRow first)
            first.BringIntoView();
    }
    void Filter(object sender, RoutedEventArgs e)
    {
        if (!ready || index != 1) return;
        var previous = CardEmpty.Text;
        ShowList();
        if (previous != CardEmpty.Text) Announce(CardEmpty.IsVisible ? CardEmpty : Timeline.IsChecked == true ? TrackTitle : ListHelp);
    }
    void ClearHistory()
    {
        Log.ItemsSource = null;
        LogScreens.Visibility = NoIncidents.Visibility = ClearHistoryFilter.Visibility = Visibility.Collapsed;
        PreviousPage.IsEnabled = NextPage.IsEnabled = false;
        PageNumber.Text = "";
    }
    void LoadingHistory()
    {
        ClearHistory();
        PreviousPage.IsEnabled = page > 0;
        PageNumber.Text = T("확인 중");
        Retention.Text = HistoryFilter.SelectedIndex == 5 ? T("최근 24시간 · 최대 500건") : T("최근 7일 · 최대 500건");
    }
    void ShowHistory(Snapshot s, int filter)
    {
        bool review = filter == 5;
        bool unavailable = Dashboard.MissingData(s) || s.Attention == null && s.Diagnostics?.Mode is "Protected" or "Recovering";
        bool limited = s.HistoryTruncated || s.HasMoreHistory == null;
        Retention.Text = !review ? T("최근 7일 · 최대 500건") : limited
            ? T("최근 24시간 중 최대 500건만 확인합니다. 이전 기록은 포함되지 않을 수 있습니다.") : T("최근 24시간 · 최대 500건");
        Bind(Log, s.History);
        LogScreens.Visibility = VisibleIf(s.History.Any(Dashboard.ScreenUnknown));
        bool empty = s.History.Length == 0;
        NoIncidents.Visibility = VisibleIf(empty);
        NoIncidents.Text = unavailable ? T("기록을 확인할 수 없습니다.") : review && page == 0
            ? limited ? T("최근 24시간 중 최대 500건 안에 확인이 필요한 기록이 없습니다.") : T("최근 24시간 동안 확인이 필요한 기록이 없습니다.")
            : page > 0 ? T("이 페이지에 기록이 없습니다. 이전 페이지를 확인하세요.") : T("표시할 기록이 없습니다.");
        ClearHistoryFilter.Visibility = VisibleIf(empty && filter > 0 && !unavailable);
        PreviousPage.IsEnabled = page > 0;
        // Older services do not report the existence of a 51st row.
        NextPage.IsEnabled = page < 9 && (s.HasMoreHistory ?? s.History.Length >= 50);
        PageNumber.Text = T("{0} 페이지", page + 1);
    }
    void LoadPage(int target)
    {
        page = target;
        if (index != 2) return;
        LoadingHistory();
        _ = RefreshDisplay();
    }
    void HistoryFilterChanged(object sender, SelectionChangedEventArgs e) { if (ready) LoadPage(0); }
    void ClearHistoryClick(object sender, RoutedEventArgs e)
    {
        HistoryFilter.SelectedIndex = 0;
        HistoryFilter.Focus();
    }
    void More(object sender, RoutedEventArgs e) { if (NextPage.IsEnabled && page < 9) LoadPage(page + 1); }
    void Previous(object sender, RoutedEventArgs e) { if (page > 0) LoadPage(page - 1); }
    async void RefreshClick(object sender, RoutedEventArgs e)
    {
        if (working) return;
        if (HealthHistory.IsVisible && HealthHistory.IsExpanded) RefreshEvidence();
        await Refresh(true);
    }
    async void RetryClick(object sender, RoutedEventArgs e)
    {
        if (CanAct && model?.CanEdit == true) await Change(new(Operation.Reconcile));
    }
    void BackupSelected(object sender, SelectionChangedEventArgs e) => Controls();
    /// <summary>Runs the Home next step. Resume opens the existing confirmation and never resumes by itself.</summary>
    async void NextStepClick(object sender, RoutedEventArgs e)
    {
        switch (NextAction.Tag as string)
        {
            case "check-pause": if (CanAct) await Refresh(); break;
            case "protect": if (CanPause && vm?.ProtectiveStop == true) await ConfirmStayPaused(vm.ProtectionDetail); break;
            case "diagnostics": SelectPage(4); break;
            case "review": GoRules(sender, e); break;
            case "tray": await StartTray(); break;
            case "tray-rights": SelectPage(4); break;
            case "resume": if (CanEdit) await ResumeWithPreview(); break;
            case "access":
            case "tray-check":
            case "locked": await Refresh(true); break;
            case "screen":
                // The editor holds the screen test and the approval. Opening it approves nothing.
                if (model?.Data.Rules.FirstOrDefault(r => r.Id == stepRule) is { } held) Edit(held, false);
                break;
            case "enable":
                LeaveTimeline();
                SearchOptions.IsChecked = true; Search.Clear(); RuleFilter.SelectedIndex = 2;
                SelectPage(1); ShowList();
                break;
        }
    }
    /// <summary>Starts the tray in this signed-in session. Needs a connection only, editor rights are not required.</summary>
    async Task StartTray()
    {
        bool CanStart() => CanAct && trayRequested == null && vm?.Tray.CanStart == true &&
            NextAction.Tag as string == "tray" && (!demo || Testing && ReadService != null);
        if (!CanStart() || !Confirm(T("트레이 시작"),
            T("응답이 없어도 트레이가 실행 중일 수 있습니다. 이 로그인에서 트레이가 없는 것을 확인했을 때만 시작하세요."),
            T("트레이 시작"))) return;
        await Refresh();
        if (!CanStart()) return;
        try
        {
            if (!demo)
            {
                using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
                if (new System.Security.Principal.WindowsPrincipal(identity).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator))
                {
                    Info(T("일반 사용자 권한으로 다시 열어 트레이를 시작하세요."));
                    return;
                }
                using var process = Process.Start(new ProcessStartInfo(Transport.Sibling("Agent")) { UseShellExecute = false });
                if (process == null) throw new InvalidOperationException();
            }
            trayRequested = DateTimeOffset.Now;
            NextAction.IsEnabled = false;
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or UnauthorizedAccessException or InvalidOperationException)
        { Info(T("트레이를 시작하지 못했습니다. 설치 파일을 확인하세요.")); return; }
        // Only a subsequent agent response clears the request. Use the ordinary read cadence after this check.
        if (CanRefresh) await Refresh(true);
    }
    void ResetLanguageChoice() => LanguageBox.SelectedIndex = I18n.Language switch { "ko" => 1, "en" => 2, _ => 0 };
    /// <summary>The wheel and the arrow keys also change the choice, so it only offers Apply. It saves and reopens nothing.</summary>
    void LanguageChanged(object sender, SelectionChangedEventArgs e) =>
        ApplyLanguage.Visibility = VisibleIf(LanguageBox.SelectedItem is ComboBoxItem { Tag: string value } && value != I18n.Language);
    async void ApplyLanguageClick(object sender, RoutedEventArgs e)
    {
        if (!ready || reopening || working || editing || OwnedWindows.Count > 0 ||
            LanguageBox.SelectedItem is not ComboBoxItem { Tag: string value } || value == I18n.Language) return;
        // The window is rebuilt for a new language, so an unsaved draft is saved or discarded first.
        // Keeping the draft leaves the choice and the Apply button in place.
        if (SettingsDirty && (!await LeaveSettings() || SettingsDirty)) return;
        if (!ready || reopening || working || editing) return;
        try { SetLanguage(value); }
        catch (Exception) { Info(T("언어 설정을 저장하지 못했습니다.")); return; }
        Reopen(3);
    }
    /// <summary>Rebuilds the window so every XAML and code string uses the new language.</summary>
    void Reopen(int command)
    {
        reopening = true; timer.Stop();
        var next = new MainWindow(demo, command)
        {
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = Left, Top = Top, Width = Width, Height = Height
        };
        next.waiting ??= waiting;
        next.link = link;
        next.trayRequested = trayRequested;
        next.last = last;
        Application.Current.MainWindow = next;
        next.Show();
        if (WindowState == WindowState.Maximized) next.WindowState = WindowState.Maximized;
        Close();
    }
    void Shortcut(object sender, KeyEventArgs e)
    {
        if (index == 1 && HasData && e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
        {
            e.Handled = true; SearchOptions.IsChecked = true; Search.Focus(); Search.SelectAll();
        }
        if (index == 1 && e.Key == Key.Escape && Filters.IsKeyboardFocusWithin)
        {
            e.Handled = true; SearchOptions.IsChecked = false; SearchOptions.Focus();
        }
        if (e.Key == Key.N && Keyboard.Modifiers == ModifierKeys.Control && CanEdit) { e.Handled = true; AddClick(this, e); }
        if (e.Key == Key.Enter && TableMode.IsChecked == true && List.IsKeyboardFocusWithin && CanEdit && e.OriginalSource is not ScheduleSwitch) EditClick(this, e);
    }
}
