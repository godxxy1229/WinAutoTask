using System.Collections.Frozen;

namespace WinAutoTask.Core;

// Result reasons the tray agent may report. The service stores each reason by its stable code, so released
// texts and codes never change. A new reason needs a new code here and an English resource.
public static class AgentMessages
{
    public const string Panel = "화면 전원 요청 전달 · 실제 상태 미확인", Cancel = "사용자가 취소함", Pause = "중지 또는 세션 전환",
        Fail = "사용자 작업 실패", Done = "작업 완료", Notification = "알림 전달됨", Missing = "대상을 찾지 못함", Busy = "입력 작업 충돌",
        Permission = "접근 거부 또는 권한 부족", Timeout = "시간 초과 · 결과 미확인", Submitted = "시스템 요청 전달됨", Invalid = "대상 또는 입력 조건 변경";
    // 0.2.0-beta.8. Notification stays readable for history written by earlier agents.
    public const string NoticeShown = "알림 표시됨", NoticeQueued = "알림 요청 전달 · 표시 미확인", NoticeFailed = "알림 표시 실패",
        NoAudio = "오디오 출력 사용 불가", SoundOff = "음소거 또는 볼륨 0 상태로 재생", VolumeMuted = "볼륨 적용됨 · 음소거 유지",
        VolumeUnconfirmed = "볼륨 적용 미확인", Running = "실행 중 확인", Exited = "실행 후 곧 종료됨", ExitError = "실행 후 곧 오류로 종료",
        LaunchUnverified = "실행 요청 전달 · 상태 미확인", KeepDisplay = "사용 중이거나 입력 상태를 확인할 수 없어 화면 끄기 생략";
    // 0.2.0-beta.9. A schedule for one screen is held, never widened to every screen.
    public const string ScreenApproval = "지정 화면 승인 필요 · 실행 보류", ScreenMissing = "지정 화면을 확인할 수 없어 실행 보류",
        ScreenNoReply = "지정 화면이 전원 명령에 응답하지 않음";
    // After 0.2.0-beta.14. Earlier versions clicked another pixel for this coordinate, so an operator has to confirm it first.
    public const string ClickScale = "배율이 다른 화면의 클릭 좌표 확인 필요 · 실행 보류";
    // 0.2.0-beta.17. Panel means that Windows took the request and only the panel is unknown. These say that the request itself
    // failed, timed out or reached some screens only, or that the approved set of screens is no longer the connected one.
    public const string PanelTimeout = "화면 전원 요청 시간 초과 · 실제 상태 미확인", PanelFailed = "화면 전원 요청 실패 · Windows API 오류",
        PanelPartial = "일부 화면만 전원 명령 수락 · 실제 상태 미확인", ScreensNoReply = "화면이 전원 명령에 응답하지 않음",
        LayoutChanged = "화면 구성이 승인 때와 달라 실행 보류";
    public const string DeliveryUnknown = "작업 중단 · 대상 전달 미확인", InputPartial = "입력 중단 · 전송 범위 미확인 · 처리 내역 확인 필요",
        ClosePartial = "종료 요청 중단 · 대상 프로그램 상태 확인 필요", RestartIncomplete = "기존 앱 종료 확인 · 재실행 여부 확인 필요",
        RestartCanceled = "기존 앱 종료 확인 · 재실행 승인 취소";

    // Stable storage code for every agent reason. Reasons in I18n.cs starts from this table.
    public static readonly FrozenDictionary<string, string> Codes = new Dictionary<string, string>
    {
        ["panel"] = Panel, ["cancel"] = Cancel, ["paused"] = Pause, ["failure"] = Fail, ["done"] = Done, ["notice"] = Notification,
        ["missing"] = Missing, ["busy"] = Busy, ["permission"] = Permission, ["timeout"] = Timeout, ["submitted"] = Submitted, ["target"] = Invalid,
        ["notice_shown"] = NoticeShown, ["notice_queued"] = NoticeQueued, ["notice_failed"] = NoticeFailed, ["no_audio"] = NoAudio,
        ["sound_off"] = SoundOff, ["volume_muted"] = VolumeMuted, ["volume_unconfirmed"] = VolumeUnconfirmed,
        ["running"] = Running, ["exited"] = Exited, ["exit_error"] = ExitError, ["launch_unverified"] = LaunchUnverified,
        ["keep_display"] = KeepDisplay, ["screen_approval"] = ScreenApproval, ["screen_missing"] = ScreenMissing,
        ["screen_no_reply"] = ScreenNoReply, ["click_scale"] = ClickScale,
        ["panel_timeout"] = PanelTimeout, ["panel_failed"] = PanelFailed, ["panel_partial"] = PanelPartial,
        ["screens_no_reply"] = ScreensNoReply, ["layout_changed"] = LayoutChanged,
        ["delivery_unknown"] = DeliveryUnknown, ["input_partial"] = InputPartial, ["close_partial"] = ClosePartial,
        ["restart_incomplete"] = RestartIncomplete, ["restart_canceled"] = RestartCanceled
    }.ToFrozenDictionary(StringComparer.Ordinal);
    // The service accepts only these texts from a Report.
    public static readonly FrozenSet<string> All = Codes.Values.ToFrozenSet(StringComparer.Ordinal);

    // Read-back tolerance in percentage points. Devices with coarse hardware steps round the requested level.
    public const int VolumeTolerance = 5;

    // LASTINPUTINFO is a wrapping 32-bit tick. Compare elapsed times over a short
    // interval, never signed absolute ticks (including after 49.7 days of uptime).
    public static bool IdleSince(long now, long boundary, uint lastInput)
    {
        long idle = Planner.IdleDelta(unchecked((uint)now), lastInput);
        return boundary >= 0 && now >= boundary && idle <= now && idle >= now - boundary;
    }

    // Result of the power request that is broadcast to every window. returned is false when SendMessageTimeout gave 0.
    // A returned call proves nothing about the panel. After a timeout some windows may already have acted on the request,
    // so it is unconfirmed as well. Any other error, including an unexplained 0, is a failure. No outcome is sent again.
    public const int TimeoutError = 1460;
    public static Result Power(bool returned, int error) =>
        returned ? Result.Unknown(Panel) : error == TimeoutError ? Result.Unknown(PanelTimeout) : Result.Fail(PanelFailed);

    // Accepted means Windows took the request. Shown means the shell reported the banner on screen.
    // Focus assist, a full-screen app or a newer notification leave the request accepted but not shown.
    public static Result Notice(bool accepted, bool shown) =>
        !accepted ? Result.Fail(NoticeFailed) : shown ? Result.Ok(NoticeShown) : Result.Unknown(NoticeQueued);

    // The level is applied and mute is left as the user set it. A different read-back means the device or another program overrode it.
    public static Result Volume(int percent, AudioLevel? after) => after switch
    {
        null => Result.Fail(NoAudio),
        { } a when !float.IsFinite(a.Volume) || Math.Abs(a.Volume * 100 - percent) > VolumeTolerance => Result.Unknown(VolumeUnconfirmed),
        { Muted: true } when percent > 0 => Result.Ok(VolumeMuted),
        _ => Result.Ok(Done)
    };

    // The WAV still plays on a silent output. History shows that nobody could hear it, and mute is never changed.
    public static Result Sound(AudioLevel? before) => before switch
    {
        null => Result.Fail(NoAudio),
        { Silent: true } => Result.Unknown(SoundOff),
        _ => Result.Ok(Done)
    };

    // Only a process still running after the short watch counts as success. A quick exit may be a hand-off to another
    // instance, a short tool or a silent failure, so exit code 0 stays unconfirmed. A nonzero code is a failure.
    // exited is null when the agent could not watch the process, for example no handle, no wait access or no time left.
    public static Result Launch(bool? exited, int? exitCode) => exited switch
    {
        false => Result.Ok(Running),
        true when exitCode is { } code && code != 0 => Result.Fail(ExitError),
        true => Result.Unknown(Exited),
        null => Result.Unknown(LaunchUnverified)
    };
}

// Default output endpoint state. Volume is the 0 to 1 scalar shown by the Windows volume slider.
public readonly record struct AudioLevel(float Volume, bool Muted)
{
    public bool Silent => Muted || !(Volume >= 0.005f);
}
