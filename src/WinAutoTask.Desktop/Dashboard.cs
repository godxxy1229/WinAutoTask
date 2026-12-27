using System.ComponentModel;
using WinAutoTask.Core;
using static WinAutoTask.Core.I18n;
namespace WinAutoTask.Desktop;

/// <summary>Day is empty for today, so an older result never looks like one from today. Fault marks a failed run.</summary>
public sealed record ShortRow(string Clock, string Name, string Detail, string Status, string Day = "", bool Fault = false)
{
    public Guid? ApprovalRule { get; init; }
    public string AccessibleName => string.Join(", ", new[] { Day, Clock, Name, Detail, Status }.Where(x => x.Length > 0));
}
/// <summary>Result column of the history. A delivered display request is not listed as an unknown result of the same kind as an error.</summary>
public sealed class ResultText : System.Windows.Data.IValueConverter
{
    public static ResultText Instance { get; } = new();
    public object Convert(object value, Type type, object parameter, System.Globalization.CultureInfo culture) =>
        value is not Entry entry ? "" : parameter switch
        {
            "delivery" => RunReview.Delivery(entry),
            "reason" => RunReview.Reason(entry),
            "advice" => RunReview.Advice(entry),
            _ => Dashboard.ResultOf(entry)
        };
    public object ConvertBack(object value, Type type, object parameter, System.Globalization.CultureInfo culture) => throw new NotSupportedException();
}
/// <summary>The next action for Home. Key selects the handler, and Rule identifies a screen schedule to review.</summary>
public sealed record NextStep(string Key, string Title, string Detail, string Action, Guid? Rule = null);
// Keep one binding source per visible schedule. A three-second refresh must not
// recreate switches, cancel animations, or change the grid's current selection.
public sealed partial class RuleRow(Schedule rule, DateTimeOffset? date, string status, string detail = "", string lastEdit = "", int? year = null) : INotifyPropertyChanged
{
    // The current year. Dates outside it show their own year.
    int thisYear = year ?? DateTime.Today.Year;
    public Schedule Rule { get; private set; } = rule;
    public DateTimeOffset? Date { get; private set; } = date;
    public string Status { get; private set; } = status;
    public string Detail { get; private set; } = detail;
    public string LastChange { get; private set; } = lastEdit;
    public Guid? ApprovalRule { get; internal set; }
    internal bool ForecastIncomplete { get; set; }
    internal string ForecastHold { get; set; } = "";
    public string NextOn { get; internal set; } = "";
    public event PropertyChangedEventHandler? PropertyChanged;

    internal void Update(RuleRow row)
    {
        if (Rule == row.Rule && Date == row.Date && Status == row.Status && Detail == row.Detail && LastChange == row.LastChange &&
            thisYear == row.thisYear && ApprovalRule == row.ApprovalRule && ForecastIncomplete == row.ForecastIncomplete &&
            ForecastHold == row.ForecastHold && NextOn == row.NextOn) return;
        ForecastHold = row.ForecastHold;
        NextOn = row.NextOn;
        ApprovalRule = row.ApprovalRule;
        ForecastIncomplete = row.ForecastIncomplete;
        (Rule, Date, Status) = (row.Rule, row.Date, row.Status);
        (Detail, LastChange, thisYear) = (row.Detail, row.LastChange, row.thisYear);
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
    }

    public string Next => ForecastHold.Length > 0 ? ForecastHold : ForecastIncomplete ? T("다음 시각 미확인") : ApprovalRule != null ? T("화면 승인 필요") : SlotText;
    public string ForecastDetail => ForecastHold.Length > 0 || ForecastIncomplete ? Detail : CardDetail;
    internal string SlotText => Date is { } d ? DateText.Local(d, thisYear, "MM.dd (ddd) HH:mm:ss", compact: true) : Rule.Calendar ? "—" : T("조건 충족 시");
    public string OccurrenceDay => Date is { } due ? DateText.Local(due, thisYear, "MM.dd (ddd)") : "";
    public string OccurrenceDetail => (Rule.Name.Trim() == Rule.Label ? "" : Rule.Label + "  ·  ") +
        (NextOn.Length > 0 ? NextOn : Frequency);
    /// <summary>Accessible name of the row switch.</summary>
    public string Toggle => T("‘{0}’ 사용", Rule.Name) + (ApprovalRule != null ? ", " + T("화면 승인 필요") : "");
    public string SwitchTip => Rule.Enabled ? T("끄려면 누르세요.") :
        ScheduleChanges.CanQuickEnable(Rule) ? T("켜려면 누르세요.") : T("켜기 전에 편집 화면에서 동작을 확인합니다.");
}
public sealed class Dashboard(Snapshot s)
{
    // Older services can hand an operator an uninitialized state after a failed open. Guard writes to that
    // placeholder. A redacted read-only snapshot needs the explicit flag, not a guess from its warning.
    internal static bool MissingData(Snapshot view) => view.DataUnavailable ||
        view.CanEdit && view.Data is { Version: 0, Rules.Length: 0 } && !view.ClockHold &&
        view.Diagnostics?.Mode is "Recovering" or "NeedsOperator";
    internal bool Unavailable => MissingData(s);
    internal bool Writable => s.CanEdit && !Unavailable && !SavePending && !ProtectiveStop && s.Diagnostics?.Mode is not ("Protected" or "Recovering");
    public Schedule[] Rules => Unavailable ? [] : s.Data.Rules;
    public int Enabled => Rules.Count(r => r.Enabled);
    public DateTimeOffset Now => s.Now.ToLocalTime();
    internal bool ForecastIncomplete { get; } = s.ClaimedSlots?.Any(x => x.Incomplete) == true;
    public IEnumerable<Occurrence> Upcoming
    {
        get
        {
            var slots = Planner.Range(Rules, Now, Now.AddHours(24), TimeZoneInfo.Local, includeSkips: true);
            // Keep intentional skips in the timeline, but omit already claimed local dates.
            return s.ClaimedSlots is not { Length: > 0 } claims ? slots : slots.Where(o =>
                claims.FirstOrDefault(c => c.Id == o.Rule.Id) is not { } claim ||
                !claim.Incomplete && Array.BinarySearch(claim.Days, DateOnly.FromDateTime(o.Due.LocalDateTime).DayNumber) < 0);
        }
    }
    internal bool SavePending => s.PauseSavePending;
    internal bool MayOverridePending => !Unavailable && s is
        { CanEdit: true, PauseSavePending: true, RequestedResumeAt: not null, CanOverridePending: true };
    // A storage fault masks the saved state as paused without an end. Older
    // services cannot tell us whether that state will survive recovery.
    internal bool ProtectiveStop => !SavePending && (s.AutoMonitorOnRecovery || s.PendingResumeAt != null ||
        s.Data is { Paused: true, Until: null } && (s.Diagnostics?.Mode == "Protected" ||
            s.HasMoreHistory == null && s.Diagnostics?.Mode == "Recovering"));
    internal bool LimitedResume => s.MonitorOnlyAfterResume && s.Data is { Paused: true, Until: not null };
    internal string ProtectionSummary
    {
        get
        {
            var prior = s.PendingResumeAt is { } end ? T("기존 자동 재개 {0}", DateText.Upcoming(end, Now)) : "";
            if (SavePending && s.RequestedResumeAt is { } requested)
                return T("요청한 자동 재개 {0}", DateText.Upcoming(requested, Now)) + (prior.Length == 0 ? "" : " · " + prior);
            return prior.Length > 0 ? prior : s.AutoMonitorOnRecovery ? T("복구 후 모니터 전용") : T("중지 확인 필요");
        }
    }
    internal string ProtectionDetail
    {
        get
        {
            string timer = s.PendingResumeAt is { } end ? T("기존 자동 재개 시각은 {0}입니다.", DateText.Upcoming(end, Now)) : "";
            if (SavePending)
            {
                string detail = T("중지 요청의 저장을 확인하지 못했습니다.") + " " +
                    T("저장되기 전에 서비스가 다시 시작되면 자동화가 재개될 수 있습니다.");
                if (s.RequestedResumeAt is not { } requested) return timer.Length == 0 ? detail : detail + " " + timer;
                detail += "\n" + ProtectionSummary + "\n" +
                    (requested <= Now ? T("요청한 시각이 지났습니다. 저장 상태를 다시 확인하세요.") :
                     requested < s.PendingResumeAt ? T("저장소가 복구되면 요청한 시각에 더 일찍 재개될 수 있습니다.") :
                     T("저장소가 복구되면 요청한 시각에 재개될 수 있습니다."));
                return MayOverridePending ? detail + " " + T("자동 재개를 원하지 않으면 ‘직접 재개할 때까지 중지’를 선택하세요.") : detail;
            }
            string recovery = s.AutoMonitorOnRecovery ? T("복구 후에는 시각이 정해진 모니터 예약만 자동으로 재개될 수 있습니다.") :
                T("복구 후에도 중지될지는 아직 확인할 수 없습니다.");
            return (timer.Length > 0 ? timer + " " : "") + recovery;
        }
    }
    internal string RestrictionDetail => T("자동 재개 시 시각이 정해진 모니터 예약만 실행합니다. 직접 재개하면 다른 작업도 허용됩니다.");
    bool Eligible(Schedule rule) => Readiness.Eligible(rule, s);
    internal bool Held => Unavailable || SavePending || ProtectiveStop || s.ClockHold || s.Diagnostics?.Mode is "Recovering" or "Protected" or "NeedsOperator";
    internal bool InstallReview => s.BeforeInstall != null && s.CanEdit && s.Data is { Paused: true, Until: null } && !Held;
    // A successful read proves connectivity, not that the service can execute schedules.
    internal (string Full, string Compact) ConnectionWarning(NextStep? step, bool hasWarnings)
    {
        static (string, string) Both(string text) => (text, text);
        if (Held) return Both(T("실행 차단"));
        if (LimitedResume) return (T("재개 후 모니터 전용"), T("재개 시 제한"));
        if (s.Diagnostics?.Mode == "MonitorOnly") return Both(T("모니터 전용"));
        if (Hold is not (null or Readiness.Checking)) return (T("자동 재개 보류"), T("재개 보류"));
        if (hasWarnings || step?.Key is "tray" or "tray-check" or "tray-rights" or "screen" or "locked")
            return Both(T("확인 필요"));
        return Both(s.Data.Paused && Enabled > 0 ? T("일시 중지") : "");
    }
    public bool Timed => s.Data.Paused && !Held && !ResumePreview.Uncertain(s.Data, s.Now, s);
    /// <summary>Runs after this moment can happen. Null while a hold or an open-ended pause stops everything.</summary>
    DateTimeOffset? From => Held || s.Data.Paused && !Timed ? null : ResumePreview.CalendarAfter(s);
    Occurrence? FirstAfter(DateTimeOffset after) =>
        Rules.Where(r => r.Enabled && Eligible(r) && Readiness.Of(r, s) != RunBlock.Screen).SelectMany(r => Planner.Available(s, r, after, TimeZoneInfo.Local))
            .OrderBy(o => o.Due).ThenBy(o => o.Rule.Id).Cast<Occurrence?>().FirstOrDefault();
    public Occurrence? First => From is { } after ? FirstAfter(after) : null;
    internal string DisplayOnNote(Occurrence first)
    {
        if (first.Rule.Action != ActionKind.MonitorOff || Readiness.Of(first.Rule, s) == RunBlock.Screen) return "";
        var rules = LimitedResume || s.Diagnostics?.Mode == "MonitorOnly" ? Rules.Where(Eligible) : Rules;
        var plan = DisplayOnPlan.After(first.Rule, first.Due, rules, TimeZoneInfo.Local, s);
        return "\n" + OnText(plan);
    }
    string OnText(DisplayOnPlan plan) => plan.Incomplete ? T("자동 켜기 시각 미확인") :
        plan.Automatic is { } at ? T("다음 켜기 · {0}", DateText.Upcoming(at, Now)) : DateText.DisplayOn(plan, Now);

    // Reuse the resume preview's per-screen sweep for a whole list, including holidays and claimed slots.
    Dictionary<Guid, DisplayOnPlan>? displayPlans;
    string NextOn(Schedule off)
    {
        if (off.Action != ActionKind.MonitorOff || From == null || !Eligible(off) || Readiness.Of(off, s) == RunBlock.Screen) return "";
        if (displayPlans == null)
        {
            var data = LimitedResume || s.Diagnostics?.Mode == "MonitorOnly" ? s.Data with { Rules = Rules.Where(Eligible).ToArray() } : s.Data;
            var view = s with { Data = data, Now = Timed ? data.Until!.Value : Now };
            displayPlans = ResumePreview.Of(view, TimeZoneInfo.Local).DisplayOns.ToDictionary(x => x.Rule.Id, x => x.Plan);
        }
        return displayPlans.TryGetValue(off.Id, out var plan) ? OnText(plan) : "";
    }
    internal string PauseTime(DateTimeOffset at) => DateText.Local(at, Now.Year,
        (at.LocalDateTime.Date == Now.Date ? "" : "MM.dd ") + (at.Second == 0 ? "HH:mm" : "HH:mm:ss"));
    public string ResumeLabel => Timed && s.Data.Until is { } end ? T("{0} 재개 예정 · {1}분 남음", PauseTime(end),
        Math.Ceiling((end - Now).TotalMinutes)) + (LimitedResume ? " · " + T("모니터 전용") : "") : "";
    internal string TimedPauseNotice => Unavailable || s.Data is not { Paused: true, Until: { } end } ? "" :
        end <= Now ? HoldLabel : Timed ? T("{0} 자동 재개 예정", DateText.Upcoming(end, Now)) :
        T("자동 재개 설정 · {0}", DateText.Upcoming(end, Now));
    /// <summary>Reason token of a timed pause that is past its end. Null when no pause is overdue.</summary>
    public string? Hold => Unavailable ? null : Readiness.ResumeHold(s);
    /// <summary>State and cause of an overdue pause. It never names the end time that has already passed.</summary>
    public string HoldLabel => Hold == null ? "" : PauseStatus + (HoldCause.Length > 0 ? " · " + HoldCause : "");
    internal string HoldCause => Hold switch
    {
        Readiness.TrayHold => T("트레이 중지 확인 대기"),
        Readiness.CancelHold => T("작업 취소 확인 대기"),
        Readiness.SchedulerHold => CheckingWindows ? T("Windows 예약 대조 중") : T("Windows 예약 확인 실패"),
        _ => ""
    };
    /// <summary>What an overdue pause waits for and what the user can do. Empty while a short check is still running.</summary>
    public string HoldDetail
    {
        get
        {
            if (Hold is not { } reason || reason == Readiness.Checking || reason == Readiness.SchedulerHold && CheckingWindows ||
                s.Data.Until is not { } until) return "";
            string since = PauseTime(until);
            return reason switch
            {
                Readiness.TrayHold => T("{0}부터 트레이의 중지 확인을 기다리고 있습니다. 확인 후 나머지 재개 조건을 다시 점검합니다.", since),
                Readiness.CancelHold => T("{0}에 재개할 예정이었지만 작업 취소가 확인되지 않았습니다. 실행 기록에서 이전 작업의 결과를 확인하세요.", since),
                Readiness.SchedulerHold when !s.CanEdit => T("Windows 예약을 확인하지 못했습니다. 운영자에게 점검을 요청하세요."),
                Readiness.SchedulerHold => T("{0}에 재개할 예정이었지만 Windows 예약을 확인하지 못했습니다. 설정에서 ‘Windows 예약 다시 대조’를 선택하세요.", since),
                _ => T("{0}에 재개할 예정이었습니다. 중지가 계속되면 진단에서 서비스 상태를 확인하세요.", since)
            };
        }
    }
    public string Uptime
    {
        get
        {
            if (s.ClockHold || s.Now < s.Started) return T("시각 변경 · 실행 시간 확인 보류");
            var elapsed = s.Diagnostics is { } stats ? TimeSpan.FromSeconds(stats.UptimeSeconds) : s.Now - s.Started;
            return T("연속 실행 {0}일 {1}시간 {2}분", elapsed.Days, elapsed.Hours, elapsed.Minutes);
        }
    }
    (string Status, Guid? ApprovalRule) Waiting(Occurrence o)
    {
        if (DateRules.Exclusion(o.Rule, o.Due, TimeZoneInfo.Local) != null || o.Due <= ResumePreview.CalendarAfter(s))
            return (T("건너뜀 예정"), null);
        if (Held || !Eligible(o.Rule)) return (T("실행 차단"), null);
        if (s.Data.Paused && !Timed) return (PauseStatus, null);
        var block = Readiness.Of(o.Rule, s);
        if (block == RunBlock.Screen) return (T("화면 승인 필요"), o.Rule.Id);
        string requirement = Requirement(block);
        return (requirement.Length != 0 ? requirement : Timed ? T("재개 후 예정") : T("대기"), null);
    }
    internal string PauseStatus => Hold == null ? T("일시 중지") :
        Hold == Readiness.Checking ? T("재개 조건 확인 중") : T("자동 재개 보류");
    internal static string Requirement(RunBlock block) => block switch
    {
        RunBlock.Tray => T("트레이 응답 필요"),
        RunBlock.TrayUnknown => T("무인 승인 확인 필요"),
        RunBlock.Locked => T("잠금 해제 필요"),
        _ => ""
    };
    ShortRow Row(Entry e) => new(Ui.Local(e.Due, "HH:mm:ss"),
        Rules.FirstOrDefault(r => r.Id == e.Id)?.Name ?? e.Label, (e.Demo && !e.Reason.StartsWith(T("모의 실행"), StringComparison.CurrentCultureIgnoreCase) ? T("모의 실행") + " · " : "") + e.Label + "  ·  " + RunReview.Reason(e), ResultOf(e), Day(e.Due),
        e.Status == Outcome.Failed || RunReview.Advice(e).Length > 0);
    /// <summary>
    /// Windows took the display request and only the panel is unknown. This is normal, unlike a timeout or a partly
    /// accepted request, which keep the general unknown result and count as something to check.
    /// </summary>
    internal static bool ScreenUnknown(Entry e) => e is { Status: Outcome.Unconfirmed, Sent: true, Demo: false } && e.Reason == T(AgentMessages.Panel);
    internal static string ResultOf(Entry e) => ScreenUnknown(e) ? T("화면 상태 미확인") :
        RunReview.InterruptedSkip(e) ? T("확인 필요") : e.Result;
    /// <summary>Display requests of the last 24 hours among the latest runs. Empty when there are none.</summary>
    public string ScreenNote
    {
        get
        {
            int sent = s.History.Count(e => ScreenUnknown(e) && e.At > s.Now.AddDays(-1));
            return sent == 0 ? "" : T("화면 전원 요청 {0}건 전달 · 실제 화면 상태 미확인", (s.HasMoreHistory ?? s.History.Length >= 50) ? sent + "+" : sent);
        }
    }
    string Day(DateTimeOffset at) => at.LocalDateTime.Date == Now.Date ? "" :
        at.LocalDateTime.Date == Now.Date.AddDays(-1) ? T("어제") : DateText.Local(at, Now.Year, "MM.dd (ddd)", compact: true);
    public ShortRow[] Recent => s.History.Take(3).Select(Row).ToArray();
    // Completed runs already appear in Recent. Here only show today's remaining occurrences.
    const int Shown = 5;
    Occurrence[]? remaining;
    Occurrence[] Remaining => remaining ??= Upcoming.Where(o => o.Due.LocalDateTime.Date == Now.Date).ToArray();
    /// <summary>Runs left today beyond the listed ones.</summary>
    public int MoreToday => Math.Max(0, Remaining.Length - Shown);
    public ShortRow[] Today => Remaining.Take(Shown).Select(o =>
    {
        var (status, approval) = Waiting(o);
        string detail = o.Rule.Label == o.Rule.Name ? "" : o.Rule.Label;
        if (o.Rule.Action == ActionKind.MonitorOff && status != T("건너뜀 예정") && NextOn(o.Rule) is { Length: > 0 } on)
            detail = detail.Length == 0 ? on : detail + "\n" + on;
        return new ShortRow(Ui.Local(o.Due, o.Due.Second == 0 ? "HH:mm" : "HH:mm:ss"),
            o.Rule.Name, detail, status) { ApprovalRule = approval };
    }).ToArray();
    /// <summary>
    /// One next step for Home, or null when nothing needs the user. A clean install (paused, no schedules, editor
    /// rights) returns null so the first-schedule card is the only call to action. A missing tray is a step only when
    /// an enabled schedule or an overdue resume depends on it. Resume always goes through the existing confirmation.
    /// Nothing here resumes on its own.
    /// </summary>
    public NextStep? Next
    {
        get
        {
            if (SavePending) return new("check-pause", T("중지 저장 확인 필요"), ProtectionDetail, T("저장 상태 다시 확인"));
            if (Unavailable) return new("diagnostics", T("예약을 불러올 수 없습니다"),
                T("저장소에 다시 연결되면 예약과 설정을 표시합니다."), T("진단 보기"));
            if (ProtectiveStop && s.CanEdit && (s.AutoMonitorOnRecovery || s.Diagnostics?.Mode == "Protected" || s.PendingResumeAt != null))
                return new("protect", T("저장소 보호로 실행이 일시 중단되었습니다"), ProtectionDetail, T("복구 후에도 중지"));
            var step = Suggested;
            if (!InstallReview) return step;
            step ??= new("resume", "", "", T("자동화 재개"));
            var prior = s.BeforeInstall switch
            {
                "running" => T("설치 전 실행 중 → 현재 일시 중지"),
                "timed" => T("시간제 중지 → 직접 재개할 때까지 중지"),
                "paused" => T("설치 전과 같이 일시 중지"),
                _ => T("설치 후 일시 중지")
            };
            var devices = T("트레이") + " · " + Tray.Status;
            var missing = Rules.Count(r => r.Enabled && Readiness.Of(r, s) == RunBlock.Screen);
            if (missing > 0) devices += " · " + T("화면 승인 필요 {0}건", missing);
            string detail = Enabled > 0 ? T("예약 {0}건이 켜져 있지만 재개하기 전에는 실행되지 않습니다.", Enabled) : T("켜진 예약이 없습니다");
            detail += "\n" + devices;
            if (FirstAfter(ResumePreview.CalendarAfter(s)) is { } first)
                detail += "\n" + (ForecastIncomplete ? T("확인된 다음 예약") : T("재개 후 첫 예약")) + " · " +
                    DateText.Upcoming(first.Due, Now) + " " + first.Rule.Name + DisplayOnNote(first);
            else if (Enabled > 0) detail += "\n" + (ForecastIncomplete ? T("다음 시각 미확인") : T("시각이 정해진 다음 실행이 없습니다."));
            return step with { Title = prior, Detail = detail, Action = step.Key == "resume" ? T("재개 전 확인") : step.Action };
        }
    }

    NextStep? Suggested
    {
        get
        {
            if (!Held && s.CanEdit && !s.Demo && !s.AgentOnline && s.Data is { Paused: true, Until: null } && Enabled > 0)
                return new("review", T("자동화가 일시 중지되어 있습니다"),
                    T("트레이가 응답해도 중지는 유지됩니다. 중지한 이유와 켜진 예약을 먼저 확인하세요."), T("예약 보기"));
            if (!Held && Hold is (null or Readiness.TrayHold) && TrayStep is { } tray) return tray;
            if (!s.CanEdit)
                return new("access", T("읽기 전용으로 열려 있습니다"),
                    T("관리자에게 현재 계정을 WinAutoTask Operators 그룹에 직접 추가해 달라고 요청한 뒤 상태를 새로 고치세요."), T("상태 새로 고침"));
            if (Held || Hold != null) return null;
            if (LimitedResume) return new("diagnostics", T("재개 후 모니터 전용"), RestrictionDetail, T("제한 확인"));
            if (Rules.Length > 0 && Enabled == 0)
                return new("enable", T("켜진 예약이 없습니다"), T("예약 {0}건이 모두 꺼져 있습니다. 내용을 검토한 뒤 사용할 예약을 켜세요.", Rules.Length), T("꺼진 예약 검토"));
            if (s.Data.Paused && s.Data.Until == null && Enabled > 0)
                return new("resume", T("자동화가 일시 중지되어 있습니다"), T("켜진 예약 {0}건이 실행되지 않습니다. 예약을 검토한 뒤 재개하세요.", Enabled), T("직접 재개 검토"));
            if (From is { } ready && Risk(RunBlock.Screen, ready) is { } held)
                return new("screen", T("지정 화면 승인이 필요합니다"), Planned(held) + " · " + T("이 PC에서 화면을 확인할 때까지 실행하지 않습니다.") + Others(held),
                    T("예약 편집"), held.Rule.Id);
            // A lock is usually temporary, so it is named only for a run within the next 24 hours.
            if (From is { } open && Risk(RunBlock.Locked, open) is { Next: { } blocked } locked &&
                blocked.Due <= Now.AddHours(24))
                return new("locked", T("PC가 잠겨 있습니다"), Planned(locked) + " · " + T("트레이는 연결되어 있지만 잠금을 해제해야 실행됩니다.") + Others(locked),
                    T("상태 새로 고침"));
            return null;
        }
    }
    RunRisk? Risk(RunBlock block, DateTimeOffset? from) => Readiness.Find(s, block, from, TimeZoneInfo.Local);
    static string Others(RunRisk risk) => risk.Count > 1 ? " " + T("같은 상태의 예약은 모두 {0}건입니다.", risk.Count) : "";
    string Planned(RunRisk risk) => (risk.Next is { } o ? DateText.Local(o.Due, Now.Year, (o.Due.LocalDateTime.Date == Now.Date ? "" : "MM.dd (ddd) ") +
        (o.Due.Second == 0 ? "HH:mm" : "HH:mm:ss")) + " " : "") + risk.Rule.Name;
    TrayReading? trayReading;
    internal TrayReading Tray => trayReading ??= TrayReading.Of(s);
    NextStep? TrayStep
    {
        get
        {
            if (s.Demo || s.AgentOnline) return null;
            string title = T("트레이") + " · " + Tray.Status;
            NextStep Check(string impact) => Tray.CanStart
                ? new("tray", title, impact + " " + T("로그인 상태를 확인하고 트레이가 실행 중이 아닐 때만 시작하세요."), T("트레이 시작"))
                : new("tray-check", title, impact + " " + T("트레이가 실행 중일 수 있습니다. 시작을 반복하지 말고 새 응답을 확인하세요."), T("상태 새로 고침"));
            if (Hold == Readiness.TrayHold) return Check(T("트레이 연결과 이번 중지 확인은 별개입니다."));
            var from = From;
            if (Risk(RunBlock.Tray, from) is { } risk)
            {
                if (risk.Next == null) return Check(T("켜진 예약 {0}건은 트레이가 있어야 실행됩니다.", risk.Count));
                return Check(Planned(risk) + " · " + T("이 상태가 계속되면 건너뜁니다.") + Others(risk));
            }
            return Risk(RunBlock.TrayUnknown, from) is { } maybe
                ? Check(T("모니터 예약 {0}건은 트레이가 없으면 실행되지 않을 수 있습니다.", maybe.Count)) : null;
        }
    }
    /// <summary>
    /// Real faults for the banner: service issues, tray errors and a non-normal mode detail.
    /// Tray and permission states appear as the next step instead. Exact repeats, lines contained in a longer line,
    /// and the generic "needs operator" summary sent to read-only users are dropped when a specific line exists.
    /// </summary>
    public bool CheckingWindows => s.Issues.Contains(T("Windows 예약 대조 중"));
    public string[] Warnings
    {
        get
        {
            var d = s.Diagnostics;
            var all = s.Issues.Where(i => i != T("Windows 예약 대조 중")).Cast<string?>().Append(s.AgentError).Append(d is { Mode: not "Normal" } ? d.Detail : null)
                .Append(ForecastIncomplete ? T("이전 실행 기록이 많아 일부 예약의 다음 시각과 전원 작업을 확인할 수 없습니다.") : null)
                .Where(w => !string.IsNullOrWhiteSpace(w)).Select(w => w!.Trim()).Distinct(StringComparer.CurrentCultureIgnoreCase).ToList();
            string generic = T("운영자 확인 필요");
            if (Unavailable && all.Count == 0) return [T("현재 설정을 읽지 못했습니다. 다시 시도하세요.")];
            if (all.Count > 1) all.RemoveAll(w => w.Equals(generic, StringComparison.CurrentCultureIgnoreCase));
            return all.Where(w => !all.Any(o => o.Length > w.Length && o.Contains(w, StringComparison.CurrentCultureIgnoreCase))).ToArray();
        }
    }
    public RuleRow[] Filter(string text, int filter, bool timeline)
    {
        var edits = s.Edits?.ToDictionary(e => e.Id);
        int year = Now.Year;
        var from = From;
        var rows = timeline ? Upcoming.Select(o =>
        {
            var (status, approval) = Waiting(o);
            var nextOn = from is { } after && o.Due > after && o.Rule.Action == ActionKind.MonitorOff &&
                DateRules.Exclusion(o.Rule, o.Due, TimeZoneInfo.Local) == null ? NextOn(o.Rule) : "";
            return new RuleRow(o.Rule, o.Due, status, year: year) { ApprovalRule = approval, NextOn = nextOn };
        }) : Rules.Select(r =>
        {
            string hold = !r.Enabled ? "" : Held || !Eligible(r) ? T("실행 차단") : from == null ? PauseStatus : "";
            var date = r.Enabled && hold.Length == 0 && from is { } after
                ? Planner.Available(s, r, after, TimeZoneInfo.Local).Select(o => (DateTimeOffset?)o.Due).FirstOrDefault() : null;
            var block = r.Enabled && hold.Length == 0 && (!r.Calendar || date != null) ? Readiness.Of(r, s) : RunBlock.None;
            bool approval = block == RunBlock.Screen;
            bool incomplete = r.Enabled && ForecastIncomplete && Planner.Incomplete(s, r);
            string detail = Detail(r);
            if (incomplete) detail = T("다음 시각 미확인") + (detail.Length == 0 ? "" : " · " + detail);
            string status = hold.Length > 0 ? hold : approval ? T("화면 승인 필요") : Requirement(block);
            if (status.Length > 0) detail = status + (detail.Length == 0 ? "" : " · " + detail);
            return new RuleRow(r, date, Ui.OnOff(r.Enabled), detail, ChangeLabel(edits?.GetValueOrDefault(r.Id)), year)
                { ApprovalRule = approval ? r.Id : null, ForecastIncomplete = incomplete, ForecastHold = hold,
                    NextOn = r.Enabled && (!r.Calendar || date != null) ? NextOn(r) : "" };
        });
        var matches = rows.Where(o => (filter == 0 || o.Rule.Enabled == (filter == 1)) &&
            (o.Rule.Name + " " + o.Rule.Label).Contains(text.Trim(), StringComparison.CurrentCultureIgnoreCase));
        // Stable OrderBy preserves stored order for ties. Only the timeline sorts by occurrence.
        return timeline ? matches.OrderBy(o => o.Date).ToArray() :
            matches.OrderBy(o => o.Rule.Trigger switch
            {
                Trigger.AfterBoot => 1, Trigger.Idle => 2, Trigger.Hotkey => 3, _ => 0
            }).ThenBy(o => o.Rule.Calendar ? o.Rule.Time.Ticks :
                o.Rule.Trigger == Trigger.Hotkey ? 0 : o.Rule.Minutes).ToArray();
    }

    string Detail(Schedule r) => r.SkipUntil > Now ? T("{0}까지 건너뜀", DateText.Local(r.SkipUntil.Value, Now.Year, "MM.dd HH:mm")) :
        r.Dates.Length == 0 ? "" : r.OnlyDates ? T("지정일만") : T("예외일 있음");
    string ChangeLabel(LastEdit? e) => e == null ? "" : T("마지막 변경 {0} · {1}",
        DateText.Local(e.At, Now.Year, "MM.dd HH:mm"), e.Kind switch {
            EditKind.Added => T("추가"), EditKind.Enabled => T("켬"), EditKind.Disabled => T("끔"),
            EditKind.Skipped => T("건너뛰기"), _ => T("편집") });
}
