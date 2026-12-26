using WinAutoTask.Core;
using static WinAutoTask.Core.I18n;

namespace WinAutoTask.Desktop;

/// <summary>What the reviewed result can do. The service also checks the first deadline when it commits.</summary>
internal sealed record EditPreview(string Text, DateTimeOffset? Deadline, bool Expired)
{
    internal static string At(DateTimeOffset t) => Ui.Local(t, "yyyy-MM-dd HH:mm:ss");

    internal static string ActionText(Schedule r)
    {
        List<string> parts = [r.Label];
        if (r.Value.Length > 0) parts.Add(r.Value);
        if (r.Monitor) parts.Add(r.Display ?? T("모든 화면 (기본)"));
        if (r.Power) parts.Add(r.Warn ? T("실행 전 확인") : T("확인 없이 실행"));
        if (r.Elevated) parts.Add(T("관리자 권한"));
        if (r.Force) parts.Add(T("강제 종료 허용"));
        if (r.Action == ActionKind.Click) parts.Add(r.PhysicalClick ? T("실제 픽셀 확인됨") : T("실제 픽셀 확인 필요"));
        return string.Join(" · ", parts);
    }

    internal static DateTimeOffset? Next(Schedule rule, DateTimeOffset after, Snapshot? basis = null) =>
        rule.Enabled && rule.Calendar ? Planner.Available(basis, rule, after, TimeZoneInfo.Local).Select(o => (DateTimeOffset?)o.Due).FirstOrDefault() : null;

    // Enable preserves the order of the profile. Only a newly activated calendar run can
    // expire this decision. Use the same instant for planning and finding the first slot.
    internal static Request EnableRequest(State state, EnablePlan plan, DateTimeOffset now, Snapshot? basis = null)
    {
        DateTimeOffset? deadline = null;
        for (int i = 0; i < plan.Rules.Length; i++)
            if (!state.Rules[i].Enabled && Next(plan.Rules[i], now, basis) is { } due && (deadline == null || due < deadline))
                deadline = due;
        return new(Operation.Save) { Rules = plan.Rules, Version = state.Version, Until = deadline };
    }

    internal static bool NoRun(Schedule rule, DateTimeOffset now, Snapshot? basis = null) =>
        rule.Calendar && !Planner.Available(basis, rule, now, TimeZoneInfo.Local).Any();

    internal static bool SkipHidesLastRun(Schedule rule, DateTimeOffset now, Snapshot? basis = null) =>
        rule.SkipUntil > now && NoRun(rule, now, basis) &&
        Planner.Available(basis, rule with { SkipUntil = null }, now, TimeZoneInfo.Local).Any();

    internal static string StartWaitNotice(DateTimeOffset now, DateTimeOffset skipped, DateTimeOffset? next, DateTimeOffset ready)
    {
        // Schedules use whole seconds. Never suggest the rounded-down second before startup completes.
        long fraction = ready.Ticks % TimeSpan.TicksPerSecond;
        if (fraction != 0) ready = ready.AddTicks(TimeSpan.TicksPerSecond - fraction);
        return T("시작 대기로 {0} 실행을 건너뜁니다.", DateText.Upcoming(skipped, now)) + "\n" +
            (next is { } due ? T("첫 실행 가능 시각 · {0}", DateText.Upcoming(due, now)) :
                T("다음 실행 없음") + " · " + T("시작 대기 종료 {0}", DateText.Upcoming(ready, now)));
    }

    internal bool StillCurrent(Snapshot reviewed, Snapshot fresh, Schedule result, bool timing) =>
        reviewed.Data.Version == fresh.Data.Version && EditDrafts.SameBasis(reviewed, fresh) &&
        reviewed.Data.Paused == fresh.Data.Paused && reviewed.Data.Until == fresh.Data.Until &&
        this == Create(fresh, result, timing);

    internal static EditPreview Create(Snapshot view, Schedule result, bool timing)
    {
        var state = view.Data;
        var dashboard = new Dashboard(view);
        var deadline = Next(result, view.Now, view);
        bool expired = result.Enabled && result.Calendar && deadline == null;
        List<string> lines = [];
        if (state.Paused)
        {
            lines.Add(dashboard.Timed ? dashboard.ResumeLabel : dashboard.HoldLabel is { Length: > 0 } hold ? hold :
                state.Until is { } end ? T("중지 중 · {0}까지", At(end)) : T("자동화가 일시 중지되어 있습니다."));
            if (state.Until > view.Now && (deadline == null || state.Until < deadline)) deadline = state.Until;
        }
        if (!result.Enabled) lines.Add(T("예약이 꺼져 있어 실행되지 않습니다."));
        if (expired) lines.Add(T("미래의 시각을 선택하세요."));
        if (view.ClockHold) lines.Add(T("시각 변경으로 실행 차단 중"));
        else if (!state.Paused || dashboard.Timed)
        {
            var from = dashboard.Timed ? state.Until!.Value : view.Now;
            var ready = view.Started.AddSeconds(state.Settings.StartWait);
            var after = ResumePreview.After(from, ready);
            if (result.Enabled && !expired)
            {
                if (!Readiness.Eligible(result, view)) lines.Add(T("복구 후 모니터 예약만 실행"));
                else if (Readiness.Of(result, view) == RunBlock.Screen) lines.Add(T("지정 화면 확인 필요"));
                else if (!result.Calendar) lines.Add(T("조건 충족 시") + " · " + result.When);
                else if (deadline is { } skipped && skipped > from && skipped < ready)
                    lines.Add(StartWaitNotice(view.Now, skipped, Next(result, after, view), ready));
                else lines.Add(Next(result, after, view) is { } next ? T("예상 시각") + " · " + At(next) : T("다음 실행 없음"));
            }
            if (timing)
            {
                var rules = EditMerge.Replace(state, result).Where(r => Readiness.Eligible(r, view) && Readiness.Of(r, view) != RunBlock.Screen);
                var preview = ResumePreview.Create(rules, from, TimeZoneInfo.Local, ready, view);
                if (preview.First is { } first)
                {
                    lines.Add(T("다음 {0}  {1}", At(first.Due), first.Rule.Name + " · " + first.Rule.Label));
                    if (deadline == null || first.Due < deadline) deadline = first.Due;
                }
                else lines.Add(T("시각이 정해진 다음 실행이 없습니다."));
                if (preview.Power.Length > 0) lines.Add(T("10분 안의 전원 작업 {0}건", preview.Power.Length) + " · " +
                    string.Join(", ", preview.Power.Take(3).Select(o => At(o.Due) + " " + o.Rule.Label)));
                if (preview.Conditional > 0) lines.Add(T("조건 예약 {0}건은 조건이 충족되면 실행되므로 시각을 미리 표시하지 않습니다.", preview.Conditional));
            }
        }
        return new(string.Join("\n", lines), deadline, expired);
    }
}
