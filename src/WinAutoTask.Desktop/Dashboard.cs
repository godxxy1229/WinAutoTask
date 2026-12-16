using WinAutoTask.Core;
using static WinAutoTask.Core.I18n;
namespace WinAutoTask.Desktop;

public sealed record ShortRow(string Clock, string Name, string Detail, string Status);
public sealed record CheckRow(string Key, bool Done, string Title, string Detail, string Action)
{
    public string State => Done ? T("완료") : T("확인 필요");
}
public sealed record RuleRow(Schedule Rule, DateTimeOffset? Date, string Status)
{
    public string Next => Date is { } d ? Ui.Local(d, "MM.dd (ddd) HH:mm:ss") : Rule.Calendar ? "—" : T("조건 충족 시");
}
public sealed class Dashboard(Snapshot s)
{
    public Schedule[] Rules => s.Data.Rules;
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
    public ShortRow[] Today => s.History.Where(e => e.Due.LocalDateTime.Date == Now.Date).Take(2).Reverse().Select(Row).Concat(
        Upcoming.Where(o => o.Due.LocalDateTime.Date == Now.Date).Take(5).Select(o => new ShortRow(
        Ui.Local(o.Due, "HH:mm:ss"), o.Rule.Name, o.Rule.Label + "  ·  " + o.Rule.When, Waiting(o.Rule)))).ToArray();
    /// <summary>First-run checklist. Each item can be completed without leaving the app.</summary>
    public CheckRow[] Checklist(bool demo)
    {
        bool tray = s.Demo || s.AgentOnline;
        return
        [
            new("service", !demo, T("서비스"), demo ? T("모의 엔진으로 실행 중입니다. 실제 예약에는 Windows 서비스 설치가 필요합니다.") : T("Windows 서비스에 연결되었습니다."), demo ? T("설치 안내") : ""),
            new("tray", tray, T("트레이"), s.Demo ? T("모의 모드에서는 트레이가 필요하지 않습니다.") : tray ? T("트레이가 사용자 작업을 받을 수 있습니다.") : T("로그인한 사용자 세션에서 트레이를 실행하세요."), tray ? "" : T("트레이 시작")),
            new("access", s.CanEdit, T("권한"), s.CanEdit ? T("예약을 변경할 수 있습니다.") : T("읽기 전용입니다. WinAutoTask Operators 그룹에 추가된 계정으로 로그아웃 후 다시 로그인하세요."), ""),
            new("import", Rules.Length > 0, T("예약 가져오기"), Rules.Length > 0 ? T("예약 {0}건이 있습니다.", Rules.Length) : T("기존 TXT 설정을 가져오거나 새 예약을 만드세요."), Rules.Length > 0 || !s.CanEdit ? "" : T("가져오기"))
        ];
    }
    public RuleRow[] Filter(string text, int filter, bool timeline)
    {
        var rows = timeline ? Upcoming.Select(o => new RuleRow(o.Rule, o.Due, Waiting(o.Rule))) :
            Rules.Select(r => new RuleRow(r, r.Enabled ? Planner.Next(r, Now, TimeZoneInfo.Local).Select(o => (DateTimeOffset?)o.Due).FirstOrDefault() : null,
                Ui.OnOff(r.Enabled)));
        return rows.Where(o => (filter == 0 || o.Rule.Enabled == (filter == 1)) &&
            (o.Rule.Name + " " + o.Rule.Label).Contains(text.Trim(), StringComparison.CurrentCultureIgnoreCase))
            .OrderBy(o => o.Date ?? DateTimeOffset.MaxValue).ToArray();
    }
}
