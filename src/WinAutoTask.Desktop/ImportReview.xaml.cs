using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using WinAutoTask.Core;
using Trigger = WinAutoTask.Core.Trigger;
using Screens = WinAutoTask.Windows.Screens;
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

/// <summary>
/// One row of the import preview. Action and Target stay visible for rows that need review.
/// Change is set for rows of a replacement. A deleted schedule has no file item, so its Line is 0.
/// </summary>
public sealed record ImportView(int Line, ImportDisposition Status, string StatusText, string Tone, string Item, string Action, string Target,
    string Reason, ImportChange? Change = null)
{
    public bool HasTarget => Target.Length > 0;
    public string LineText => Line > 0 ? Line.ToString(Ui.Culture) : "";
    /// <summary>Filter key. Replacement rows are grouped by change and rejected file items by their status.</summary>
    public string Group => Change?.ToString() ?? Status.ToString();
    /// <summary>The same row with what still has to be checked on this PC. A held schedule says so whether it is on or off.</summary>
    public ImportView With(DisplayReadiness check, DateTimeOffset now, DateTimeOffset? first = null, bool provisional = false)
    {
        List<string> notes = [];
        if (check.Held) notes.Add(T("지정 화면 확인 필요") + " · " + (check.Screen == ScreenCheck.Missing ? T("이 PC에 없는 화면") : T("이 PC에서 승인 전")));
        if (first is { } at && !check.Held && !provisional)
            notes.Add(check.OnPlan == null ? T("첫 켜기 {0}", EditPreview.At(at)) : T("첫 끄기 {0}", EditPreview.At(at)));
        if (check.OnPlan is { Incomplete: true } || check.OnPlan != null && (check.Held || provisional))
            notes.Add(T("자동 켜기 시각 미확인"));
        else if (check.OnPlan is { Automatic: { } on })
            notes.Add(T("{0} 자동 켜기 예정", EditPreview.At(on)) +
                (first is { } off ? " (" + DisplayImpactText.Gap(on - off) + ")" : ""));
        else if (check.OnPlan is { } plan)
            notes.Add(plan == default ? check.EveryScreen ? T("모든 화면을 다시 켜는 예약 없음") : T("이 화면을 다시 켜는 예약 없음") :
                global::WinAutoTask.Desktop.DateText.DisplayOn(plan, now));
        // Displays without unattended approval are summed up above the table, because that applies to all of them at once.
        if (check.SkippedWhileLocked && !check.Unattended) notes.Add(T("PC가 잠겨 있으면 건너뜀"));
        if (notes.Count == 0) return this;
        if (Reason.Length > 0) notes.Add(Reason);
        return this with { Reason = string.Join("  ·  ", notes), Tone = check.Held || check.NoWayOn ? "Alert" : Tone,
            StatusText = check.Held ? StatusText + " · " + T("실행 보류") : StatusText };
    }
    public static string Label(ImportDisposition status) => status switch
    {
        ImportDisposition.Enabled => T("켜짐"),
        ImportDisposition.Disabled => T("꺼짐"),
        ImportDisposition.Review => T("확인 필요"),
        ImportDisposition.Conflict => T("켜기 불가"),
        ImportDisposition.Duplicate => T("중복"),
        _ => T("제외")
    };
    public static string Label(ImportChange change) => change switch
    {
        ImportChange.Add => T("추가됨"),
        ImportChange.Update => T("변경됨"),
        ImportChange.Remove => T("삭제됨"),
        _ => T("그대로")
    };
    public static ImportView From(ImportRow row)
    {
        var rule = row.Added ?? row.Source.Rule;
        bool added = row.Added != null;
        string status = row.Status switch
        {
            _ when row.HeldOff => T("끄기 보류 · 확인 필요"),
            _ when row.DisabledLocal || row.HistoryIncomplete => T("확인 필요 · 제외"),
            ImportDisposition.Review => added ? T("꺼짐 · 확인 필요") : T("확인 필요 · 제외"),
            ImportDisposition.Conflict => added ? T("꺼짐 · 켜기 불가") : T("켜기 불가 · 제외"),
            ImportDisposition.Duplicate => T("중복 · 제외"),
            _ => Label(row.Status)
        };
        string tone = row.Status switch
        {
            _ when row.DisabledLocal || row.HistoryIncomplete => "Alert",
            ImportDisposition.Enabled => "Good",
            ImportDisposition.Disabled => "Blue",
            ImportDisposition.Review or ImportDisposition.Conflict => "Alert",
            _ => "Muted"
        };
        string item = rule?.Name is { Length: > 0 } name ? name : row.Source.Item.Length > 0 ? row.Source.Item : row.Source.Category;
        return new(row.Source.Line, row.Status, status, tone, item,
            rule != null ? ScheduleText(rule) : row.Source.Category, rule != null ? Describe(rule) : "", row.Reason ?? row.Source.Message)
            { Details = FullDates(rule) };
    }
    /// <summary>A schedule of a replacement. Deletions and schedules kept off against the file's request are marked as alerts.</summary>
    public static ImportView From(ImportEntry entry, ImportRow? row)
    {
        var rule = entry.After ?? entry.Before!;
        string status = entry.Change == ImportChange.Remove ? Label(entry.Change) : Label(entry.Change) + " · " + (rule.Enabled ? T("켜짐") : T("꺼짐"));
        if (row?.HeldOff == true) status += " · " + T("끄기 보류 · 확인 필요");
        else if (row?.Source.RequiresReview == true || row?.HistoryIncomplete == true) status += " · " + T("확인 필요");
        string tone = entry.Change == ImportChange.Remove || entry.Held || row?.Source.RequiresReview == true || row?.HistoryIncomplete == true
            ? "Alert" : entry.Change == ImportChange.Unchanged ? "Muted" : rule.Enabled ? "Good" : "Blue";
        return new(entry.Line, row?.Status ?? ImportDisposition.Excluded, status, tone, rule.Name.Length > 0 ? rule.Name : rule.Label,
            ScheduleText(rule), Describe(rule), Explain(entry), entry.Change)
            { Details = entry.Change == ImportChange.Update && entry.Before!.Dates.Length > 0 &&
                (entry.Before.Dates != rule.Dates || entry.Before.OnlyDates != rule.OnlyDates)
                ? (T("변경 전 {0}", FullDates(entry.Before)) + "\n" + FullDates(rule)).TrimEnd() : FullDates(rule) };
    }
    static string ScheduleText(Schedule rule)
    {
        string text = rule.Label + "  ·  " + rule.When;
        if (rule.Calendar && rule.Trigger != Trigger.Once && rule.Start > DateOnly.FromDateTime(DateTime.Today))
            text += "\n" + T("시작 날짜") + "  " + rule.Start.ToString("yyyy-MM-dd", Ui.Culture);
        if (rule.Dates.Length > 0) text += "\n" + DateText(rule);
        if (rule.SkipUntil > DateTimeOffset.Now) text += "\n" + T("{0}까지 건너뜀", Ui.Local(rule.SkipUntil.Value, "MM.dd HH:mm"));
        return text;
    }
    static string DateText(Schedule r)
    {
        var days = r.Dates.Split(',', StringSplitOptions.RemoveEmptyEntries);
        return (r.OnlyDates ? T("지정일만") : T("제외일")) + "  " + string.Join(", ", days.Take(2)) +
            (days.Length > 2 ? " " + T("외 {0}건", days.Length - 2) : "");
    }
    // The accessible tooltip lists every holiday, including those abbreviated in the row.
    public string Details { get; init; } = "";
    public bool HasDetails => Details.Length > 0;
    public string SelectedText => string.Join("\n", new[] { Item + " · " + StatusText, Action, Target, Reason, Details }
        .Where(part => part.Length > 0));
    static string FullDates(Schedule? r) => r == null || r.Dates.Length == 0 ? "" :
        (r.OnlyDates ? T("지정일만") : T("제외일")) + "  " + r.Dates.Replace(",", ", ");
    /// <summary>What a replacement changes in plain words, followed by why a schedule stays off.</summary>
    static string Explain(ImportEntry entry)
    {
        List<string> parts = [];
        if (entry is { Change: ImportChange.Update, Before: { } before, After: { } after })
        {
            if (entry.Fields.HasFlag(ImportFields.Name)) parts.Add(T("이전 이름 {0}", before.Name));
            if (entry.Fields.HasFlag(ImportFields.Effect))
                parts.Add(T("이전 동작 {0}", before.Label + (Describe(before) is { Length: > 0 } target ? "  ·  " + target : "")));
            if (entry.Fields.HasFlag(ImportFields.Timing))
            {
                if (before.When != after.When) parts.Add(T("이전 시각 {0}", before.When));
                if (before.Start != after.Start && before.Trigger != Trigger.Once)
                    parts.Add(T("시작일 {0} → {1}", before.Start.ToString("yyyy-MM-dd", Ui.Culture), after.Start.ToString("yyyy-MM-dd", Ui.Culture)));
                if (before.OnlyDates != after.OnlyDates || before.Dates != after.Dates)
                    parts.Add(before.Dates.Length == 0 ? T("날짜 조건 추가") : T("변경 전 {0}", DateText(before)));
            }
            if (entry.Fields.HasFlag(ImportFields.Enabled)) parts.Add(after.Enabled ? T("꺼짐에서 켜짐으로") : T("켜짐에서 꺼짐으로"));
            if (entry.Fields.HasFlag(ImportFields.Skip)) parts.Add(T("건너뛰기 해제"));
        }
        else if (entry is { Change: ImportChange.Remove, Before.Enabled: true }) parts.Add(T("지금 켜져 있는 예약"));
        if (entry.Reason is { Length: > 0 } reason) parts.Add(reason);
        return string.Join("  ·  ", parts);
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
        if (r.Monitor) parts.Add(DisplayImpactText.Target(r.Display));
        if (r.Elevated) parts.Add(T("관리자 권한"));
        if (r.Force) parts.Add(T("강제 종료 허용"));
        if (r.Power) parts.Add(r.Warn ? T("실행 전 확인") : T("확인 없이 실행"));
        return string.Join("  ·  ", parts);
    }
}

/// <summary>
/// Import review. The caller parses the file. Every option change runs ScheduleChanges.Preview again and the table,
/// counts and apply button always describe exactly what Apply would save. Nothing here talks to the service.
/// Adding is the default. Any change to existing schedules needs explicit confirmation.
/// Screens that this PC does not have can be pointed at local ones. That changes the target only and never approves a screen.
/// </summary>
public partial class ImportReview : Window
{
    readonly State state;
    readonly Snapshot? basis;
    readonly ImportPlan plan;
    readonly bool isJson;
    readonly bool demo;
    readonly string? displayId;
    readonly Screens.ScreenChoice[] screens;
    // Screen IDs of the file and the local screens chosen for them. Empty until the operator chooses.
    readonly Dictionary<string, string> screenMap = new(StringComparer.Ordinal);
    readonly List<ComboBox> screenBoxes = [];
    readonly HashSet<Guid> chosenStarts = [];
    sealed record ScreenOption(string? Id, string Text) { public override string ToString() => Text; }
    int held;
    readonly PreferenceChange[] changes;
    readonly List<(string? Key, string Label, RadioButton Chip)> chips = [];
    string? filter;
    sealed record ReviewData(ImportPreview Preview, ImportView[] Rows, int Held, string LockNotes, DateTimeOffset? Deadline);
    internal DateTimeOffset? Deadline { get; private set; }
    readonly bool background;
    CancellationTokenSource? running;
    ImportPreview? queuedApply;
    bool queued;
    ImportView[] rows = [];
    bool ready;
    public ImportPreview? Result { get; private set; }
    public ImportPreview? Current { get; private set; }
    public ImportMode Mode { get; private set; } = ImportMode.Preserve;
    /// <summary>True when the user chose to match this JSON file, including settings-only changes.</summary>
    public bool MatchFile { get; private set; }
    public bool ApplySettings => changes.Length > 0 && UseSettings.IsChecked == true;

    // The main window can receive another snapshot while the dialog or the file read is open.
    internal bool SameForecast(Snapshot latest)
    {
        if (basis == null || Result?.Request is not { } request) return false;
        if (!EditDrafts.SameBasis(basis, latest) || state.Paused != latest.Data.Paused ||
            state.Until != latest.Data.Until || request.Until <= latest.Now ||
            (request.Settings ?? state.Settings).StartWait != 0 && basis.Started != latest.Started ||
            ResumePreview.Uncertain(state, basis.Now, basis) != ResumePreview.Uncertain(latest.Data, latest.Now, latest)) return false;
        if (!state.Rules.Any(r => r.Monitor && r.Calendar)) return true;
        foreach (var rule in state.Rules.Where(r => r.Monitor && r.Calendar))
        {
            var before = basis.ClaimedSlots?.FirstOrDefault(c => c.Id == rule.Id);
            var after = latest.ClaimedSlots?.FirstOrDefault(c => c.Id == rule.Id);
            if (before?.Incomplete != after?.Incomplete || before?.Time != after?.Time ||
                !(before?.Days).AsSpan().SequenceEqual(after?.Days) ||
                !(before?.Other).AsSpan().SequenceEqual(after?.Other)) return false;
        }
        return true;
    }
    public IReadOnlyList<PreferenceChange> SettingDifferences => changes;
    public ImportView[] Rows => Current == null ? [] : rows;
    internal IReadOnlyList<ComboBox> ScreenBoxes => screenBoxes;

    /// <param name="displayId">Snapshot.DisplayId, used only to say whether unattended use is approved. Null when unknown.</param>
    /// <param name="screens">Screens of this PC. Read once here when the file names a screen and none are given.</param>
    public ImportReview(State state, ImportPlan plan, bool isJson, string fileName, bool demo,
        string? displayId = null, Screens.ScreenChoice[]? screens = null, Snapshot? basis = null)
    {
        this.basis = basis;
        this.state = state; this.plan = plan; this.isJson = isJson; this.demo = demo; this.displayId = displayId;
        // Small reviews can update within a frame. Bound both the existing list and the file,
        // since display-on advice also searches schedules already on this PC.
        background = state.Rules.Length + plan.Lines.Length > 32;
        this.screens = screens ?? (plan.Rules.Any(r => r.Display != null) ? Screens.Choices() : []);
        Language = Ui.Xml;
        InitializeComponent();
        Width = Math.Min(Width, SystemParameters.WorkArea.Width); Height = Math.Min(Height, SystemParameters.WorkArea.Height);
        SourceInfo.Text = string.Join("  ·  ", new[] { fileName, isJson ? "JSON" : "TXT", isJson ? T("항목 {0}개", plan.Lines.Length) : T("{0}행", plan.Lines.Length), demo ? T("모의 모드") : "" }.Where(s => s.Length > 0));
        changes = PreferenceChanges.Compare(state.Settings, plan.SettingsFor(state.Settings));
        SettingChanges.ItemsSource = changes;
        // No differences: the whole option is hidden. Differences: it is shown unticked with only the changed settings.
        SettingsCard.Visibility = changes.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        UseSettings.IsChecked = false;
        SettingsHelp.Text = T("현재 설정과 다른 {0}개 항목만 표시합니다. 선택하지 않으면 현재 설정을 그대로 둡니다.", changes.Length);
        // TXT has no complete list to match, so only JSON offers the choice.
        MethodPanel.Visibility = isJson ? Visibility.Visible : Visibility.Collapsed;
        MethodAppend.IsChecked = true;
        ModeKeep.IsChecked = true;
        BuildScreenMap();
        SizeChanged += (_, _) => Fit();
        Loaded += (_, _) => { Fit(); (isJson ? MethodAppend : ModeKeep).Focus(); Motion.Dialog(this); };
        Closed += (_, _) => { ready = false; running?.Cancel(); };
        if (state.Paused && state.Until is { } end && end > DateTimeOffset.Now)
        {
            // Refresh once at the pause boundary, even for a file with no display schedules.
            var timer = new System.Windows.Threading.DispatcherTimer();
            void ScheduleCheck() => timer.Interval = TimeSpan.FromMilliseconds(
                Math.Clamp((end - DateTimeOffset.Now).TotalMilliseconds, 1, int.MaxValue - 1));
            timer.Tick += (_, _) =>
            {
                if (DateTimeOffset.Now < end) { ScheduleCheck(); return; }
                timer.Stop();
                if (ready) RefreshPreview(null);
            };
            Loaded += (_, _) => { ScheduleCheck(); timer.Start(); };
            Closed += (_, _) => timer.Stop();
        }
        ready = true;
        Recalculate(this, new RoutedEventArgs());
    }
    void Fit()
    {
        Modes.Columns = ActualWidth < 820 ? 1 : 3;
        Methods.Columns = ActualWidth < 820 ? 1 : 2;
        // The table can fill the visible body. The body scrolls to it on short windows.
        if (Body.ActualHeight > 0) Table.MaxHeight = Math.Max(180, Body.ActualHeight - 56);
    }
    /// <summary>Sets the mode and settings choice as a user would. Used by the UI checks. A null method keeps the current one.</summary>
    internal void Choose(ImportMode mode, bool settings, bool? matchFile = null)
    {
        if (matchFile is { } replace && isJson) (replace ? MethodReplace : MethodAppend).IsChecked = true;
        (mode switch { ImportMode.Preserve => ModeKeep, ImportMode.EnableEligible => ModeEligible, _ => ModeOff }).IsChecked = true;
        UseSettings.IsChecked = settings && changes.Length > 0;
        Recalculate(this, new RoutedEventArgs());
    }
    void Recalculate(object sender, RoutedEventArgs e)
    {
        if (!ready) return;
        chosenStarts.Clear();
        Mode = ModeKeep.IsChecked == true ? ImportMode.Preserve : ModeEligible.IsChecked == true ? ImportMode.EnableEligible : ImportMode.Disabled;
        bool matchFile = isJson && MethodReplace.IsChecked == true;
        if (matchFile != MatchFile || chips.Count == 0)
        {
            MatchFile = matchFile;
            DescribeModes();
            BuildChips();
        }
        RefreshPreview(null);
    }

    void RefreshPreview(ImportPreview? applying)
    {
        Current = null;
        Apply.IsEnabled = false;
        if (applying == null) ConfirmReplace.IsChecked = false;
        if (!background) { Calculate(applying); return; }

        // Keep the options and Cancel usable. Hide stale counts and rows without moving the controls.
        Apply.Content = Outcome.Text = T("확인 중");
        AutomationProperties.SetHelpText(Apply, Outcome.Text);
        Outcome.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        RunNote.Text = "";
        ConfirmReplace.IsEnabled = false;
        StartCard.IsEnabled = false;
        if (ConfirmReplace.Visibility == Visibility.Visible) ConfirmReplace.Visibility = Visibility.Hidden;
        ErrorBar.Visibility = UnattendedNote.Visibility = Empty.Visibility = RecoveryPanel.Visibility = Visibility.Collapsed;
        Chips.Visibility = Table.Visibility = Visibility.Hidden;
        Table.SelectedItem = null;
        // At most one worker and one pending request. Input queued before the next dispatcher
        // turn is folded into that request, including changes during an Apply recheck.
        if (running != null) { running.Cancel(); return; }
        queuedApply = applying;
        if (queued) return;
        queued = true;
        Dispatcher.InvokeAsync(() =>
        {
            queued = false;
            var reviewed = queuedApply;
            queuedApply = null;
            if (ready) Calculate(reviewed);
        }, System.Windows.Threading.DispatcherPriority.Background);
    }

    async void Calculate(ImportPreview? applying)
    {
        using var work = new CancellationTokenSource();
        running = work;
        var mapping = new Dictionary<string, string>(screenMap, StringComparer.Ordinal);
        var starts = new HashSet<Guid>(chosenStarts);
        var mode = Mode;
        bool settings = ApplySettings, replace = MatchFile;
        ReviewData? data = null;
        try
        {
            ReviewData Read() => Compute(mapping, starts, mode, settings, replace, work.Token);
            data = background ? await Task.Run(Read, work.Token) : Read();
        }
        catch (OperationCanceledException) when (work.IsCancellationRequested) { }
        catch (Exception ex) when (ex is InvalidDataException or ArgumentException or InvalidOperationException or FormatException or OverflowException)
        { data = new(new([], [], T("가져올 내용을 확인할 수 없습니다. 파일 형식을 확인하세요.")), [], 0, "", null); }
        finally { running = null; }
        if (!ready) return;
        if (work.IsCancellationRequested || data == null) { RefreshPreview(null); return; }

        // Recheck time-dependent results on Apply. Keep the exact IDs the operator reviewed.
        if (applying != null && data.Preview.Request != null && applying.PauseNote == data.Preview.PauseNote && rows.SequenceEqual(data.Rows) &&
            applying.Starts.SequenceEqual(data.Preview.Starts) &&
            Deadline == data.Deadline && !(Deadline <= DateTimeOffset.UtcNow))
        {
            Current = Result = applying;
            DialogResult = true;
            return;
        }
        ConfirmReplace.IsChecked = false;
        ConfirmReplace.IsEnabled = true;
        Chips.Visibility = Table.Visibility = Visibility.Visible;
        Current = data.Preview;
        ShowStarts(Current);
        ShowRecovery(Current);
        Deadline = data.Deadline;
        rows = data.Rows;
        held = data.Held;
        UnattendedNote.Text = data.LockNotes;
        UnattendedNote.Visibility = data.LockNotes.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        ShowPreview();
        if (applying != null && Current.Error == null)
        {
            ErrorText.Text = T("미리 보기 결과가 바뀌었습니다. 내용을 다시 확인하세요.");
            ErrorBar.Visibility = Visibility.Visible;
        }
    }

    // Only immutable inputs and the captured options are read here. No dispatcher objects.
    ReviewData Compute(Dictionary<string, string> mapping, HashSet<Guid> starts, ImportMode mode, bool settings, bool replace, CancellationToken token)
    {
        var now = DateTimeOffset.Now;
        var zone = TimeZoneInfo.Local;
        var preview = ScheduleChanges.Preview(state, ScheduleChanges.MapScreens(plan, mapping), isJson, mode, settings, now, zone, replace, starts, basis);
        var effective = settings ? state with { Settings = plan.SettingsFor(state.Settings) } : state;
        var viewBasis = basis == null ? null : basis with { Data = effective, Now = now };
        var from = ResumePreview.CalendarAfter(effective, now, basis?.Started.AddSeconds(effective.Settings.StartWait));
        bool provisional = ResumePreview.Uncertain(state, now, basis);
        token.ThrowIfCancellationRequested();
        Schedule[] imported = replace && preview.Diff is { } planned
            ? [.. planned.Entries.Where(x => x.After != null).Select(x => x.After!)] : preview.Added;
        Schedule[] all = preview.Request?.Rules ?? (replace ? imported : [.. state.Rules, .. imported]);
        string[] connected = [.. screens.Select(s => s.Id)];
        // Core already looked up the automatic ON for each timed OFF. Keep the
        // existing readiness warnings for manual, conditional and disabled options.
        var otherWays = all.Where(r => r.Action == ActionKind.MonitorOn && (!r.Enabled || !r.Calendar)).ToArray();
        var checks = new Dictionary<Guid, DisplayReadiness>();
        var first = new Dictionary<Guid, DateTimeOffset>();
        foreach (var row in preview.Rows)
        {
            token.ThrowIfCancellationRequested();
            if (row.Added is not { } rule) continue;
            if (row.FirstDisplay is { } at) first[rule.Id] = at;
            bool timedOff = rule is { Enabled: true, Calendar: true, Action: ActionKind.MonitorOff };
            var check = DisplayReadiness.Check(timedOff && row.FirstDisplay == null ? rule with { Enabled = false } : rule,
                timedOff ? otherWays : all, state.VerifiedDisplays, connected, displayId, from, zone, viewBasis);
            if (row.FollowingOn is { } on)
                check = check with { NoWayOn = false, OnPlan = new(on, false, false, false, false) };
            if (timedOff && row.HistoryIncomplete)
                check = check with { NoWayOn = true, OnPlan = new DisplayOnPlan { Incomplete = true } };
            checks[rule.Id] = check;
        }
        int unattended = demo ? 0 : checks.Values.Count(c => c.Unattended);
        int locked = checks.Values.Count(c => c.SkippedWhileLocked && !c.Unattended);
        List<string> lockNotes = [];
        if (unattended > 0) lockNotes.Add(T("모니터 예약 {0}건은 PC가 잠겨 있거나 로그인 전이면 건너뜁니다. 잠금 중 제어를 아직 승인하지 않았습니다.", unattended));
        if (locked > 0) lockNotes.Add(T("PC가 잠겨 있으면 건너뛸 예약 {0}건", locked));
        ImportView Marked(ImportView view, Schedule? rule)
        {
            if (rule == null || !checks.TryGetValue(rule.Id, out var check)) return view;
            if (first.TryGetValue(rule.Id, out var at)) return view.With(check, now, at, provisional);
            if (rule is { Enabled: true, Monitor: true, Calendar: true } && !Planner.Incomplete(basis, rule))
                view = view with { Reason = (T("다음 실행 없음") + "  " + view.Reason).TrimEnd(), Tone = "Alert" };
            return view.With(check, now, provisional: provisional);
        }
        var views = replace && preview.Diff != null ? ReplacementRows(preview, Marked) : preview.Rows.Select(row => Marked(ImportView.From(
            !isJson && row.Added != null && row.Reason == null ? row with { Reason = row.Source.Category } : row), row.Added)).ToArray();
        return new(preview, views, checks.Values.Count(c => c.Held), string.Join("\n", lockNotes), preview.Request?.Until);
    }

    void ShowPreview()
    {
        foreach (var (key, label, chip) in chips)
        {
            int count = key == null ? rows.Length : rows.Count(r => Matches(r, key));
            string text = label + "  " + count.ToString(Ui.Culture);
            chip.Content = text;
            AutomationProperties.SetName(chip, text);
            chip.Visibility = key == null || count > 0 || chip.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        }
        ShowRows();
        ShowOutcome();
    }
    void ShowRecovery(ImportPreview preview)
    {
        var monitors = preview.Rows.Where(r => r.Added?.Monitor == true).ToArray();
        RecoveryPanel.Visibility = monitors.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        var first = monitors.Where(r => r.Recovery != null).OrderBy(r => r.Recovery!.Off).FirstOrDefault();
        var note = EditPreview.ForecastNote(state, DateTimeOffset.Now, basis);
        RecoveryText.Text = first == null ? note : first.Reason + "\n" + note;
        RecoveryText.SetResourceReference(TextBlock.ForegroundProperty, first == null ? "Ink" : "Alert");
    }

    void ShowStarts(ImportPreview preview)
    {
        int gaps = preview.Rows.Count(r => r.HeldOff);
        int uncertain = preview.Rows.Count(r => r.HeldOff && r.HistoryIncomplete);
        int limited = preview.Rows.Count(r => r.Recovery?.Kind == DisplayImpactKind.Limit);
        bool options = preview.Starts.Length > 0;
        StartCard.IsEnabled = true;
        StartCard.Visibility = gaps + limited > 0 || options ? Visibility.Visible : Visibility.Collapsed;
        StartHelp.SetResourceReference(TextBlock.ForegroundProperty, gaps + limited > 0 ? "Alert" : "Ink");
        StartHelp.Text = string.Join(" ", new[]
        {
            limited > 0 ? T("검사 한도를 넘어 끄기 {0}건을 보류합니다. 저장 후 개별 편집에서 확인하세요.", limited) : "",
            uncertain > 0 ? T("이전 실행 기록을 확인할 수 없어 끄기 {0}건을 보류합니다. 저장 후 편집에서 먼저 확인하세요.", uncertain) : "",
            gaps > uncertain ? T("자동 켜기가 빠져 끄기 {0}건을 보류합니다. 이대로 저장하면 편집에서 확인할 때까지 꺼진 상태로 유지됩니다.", gaps - uncertain) : "",
            options ? T("기존 켜기 예약의 시작일을 앞당기려면 선택하세요. 적용 전에 결과를 다시 확인하세요.") : ""
        }.Where(t => t.Length > 0));

        // Reuse each choice on recalculation so keyboard focus stays on the check box.
        chosenStarts.Clear();
        for (int i = 0; i < preview.Starts.Length; i++)
        {
            var choice = preview.Starts[i];
            var rule = choice.Before;
            string target = rule.Display == null ? T("모든 화면 (기본)") :
                screens.FirstOrDefault(s => s.Id == rule.Display) is { } screen ? Editor.ScreenText(screen, state.VerifiedDisplays) :
                T("이 PC에 없는 화면") + " · " + rule.Display;
            string label = rule.Name + " · " + target + "\n" +
                T("시작일 {0} → {1}", rule.Start.ToString("yyyy-MM-dd", Ui.Culture), choice.After.Start.ToString("yyyy-MM-dd", Ui.Culture)) +
                "  ·  " + T("첫 켜기 {0}", EditPreview.At(choice.Overlap) + " → " + EditPreview.At(choice.First));
            if (choice.Selected) chosenStarts.Add(rule.Id);
            if (i == StartOptions.Children.Count)
            {
                var option = new CheckBox { Margin = new(0, 8, 0, 0) };
                option.Click += (_, _) =>
                {
                    if (option.IsChecked == true) chosenStarts.Add((Guid)option.Tag);
                    else chosenStarts.Remove((Guid)option.Tag);
                    RefreshPreview(null);
                };
                StartOptions.Children.Add(option);
            }
            var box = (CheckBox)StartOptions.Children[i];
            box.Tag = rule.Id;
            box.Content = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap };
            AutomationProperties.SetName(box, label);
            box.IsChecked = choice.Selected;
        }
        if (StartOptions.Children.Count > preview.Starts.Length)
            StartOptions.Children.RemoveRange(preview.Starts.Length, StartOptions.Children.Count - preview.Starts.Length);
    }
    /// <summary>One choice for each screen of the file that is missing here. All its schedules follow that choice.</summary>
    void BuildScreenMap()
    {
        var missing = plan.Rules.Where(r => r.Monitor && r.Display != null && screens.All(s => s.Id != r.Display)).GroupBy(r => r.Display!).ToArray();
        if (missing.Length == 0) return;
        ScreensCard.Visibility = Visibility.Visible;
        ScreensHelp.Text = screens.Length == 0
            ? T("이 PC에서 따로 구별할 수 있는 화면이 없습니다. 해당 예약은 실행을 보류하며 모든 화면으로 대체하지 않습니다.")
            : T("이 PC에 없는 화면입니다. 바꿀 화면을 고르지 않으면 실행을 보류합니다. 승인하지 않은 화면은 가져온 뒤 편집에서 승인해야 실행됩니다.");
        ScreenOption[] options = [new(null, T("그대로 두기 · 실행 보류")),
            .. screens.Select(s => new ScreenOption(s.Id, Editor.ScreenText(s, state.VerifiedDisplays)))];
        for (int i = 0; i < missing.Length; i++)
        {
            string id = missing[i].Key;
            // Names tell the operator which screen of the other PC this was. The file has no model or position.
            var label = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new(0, 8, 0, 4),
                Text = T("파일의 화면 {0} · 예약 {1}건", i + 1, missing[i].Count()) + " · " + id + "  ·  " +
                    string.Join(", ", missing[i].Select(r => r.Name).Distinct().Take(3)) };
            var box = new ComboBox { ItemsSource = options, SelectedIndex = 0, IsEnabled = screens.Length > 0,
                HorizontalAlignment = HorizontalAlignment.Stretch };
            AutomationProperties.SetName(box, label.Text);
            box.PreviewMouseWheel += ScreenSelection.ScrollPage;
            box.SelectionChanged += (_, e) =>
            {
                e.Handled = true;
                if (box.SelectedItem is ScreenOption { Id: { } local }) screenMap[id] = local;
                else screenMap.Remove(id);
                Recalculate(box, e);
            };
            screenBoxes.Add(box);
            ScreenMap.Children.Add(label);
            ScreenMap.Children.Add(box);
        }
    }
    /// <summary>The card texts say what each mode does for the chosen method.</summary>
    void DescribeModes()
    {
        StateTitle.Text = MatchFile ? T("바꾼 뒤의 상태") : T("추가할 때의 상태");
        KeepText.Text = MatchFile ? T("파일의 켜짐·꺼짐을 따릅니다. 개별 확인이 필요하거나 충돌하는 예약은 새로 켜지 않습니다.") :
            isJson ? T("저장된 켜짐·꺼짐을 유지합니다. 개별 확인이 필요하거나 충돌하는 예약은 꺼진 상태로 추가합니다.") :
            T("TXT에는 켜짐 정보가 없어 가능한 예약을 켭니다. 개별 확인이 필요하거나 충돌하는 예약은 꺼진 상태로 추가합니다.");
        EligibleText.Text = MatchFile ? T("파일에서 꺼진 모니터 제어와 단축키, 알림, 볼륨, WAV 재생도 켭니다. 충돌하는 예약은 꺼 둡니다.") :
            T("모니터 제어와 단축키, 알림, 볼륨, WAV 재생만 켭니다. 충돌하는 예약은 꺼진 상태로 추가합니다.");
        OffTitle.Text = MatchFile ? T("모두 끈 채로 바꾸기") : T("모두 꺼진 상태로 추가");
        OffText.Text = MatchFile ? T("모든 예약을 끈 채로 목록을 바꿉니다. 검토한 뒤 예약 목록의 스위치로 켜세요.") :
            T("모든 예약을 꺼진 상태로 추가합니다. 검토한 뒤 예약 목록의 스위치로 켜세요.");
        AutomationProperties.SetName(MethodAppend, T("목록에 추가"));
        AutomationProperties.SetName(MethodReplace, T("이 파일과 같게 맞추기"));
        AutomationProperties.SetName(ModeKeep, T("원본 상태 유지"));
        AutomationProperties.SetName(ModeEligible, T("가능한 예약 모두 켜기"));
        AutomationProperties.SetName(ModeOff, OffTitle.Text);
        AutomationProperties.SetHelpText(ModeKeep, KeepText.Text);
        AutomationProperties.SetHelpText(ModeEligible, EligibleText.Text);
        AutomationProperties.SetHelpText(ModeOff, OffText.Text);
    }
    /// <summary>Status filters with live counts. A replacement is filtered by change, an append by status.</summary>
    void BuildChips()
    {
        Chips.Children.Clear();
        chips.Clear();
        filter = MatchFile ? Important : null;
        List<(string? Key, string Label)> keys = [(null, T("전체"))];
        if (MatchFile)
        {
            keys.Insert(0, (Important, T("변경 및 확인 필요")));
            keys.AddRange(new[] { ImportChange.Add, ImportChange.Update, ImportChange.Remove, ImportChange.Unchanged }
                .Select(c => ((string?)c.ToString(), ImportView.Label(c))));
        }
        keys.AddRange(Enum.GetValues<ImportDisposition>().Where(d => !MatchFile || d is ImportDisposition.Duplicate or ImportDisposition.Excluded)
            .Select(d => ((string?)d.ToString(), ImportView.Label(d))));
        foreach (var (key, label) in keys)
        {
            var chip = new RadioButton { Style = (Style)FindResource("Chip"), GroupName = "ImportFilter", Tag = key, IsChecked = key == filter };
            chip.Checked += (_, _) => { filter = (string?)chip.Tag; ShowRows(); };
            chips.Add((key, label, chip)); Chips.Children.Add(chip);
        }
    }
    /// <summary>Deletions first because they are what a replacement can lose, then every file item in order.</summary>
    static ImportView[] ReplacementRows(ImportPreview preview, Func<ImportView, Schedule?, ImportView> mark)
    {
        var entries = preview.Diff!.Entries;
        var byLine = entries.Where(e => e.Line > 0).ToDictionary(e => e.Line);
        return [.. entries.Where(e => e.Change == ImportChange.Remove).Select(e => ImportView.From(e, null)),
            .. preview.Rows.Select(row => byLine.TryGetValue(row.Source.Line, out var entry)
                ? mark(ImportView.From(entry, row), entry.After) : ImportView.From(row))];
    }
    const string Important = "Important";
    static bool Matches(ImportView row, string key) => key == Important
        ? row.Change != ImportChange.Unchanged || row.Tone == "Alert" : row.Group == key;
    void ShowRows()
    {
        var shown = filter == null ? rows : rows.Where(r => Matches(r, filter)).ToArray();
        Table.ItemsSource = shown;
        Table.Visibility = shown.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        Empty.Text = filter == Important ? T("바뀌는 예약 없음") : T("이 상태에 해당하는 행이 없습니다.");
        Empty.Visibility = shown.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
    }
    void ConfirmChanged(object sender, RoutedEventArgs e)
    {
        if (ready) ShowOutcome();
    }
    void ShowOutcome()
    {
        if (Current is not { } preview) return;
        bool blocked = preview.Error != null, settings = ApplySettings, warn = false;
        ErrorBar.Visibility = blocked ? Visibility.Visible : Visibility.Collapsed;
        ErrorText.Text = preview.Error ?? "";
        string settingsNote = settings ? "  ·  " + T("설정 {0}건 변경", changes.Length) : "";
        string heldNote = held > 0 ? "  ·  " + T("실행 보류 {0}건", held) : "";
        int gaps = preview.Rows.Count(r => r.HeldOff || r.Recovery?.Kind == DisplayImpactKind.Limit);
        if (gaps > 0) heldNote += "  ·  " + T("끄기 보류 {0}건", gaps);
        if (MatchFile && preview.Diff is { } diff)
        {
            var after = diff.Entries.Where(x => x.After != null).Select(x => x.After!).ToArray();
            int on = after.Count(r => r.Enabled), risky = diff.Removed + diff.Updated;
            bool confirm = !blocked && risky > 0;
            ConfirmReplace.Visibility = confirm ? Visibility.Visible : Visibility.Collapsed;
            ConfirmText.Text = T("현재 예약 {0}건이 삭제되거나 바뀌는 것을 확인했습니다.", risky);
            AutomationProperties.SetName(ConfirmReplace, ConfirmText.Text);
            Apply.IsEnabled = !blocked && (diff.Changes > 0 || settings) && (!confirm || ConfirmReplace.IsChecked == true);
            Apply.Content = diff.Changes > 0 ? T("예약 목록 바꾸기") : settings ? T("설정만 적용") : T("바뀌는 예약 없음");
            Outcome.Text = blocked ? T("이 파일과 같게 맞출 수 없습니다.") :
                T("추가 {0}건 · 변경 {1}건 · 삭제 {2}건 · 그대로 {3}건", diff.Added, diff.Updated, diff.Removed, diff.Unchanged) + heldNote + settingsNote;
            RunNote.Text = blocked ? "" : diff.Changes == 0 ? T("예약 순서와 기존 백업을 유지합니다.") :
                T("적용 후 켜짐 {0}건 · 꺼짐 {1}건", on, after.Length - on) + "  ·  " + T("바꾸기 전에 백업하며 자동화는 계속 일시 중지됩니다.");
        }
        else
        {
            int adjusted = preview.Starts.Count(s => s.Selected);
            ConfirmReplace.Visibility = !blocked && adjusted > 0 ? Visibility.Visible : Visibility.Collapsed;
            ConfirmText.Text = T("기존 켜기 예약 {0}건의 시작일을 앞당기는 데 동의합니다.", adjusted);
            AutomationProperties.SetName(ConfirmReplace, ConfirmText.Text);
            int on = preview.Added.Count(r => r.Enabled), off = preview.Added.Length - on;
            Apply.IsEnabled = preview.Request != null && (adjusted == 0 || ConfirmReplace.IsChecked == true);
            Apply.Content = adjusted > 0 ? T("시작일 조정 및 적용") :
                preview.Added.Length > 0 ? T("예약 {0}건 추가", preview.Added.Length) : settings ? T("설정만 적용") : T("추가할 예약 없음");
            Outcome.Text = blocked ? T("이 파일은 적용할 수 없습니다.") : T("예약 {0}건 추가 · 켜짐 {1}건 · 꺼짐 {2}건", preview.Added.Length, on, off) + heldNote + settingsNote;
            if (!blocked && adjusted > 0) Outcome.Text += "  ·  " + T("기존 켜기 시작일 {0}건 변경", adjusted);
            warn = !blocked && on + adjusted > 0 && !state.Paused;
            RunNote.Text = blocked ? "" : preview.Request?.Op == Operation.Settings ? T("예약 순서와 기존 백업을 유지합니다.") :
                warn ? T("자동화가 실행 중입니다. 켜진 예약은 적용 직후 실행될 수 있습니다.") :
                state.Paused ? T("자동화는 일시 중지 상태로 유지됩니다. 가져오기로 재개되지 않습니다.") : T("꺼진 예약은 예약 목록에서 검토한 뒤 켜세요.");
        }
        if (!MatchFile && preview.PauseNote.Length > 0)
        {
            warn = state.Until <= DateTimeOffset.Now;
            RunNote.Text = preview.PauseNote + (preview.Request?.Op == Operation.Settings && !blocked ? " · " + RunNote.Text : "");
        }
        Outcome.SetResourceReference(TextBlock.ForegroundProperty, blocked || gaps > 0 ? "Alert" : "Ink");
        RunNote.SetResourceReference(TextBlock.ForegroundProperty, warn ? "Alert" : "Muted");
        bool waiting = ConfirmReplace.Visibility == Visibility.Visible && ConfirmReplace.IsChecked != true;
        AutomationProperties.SetHelpText(Apply, Outcome.Text + " " + RunNote.Text + (waiting ? " " + ConfirmText.Text : ""));
    }
    void ApplyClick(object sender, RoutedEventArgs e)
    {
        if (Current is not { Error: null, Request: not null } preview || !Apply.IsEnabled) return;
        RefreshPreview(preview);
    }
}
