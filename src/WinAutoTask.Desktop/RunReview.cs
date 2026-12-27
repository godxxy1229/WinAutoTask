using WinAutoTask.Core;
using static WinAutoTask.Core.I18n;

namespace WinAutoTask.Desktop;

// Keep the original reason. An interrupted operation can have effects even when an older tray reported a skip.
internal static class RunReview
{
    internal static bool InterruptedSkip(Entry e) => e is { Demo: false, Status: Outcome.Skipped } &&
        (e.Kind == ActionKind.RestartApp && e.Reason == T(AgentMessages.Cancel) ||
         e.Kind == ActionKind.Keys && e.Reason == T(AgentMessages.Invalid));

    static bool Interrupted(Entry e) => InterruptedSkip(e) || e is { Demo: false, Status: Outcome.Unconfirmed,
        Kind: ActionKind.Keys or ActionKind.Click or ActionKind.RestartApp or ActionKind.CloseApp or ActionKind.Launch or ActionKind.LogOff };

    internal static string Delivery(Entry e)
    {
        if (!Interrupted(e)) return e.Delivery;
        if (e.Reason == T(AgentMessages.RestartCanceled) || e.Reason == T(AgentMessages.RestartIncomplete) ||
            e.Reason == T(AgentMessages.ClosePartial)) return T("일부 실행");
        if (e.Reason == T(AgentMessages.LaunchUnverified) || e.Reason == T(AgentMessages.Exited)) return e.Delivery;
        return T("대상 전달 미확인");
    }

    internal static string Reason(Entry e) => !InterruptedSkip(e) ? e.Reason :
        e.Kind == ActionKind.RestartApp ? T("재실행 승인 취소 · 기존 앱 상태 확인") :
        T("입력 중단 · 전송 범위 미확인") + " · " + e.Reason;

    internal static string Advice(Entry e) => !Interrupted(e) ? "" : e.Kind switch
    {
        ActionKind.Keys or ActionKind.Click => T("원래 창과 처리 내역을 대조하세요. 일부 입력이 반영됐을 수 있으니 같은 작업을 반복하지 마세요."),
        ActionKind.Launch or ActionKind.RestartApp => T("안내 화면과 프로그램 실행 여부를 확인하세요. 실행 중이거나 승인 창이 남아 있으면 다시 시작하지 마세요."),
        ActionKind.CloseApp => T("일부 프로그램만 종료됐을 수 있습니다. 남아 있는 창과 저장하지 않은 작업을 확인하세요."),
        _ => T("다시 요청하기 전에 현재 로그인 상태를 확인하세요.")
    };
}
