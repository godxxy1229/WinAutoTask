using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using WinAutoTask.Core;
using static WinAutoTask.Core.I18n;

namespace WinAutoTask.Desktop;

/// <summary>A setting that changes only if the user opts in. Name and Meaning describe the effect in plain words.</summary>
public sealed record PreferenceChange(string Key, string Name, string Meaning, string Current, string Incoming);

public static class PreferenceChanges
{
    /// <summary>Differences only. Equal settings are never listed, so an empty result means nothing would change.</summary>
    public static PreferenceChange[] Compare(Preferences current, Preferences incoming)
    {
        List<PreferenceChange> list = [];
        if (current.StartWait != incoming.StartWait)
            list.Add(new(nameof(Preferences.StartWait), T("서비스 시작 후 대기"), T("서비스가 시작된 뒤 이 시간 안에 예정된 시각 예약은 건너뜁니다."),
                T("{0}초", current.StartWait), T("{0}초", incoming.StartWait)));
        if (current.DoubleClick != incoming.DoubleClick)
            list.Add(new(nameof(Preferences.DoubleClick), T("트레이 아이콘 더블클릭"), T("켜면 트레이 아이콘을 두 번 클릭해 일시 중지·재개 확인 창을 엽니다. 끄면 한 번 클릭으로 홈을 엽니다."),
                Ui.OnOff(current.DoubleClick), Ui.OnOff(incoming.DoubleClick)));
        if (current.EarlyNotice != incoming.EarlyNotice)
            list.Add(new(nameof(Preferences.EarlyNotice), T("종료·재시작 10분 전 알림"), T("시스템 종료나 다시 시작 예약 10분 전에 미리 알림을 표시합니다."),
                Ui.OnOff(current.EarlyNotice), Ui.OnOff(incoming.EarlyNotice)));
        if (current.IgnoreKana != incoming.IgnoreKana)
            list.Add(new(nameof(Preferences.IgnoreKana), T("단축키에서 한영 키 제외"), T("켜면 한영 전환 키가 들어간 단축키 예약을 켤 수 없습니다."),
                Ui.OnOff(current.IgnoreKana), Ui.OnOff(incoming.IgnoreKana)));
        return list.ToArray();
    }
}

/// <summary>One row of the import preview. Action and Target stay visible for rows that need review.</summary>
public sealed record ImportView(int Line, ImportDisposition Status, string StatusText, string Tone, string Item, string Action, string Target, string Reason)
{
    public bool HasTarget => Target.Length > 0;
    public static string Label(ImportDisposition status) => status switch
    {
        ImportDisposition.Enabled => T("켜짐"),
        ImportDisposition.Disabled => T("꺼짐"),
        ImportDisposition.Review => T("확인 필요"),
        ImportDisposition.Conflict => T("켜기 불가"),
        ImportDisposition.Duplicate => T("중복"),
        _ => T("제외")
    };
    public static ImportView From(ImportRow row)
    {
        var rule = row.Added ?? row.Source.Rule;
        bool added = row.Added != null;
        string status = row.Status switch
        {
            ImportDisposition.Review => added ? T("꺼짐 · 확인 필요") : T("확인 필요 · 제외"),
            ImportDisposition.Conflict => added ? T("꺼짐 · 켜기 불가") : T("켜기 불가 · 제외"),
            ImportDisposition.Duplicate => T("중복 · 제외"),
            _ => Label(row.Status)
        };
        string tone = row.Status switch
        {
            ImportDisposition.Enabled => "Good",
            ImportDisposition.Disabled => "Blue",
            ImportDisposition.Review or ImportDisposition.Conflict => "Alert",
            _ => "Muted"
        };
        string item = rule?.Name is { Length: > 0 } name ? name : row.Source.Item.Length > 0 ? row.Source.Item : row.Source.Category;
        return new(row.Source.Line, row.Status, status, tone, item,
            rule != null ? rule.Label + "  ·  " + rule.When : row.Source.Category, rule != null ? Describe(rule) : "", row.Reason ?? row.Source.Message);
    }
    /// <summary>What the schedule acts on, including elevation and forced termination, so a Launch row is never anonymous.</summary>
    public static string Describe(Schedule r)
    {
        List<string> parts = [];
        if (r.Value.Length > 0)
            parts.Add(r.Action switch
            {
                ActionKind.Volume => T("음량 {0}", r.Value),
                ActionKind.RandomShutdown => T("최대 {0}분 지연", r.Value),
                ActionKind.Notice => "“" + r.Value + "”",
                _ => r.Value
            });
        if (r.Elevated) parts.Add(T("관리자 권한"));
        if (r.Force) parts.Add(T("강제 종료 허용"));
        return string.Join("  ·  ", parts);
    }
}

/// <summary>
/// Import review. The caller parses the file. Every option change runs ScheduleChanges.Preview again and the table,
/// counts and apply button always describe exactly what Apply would save. Nothing here talks to the service.
/// </summary>
public partial class ImportReview : Window
{
    readonly State state;
    readonly ImportPlan plan;
    readonly bool isJson;
    readonly PreferenceChange[] changes;
    readonly List<(ImportDisposition? Key, RadioButton Chip)> chips = [];
    ImportDisposition? filter;
    ImportView[] rows = [];
    bool ready;
    public ImportPreview? Result { get; private set; }
    public ImportPreview? Current { get; private set; }
    public ImportMode Mode { get; private set; } = ImportMode.Preserve;
    public bool ApplySettings => changes.Length > 0 && UseSettings.IsChecked == true;
    public IReadOnlyList<PreferenceChange> SettingDifferences => changes;
    public ImportView[] Rows => rows;

    public ImportReview(State state, ImportPlan plan, bool isJson, string fileName, bool demo)
    {
        this.state = state; this.plan = plan; this.isJson = isJson;
        Language = Ui.Xml;
        InitializeComponent();
        Width = Math.Min(Width, SystemParameters.WorkArea.Width); Height = Math.Min(Height, SystemParameters.WorkArea.Height);
        SourceInfo.Text = string.Join("  ·  ", new[] { fileName, isJson ? "JSON" : "TXT", isJson ? T("항목 {0}개", plan.Lines.Length) : T("{0}행", plan.Lines.Length), demo ? T("모의 모드") : "" }.Where(s => s.Length > 0));
        changes = PreferenceChanges.Compare(state.Settings, plan.Settings);
        SettingChanges.ItemsSource = changes;
        // No differences: the whole option is hidden. Differences: it is shown unticked with only the changed settings.
        SettingsCard.Visibility = changes.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        UseSettings.IsChecked = false;
        SettingsHelp.Text = T("현재 설정과 다른 {0}개 항목만 표시합니다. 선택하지 않으면 현재 설정을 그대로 둡니다.", changes.Length);
        KeepText.Text = isJson ? T("저장된 켜짐·꺼짐을 유지합니다. 개별 확인이 필요하거나 충돌하는 예약은 꺼진 상태로 추가합니다.") :
            T("TXT에는 켜짐 정보가 없어 가능한 예약을 켭니다. 개별 확인이 필요하거나 충돌하는 예약은 꺼진 상태로 추가합니다.");
        AutomationProperties.SetHelpText(ModeKeep, KeepText.Text);
        foreach (ImportDisposition? key in new ImportDisposition?[] { null }.Concat(Enum.GetValues<ImportDisposition>().Cast<ImportDisposition?>()))
        {
            var chip = new RadioButton { Style = (Style)FindResource("Chip"), GroupName = "ImportFilter", Tag = key, IsChecked = key == null };
            chip.Checked += (_, _) => { filter = (ImportDisposition?)chip.Tag; ShowRows(); };
            chips.Add((key, chip)); Chips.Children.Add(chip);
        }
        ModeKeep.IsChecked = true;
        SizeChanged += (_, _) => Fit();
        Loaded += (_, _) => { Fit(); ModeKeep.Focus(); Motion.Dialog(this); };
        ready = true;
        Recalculate(this, new RoutedEventArgs());
    }
    void Fit()
    {
        Modes.Columns = ActualWidth < 820 ? 1 : 3;
        // The table can fill the visible body. The body scrolls to it on short windows.
        if (Body.ActualHeight > 0) Table.MaxHeight = Math.Max(180, Body.ActualHeight - 56);
    }
    /// <summary>Sets the mode and settings choice as a user would. Used by the UI checks.</summary>
    internal void Choose(ImportMode mode, bool settings)
    {
        (mode switch { ImportMode.Preserve => ModeKeep, ImportMode.EnableEligible => ModeEligible, _ => ModeOff }).IsChecked = true;
        UseSettings.IsChecked = settings && changes.Length > 0;
        Recalculate(this, new RoutedEventArgs());
    }
    void Recalculate(object sender, RoutedEventArgs e)
    {
        if (!ready) return;
        Mode = ModeKeep.IsChecked == true ? ImportMode.Preserve : ModeEligible.IsChecked == true ? ImportMode.EnableEligible : ImportMode.Disabled;
        ImportPreview preview;
        try { preview = ScheduleChanges.Preview(state, plan, isJson, Mode, ApplySettings, DateTimeOffset.Now, TimeZoneInfo.Local); }
        catch (Exception ex) when (ex is InvalidDataException or ArgumentException or InvalidOperationException or FormatException)
        { preview = new([], [], T("가져올 내용을 확인할 수 없습니다. 파일 형식을 확인하세요.")); }
        Current = preview;
        rows = preview.Rows.Select(row => ImportView.From(
            !isJson && row.Added != null && row.Reason == null ? row with { Reason = row.Source.Category } : row)).ToArray();
        foreach (var (key, chip) in chips)
        {
            int count = key == null ? rows.Length : rows.Count(r => r.Status == key);
            string label = (key == null ? T("전체") : ImportView.Label(key.Value)) + "  " + count.ToString(Ui.Culture);
            chip.Content = label;
            AutomationProperties.SetName(chip, label);
            chip.Visibility = key == null || count > 0 || chip.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        }
        ShowRows();
        int on = preview.Added.Count(r => r.Enabled), off = preview.Added.Length - on;
        bool blocked = preview.Error != null;
        ErrorBar.Visibility = blocked ? Visibility.Visible : Visibility.Collapsed;
        ErrorText.Text = preview.Error ?? "";
        bool settings = ApplySettings;
        Apply.IsEnabled = !blocked && (preview.Added.Length > 0 || settings);
        Apply.Content = preview.Added.Length > 0 ? T("예약 {0}건 추가", preview.Added.Length) : settings ? T("설정만 적용") : T("추가할 예약 없음");
        Outcome.Text = blocked ? T("이 파일은 적용할 수 없습니다.") :
            T("예약 {0}건 추가 · 켜짐 {1}건 · 꺼짐 {2}건", preview.Added.Length, on, off) + (settings ? "  ·  " + T("설정 {0}건 변경", changes.Length) : "");
        Outcome.SetResourceReference(TextBlock.ForegroundProperty, blocked ? "Alert" : "Ink");
        bool warn = !blocked && on > 0 && !state.Paused;
        RunNote.Text = blocked ? "" : warn ? T("자동화가 실행 중입니다. 켜진 예약은 적용 직후 실행될 수 있습니다.") :
            state.Paused ? T("자동화는 일시 중지 상태로 유지됩니다. 가져오기로 재개되지 않습니다.") : T("꺼진 예약은 예약 목록에서 검토한 뒤 켜세요.");
        RunNote.SetResourceReference(TextBlock.ForegroundProperty, warn ? "Alert" : "Muted");
        AutomationProperties.SetHelpText(Apply, Outcome.Text + " " + RunNote.Text);
    }
    void ShowRows()
    {
        var shown = filter == null ? rows : rows.Where(r => r.Status == filter).ToArray();
        Table.ItemsSource = shown;
        Empty.Visibility = shown.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
    }
    void ApplyClick(object sender, RoutedEventArgs e)
    {
        Recalculate(sender, e);
        if (Current is not { Error: null } preview || !Apply.IsEnabled) return;
        Result = preview;
        DialogResult = true;
    }
}
