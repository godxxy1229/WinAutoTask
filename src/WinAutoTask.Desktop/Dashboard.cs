using System.ComponentModel;
using WinAutoTask.Core;
using static WinAutoTask.Core.I18n;
namespace WinAutoTask.Desktop;

public sealed record ShortRow(string Clock, string Name, string Detail, string Status);
/// <summary>The single most useful action for the Home page. Key selects the handler: tray, access, enable or resume.</summary>
public sealed record NextStep(string Key, string Title, string Detail, string Action);
// Keep one binding source per visible schedule. A three-second refresh must not
// recreate switches, cancel animations, or change the grid's current selection.
public sealed partial class RuleRow(Schedule rule, DateTimeOffset? date, string status) : INotifyPropertyChanged
{
    public Schedule Rule { get; private set; } = rule;
    public DateTimeOffset? Date { get; private set; } = date;
    public string Status { get; private set; } = status;
    public event PropertyChangedEventHandler? PropertyChanged;

    internal void Update(RuleRow row)
    {
        if (Rule == row.Rule && Date == row.Date && Status == row.Status) return;
        (Rule, Date, Status) = (row.Rule, row.Date, row.Status);
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
    }

    public string Next => Date is { } d ? Ui.Local(d, "MM.dd (ddd) HH:mm:ss") : Rule.Calendar ? "—" : T("조건 충족 시");
    public string OccurrenceDay => Date is { } due ? Ui.Local(due, "MM.dd (ddd)") : "";
    public string OccurrenceDetail => Rule.Name.Trim() == Rule.Label ? Frequency : Rule.Label + "  ·  " + Frequency;
    /// <summary>Accessible name of the row switch.</summary>
    public string Toggle => T("‘{0}’ 사용", Rule.Name);
    public string SwitchTip => Rule.Enabled ? T("끄려면 누르세요.") :
        ScheduleChanges.CanQuickEnable(Rule) ? T("켜려면 누르세요.") : T("켜기 전에 편집 화면에서 동작을 확인합니다.");
}
public sealed class Dashboard(Snapshot s)
{
    public Schedule[] Rules => s.Data.Rules;
    public int Enabled => Rules.Count(r => r.Enabled);
    public DateTimeOffset Now => s.Now.ToLocalTime();
    public IEnumerable<Occurrence> Upcoming => Planner.Range(Rules, Now, Now.AddDays(1), TimeZoneInfo.Local);
    bool Eligible(Schedule rule) => s.Diagnostics?.Mode != "MonitorOnly" || rule.Calendar && rule.Monitor;
    public Occurrence? First => Rules.Where(r => r.Enabled && Eligible(r))
        .SelectMany(r => Planner.Next(r, Now, TimeZoneInfo.Local)).OrderBy(o => o.Due).Cast<Occurrence?>().FirstOrDefault();
    public string Uptime
    {
        get
        {
            if (s.ClockHold || s.Now < s.Started) return T("시각 변경 · 실행 시간 확인 보류");
            var elapsed = s.Diagnostics is { } stats ? TimeSpan.FromSeconds(stats.UptimeSeconds) : s.Now - s.Started;
            return T("연속 실행 {0}일 {1}시간 {2}분", elapsed.Days, elapsed.Hours, elapsed.Minutes);
        }
    }
    string Waiting(Schedule rule) => s.Data.Paused || s.ClockHold || !Eligible(rule) || s.Diagnostics?.Mode is "Recovering" or "Protected" or "NeedsOperator" ? T("중지") : T("대기");
    ShortRow Row(Entry e) => new(Ui.Local(e.Due, "HH:mm:ss"),
        Rules.FirstOrDefault(r => r.Id == e.Id)?.Name ?? e.Label, (e.Demo && !e.Reason.StartsWith(T("모의 실행"), StringComparison.CurrentCultureIgnoreCase) ? T("모의 실행") + " · " : "") + e.Label + "  ·  " + e.Reason, e.Result);
    public ShortRow[] Recent => s.History.Take(3).Select(Row).ToArray();
    // Completed runs already appear in Recent. Here only show today's remaining occurrences.
    public ShortRow[] Today => Upcoming.Where(o => o.Due.LocalDateTime.Date == Now.Date).Take(5)
        .Select(o => new ShortRow(Ui.Local(o.Due, o.Due.Second == 0 ? "HH:mm" : "HH:mm:ss"),
            o.Rule.Name, o.Rule.Label == o.Rule.Name ? "" : o.Rule.Label, Waiting(o.Rule))).ToArray();
    /// <summary>
    /// One next step for Home, or null when nothing needs the user. A clean install (paused, no schedules,
    /// tray online, editor rights) returns null so the first-schedule card is the only call to action.
    /// Resume always goes through the existing confirmation. Nothing here resumes on its own.
    /// </summary>
    public NextStep? Next
    {
        get
        {
            if (!s.Demo && !s.AgentOnline)
                return new("tray", T("트레이를 시작하세요"), T("활성 콘솔 트레이가 없습니다. 사용자 작업은 실행되지 않습니다."), T("트레이 시작"));
            if (!s.CanEdit)
                return new("access", T("읽기 전용으로 열려 있습니다"),
                    T("관리자에게 현재 계정을 WinAutoTask Operators 그룹에 직접 추가해 달라고 요청한 뒤 다시 확인을 누르세요."), T("다시 확인"));
            if (Rules.Length > 0 && Enabled == 0)
                return new("enable", T("켜진 예약이 없습니다"), T("예약 {0}건이 모두 꺼져 있습니다. 내용을 검토한 뒤 사용할 예약을 켜세요.", Rules.Length), T("꺼진 예약 검토"));
            if (s.Data.Paused && Enabled > 0 && !s.ClockHold && s.Diagnostics?.Mode is not ("Recovering" or "Protected"))
                return new("resume", T("자동화가 일시 중지되어 있습니다"), T("켜진 예약 {0}건이 실행되지 않습니다. 예약을 검토한 뒤 재개하세요.", Enabled), T("자동화 재개"));
            return null;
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
                .Where(w => !string.IsNullOrWhiteSpace(w)).Select(w => w!.Trim()).Distinct(StringComparer.CurrentCultureIgnoreCase).ToList();
            string generic = T("운영자 확인 필요");
            if (all.Count > 1) all.RemoveAll(w => w.Equals(generic, StringComparison.CurrentCultureIgnoreCase));
            return all.Where(w => !all.Any(o => o.Length > w.Length && o.Contains(w, StringComparison.CurrentCultureIgnoreCase))).ToArray();
        }
    }
    public RuleRow[] Filter(string text, int filter, bool timeline)
    {
        var rows = timeline ? Upcoming.Select(o => new RuleRow(o.Rule, o.Due, Waiting(o.Rule))) :
            Rules.Select(r => new RuleRow(r, r.Enabled ? Planner.Next(r, Now, TimeZoneInfo.Local).Select(o => (DateTimeOffset?)o.Due).FirstOrDefault() : null,
                Ui.OnOff(r.Enabled)));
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
}
