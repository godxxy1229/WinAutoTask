using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using WinAutoTask.Core;
using WinAutoTask.Windows;
using static WinAutoTask.Core.I18n;

namespace WinAutoTask.Desktop;

public partial class MainWindow : Window
{
    readonly bool demo;
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(3) };
    Snapshot? model;
    Dashboard? vm;
    bool connected, working, refreshing, ready, reopening;
    int page, index, minimizedTicks, initial;
    DateTime? last;
    long configVersion = -1, viewVersion = -1;
    string? rowKey;
    readonly SemaphoreSlim refreshGate = new(1);
    static readonly string Version = typeof(MainWindow).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "";
    /// <summary>True after the latest service read succeeded. Used by the hidden UI checks.</summary>
    public bool Connected => connected && model != null;
    public MainWindow(bool demo, int command)
    {
        this.demo = demo; initial = command;
        Language = Ui.Xml;
        InitializeComponent();
        foreach (var grid in new[] { List, Log })
            foreach (var col in grid.Columns.OfType<DataGridTextColumn>())
                col.ElementStyle = (Style)FindResource("GridText");
        if (demo) Title = T("WinAutoTask (모의)");
        DemoBar.Visibility = VisibleIf(demo);
        LanguageBox.SelectedIndex = I18n.Language switch { "ko" => 1, "en" => 2, _ => 0 };
        Width = Math.Min(Width, SystemParameters.WorkArea.Width); Height = Math.Min(Height, SystemParameters.WorkArea.Height);
        SizeChanged += (_, _) => Layout();
        Loaded += LoadedUi;
        Closed += (_, _) => { ready = false; timer.Stop(); };
        // A minimized window polls every 30 s. Restoring it refreshes at once.
        timer.Tick += async (_, _) =>
        {
            if (working || refreshing) return;
            if (WindowState == WindowState.Minimized && ++minimizedTicks % 10 != 0) return;
            await Refresh();
        };
        StateChanged += async (_, _) =>
        {
            if (ready && model != null && WindowState != WindowState.Minimized && !working && !refreshing) { minimizedTicks = 0; await Refresh(); }
        };
        SetConnected(false, T("연결 중"), true);
    }
    static Visibility VisibleIf(bool yes) => yes ? Visibility.Visible : Visibility.Collapsed;
    static void Bind<TRow>(ItemsControl control, TRow[] rows)
    {
        if (control.ItemsSource is not TRow[] old || !old.SequenceEqual(rows)) control.ItemsSource = rows;
    }
    void Layout()
    {
        bool small = ActualWidth < 900;
        RailWidth.Width = new GridLength(small ? 78 : 208);
        Brand.Visibility = RailStatus.Visibility = LastSeen.Visibility = VisibleIf(!small);
        foreach (RadioButton nav in NavBar.Children)
        {
            nav.Content = small ? "" : nav.ToolTip;
            AutomationProperties.SetName(nav, nav.ToolTip.ToString()!);
        }
        Summary.Columns = ActualWidth < 790 ? 1 : 3;
        Metrics.Columns = ActualWidth < 790 ? 2 : 4;
    }
    static int PageOf(int command) => command switch { 1 => 2, 2 => 1, 3 => 3, 5 => 4, _ => 0 };
    async void LoadedUi(object sender, RoutedEventArgs e)
    {
        ready = true; Layout(); SelectPage(PageOf(initial));
        if (demo) await StartSandbox();
        await Refresh(true);
        if (!CanRefresh) return;
        timer.Start();
        if (initial is 2 or 4) NavigateTo(initial);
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
        if (!ready) { initial = command; return; }
        if (!IsEnabled || OwnedWindows.Count > 0)
        {
            if (OwnedWindows.Count > 0) OwnedWindows[0]!.Activate();
            return;
        }
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        SelectPage(PageOf(command));
        if (command is 2 or 4 && !CanEdit)
        {
            Info(!connected ? T("서비스에 연결된 후 다시 시도하세요.") : T("현재 작업 상태와 운영자 권한을 확인하세요."));
            return;
        }
        if (command == 2 && CanEdit) AddClick(this, new());
        if (command == 4 && CanEdit) PauseClick(this, new());
    }
    void SelectPage(int i) => ((RadioButton)NavBar.Children[i]).IsChecked = true;
    async void ChangePage(object sender, RoutedEventArgs e)
    {
        index = NavBar.Children.IndexOf((RadioButton)sender);
        StackPanel[] panels = [Home, Rules, History, Settings, DiagPage];
        for (int i = 0; i < panels.Length; i++) panels[i].Visibility = VisibleIf(i == index);
        PageTitle.Text = ((RadioButton)sender).ToolTip.ToString();
        HeaderButtons(); Scroll.ScrollToTop();
        if (index != 2) page = 0;
        if (index != 1) Note("");
        if (model != null) await Refresh();
    }
    void GoRules(object sender, RoutedEventArgs e) => SelectPage(1);
    void GoHistory(object sender, RoutedEventArgs e) => SelectPage(2);
    bool CanEdit => connected && model?.CanEdit == true && !working;
    bool CanAct => connected && model != null && !working;
    /// <summary>With no schedules the first-schedule card owns the create action, so Home hides the header copy of it.
    /// Pause stays available whenever schedules exist or the service reports a problem.</summary>
    void HeaderButtons()
    {
        bool none = connected && model?.Data.Rules.Length == 0;
        NewRule.Visibility = VisibleIf(index == 1 || index == 0 && !none);
        bool homeStep = index == 0 && NextStepCard.Visibility == Visibility.Visible;
        Retry.Visibility = VisibleIf(!homeStep || NextAction.Tag as string != "access");
        bool resumeOnCard = homeStep && NextAction.Tag as string == "resume";
        Pause.Visibility = VisibleIf(!resumeOnCard && (!none || model is { } s &&
            (!s.Data.Paused || s.Data.Until != null || s.Issues.Length > 0 || s.ClockHold || s.Diagnostics is { Mode: not "Normal" })));
    }
    void Controls()
    {
        Pause.IsEnabled = NewRule.IsEnabled = Actions.IsEnabled = Prefs.IsEnabled = DataActions.IsEnabled = EmptyActions.IsEnabled = CanEdit;
        // Row switches share the toolbar guard: connected, editor rights and no change in flight.
        List.Tag = CanEdit;
        BulkButtons();
        // Starting the tray, checking permissions again and opening the list do not need editor rights.
        NextAction.IsEnabled = NextSecondary.IsEnabled = CanAct;
        Verify.IsEnabled = CanEdit && !demo && model?.DisplayId.Length > 0;
        LeaveMonitor.IsEnabled = ClockButton.IsEnabled = DiagBackup.IsEnabled = CanEdit;
        RestoreButton.IsEnabled = CanAct && model?.Diagnostics?.CanRestore == true && BackupList.SelectedItem is string;
        BackupList.IsEnabled = model?.Diagnostics?.Backups.Length > 0;
        LanguageBox.IsEnabled = !working;
    }
    void SetConnected(bool online, string? text = null, bool connecting = false)
    {
        bool change = connected != online;
        connected = online; Controls();
        string message = text ?? "";
        if (!online)
        {
            if (last.HasValue) message += " · " + T("마지막 응답 {0}", last.Value.ToString("HH:mm:ss", Ui.Culture));
            AutoStatus.Text = NextName.Text = T("확인할 수 없음"); CountInfo.Text = Runtime.Text = ""; NextTime.Text = "—";
            ServiceStatus.Text = RailStatus.Text = last == null && connecting ? T("연결 중") : T("연결 끊김");
            ServiceStatus.SetResourceReference(ForegroundProperty, "Alert");
            HomeEmpty.Visibility = Onboarding.Visibility = NextStepCard.Visibility = Visibility.Collapsed;
            Summary.Visibility = TodayCard.Visibility = RecentCard.Visibility = Visibility.Visible;
            Upcoming.ItemsSource = null; Recent.ItemsSource = null; NoLog.Visibility = Visibility.Collapsed;
            List.IsEnabled = Log.IsEnabled = false;
            ModeText.Text = T("연결 끊김"); ModeBadge.SetResourceReference(Border.BackgroundProperty, "Hint");
            ModeText.SetResourceReference(TextBlock.ForegroundProperty, "Alert");
        }
        else List.IsEnabled = Log.IsEnabled = true;
        HeaderButtons();
        Warning.Visibility = VisibleIf(message.Length > 0);
        WarningText.Text = message;
        if (change && UIElementAutomationPeer.FromElement(WarningText) is { } peer) peer.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }
    bool CanRefresh => ready && !reopening && !Dispatcher.HasShutdownStarted && !Dispatcher.HasShutdownFinished;
    async Task Refresh(bool force = false)
    {
        if (!CanRefresh) return;
        await refreshGate.WaitAsync(); refreshing = true;
        try
        {
            if (!CanRefresh) return;
            int resultFilter = index == 2 ? HistoryFilter.SelectedIndex : 0;
            var reply = (await Transport.Call(new(Operation.Read) { Page = page, Filter = resultFilter > 0 ? (Outcome)(resultFilter - 1) : null }, demo)).Localized();
            if (!CanRefresh) return;
            if (reply.Error == T("권한 없음"))
            {
                SetConnected(false, T("서비스가 요청을 거부했습니다. 서비스와 앱이 같은 버전인지 확인한 뒤 다시 확인을 누르세요."));
                ServiceStatus.Text = RailStatus.Text = ModeText.Text = T("권한 없음");
                return;
            }
            if (reply.Error is { } reason) { SetConnected(false, reason); return; }
            if (reply.View is not { } s) throw new IOException();
            bool changed = model?.Data.Version != s.Data.Version;
            model = s; vm = new(s); last = DateTime.Now;
            var d = s.Diagnostics;
            // The banner carries real faults only. Tray and permission states become the Home next step.
            SetConnected(true, string.Join("\n", vm.Warnings));
            ServiceStatus.Text = demo ? T("모의 엔진") : T("연결됨");
            ServiceStatus.SetResourceReference(ForegroundProperty, "Good");
            RailStatus.Text = "●  " + (demo ? T("모의 모드") : T("서비스 연결됨"));
            LastSeen.Text = T("마지막 응답 {0}", last.Value.ToString("HH:mm:ss", Ui.Culture));
            Runtime.Text = vm.Uptime;
            bool monitorOnly = d?.Mode == "MonitorOnly", needsOperator = d?.Mode is "NeedsOperator" or "Protected" or "Recovering";
            AutoStatus.Text = s.ClockHold ? T("시각 확인 필요") : s.Data.Paused ? (s.Issues.Length > 0 ? T("중지 확인 필요") : T("일시 중지")) :
                monitorOnly ? T("모니터 전용") : needsOperator ? ModeName(d!.Mode) : T("사용 중");
            int enabled = vm.Enabled;
            bool none = s.Data.Rules.Length == 0;
            // A clean install is paused with nothing to run. That is shown as a calm status.
            AutoStatus.SetResourceReference(ForegroundProperty, s.Data.Paused && enabled > 0 || s.ClockHold || monitorOnly || needsOperator ? "Alert" : "Ink");
            Pause.Content = s.Data.Paused ? T("자동화 재개") : T("모두 일시 중지");
            CountInfo.Text = s.Data.Paused ? s.Data.Until is { } end ? T("{0}까지", Ui.Local(end, "MM.dd HH:mm")) : T("직접 재개할 때까지") :
                monitorOnly ? T("모니터 예약만 실행합니다.") : T("예약 {0}건 중 {1}건 켜짐", s.Data.Rules.Length, enabled);
            var first = needsOperator ? null : vm.First;
            NextTime.Text = s.Data.Paused || s.ClockHold || !first.HasValue ? "—" : Ui.Local(first.Value.Due, "HH:mm:ss");
            NextName.Text = s.ClockHold ? T("시계 역행으로 실행 차단 중") : s.Data.Paused ? T("중지 중에는 실행하지 않습니다.") :
                needsOperator ? ModeName(d!.Mode) : first is { } o ? Ui.Local(o.Due, "MM.dd (ddd)") + " · " + o.Rule.Name : enabled > 0 ? T("조건 대기 또는 일정 만료") : T("실행 예정 없음");
            var step = vm.Next;
            NextStepCard.Visibility = VisibleIf(step != null);
            if (step != null)
            {
                NextTitle.Text = step.Title; NextDetail.Text = step.Detail;
                NextAction.Content = step.Action; NextAction.Tag = step.Key;
                AutomationProperties.SetHelpText(NextAction, step.Detail);
                NextGlyph.Text = step.Key switch { "tray" => "\uE7F4", "access" => "\uE72E", "resume" => "\uE768", _ => "\uE8FD" };
                NextSecondary.Visibility = VisibleIf(step.Key == "resume");
            }
            // No schedules: one first-schedule card replaces the empty summary and today cards.
            Onboarding.Visibility = VisibleIf(none && s.CanEdit);
            FirstPause.Visibility = VisibleIf(s.Data.Paused && s.Data.Until == null && !needsOperator && !s.ClockHold);
            Summary.Visibility = TodayCard.Visibility = VisibleIf(!none);
            RecentCard.Visibility = VisibleIf(!none || s.History.Length > 0);
            HeaderButtons();
            var today = vm.Today;
            HomeEmpty.Visibility = VisibleIf(today.Length == 0);
            Bind(Upcoming, today);
            NoLog.Visibility = VisibleIf(s.History.Length == 0);
            Bind(Recent, vm.Recent);
            if (force || changed || Log.ItemsSource is not Entry[] old || !old.SequenceEqual(s.History)) Log.ItemsSource = s.History;
            // The service keeps at most 500 entries, 50 per page, so page 10 is the last one.
            NextPage.IsEnabled = s.History.Length >= 50 && page < 9; PageNumber.Text = T("{0} 페이지", page + 1);
            if (index == 1 || force || changed) ShowList(force);
            ConfigInfo.Text = (demo ? T("모의 모드  ·  실제 서비스는 변경하지 않음") : T("Windows 서비스 자동 시작  ·  트레이 {0}", s.AgentOnline ? T("연결됨") : T("연결 없음"))) +
                (Version.Length > 0 ? "  ·  v" + Version : "");
            bool verified = s.Data.VerifiedDisplays.Contains(s.DisplayId);
            Verify.Content = verified ? T("검증 해제") : T("장비 검증 기록");
            DisplayInfo.Text = T("Windows 활성 예약   {0}", s.ExternalCount < 0 ? T("확인 실패") : T("{0}개", s.ExternalCount)) + "\n" +
                T("로그인 후   화면 전원 요청 지원 · 실제 패널 상태는 별도 확인") + "\n" +
                T("로그인 전 · 잠금   {0}", demo ? T("모의 모드에서 사용 안 함") : verified ? T("현장 왕복 시험 확인됨") :
                    s.DisplayId.Length == 0 ? T("서비스에서 장비를 찾지 못함") : T("확인 안 됨 · 무인 실행 차단"));
            if (configVersion < 0 || index != 3 || force && configVersion == s.Data.Version)
            {
                var p = s.Data.Settings;
                Delay.Text = p.StartWait.ToString(Ui.Culture); DoubleClick.IsChecked = p.DoubleClick; EarlyNotice.IsChecked = p.EarlyNotice; IgnoreKana.IsChecked = p.IgnoreKana;
                configVersion = s.Data.Version;
            }
            ShowDiagnostics(s);
            viewVersion = s.Data.Version;
            Controls();
        }
        catch (Exception) { if (CanRefresh) SetConnected(false, T("서비스와 연결할 수 없습니다. 설치 및 실행 상태를 확인하세요.")); }
        finally { refreshing = false; refreshGate.Release(); }
    }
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
        Metrics.Visibility = UptimeInfo.Visibility = VisibleIf(d != null);
        LeaveMonitor.Visibility = VisibleIf(d?.Mode == "MonitorOnly");
        ClockButton.Visibility = VisibleIf(s.ClockHold);
        if (d == null)
        {
            ModeText.Text = T("정보 없음");
            ModeDetail.Text = T("이 서비스 버전은 진단 정보를 제공하지 않습니다.");
            RecoveryInfo.Text = s.ClockHold ? T("시스템 시각이 뒤로 이동해 실행을 보류했습니다. 현재 시각이 올바른 경우에만 수락하세요.") : T("복구가 필요한 문제가 없습니다.");
            BackupInfo.Text = T("백업 목록을 확인할 수 없습니다.");
            BackupList.ItemsSource = null;
            return;
        }
        bool normal = d.Mode == "Normal" && !s.ClockHold;
        ModeText.Text = ModeName(d.Mode);
        ModeBadge.SetResourceReference(Border.BackgroundProperty, normal ? "Tint" : "Hint");
        ModeText.SetResourceReference(TextBlock.ForegroundProperty, normal ? "Good" : "Alert");
        ModeDetail.Text = d.Detail.Length > 0 ? d.Detail : normal ? T("서비스가 정상적으로 예약을 처리하고 있습니다.") : "";
        CpuValue.Text = d.CpuPercent.ToString("0.0", Ui.Culture) + " %";
        MemoryValue.Text = (d.PrivateBytes / 1048576.0).ToString("0.0", Ui.Culture) + " MiB";
        HandleValue.Text = d.Handles.ToString("N0", Ui.Culture);
        ThreadValue.Text = d.Threads.ToString("N0", Ui.Culture);
        UptimeInfo.Text = T("서비스 실행 시간   {0}", Ui.Span(d.UptimeSeconds)) + "\n" + T("Windows 실행 시간   {0}", Ui.Span(d.SystemUptimeSeconds)) + "\n" +
            T("최근 실패   {0}건", d.RecentFailures);
        RecoveryInfo.Text = s.ClockHold ? T("시스템 시각이 뒤로 이동해 실행을 보류했습니다. 현재 시각이 올바른 경우에만 수락하세요.") : d.Mode switch
        {
            "Recovering" => T("서비스가 자동으로 복구하는 중입니다. 잠시 후 다시 확인하세요."),
            "MonitorOnly" => T("복구 후 모니터 예약만 실행하고 있습니다. 원인을 확인한 뒤 정상 실행으로 복귀하세요. 일시 중지는 별도로 사용할 수 있습니다."),
            "Protected" => T("데이터를 보호하기 위해 변경을 제한하고 있습니다. 아래 백업에서 복원할 수 있습니다."),
            "NeedsOperator" => T("운영자 확인이 필요합니다. 기록과 위 안내를 확인한 뒤 조치하세요."),
            _ => T("복구가 필요한 문제가 없습니다.")
        };
        // Read-only users receive no backup list, so the count is shown to operators only.
        BackupInfo.Text = (d.LastBackup is { } b ? T("마지막 백업 {0}", Ui.Local(b, "yyyy-MM-dd HH:mm")) : T("아직 백업이 없습니다. 서비스가 시작되고 약 5분 뒤에 자동으로 만듭니다.")) +
            (s.CanEdit ? "  ·  " + T("보관 중 {0}개", d.Backups.Length) : "") +
            (!s.CanEdit || d.CanRestore || d.Backups.Length == 0 ? "" : "  ·  " + (s.Data.Paused ? T("진행 중인 작업이 끝나면 복원할 수 있습니다.") : T("복원하려면 먼저 자동화를 일시 중지하세요.")));
        if (BackupList.ItemsSource is not string[] old || !old.SequenceEqual(d.Backups))
        {
            var keep = BackupList.SelectedItem as string;
            BackupList.ItemsSource = d.Backups;
            BackupList.SelectedItem = keep != null && d.Backups.Contains(keep) ? keep : d.Backups.FirstOrDefault();
        }
    }
    void ShowList(bool force)
    {
        if (vm == null) return;
        bool timeline = Timeline.IsChecked == true;
        var rows = vm.Filter(Search.Text, RuleFilter.SelectedIndex, timeline);
        string key = string.Join('|', rows.Select(x => $"{x.Rule.Id}/{x.Rule.Revision}/{x.Status}/{x.Date}"));
        TimeCard.Visibility = VisibleIf(timeline);
        // The timeline lists occurrences. It has no switches, no bulk changes and no selection actions.
        SwitchColumn.Visibility = VisibleIf(!timeline); StatusColumn.Visibility = VisibleIf(timeline);
        BulkGroup.Visibility = VisibleIf(!timeline);
        if (timeline) DrawTimeline(rows);
        if (!force && key == rowKey) return;
        // New rows replace the old ones after every save. Keep the user's selection by schedule ID.
        var keep = List.SelectedItems.OfType<RuleRow>().Select(r => r.Rule.Id).ToHashSet();
        rowKey = key; List.ItemsSource = rows;
        foreach (var row in rows.Where(r => keep.Contains(r.Rule.Id))) List.SelectedItems.Add(row);
        BulkButtons();
        if (timeline) ListHelp.Text = T("{0}건", rows.Length) + "  ·  " + T("지금부터 24시간 동안의 시각 예약입니다. 이 보기에서는 켜기와 끄기를 바꿀 수 없습니다.");
        else
        {
            int on = rows.Count(r => r.Rule.Enabled);
            ListHelp.Text = (Filtered ? T("검색 결과 {0}건 · 켜짐 {1}건 · 꺼짐 {2}건", rows.Length, on, rows.Length - on) : T("전체 {0}건 · 켜짐 {1}건 · 꺼짐 {2}건", rows.Length, on, rows.Length - on)) +
                "\n" + T("스위치로 바로 켜고 끕니다. 확인이 필요한 예약은 편집 화면에서 켭니다. Ctrl 또는 Shift 키로 여러 행을 선택할 수 있습니다.");
        }
    }
    bool Filtered => Search.Text.Trim().Length > 0 || RuleFilter.SelectedIndex > 0;
    /// <summary>Schedules in the current list, after search and status filter. Bulk changes never touch hidden rows.</summary>
    Schedule[] Displayed => Timeline.IsChecked == true || List.ItemsSource is not RuleRow[] rows ? [] : rows.Select(r => r.Rule).DistinctBy(r => r.Id).ToArray();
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
        SelectionGroup.Visibility = VisibleIf(picked.Length > 0 && Timeline.IsChecked != true);
        SelectionLabel.Text = T("선택 {0}건", picked.Length);
        EditButton.IsEnabled = CopyButton.IsEnabled = picked.Length == 1;
        SelectedOn.IsEnabled = picked.Any(r => !r.Enabled);
        SelectedOff.IsEnabled = picked.Any(r => r.Enabled);
    }
    void ListSelectionChanged(object sender, SelectionChangedEventArgs e) { if (ready) BulkButtons(); }
    void TrackSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (ready && Timeline.IsChecked == true && List.ItemsSource is RuleRow[] rows) DrawTimeline(rows);
    }
    void DrawTimeline(RuleRow[] rows)
    {
        if (vm == null || Track.ActualWidth < 100) return;
        Track.Children.Clear();
        double width = Track.ActualWidth - 52;
        var from = vm.Now;
        TrackTitle.Text = T("다음 24시간   ·   {0}건", rows.Length);
        void Place(FrameworkElement el, double x, double y)
        {
            Canvas.SetLeft(el, 26 + x); Canvas.SetTop(el, y); Track.Children.Add(el);
        }
        var line = new Border { Height = 3, Width = width, CornerRadius = new(2) };
        line.SetResourceReference(BackgroundProperty, "Line");
        Place(line, 0, 29);
        int step = width >= 620 ? 3 : 6;
        for (int h = 0; h <= 24; h += step)
        {
            double x = h * width / 24;
            var tick = new Border { Width = 1, Height = 15 };
            tick.SetResourceReference(BackgroundProperty, "Muted");
            Place(tick, x, 23);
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
        // Sub-pixel neighbours share a marker. The ordered grid retains every individual item.
        var groups = rows.Where(row => row.Date.HasValue)
            .GroupBy(row => (int)((row.Date!.Value - from).TotalHours * width / 24 / 24));
        foreach (var group in groups)
        {
            var entry = group.First();
            bool power = group.Any(x => x.Rule.Power);
            int count = group.Count();
            string label = string.Join("\n", group.Select(r => r.Next + "  " + r.Rule.Name + " · " + r.Rule.Label));
            var mark = new Border { CornerRadius = new(power ? 4 : 12), Width = 22, Height = 22, ToolTip = label, BorderThickness = new(2) };
            mark.SetResourceReference(BorderBrushProperty, power ? "Alert" : "Blue");
            mark.SetResourceReference(BackgroundProperty, power ? "Hint" : "Tint");
            var content = new TextBlock
            {
                Text = count > 1 ? count.ToString(Ui.Culture) : power ? "!" : "●",
                FontSize = count > 99 ? 9 : 12,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center
            };
            content.SetResourceReference(ForegroundProperty, power ? "Alert" : "Blue");
            mark.Child = content;
            AutomationProperties.SetName(mark, label);
            Place(mark, (entry.Date!.Value - from).TotalHours * width / 24 - 11, 19);
        }
    }
    void Filter(object sender, RoutedEventArgs e) { if (ready) ShowList(true); }
    async void HistoryFilterChanged(object sender, SelectionChangedEventArgs e) { if (ready) { page = 0; await Refresh(true); } }
    async void More(object sender, RoutedEventArgs e) { page++; await Refresh(true); }
    async void Previous(object sender, RoutedEventArgs e) { page = Math.Max(0, page - 1); await Refresh(true); }
    async void RetryClick(object sender, RoutedEventArgs e)
    {
        if (!connected && demo) await StartSandbox();
        if (CanEdit) await Change(new(Operation.Reconcile));
        else await Refresh(true);
    }
    void BackupSelected(object sender, SelectionChangedEventArgs e) => Controls();
    /// <summary>Runs the Home next step. Resume opens the existing confirmation and never resumes by itself.</summary>
    async void NextStepClick(object sender, RoutedEventArgs e)
    {
        switch (NextAction.Tag as string)
        {
            case "tray": await StartTray(); break;
            case "access": RetryClick(sender, e); break;
            case "resume": PauseClick(sender, e); break;
            case "enable":
                Timeline.IsChecked = false; Search.Clear(); RuleFilter.SelectedIndex = 2;
                SelectPage(1); ShowList(true);
                break;
        }
    }
    /// <summary>Starts the tray in this signed-in session. Needs a connection only, editor rights are not required.</summary>
    async Task StartTray()
    {
        if (demo || !CanAct) return;
        try
        {
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            if (new System.Security.Principal.WindowsPrincipal(identity).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator))
            {
                Info(T("일반 사용자 권한으로 다시 열어 트레이를 시작하세요."));
                return;
            }
            using var process = Process.Start(new ProcessStartInfo(Transport.Sibling("Agent")) { UseShellExecute = false });
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or UnauthorizedAccessException or InvalidOperationException)
        { Info(T("트레이를 시작하지 못했습니다. 설치 파일을 확인하세요.")); return; }
        // The tray registers with the service shortly after it starts.
        await Task.Delay(2000);
        if (CanRefresh) await Refresh(true);
    }
    void LanguageChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ready || reopening || LanguageBox.SelectedItem is not ComboBoxItem { Tag: string value } || value == I18n.Language) return;
        if (OwnedWindows.Count > 0 || working) { LanguageBox.SelectedIndex = I18n.Language switch { "ko" => 1, "en" => 2, _ => 0 }; return; }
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
        Application.Current.MainWindow = next;
        next.Show();
        if (WindowState == WindowState.Maximized) next.WindowState = WindowState.Maximized;
        Close();
    }
    void Shortcut(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.N && Keyboard.Modifiers == ModifierKeys.Control && CanEdit) { e.Handled = true; AddClick(this, e); }
        if (e.Key == Key.Enter && List.IsKeyboardFocusWithin && CanEdit) EditClick(this, e);
    }
}
