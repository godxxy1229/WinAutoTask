using WinAutoTask.Core;
using static WinAutoTask.Core.I18n;

namespace WinAutoTask.Desktop;

/// <summary>How one pause request ended. NotSent means it cannot have reached the service. Unknown means it may have.</summary>
internal enum PauseDelivery { Accepted, Refused, NotSent, Unknown }
internal sealed record PauseReply(PauseDelivery Delivery, string Error = "");

internal enum PauseStep { Sending, Checking, Done, NotDone, Unknown }

/// <summary>
/// What can be said about a pause request. The state read afterwards decides, because the service can hold automation and
/// still answer with an error. Accepted and fully checked are separate steps, and no text claims that a delivered action was cancelled.
/// </summary>
internal sealed record PauseReport(PauseStep Step, string Text)
{
    internal bool InPlace => Step is PauseStep.Checking or PauseStep.Done;
    internal bool CanRetry => Step is PauseStep.NotDone or PauseStep.Unknown;
    internal static PauseReport Sending => new(PauseStep.Sending, T("중지 요청을 보내고 있습니다. 아직 중지가 확인되지 않았습니다."));

    /// <param name="view">A state read after the request ended, or null while the service cannot be read.</param>
    /// <param name="until">The requested end. Null asks for a pause until someone resumes.</param>
    internal static PauseReport Of(PauseReply reply, Snapshot? view, DateTimeOffset? until = null)
    {
        string reason = reply.Error.Length > 0 ? " " + reply.Error : "";
        if (view == null) return new(PauseStep.Unknown, reply.Delivery switch
        {
            PauseDelivery.Accepted => T("중지 요청은 접수됐지만 연결이 끊겨 지금은 중지 여부를 확인할 수 없습니다."),
            PauseDelivery.NotSent => T("중지 요청을 보내지 못했습니다. 중지 여부를 확인할 수 없습니다. 서비스 연결을 확인한 뒤 다시 시도하세요."),
            _ => T("중지 여부를 확인할 수 없습니다. 연결되면 다시 확인합니다.") + reason
        });
        if (Dashboard.MissingData(view)) return new(PauseStep.Unknown, T("중지 여부를 확인할 수 없습니다.") + reason);
        if (!view.Data.Paused) return new(PauseStep.NotDone, reply.Delivery switch
        {
            PauseDelivery.Accepted => T("중지 요청은 접수됐지만 지금은 자동화가 실행 중입니다. 다른 곳에서 재개했을 수 있습니다."),
            PauseDelivery.Refused => T("아직 중지되지 않았습니다.") + reason,
            PauseDelivery.NotSent => T("아직 중지되지 않았습니다.") + " " + T("중지 요청을 보내지 못했습니다. 다시 시도하세요."),
            _ => T("아직 중지되지 않았습니다.") + " " + T("요청 결과를 받지 못했습니다. 상태를 계속 확인합니다.")
        });
        if (view.Data.Until is { } actual && until != null && (actual < until || actual <= view.Now))
            return new(PauseStep.NotDone, T("중지 기간을 바꾸지 못했습니다. 현재 중지 상태를 확인하세요.") + " " +
                Ui.Local(actual, "MM.dd HH:mm") + reason);
        if (view.Data.Until is { } end && until == null)
            return new(PauseStep.NotDone, T("{0}까지만 중지되어 있습니다. 직접 재개할 때까지 중지하려면 다시 요청하세요.", Ui.Local(end, "MM.dd HH:mm")) + reason);
        // A failed backup says nothing about the pause. Every other open point keeps the check open.
        var open = view.Issues.Where(i => !ResumePreview.BackupAdvisory(i)).Distinct().ToArray();
        return open.Length > 0 ? new(PauseStep.Checking, T("중지 요청이 접수됐습니다. 남은 확인 · {0}", string.Join(", ", open))) :
            new(PauseStep.Done, (view.Data.Until is { } due ? T("중지 중 · {0}까지", Ui.Local(due, "MM.dd HH:mm")) :
                T("모두 중지했습니다. 직접 재개할 때까지 예약을 실행하지 않습니다.")) + " " + T("이미 전달된 요청은 취소하지 못할 수 있습니다."));
    }
}

/// <summary>Decides whether the input still fits the state the operator reviewed.</summary>
internal static class EditDrafts
{
    internal static bool RunsSooner(State before, State now) => before.Paused &&
        (!now.Paused || now.Until is { } end && (before.Until == null || end < before.Until));

    /// <summary>
    /// True when only the version or a stricter pause changed. Schedules, settings and approvals are the ones the user saw,
    /// and automation does not run sooner than the user was told.
    /// </summary>
    internal static bool SameBasis(State before, State now) => !RunsSooner(before, now) &&
        before.Settings == now.Settings && before.RecoverMonitor == now.RecoverMonitor &&
        before.VerifiedDisplays.SequenceEqual(now.VerifiedDisplays) && before.Rules.SequenceEqual(now.Rules);

    internal static bool TimingChanged(Snapshot before, Snapshot now) => RunsSooner(before.Data, now.Data) ||
        now.Data is { Paused: true, Until: { } end } && end <= now.Now && end > before.Now;

    internal static bool SameBasis(Snapshot before, Snapshot now) => !TimingChanged(before, now) &&
        before.ClockHold == now.ClockHold && before.Diagnostics?.Mode == now.Diagnostics?.Mode &&
        before.DisplayId == now.DisplayId && (now.Data.Settings.StartWait == 0 || before.Started == now.Started) &&
        SameBasis(before.Data, now.Data);

    /// <summary>True when the schedule is already stored with these values, for example after the answer to a save was lost.</summary>
    internal static bool Stored(Schedule edited, State now) =>
        now.Rules.FirstOrDefault(r => r.Id == edited.Id) is { } saved && saved with { Revision = edited.Revision } == edited;
}
