using System.Globalization;
using static WinAutoTask.Core.I18n;
using static WinAutoTask.Windows.RecoveryStage;

namespace WinAutoTask.Windows;

/// <summary>Historical samples only. They do not establish a shared incident or current service state.</summary>
public static class HealthEvidence
{
    internal static string DefaultPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "WinAutoTask", "Data", "health-evidence");

    /// <summary>Localized diagnostic lines, or none when no recent, readable evidence is available.</summary>
    public static string[] Summary(DateTimeOffset now, string? path = null)
    {
        HealthRecord record;
        try { record = HealthRecord.Load(path ?? DefaultPath, now.ToUnixTimeSeconds()); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException
            or ArgumentException or NotSupportedException) { return []; }
        if (record == default) return [];

        List<string> lines = [T("과거 점검 기록 · 서로 다른 장애의 기록이 섞이거나 일부가 빠질 수 있습니다. 현재 상태는 별도로 확인하세요.")];
        if (record.First != default) lines.Add(Failure(record.First, 1));
        if (record.Third != default) lines.Add(Failure(record.Third, 3));
        if (record.Control != default) lines.Add(Control(record.Control));
        if (record.Reply != default)
            lines.Add(Answer(record.Reply, record.Reply.Result == ProbeResult.Reply
                ? T("처음 저장된 응답 · 오류 없음") : T("처음 저장된 응답 · 오류 있음")));
        if (record.Clean != default && record.Clean != record.Reply)
            lines.Add(Answer(record.Clean, T("처음 저장된 오류 없는 응답")));
        return [.. lines];
    }

    static string At(long time) => DateTimeOffset.FromUnixTimeSeconds(time).ToLocalTime()
        .ToString("MM.dd HH:mm:ss", CultureInfo.InvariantCulture);

    static string Times(ProbeSample sample)
    {
        static string Ms(ushort value) => (value == ProbeSample.Limit ? "≥" : "") + value.ToString(CultureInfo.InvariantCulture);
        List<string> times = [T("전체 {0} ms", Ms(sample.Total))];
        if (sample.Connect is { } c) times.Add(T("연결 {0} ms", Ms(c)));
        if (sample.Verify is { } v) times.Add(T("검증 {0} ms", Ms(v)));
        if (sample.Write is { } w) times.Add(T("쓰기 {0} ms", Ms(w)));
        if (sample.Read is { } r) times.Add(T("읽기 {0} ms", Ms(r)));
        return string.Join(", ", times);
    }

    static string Failure(ProbeSample sample, int count)
    {
        string phase = sample.Stage switch
        {
            CallStage.Connect => T("연결 단계"),
            CallStage.Verify => T("검증 단계"),
            CallStage.Write => T("쓰기 단계"),
            CallStage.Read => T("읽기 단계"),
            _ => T("단계 미확인")
        };
        string reason = sample.Result switch
        {
            ProbeResult.Timeout => T("시간 초과"),
            ProbeResult.Closed => T("연결 끊김"),
            ProbeResult.Denied => T("접근 거부 또는 권한 부족"),
            ProbeResult.BadData => T("메시지 형식 오류"),
            ProbeResult.IO => T("입출력 오류"),
            _ => T("원인 미확인")
        };
        return string.Join(" · ", At(sample.At), T("실패 계산값 {0}", count), phase, reason, Times(sample),
            sample.CheckpointError ? T("횟수 저장 오류") : T("횟수 저장 오류 없음"));
    }

    static string Answer(ProbeSample sample, string label) => string.Join(" · ", At(sample.At), label, Times(sample),
        sample.CheckpointError ? T("횟수 삭제 오류") : T("횟수 삭제 오류 없음"));

    static string Control(RecoverySample sample)
    {
        List<string> parts = [At(sample.At)];
        if (sample.Count == 0) parts.Add(T("이전 요청의 시작 시도"));
        else
        {
            parts.Add(sample.Has(Entered) ? T("복구 판단 진입 · 실패 계산값 {0}", sample.Count) : T("복구 판단 미진입"));
            if (!sample.Has(Stop)) parts.Add(T("STOP 호출 미확인"));
            else
            {
                parts.Add(sample.Has(StopReturned) ? T("STOP 정상 반환") :
                    sample.Has(StopRefused) ? T("STOP 호출 예외") : T("STOP 반환 미확인"));
                string confirmation = sample.Has(Confirmed) ? T("중지 확인 기록 저장") :
                    sample.Has(ConfirmationError) ? T("중지 확인 기록 저장 오류") : T("중지 확인 기록 미확인");
                if (sample.Has(StopReturned)) parts.Add(confirmation);
                if (sample.Has(Force)) parts.Add(sample.Has(ForceReturned) ? T("강제 종료 호출 반환") : T("강제 종료 반환 미확인"));
                if (!sample.Has(StopReturned)) parts.Add(confirmation);
                if (sample.Has(Stopped)) parts.Add(T("Windows 서비스 중지 확인"));
            }
        }
        if (sample.Has(Charged)) parts.Add(T("시작 횟수 반영"));
        if (sample.Has(Start))
        {
            parts.Add(T("시작 호출 {0}", At(sample.StartedAt)));
            parts.Add(sample.Has(StartReturned) ? T("시작 호출 반환") : T("시작 반환 미확인"));
            parts.Add(sample.Has(Running) ? T("서비스 실행 확인 {0}", At(sample.RunningAt)) : T("서비스 실행 미확인"));
        }
        return string.Join(" · ", parts);
    }
}
