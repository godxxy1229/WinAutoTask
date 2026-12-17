using Microsoft.Win32;
using Validation = WinAutoTask.Core.Validation;
using Trigger = WinAutoTask.Core.Trigger;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using WinAutoTask.Core;
using WinAutoTask.Windows;
using static WinAutoTask.Core.I18n;
namespace WinAutoTask.Desktop;

public partial class MainWindow
{
    void Info(string text) => MessageBox.Show(this, text, "WinAutoTask", MessageBoxButton.OK, MessageBoxImage.Information);
    bool Confirm(string text) => MessageBox.Show(this, text, "WinAutoTask", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;
    /// <summary>Sends one change. Recovery requests skip the editor permission check because the service decides.</summary>
    async Task<bool> Change(Request request, bool edit = true)
    {
        if (edit ? !CanEdit : !CanAct) return false;
        working = true; Controls();
        bool ok = false;
        try
        {
            var reply = (await Transport.Call(request with { Version = request.Version < 0 ? viewVersion : request.Version }, demo, 12000)).Localized();
            if (reply.Error != null) Info(reply.Error);
            else { ok = true; configVersion = -1; }
        }
        catch (Exception) { Info(T("처리 결과를 확인하지 못했습니다. 현재 상태를 다시 확인하세요.")); }
        finally { working = false; await Refresh(true); Controls(); }
        return ok;
    }
    void InstallHelp(object sender, RoutedEventArgs e) => Info(
        T("모의 예약과 실제 서비스는 분리됩니다.\n\n실제 사용은 WinAutoTask-Setup-x64.exe 또는 오프라인 설치 파일을 실행하세요. 설치가 끝나면 시작 메뉴에서 WinAutoTask를 여세요.\n\n모의 설정을 옮기려면 설정에서 JSON으로 내보낸 뒤 실제 모드에서 가져오세요."));
    async void PauseClick(object sender, RoutedEventArgs e)
    {
        if (!CanEdit || model == null) return;
        var s = model.Data;
        if (s.Paused)
        {
            if (Confirm(T("자동화를 재개하시겠습니까?\n지나간 예약은 실행하지 않습니다.\n켜진 예약 {0}건", s.Rules.Count(r => r.Enabled))))
                await Change(new(Operation.Resume) { Version = s.Version });
            return;
        }
        var box = new ComboBox { ItemsSource = new[] { T("직접 재개할 때까지"), T("1시간"), T("오늘까지") }, SelectedIndex = 0 };
        System.Windows.Automation.AutomationProperties.SetName(box, T("중지 기간"));
        if (!Dialogs.Confirm(this, T("모두 일시 중지"), T("예약, 전원 작업, 단축키와 반복 입력을 중지합니다.\n이미 전달된 요청은 취소하지 못할 수 있습니다."), box, T("중지"))) return;
        DateTimeOffset? until = box.SelectedIndex switch { 1 => DateTimeOffset.UtcNow.AddHours(1), 2 => new DateTimeOffset(DateTime.Today.AddDays(1)).ToUniversalTime(), _ => null };
        await Change(new(Operation.Pause) { Version = s.Version, Until = until });
    }
    async void LeaveMonitorClick(object sender, RoutedEventArgs e)
    {
        if (!CanEdit || model is not { Diagnostics.Mode: "MonitorOnly" } s) return;
        var ok = new CheckBox { Content = new TextBlock { Text = T("원인을 확인했으며 모든 켜진 예약의 실행을 다시 허용합니다."), TextWrapping = TextWrapping.Wrap } };
        if (!Dialogs.Confirm(this, T("정상 실행으로 복귀"),
            T("모니터 전용 모드를 해제합니다. 지나간 예약은 실행하지 않습니다.\n켜진 예약 {0}건", s.Data.Rules.Count(r => r.Enabled)), ok, T("복귀"))) return;
        await Change(new(Operation.Resume) { Version = s.Data.Version });
    }
    async void AcceptClockClick(object sender, RoutedEventArgs e)
    {
        if (!CanEdit || model is not { ClockHold: true } s) return;
        var ok = new CheckBox { Content = new TextBlock { Text = T("Windows 시각과 시간대가 올바른지 확인했습니다."), TextWrapping = TextWrapping.Wrap } };
        if (!Dialogs.Confirm(this, T("현재 시각 수락"),
            T("현재 시스템 시각 {0}을 기준으로 예약을 다시 계산합니다.\n시각이 잘못된 상태에서 수락하면 예약이 의도하지 않은 시각에 실행될 수 있습니다.", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", Ui.Culture)),
            ok, T("수락"))) return;
        await Change(new(Operation.AcceptClock) { Version = s.Data.Version });
    }
    async void RestoreClick(object sender, RoutedEventArgs e)
    {
        if (!CanAct || model is not { Diagnostics.CanRestore: true } s || BackupList.SelectedItem is not string name) return;
        var ok = new CheckBox { Content = new TextBlock { Text = T("현재 예약과 설정이 백업 내용으로 바뀌는 것을 확인했습니다."), TextWrapping = TextWrapping.Wrap } };
        if (!Dialogs.Confirm(this, T("백업에서 복원"),
            T("{0}\n\n현재 예약과 설정을 이 백업으로 바꿉니다. 필요하면 먼저 현재 상태를 백업하세요.", name), ok, T("복원"))) return;
        if (await Change(new(Operation.Restore) { BackupName = name, Version = s.Data.Version }, false))
            Info(T("백업을 복원했습니다. 예약을 검토한 뒤 필요한 예약을 켜세요."));
    }
    void AddClick(object sender, RoutedEventArgs e) => Edit(null, false);
    void EditClick(object sender, RoutedEventArgs e)
    {
        if (List.SelectedItem is RuleRow row && List.SelectedItems.Count == 1) Edit(row.Rule, false);
        else if (sender != List) Info(T("편집할 예약 한 건을 선택하세요."));
    }
    void CopyClick(object sender, RoutedEventArgs e)
    {
        if (List.SelectedItem is RuleRow row && List.SelectedItems.Count == 1) Edit(row.Rule, true); else Info(T("복제할 예약 한 건을 선택하세요."));
    }
    async void Edit(Schedule? rule, bool copy)
    {
        if (!CanEdit || model == null) return;
        var original = model.Data;
        if (copy && rule != null) rule = rule with { Id = Guid.NewGuid(), Name = T("{0} 복사본", rule.Name[..Math.Min(58, rule.Name.Length)]), Enabled = false, Revision = 0 };
        var dialog = new Editor(rule, original, demo) { Owner = this };
        if (dialog.ShowDialog() != true || dialog.Saved is not { } edited) return;
        var next = original.Rules.Where(r => r.Id != edited.Id).Append(edited).ToArray();
        if (await Change(new(Operation.Save) { Rules = next, Version = original.Version }))
        {
            Timeline.IsChecked = false; Search.Clear(); RuleFilter.SelectedIndex = 0;
            if (original.Rules.Length == 0 && original.Paused)
            {
                SelectPage(0);
                Scroll.ScrollToTop();
                return;
            }
            SelectPage(1); ShowList(true);
            List.SelectedItem = List.Items.OfType<RuleRow>().FirstOrDefault(r => r.Rule.Id == edited.Id);
            if (List.SelectedItem != null) List.ScrollIntoView(List.SelectedItem);
        }
    }
    void EnableClick(object sender, RoutedEventArgs e) => Batch(true);
    void DisableClick(object sender, RoutedEventArgs e) => Batch(false);
    void DeleteClick(object sender, RoutedEventArgs e) => Batch(null);
    async void Batch(bool? value)
    {
        if (!CanEdit || model == null) return;
        var s = model.Data;
        var selected = List.SelectedItems.Cast<RuleRow>().Select(x => x.Rule).DistinctBy(r => r.Id).ToArray();
        if (selected.Length == 0) { Info(T("목록에서 예약을 먼저 선택하세요.")); return; }
        var ids = selected.Select(r => r.Id).ToHashSet();
        string verb = value switch { true => T("켜기"), false => T("끄기"), _ => T("삭제") };
        var msg = string.Join("\n", selected.Take(10).Select(r => r.Name + " · " + r.Label + " · " + r.When));
        if (value == true && selected.Any(r => r.Power || r.Elevated || r.Force || r.Action is ActionKind.Keys or ActionKind.Click or ActionKind.CloseApp or ActionKind.RestartApp))
        {
            Info(T("전원, 입력, 승격, 프로그램 종료·재시작 예약은 개별 편집 화면에서 내용을 확인하고 켜세요.")); return;
        }
        if (!Confirm(T("{0}개 예약 {1}\n\n{2}\n\n계속하시겠습니까?", ids.Count, verb, msg))) return;
        var rules = s.Rules.Where(r => value.HasValue || !ids.Contains(r.Id)).Select(r => ids.Contains(r.Id) ? r with { Enabled = value == true } : r).ToArray();
        await Change(new(Operation.Save) { Rules = rules, Version = s.Version });
    }
    async void SaveSettings(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(Delay.Text, out var seconds)) { Info(T("시작 대기는 초 단위 정수를 입력하세요.")); return; }
        if (await Change(new(Operation.Settings) { Version = configVersion, Settings = new(seconds, DoubleClick.IsChecked == true, EarlyNotice.IsChecked == true, IgnoreKana.IsChecked == true) })) Info(T("설정을 저장했습니다."));
    }
    async void VerifyDisplay(object sender, RoutedEventArgs e)
    {
        if (!CanEdit || model == null || demo || model.DisplayId == "") return;
        var s = model;
        bool revoke = s.Data.VerifiedDisplays.Contains(s.DisplayId);
        if (!revoke)
        {
            var ok = new CheckBox { Content = new TextBlock { Text = T("로그인 전 및 잠금 중 모든 화면에서 왕복 시험을 마쳤습니다."), TextWrapping = TextWrapping.Wrap } };
            if (!Dialogs.Confirm(this, T("무인 화면 제어 승인"),
                T("장비 구성 {0}\n\n이 설정은 하드웨어 시험 결과를 기록합니다. 자동 검증하지 않습니다.\nDDC/CI D6 모드 04와 01을 사용합니다. 일부 화면은 꺼진 뒤 원격으로 켤 수 없습니다.\n각 상태별 10회 이상 실제 장비 시험을 완료한 경우에만 승인하세요.", s.DisplayId[..Math.Min(12, s.DisplayId.Length)]),
                ok, T("승인"))) return;
        }
        await Change(new(revoke ? Operation.RevokeDisplay : Operation.VerifyDisplay) { DisplayId = s.DisplayId, Version = s.Data.Version });
    }
    async void BackupClick(object sender, RoutedEventArgs e)
    {
        if (await Change(new(Operation.Backup))) Info(T("로컬 데이터 폴더에 검증된 백업을 저장했습니다."));
    }
    async void ExportClick(object sender, RoutedEventArgs e)
    {
        if (!CanEdit || model == null) return;
        var dialog = new SaveFileDialog { Filter = T("WinAutoTask 설정") + "|*.json", FileName = "WinAutoTask-" + DateTime.Today.ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture) };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            var output = new Configuration(1, model.Data.Settings, model.Data.Rules);
            await File.WriteAllTextAsync(dialog.FileName, JsonSerializer.Serialize(output, new JsonSerializerOptions(Json.Options) { WriteIndented = true }));
            Info(T("내보내기를 마쳤습니다. 이 파일에는 경로와 알림 문구가 포함될 수 있습니다."));
        }
        catch (Exception) { Info(T("저장 권한과 경로를 확인하세요.")); }
    }
    async void ImportClick(object sender, RoutedEventArgs e)
    {
        if (!CanEdit || model == null) return;
        var state = model.Data;
        var file = new OpenFileDialog { Filter = T("기존 설정 및 WinAutoTask") + "|*.txt;*.json" };
        if (file.ShowDialog(this) != true) return;
        try
        {
            string alt = Path.Combine(Path.GetDirectoryName(file.FileName)!, "a.txt");
            if (file.FileName.EndsWith(".txt", StringComparison.OrdinalIgnoreCase) && File.Exists(alt)
                && !file.FileName.Equals(alt, StringComparison.OrdinalIgnoreCase) &&
                !Confirm(T("이 폴더에는 원본이 우선 읽는 a.txt도 있습니다. 지금 선택한 파일만 읽을까요?"))) return;
            if (new FileInfo(file.FileName).Length > 1048576) throw new InvalidDataException();
            byte[] data = await File.ReadAllBytesAsync(file.FileName);
            string text;
            try { text = Migration.Decode(data); }
            catch (DecoderFallbackException) { if (!Confirm(T("UTF-8로 읽을 수 없습니다. CP949로 다시 읽을까요?"))) return; text = Migration.Decode(data, true); }
            ImportPlan plan;
            if (file.FileName.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            {
                var cfg = Json.Read<Configuration>(text);
                if (cfg.Format != 1 || cfg.Settings == null || cfg.Rules == null || cfg.Rules.Length > 256) throw new InvalidDataException();
                plan = new(cfg.Rules.Select((r, i) => Validation.Rule(r) is { } error ? new ImportLine(i + 1, r.Name, T("변환 필요"), error) :
                    new ImportLine(i + 1, r.Name, T("적용 가능"), r.Label + " · " + r.When, r)).ToArray(), cfg.Settings);
            }
            else plan = Migration.Parse(text, state.Settings, DateOnly.FromDateTime(DateTime.Today));
            static Schedule Neutral(Schedule r) => r with { Id = Guid.Empty, Enabled = false, Revision = 0, Name = "", Start = r.Trigger == Trigger.Weekly ? DateOnly.MinValue : r.Start };
            var seen = state.Rules.Select(Neutral).ToHashSet();
            List<Schedule> added = [];
            var rows = plan.Lines.Select(l =>
            {
                if (l.Rule == null) return l;
                if (!seen.Add(Neutral(l.Rule))) return l with { Category = T("중복"), Message = T("이미 있는 예약 · 제외"), Rule = null };
                added.Add(l.Rule with { Id = Guid.NewGuid(), Revision = 0, Enabled = false });
                return l;
            }).ToArray();
            var table = new DataGrid { IsReadOnly = true, AutoGenerateColumns = false, ItemsSource = rows, Height = 305, HeadersVisibility = DataGridHeadersVisibility.Column };
            foreach (var (name, key, width) in new[] { (T("줄"), "Line", 55), (T("항목"), "Item", 155), (T("분류"), "Category", 115), (T("변환 결과"), "Message", 340) })
                table.Columns.Add(new DataGridTextColumn { Header = name, Binding = new System.Windows.Data.Binding(key), Width = width });
            var panel = new StackPanel();
            panel.Children.Add(table);
            var prefs = plan.Settings;
            var use = new CheckBox
            {
                Content = new TextBlock
                {
                    TextWrapping = TextWrapping.Wrap,
                    Text = T("설정도 적용 · 시작 대기 {0}초, 더블클릭 {1}, 사전 알림 {2}, 한영 제외 {3}", prefs.StartWait, Ui.OnOff(prefs.DoubleClick), Ui.OnOff(prefs.EarlyNotice), Ui.OnOff(prefs.IgnoreKana))
                },
                Margin = new Thickness(0, 12, 0, 0)
            };
            panel.Children.Add(use);
            string summary = string.Join("  ·  ", rows.GroupBy(l => l.Category).Select(g => g.Key + " " + g.Count()));
            if (!Dialogs.Confirm(this, T("가져오기 검토"), summary + "\n" + T("예약 {0}건을 끈 상태로 추가합니다. 중복과 미해결 행은 제외합니다.", added.Count), panel, T("확인 후 적용"), 780)) return;
            var check = await File.ReadAllBytesAsync(file.FileName);
            if (!SHA256.HashData(data).SequenceEqual(SHA256.HashData(check))) { Info(T("파일이 변경되었습니다. 다시 선택하세요.")); return; }
            if (added.Count == 0 && use.IsChecked != true) { Info(T("선택된 변경 사항이 없습니다.")); return; }
            if (await Change(new(Operation.Save) { Version = state.Version, Rules = [.. state.Rules, .. added], Settings = use.IsChecked == true ? prefs : null }))
            { SelectPage(1); Info(T("예약 {0}건을 추가했습니다. 검토 후 사용할 예약을 켜세요.", added.Count)); }
        }
        catch (Exception) { Info(T("파일 크기(1 MiB), 형식 버전, 인코딩 또는 읽기 권한을 확인하세요.")); }
    }
}
static class Dialogs
{
    /// <summary>Modal confirmation. A CheckBox input must be ticked before the action button is enabled.</summary>
    public static bool Confirm(Window owner, string title, string message, FrameworkElement input, string action, double width = 510)
    {
        var win = new Window
        {
            Owner = owner,
            Title = title,
            Width = Math.Min(width, SystemParameters.WorkArea.Width),
            SizeToContent = SizeToContent.Height,
            MaxHeight = SystemParameters.WorkArea.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false,
            FontFamily = owner.FontFamily,
            Language = owner.Language
        };
        win.SetResourceReference(Window.BackgroundProperty, "Canvas");
        win.SetResourceReference(Window.ForegroundProperty, "Ink");
        var body = new StackPanel { Margin = new Thickness(24) };
        body.Children.Add(new TextBlock { Text = title, FontSize = 21, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
        body.Children.Add(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 14, 0, 18) });
        body.Children.Add(input);
        var buttons = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 20, 0, 0) };
        var cancel = new Button { Content = T("취소"), IsCancel = true, MinWidth = 92, Height = 36, Margin = new Thickness(0, 0, 8, 0) };
        var ok = new Button { Content = action, MinWidth = 102, Height = 36 };
        if (input is CheckBox gate)
        {
            ok.IsEnabled = gate.IsChecked == true;
            gate.Checked += (_, _) => ok.IsEnabled = true;
            gate.Unchecked += (_, _) => ok.IsEnabled = false;
        }
        ok.Click += (_, _) => win.DialogResult = true;
        buttons.Children.Add(cancel); buttons.Children.Add(ok); body.Children.Add(buttons);
        win.Content = new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        win.Loaded += (_, _) => cancel.Focus();
        return win.ShowDialog() == true && (input is not CheckBox c || c.IsChecked == true);
    }
}
