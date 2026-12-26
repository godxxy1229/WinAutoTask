using System.Globalization;
using System.Text;

namespace WinAutoTask.Core;

public sealed record ImportLine(int Line, string Item, string Category, string Message, Schedule? Rule = null, bool IsPreference = false)
{
    // A valid draft can still have values supplied by the editor defaults instead of the file.
    public bool RequiresReview { get; init; }
}
public sealed record ImportPlan(ImportLine[] Lines, Preferences Settings)
{
    public Schedule[] Rules => Lines.Where(l => l.Rule != null).Select(l => l.Rule!).ToArray();

    // TXT is already overlaid on the current preferences. A format-1 JSON file may
    // omit any setting, even one whose explicit value is the constructor default.
    internal string[]? SettingNames { get; init; }
    public Preferences SettingsFor(Preferences current) => SettingNames is not { } keys ? Settings : new(
        keys.Contains(nameof(Preferences.StartWait)) ? Settings.StartWait : current.StartWait,
        keys.Contains(nameof(Preferences.DoubleClick)) ? Settings.DoubleClick : current.DoubleClick,
        keys.Contains(nameof(Preferences.EarlyNotice)) ? Settings.EarlyNotice : current.EarlyNotice,
        keys.Contains(nameof(Preferences.IgnoreKana)) ? Settings.IgnoreKana : current.IgnoreKana);
}
public static class Migration
{
    public static string Decode(byte[] bytes, bool korean = false)
    {
        if (bytes.Length > 1024 * 1024) throw new InvalidDataException(I18n.T("1 MiB 이하 파일만 가져올 수 있습니다."));
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        Encoding enc = korean ? Encoding.GetEncoding(949, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback) : new UTF8Encoding(false, true);
        using var reader = new StreamReader(new MemoryStream(bytes), enc, true);
        return reader.ReadToEnd().TrimStart('\uFEFF');
    }
    static string Ok => I18n.T("적용 가능");
    static string Review => I18n.T("변환 필요");
    static string Unknown => I18n.T("인식 불가");
    public static ImportPlan Parse(string text, Preferences prefs, DateOnly today)
    {
        List<ImportLine> rows = [];
        Dictionary<string, (string Value, int Index)> options = new(StringComparer.OrdinalIgnoreCase);
        using var reader = new StringReader(text);
        while (reader.ReadLine() is { } raw)
        {
            int i = rows.Count + 1;
            if (i > 5000) throw new InvalidDataException(I18n.T("한 번에 5,000행까지만 읽습니다."));
            string s = raw.Trim();
            if (s.Length == 0) rows.Add(new(i, "", I18n.T("빈 행"), I18n.T("제외")));
            else if (s.Length > 2048) rows.Add(new(i, I18n.T("긴 행"), Unknown, I18n.T("행 길이 초과")));
            else if (s.Length > 2 && char.IsDigit(s[0])) rows.Add(ParseRow(s, i, today));
            else if (s.IndexOf(':') is int sep && sep > 0)
            {
                string k = s[..sep].Trim(), value = s[(sep + 1)..].Trim();
                if (options.TryGetValue(k, out var old)) rows[old.Index] = new(old.Index + 1, k, Review, I18n.T("중복 옵션 · 이전 값 제외"));
                options[k] = (value, i - 1);
                rows.Add(new(i, k, Unknown, I18n.T("정의되지 않은 옵션")));
            }
            else rows.Add(new(i, I18n.T("형식 오류"), Unknown, I18n.T("구분자를 확인하세요.")));
        }
        foreach (var (key, (v, index)) in options)
        {
            string k = key.ToLowerInvariant();
            bool isFlag = bool.TryParse(v, out var flag);
            bool minutes = int.TryParse(v, out int n) && n is >= 1 and <= 525600;
            void Set(string message, string? category = null, Schedule? r = null) => rows[index] = new(index + 1, key, category??Ok, message, r);
            void Preference(string message) => rows[index] = new(index + 1, key, Ok, message, IsPreference: true);
            switch (k)
            {
                case "startwait" when int.TryParse(v, out int wait) && wait is >= 0 and <= 86400: prefs = prefs with { StartWait = wait }; Preference(I18n.T("{0}초 대기",wait)); break;
                case "enablenotifyiconclick" when isFlag: prefs = prefs with { DoubleClick = flag }; Preference(I18n.T("트레이 더블클릭 {0}",v)); break;
                case "showshutdownmessagebefore" when isFlag: prefs = prefs with { EarlyNotice = flag }; Preference(I18n.T("사전 알림 {0}",v)); break;
                case "kanamodedisable" when isFlag: prefs = prefs with { IgnoreKana = flag }; Preference(I18n.T("한영 키 제외 {0}",v)); break;
                case "killprocess" when isFlag: Set(flag ? I18n.T("일괄 강제 종료 제외") : I18n.T("강제 종료 안 함"), flag ? Review : Ok); break;
                case "bootup":
                case "bootuptime":
                case "bootupsleep":
                case "bootuphibernate":
                    Set(I18n.T("전원 종류를 확인한 후 직접 등록"), Review); break;
                case "bootupshutdowntime":
                case "bootuphibernatetime":
                case "bootupsleeptime":
                case "lastinputtime":
                    Set(minutes ? I18n.T("{0}분 · 원본 기준",n) : I18n.T("분 값 오류"), minutes ? Ok : Review); break;
                case "lastinput" or "bootupshutdown" when isFlag:
                    if (!flag) { Set(I18n.T("사용 안 함")); break; }
                    if (!options.TryGetValue(k + "time", out var opt) || !int.TryParse(opt.Value, out int m) || m is < 1 or > 525600)
                    { Set(I18n.T("시간 확인 필요"), Review); break; }
                    var power = new Schedule { Name = k == "lastinput" ? I18n.T("유휴 종료") : I18n.T("부팅 후 종료"), Trigger = k == "lastinput" ? Trigger.Idle : Trigger.AfterBoot, Minutes = m, Action = ActionKind.Shutdown, Start = today };
                    Set(power.When + I18n.T(" · 종료"), Ok, power); break;
                case "monitoroffkeys":
                    if (v == "") { Set(I18n.T("단축키 없음")); break; }
                    var hot = new Schedule { Name = I18n.T("모니터 끄기 단축키"), Trigger = Trigger.Hotkey, Hotkey = v, Start = today };
                    if (Validation.Rule(hot) is { } e) Set(e, Review); else Set(I18n.T("단축키"), Ok, hot); break;
                case "hooktimer": case "customlanguage": Set(I18n.T("신규 앱에서 사용하지 않음"), Review); break;
            }
        }
        return new(rows.ToArray(), prefs);
    }

    private static ImportLine ParseRow(string s, int line, DateOnly today)
    {
        int a = s.IndexOf("//", StringComparison.Ordinal);
        int b = s.IndexOf("//", a + 2, StringComparison.Ordinal);
        int c = s.LastIndexOf("//", StringComparison.Ordinal);
        if (a != 12 || b <= a + 2 || c < b + 2 || !TimeOnly.TryParseExact(s[..a], "HH':'mm':'ss':'fff", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
            return new(line, I18n.T("예약"), Unknown, I18n.T("시각 또는 구분자 오류"));
        string command = s[(a + 2)..b].Trim(), val = s[(b + 2)..c].Trim(), day = s[(c + 2)..].Trim();
        ImportLine Need(string why) => new(line, command, Review, why);
        if (time.Millisecond != 0 || val.Contains("//")) return Need(I18n.T("밀리초 또는 추가 구분자 확인"));
        int mask = 0;
        foreach (var d in day.Split('.', StringSplitOptions.TrimEntries))
        {
            int bit = Array.FindIndex("월요일 화요일 수요일 목요일 금요일 토요일 일요일".Split(' '), x => x == d);
            if (bit < 0) bit = Array.FindIndex("Monday Tuesday Wednesday Thursday Friday Saturday Sunday".Split(' '), x => x.Equals(d, StringComparison.OrdinalIgnoreCase));
            if (bit < 0) return Need(I18n.T("요일 확인 필요"));
            mask |= 1 << bit;
        }
        ActionKind? kind = command.ToLowerInvariant() switch
        {
            "monitor" when val.Equals("On", StringComparison.OrdinalIgnoreCase) => ActionKind.MonitorOn,
            "monitor" when val.Equals("Off", StringComparison.OrdinalIgnoreCase) => ActionKind.MonitorOff,
            "presskey" => ActionKind.Keys,
            "mouseclick" => ActionKind.Click,
            "playwav" => ActionKind.Sound,
            "setvolume" => ActionKind.Volume,
            "shutdown" => ActionKind.Shutdown,
            "restart" => ActionKind.Restart,
            "logoff" => ActionKind.LogOff,
            "shutdownrandom" => ActionKind.RandomShutdown,
            "startapp" => ActionKind.Launch,
            "restartapp" => ActionKind.RestartApp,
            "showballoonmsg" => ActionKind.Notice,
            "synctime" => ActionKind.SyncTime,
            _ => null
        };
        if (kind == null) return command.ToLowerInvariant() is "wakeup" or "hibernate" or "terminateapp" or "monitor"
            ? Need(I18n.T("동작 또는 대상 확인 필요")) : new(line, command, Unknown, I18n.T("알 수 없는 명령"));
        bool elevated = false;
        if (kind is ActionKind.Launch or ActionKind.RestartApp)
        {
            int pos = val.LastIndexOf(':');
            if (pos > 1 && bool.TryParse(val[(pos + 1)..], out elevated)) val = val[..pos];
            else if (kind == ActionKind.RestartApp) return Need(I18n.T("권한 설정 확인"));
        }
        else if (kind is ActionKind.MonitorOn or ActionKind.MonitorOff) val = "";
        else if (kind is ActionKind.Shutdown or ActionKind.Restart or ActionKind.LogOff or ActionKind.SyncTime)
        {
            if (val != "-") return Need(I18n.T("예상하지 못한 값"));
            val = "";
        }
        var rule = new Schedule { Start = today, Time = time, Days = mask, Name = Korean.ActionName(kind.Value), Action = kind.Value, Value = val, Elevated = elevated };
        if (Validation.Rule(rule) is { } error) return Need(error);
        return new(line, command, Ok, $"{rule.When} · {rule.Label}" + (elevated ? I18n.T(" · 승격") : ""), rule);
    }
}
