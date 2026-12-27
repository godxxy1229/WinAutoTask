using WinAutoTask.Core;
using static WinAutoTask.Core.I18n;

namespace WinAutoTask.Desktop;

/// <summary>What the reviewed result can do. The service also checks the first deadline when it commits.</summary>
internal sealed record EditPreview(string Text, DateTimeOffset? Deadline, bool Expired)
{
    internal bool RecoveryBlocked { get; init; }
    internal bool ReviewRecovery { get; init; }
    internal static string At(DateTimeOffset t) => Ui.Local(t, "yyyy-MM-dd HH:mm:ss");

    internal static string ForecastNote(State state, DateTimeOffset now, Snapshot? basis) =>
        ResumePreview.Uncertain(state, now, basis) ? T("재개 시각 미정 · 지금 재개한다고 가정한 일정입니다. 재개 전에 다시 확인하세요.") :
        state.Paused && state.Until is { } end ? T("{0}에 재개하면 그 시각까지의 예약은 건너뜁니다. 실제 재개가 늦어지면 일정이 달라집니다.", At(end)) :
        T("예약 시각만 비교합니다. 화면이 실제로 켜지는지는 확인할 수 없습니다.");

    internal static string RecoveryText(State state, Schedule rule, DisplayImpact[] changes, DateTimeOffset now, Snapshot? basis)
    {
        var previous = state.Rules.FirstOrDefault(r => r.Id == rule.Id);
        List<string> lines = [];
        if (previous is { Monitor: true } && rule.Monitor && previous.Display != rule.Display)
            lines.Add(T("대상 화면 변경 · {0} → {1}", DisplayImpactText.Target(previous.Display), DisplayImpactText.Target(rule.Display)));
        lines.AddRange(changes.Select(c => c.Describe(TimeZoneInfo.Local)));
        if (lines.Count > 0) lines.Add(ForecastNote(state, now, basis));
        return string.Join("\n", lines);
    }

    internal static string RandomDelay(Schedule rule, DateTimeOffset? due)
    {
        if (!int.TryParse(rule.Value, out int minutes) || minutes is < 1 or > 100000) return T("지연 상한 (분)");
        string range = due is { } at ? At(at.AddSeconds(1)) + " ~ " + At(at.AddSeconds(minutes * 60 - 1))
            : T("예약 시각에서 1초 이상 {0}분 미만 지연", minutes);
        return rule.Warn ? T("경고 시작 범위 · {0}. 경고 후 60초 동안 취소하거나 한 번 연기할 수 있습니다.", range)
            : T("종료 예정 범위 · {0}. 취소 창 없이 실행합니다.", range);
    }

    internal static string ActionText(Schedule r)
    {
        List<string> parts = [r.Label];
        if (r.Value.Length > 0) parts.Add(r.Value);
        if (r.Monitor) parts.Add(DisplayImpactText.Target(r.Display));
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
            var after = ResumePreview.CalendarAfter(view);
            if (result.Enabled && !expired)
            {
                if (!Readiness.Eligible(result, view)) lines.Add(T("복구 후 모니터 예약만 실행"));
                else if (Readiness.Of(result, view) == RunBlock.Screen) lines.Add(T("지정 화면 확인 필요"));
                else if (!result.Calendar) lines.Add(T("조건 충족 시") + " · " + result.When);
                else if (deadline is { } skipped && skipped > from && skipped < ready)
                    lines.Add(StartWaitNotice(view.Now, skipped, Next(result, after, view), ready));
                else if (deadline is { } paused && paused <= from)
                    lines.Add(T("일시 중지로 {0} 실행을 건너뜁니다.", At(paused)) + "\n" +
                        (Next(result, after, view) is { } at ? T("첫 실행 가능 시각 · {0}", At(at)) : T("다음 실행 없음")));
                else lines.Add(Next(result, after, view) is { } next ? T("예상 시각") + " · " + At(next) : T("다음 실행 없음"));
                if (result.Action == ActionKind.RandomShutdown) lines.Add(RandomDelay(result, Next(result, after, view)));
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
        var changes = DisplayRecovery.ForEdit(state, result, view.Now, TimeZoneInfo.Local, view);
        var note = RecoveryText(state, result, changes, view.Now, view);
        if (note.Length > 0) lines.Add(note);
        foreach (var c in changes)
        foreach (var at in new[] { c.Off, c.PreviousOff, c.Before, c.After })
            if (at != null && (deadline == null || at < deadline)) deadline = at;
        return new(string.Join("\n", lines), deadline, expired)
        {
            RecoveryBlocked = changes.Any(c => c.Unverified),
            ReviewRecovery = changes.Any(c => c.Loss || c.Kind is DisplayImpactKind.FirstMoved or DisplayImpactKind.Conditional)
        };
    }
}
