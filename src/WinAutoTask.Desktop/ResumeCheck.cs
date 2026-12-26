using System.Windows;
using System.Windows.Controls;
using WinAutoTask.Core;
using static WinAutoTask.Core.I18n;
namespace WinAutoTask.Desktop;

/// <summary>
/// Direct resume from the header, the Home card or the tray. The confirmation shows the first run after resuming and,
/// separately, any power action due within ten minutes. After the user confirms, the service is read again. If the
/// settings version or the preview changed while the dialog was open, the preview is recalculated and shown again.
/// Cancel has focus first. Nothing runs from the preview.
/// </summary>
public partial class MainWindow
{
    internal static ResumePreview PreviewOf(Snapshot view) => ResumePreview.Of(view, TimeZoneInfo.Local);

    internal static string ResumeMessage(Snapshot view, ResumePreview preview, bool recalculated)
    {
        int on = view.Data.Rules.Count(r => r.Enabled);
        string When(Occurrence o) => DateText.Upcoming(o.Due, view.Now);
        static string Name(Schedule r) => r.Label + (r.Name.Trim() == r.Label ? "" : " · " + r.Name);
        static string What(Occurrence o) => Name(o.Rule);
        List<string> lines = [];
        if (recalculated) lines.Add(T("확인하는 동안 시각이나 설정이 바뀌어 다시 계산했습니다.") + "\n");
        if (on == 0)
        {
            lines.Add(T("켜진 예약이 없으므로 재개해도 지금 실행되는 작업은 없습니다.\n나중에 켠 예약은 켠 시점부터 적용됩니다."));
            return string.Join("\n", lines);
        }
        lines.Add(T("켜진 예약 {0}건의 실행을 다시 허용합니다.\n지나간 예약은 실행하지 않습니다.", on));
        if (preview.Incomplete)
            lines.Add(T("이전 실행 기록이 많아 일부 예약의 다음 시각과 전원 작업을 확인할 수 없습니다."));
        lines.Add("");
        lines.Add(preview.First is { } first ? T("다음 {0}  {1}", When(first), What(first)) : T("시각이 정해진 다음 실행이 없습니다."));
        if (preview.First is { Rule.Action: ActionKind.MonitorOff } off)
        {
            var plan = preview.DisplayOns.FirstOrDefault(d => d.Rule.Id == off.Rule.Id).Plan;
            if (plan.Automatic != null) lines.Add(DateText.DisplayOn(plan, view.Now));
        }
        if (preview.Power.Length > 0)
        {
            lines.Add("");
            lines.Add(T("10분 안의 전원 작업 {0}건", preview.Power.Length));
            lines.AddRange(preview.Power.Take(5).Select(o => "·  " + T("{0} {1} 예정", When(o), What(o))));
            if (preview.Power.Length > 5) lines.Add(T("외 {0}건", preview.Power.Length - 5));
        }
        if (preview.Conditional > 0) lines.Add(T("조건 예약 {0}건은 조건이 충족되면 실행되므로 시각을 미리 표시하지 않습니다.", preview.Conditional));
        // Only what needs attention is listed. A missing approval and a locked PC are separate reasons with separate remedies.
        void Note(string title, Schedule[] rules)
        {
            if (rules.Length == 0) return;
            lines.Add("");
            lines.Add(title);
            lines.AddRange(rules.Take(3).Select(r => "·  " + Name(r)));
            if (rules.Length > 3) lines.Add(T("외 {0}건", rules.Length - 3));
        }
        Note(T("지정 화면을 승인하지 않아 실행하지 않을 예약 {0}건", preview.Held.Length), preview.Held);
        Note(T("PC가 잠겨 있으면 건너뛸 예약 {0}건", preview.SkippedWhileLocked.Length), preview.SkippedWhileLocked);
        var missing = preview.DisplayOns.Where(d => d.Plan.Automatic == null).ToArray();
        if (missing.Length > 0)
        {
            lines.Add("");
            lines.Add(T("화면을 끈 뒤 켜기 시각이 정해지지 않은 예약 {0}건", missing.Length));
            lines.AddRange(missing.Take(3).Select(d => "·  " + Name(d.Rule) + " · " + DateText.DisplayOn(d.Plan, view.Now)));
            if (missing.Length > 3) lines.Add(T("외 {0}건", missing.Length - 3));
        }
        return string.Join("\n", lines);
    }

    bool previewingResume;
    async Task ResumeWithPreview(bool leavingMonitorOnly = false)
    {
        if (previewingResume) return;
        previewingResume = true;
        try
        {
            // Another operator can edit a schedule between polls, even while it stays paused.
            await Refresh();
            if (CanRefresh && CanEdit && model is { } view &&
                (leavingMonitorOnly ? view.Diagnostics?.Mode == "MonitorOnly" : view.Data.Paused))
                await ConfirmResume(view);
        }
        finally { previewingResume = false; }
    }

    async Task ConfirmResume(Snapshot view)
    {
        for (int round = 0; round < 3; round++)
        {
            var preview = PreviewOf(view);
            bool risky = view.Data.Rules.Any(r => r.Enabled);
            var message = ResumeMessage(view, preview, round > 0) + (risky ? LegacyWarning : "");
            string? summary = FluentDialog.ResumeSummary(preview);
            if (view.Diagnostics?.Mode == "MonitorOnly")
            {
                var ok = new CheckBox { Content = new TextBlock
                    { Text = T("원인을 확인했으며 모든 켜진 예약의 실행을 다시 허용합니다."), TextWrapping = TextWrapping.Wrap } };
                if (!Dialogs.Confirm(this, T("정상 실행으로 복귀"), message, ok, T("복귀"), summary: summary)) return;
            }
            else if (!Dialogs.Confirm(this, T("자동화 재개"), message, null, T("재개"), 480,
                risky ? DialogTone.Warning : DialogTone.Info, summary: summary)) return;
            if (!CanEdit) return;
            await Refresh();
            if (!CanRefresh || !CanEdit || model is not { } fresh ||
                !fresh.Data.Paused && fresh.Diagnostics?.Mode != "MonitorOnly") return;
            bool SameReview(Snapshot latest) =>
                latest.Data.Version == view.Data.Version && latest.Diagnostics?.Mode == view.Diagnostics?.Mode &&
                latest.Data.Paused == view.Data.Paused && latest.Started == view.Started &&
                (preview.ValidUntil == null || latest.Now < preview.ValidUntil) && PreviewOf(latest).Same(preview);
            if (SameReview(fresh))
            {
                // A queued display read can finish while Change waits to submit.
                // Compare inside the serialized write path, not just after Refresh.
                bool stale = false;
                await Change(new(Operation.Resume) { Version = fresh.Data.Version, Until = preview.ValidUntil },
                    stillReviewed: latest =>
                    {
                        stale = !SameReview(latest);
                        return !stale;
                    });
                if (!stale || !CanRefresh || !CanEdit || model is not { } current ||
                    !current.Data.Paused && current.Diagnostics?.Mode != "MonitorOnly") return;
                fresh = current;
            }
            view = fresh;
        }
        Info(T("설정이 계속 바뀌고 있습니다. 잠시 후 다시 시도하세요."));
    }
}
