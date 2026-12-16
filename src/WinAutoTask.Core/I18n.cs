using System.Globalization;
using System.Resources;

namespace WinAutoTask.Core;

// Only the user-facing processes call Refresh. The service uses stable codes and invariant source labels.
public static class I18n
{
    static readonly bool KoreanByDefault = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName=="ko";
    static readonly ResourceManager English = new("WinAutoTask.Core.English", typeof(I18n).Assembly);
    static readonly string SettingsFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"WinAutoTask","language");
    public static string Language { get; private set; } = "auto";
    public static bool IsKorean { get; private set; } = true;
    public static void Refresh()
    {
        var lang=Environment.GetEnvironmentVariable("WAT_TEST_LANGUAGE");
        if(lang is not ("ko" or "en"))
        {
            try{lang=File.Exists(SettingsFile)?File.ReadAllText(SettingsFile).Trim():"auto";}
            catch(IOException){return;}
            catch(UnauthorizedAccessException){return;}
        }
        Language=lang is "ko" or "en"?lang:"auto";
        IsKorean=Language=="ko" || Language=="auto" && KoreanByDefault;
        CultureInfo.DefaultThreadCurrentUICulture=CultureInfo.CurrentUICulture=CultureInfo.GetCultureInfo(IsKorean?"ko-KR":"en-US");
    }
    public static void SetLanguage(string value)
    {
        if(value is not ("ko" or "en" or "auto"))throw new ArgumentOutOfRangeException(nameof(value));
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsFile)!);
        var temp=SettingsFile+"."+Guid.NewGuid().ToString("N")+".tmp";
        try{File.WriteAllText(temp,value);File.Move(temp,SettingsFile,true);}
        finally{File.Delete(temp);}
        Refresh();
    }
    public static string T(string korean, params object?[] args)
    {
        string format=IsKorean?korean:English.GetString(korean,CultureInfo.InvariantCulture)??korean;
        return args.Length==0?format:string.Format(CultureInfo.CurrentCulture,format,args);
    }
    public static string Text(string raw)
    {
        raw=Reasons.Decode(raw);
        if(IsKorean)return raw;
        const string verification = "Windows 예약 대조 실패 · 코드 ";
        if(raw.StartsWith(verification,StringComparison.Ordinal))return T("Windows 예약 대조 실패 · 코드 ")+raw[verification.Length..];
        int split=raw.IndexOf(" · ",StringComparison.Ordinal);
        if(split>0 && raw[..split] is "등록 실패" or "등록 확인 필요" or "소유권 불일치" or "활성 작업 남음" or "해제 실패")
            return T(raw[..split])+raw[split..];
        if(raw.StartsWith("시스템 도구 오류 ",StringComparison.Ordinal))return T("시스템 도구 오류")+raw[9..];
        if(raw.StartsWith('‘') && raw.Contains("’ 예약이 같은 대상"))return T("‘{0}’ 예약이 같은 대상의 다른 예약과 겹칩니다.",raw[1..raw.LastIndexOf('’')]);
        return T(raw);
    }
    public static Response Localized(this Response response)
    {
        var v=response.View;
        return response with {
            Error=response.Error is {} error?Text(error):null,
            View=v==null?null:v with{
                Issues=v.Issues.Select(Text).ToArray(),
                AgentError=v.AgentError is {} msg?Text(msg):null,
                History=v.History.Select(e=>e with{Reason=Text(e.Reason)}).ToArray(),
                Diagnostics=v.Diagnostics is {} d?d with{Detail=Text(d.Detail)}:null,
                Data=v.CanEdit?v.Data:v.Data with{Rules=v.Data.Rules.Select(r=>r with{Name=r.Label}).ToArray()}
            }
        };
    }
}

// Stable on-disk identifiers. Old 0.1 text entries remain readable.
public static class Reasons
{
    static readonly Dictionary<string,string> labels=new()
    {
        ["panel"]=AgentMessages.Panel,["cancel"]=AgentMessages.Cancel,["paused"]=AgentMessages.Pause,
        ["failure"]=AgentMessages.Fail,["done"]=AgentMessages.Done,["notice"]=AgentMessages.Notification,
        ["missing"]=AgentMessages.Missing,["busy"]=AgentMessages.Busy,["permission"]=AgentMessages.Permission,
        ["timeout"]=AgentMessages.Timeout,["submitted"]=AgentMessages.Submitted,["target"]=AgentMessages.Invalid,
        ["interrupted"]="중단 후 결과 미확인",["service_gap"]="서비스 중단 중 지나감",["clock_unknown"]="시각 변경 · 결과 미확인",
        ["clock_cancel"]="시각 변경으로 취소",["edit_elapsed"]="중지 또는 설정 변경 중 경과",["changed"]="설정 변경 또는 대기",
        ["paused_change"]="변경 또는 중지됨",["clock_gap"]="서비스 또는 시계 공백",["resumed_late"]="복귀 후 만료",
        ["pause_all"]="전체 일시 중지",["late"]="실행 시각 경과",["startup"]="시작 대기 중",["conflict"]="동시 예약 충돌",
        ["simulated"]="모의 실행 · 장치 제어 없음",["wake"]="깨우기 예약 도달 · 물리 상태 미확인",["executor"]="실행기 오류",
        ["device_timeout"]="장치 응답 제한 시간 초과",["cancel_pending"]="취소 요청 · 완료 여부 미확인",["expired"]="경고 확인 만료",
        ["no_reply"]="트레이 응답 없음",["idle_change"]="중지 또는 유휴 조건 변경",["no_session"]="응답 가능한 콘솔 세션 없음",
        ["unverified"]="무인 모니터 제어 미검증",["clock_gap_cancel"]="시각 변경 또는 복귀로 취소",["power_invalid"]="전원 확인 무효",
        ["received"]="실행 결과 수신",["sleep"]="절전 API 응답",["denied"]="전원 요청 거부",["unsupported"]="지원하지 않는 시스템 동작",
        ["tool_error"]="시스템 도구 실행 실패",["system_timeout"]="시스템 응답 없음",["power_sent"]="전원 요청 전달",
        ["time_sync"]="시간 서비스 응답",["limited"]="복구 후 모니터 예약만 실행",["saturated"]="동시 실행 한도"
    };
    static readonly Dictionary<string,string> ids=labels.ToDictionary(p=>p.Value,p=>p.Key);
    public static string Encode(string text)=>ids.TryGetValue(text,out var id)?id:
        text.StartsWith("시스템 도구 오류 ",StringComparison.Ordinal)?"tool:"+text.Split(' ')[^1]:"received";
    public static string Decode(string text)=>text.StartsWith("tool:",StringComparison.Ordinal)?"시스템 도구 오류 "+text[5..]:labels.GetValueOrDefault(text,text);
}
