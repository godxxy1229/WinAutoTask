namespace WinAutoTask.Core;

public static class AgentMessages
{
    public const string Panel = "화면 전원 요청 전달 · 실제 상태 미확인", Cancel = "사용자가 취소함", Pause = "중지 또는 세션 전환",
        Fail = "사용자 작업 실패", Done = "작업 완료", Notification = "알림 전달됨", Missing = "대상을 찾지 못함", Busy = "입력 작업 충돌",
        Permission = "접근 거부 또는 권한 부족", Timeout = "시간 초과 · 결과 미확인", Submitted = "시스템 요청 전달됨", Invalid = "대상 또는 입력 조건 변경";
    public static readonly HashSet<string> All = [Panel, Cancel, Pause, Fail, Done, Notification, Missing, Busy, Permission, Timeout, Submitted, Invalid];
}
