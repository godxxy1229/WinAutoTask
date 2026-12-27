using System.Globalization;
namespace WinAutoTask.Core;

public static class InputKeys
{
    static readonly Dictionary<string, int> Map = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Ctrl"] = 17,
        ["Control"] = 17,
        ["ControlKey"] = 17,
        ["LControlKey"] = 17,
        ["RControlKey"] = 17,
        ["Shift"] = 16,
        ["ShiftKey"] = 16,
        ["LShiftKey"] = 16,
        ["RShiftKey"] = 16,
        ["Alt"] = 18,
        ["Menu"] = 18,
        ["LMenu"] = 18,
        ["RMenu"] = 18,
        ["LWin"] = 91,
        ["RWin"] = 91,
        ["Win"] = 91,
        ["Space"] = 32,
        ["Enter"] = 13,
        ["Return"] = 13,
        ["Tab"] = 9,
        ["Escape"] = 27,
        ["Esc"] = 27,
        ["Back"] = 8,
        ["Delete"] = 46,
        ["End"] = 35,
        ["Home"] = 36,
        ["Left"] = 37,
        ["Up"] = 38,
        ["Right"] = 39,
        ["Down"] = 40,
        ["Insert"] = 45,
        ["PageUp"] = 33,
        ["PageDown"] = 34,
        ["VolumeUp"] = 175,
        ["VolumeDown"] = 174,
        ["VolumeMute"] = 173,
        ["MediaPlayPause"] = 179,
        ["HanjaMode"] = 25,
        ["KanaMode"] = 21,
        ["HangulMode"] = 21
    };
    static InputKeys()
    {
        for (int k = 65; k <= 90; k++) Map[((char)k).ToString()] = k;
        for (int i = 0; i < 10; i++) { Map["D" + i] = Map[i.ToString()] = 48 + i; Map["NumPad" + i] = 96 + i; }
        for (int i = 1; i <= 24; i++) Map["F" + i] = 111 + i;
    }
    public static int[] Chord(string text) => text.Split(['.', '+'], StringSplitOptions.TrimEntries)
        .Select(k => Map.GetValueOrDefault(k)).OrderBy(k => k is 16 or 17 or 18 or 91 ? k : 256).ToArray();
    public static bool Valid(int[] keys) => keys.Length is > 0 and <= 6 && !keys.Contains(0) && keys.Distinct().Count() == keys.Length;
    public static (int[] Keys, int Count, int DelayMs)? Sequence(string text)
    {
        var a = text.Split('/');
        var keys = Chord(a[0]);
        if (!Valid(keys)) return null;
        if (a.Length == 1) return (keys, 1, 0);
        if (a.Length != 3 || !int.TryParse(a[1], out int n) || n is < 1 or > 100 ||
            !decimal.TryParse(a[2], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var seconds)
            || seconds is < 0.1m or > 60 || seconds * (n - 1) > 300) return null;
        return (keys, n, (int)(seconds * 1000));
    }
}
public static class Validation
{
    public static bool LocalFile(string path, string suffix) => path.Length is > 3 and <= 512 && char.IsAsciiLetter(path[0])
        && path[1] == ':' && path[2] == '\\' && !path[2..].Contains(':') && path.IndexOfAny(['*', '?', '"', '<', '>', '|', '/']) < 0
        && path.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) && !path.Split('\\').Any(x => x is "." or "..");

    public static string? Rule(Schedule r) => Rule(r, out _);

    static string? Rule(Schedule r, out DateOnly[] dates)
    {
        dates = [];
        if (r.Enabled && r.RequiresReview) return I18n.T("개별 편집에서 동작을 확인한 후 켜세요.");
        if (r.Id == Guid.Empty || string.IsNullOrWhiteSpace(r.Name) || r.Name.Length > 64 || r.Name.Any(char.IsControl))
            return I18n.T("이름을 1~64자로 입력하세요.");
        if (!Enum.IsDefined(r.Action) || !Enum.IsDefined(r.Trigger) || r.Value == null || r.Hotkey == null ||
            r.Value.Length > 512 || r.Hotkey.Length > 120 || r.Value.Any(char.IsControl) || r.Hotkey.Any(char.IsControl)) return I18n.T("동작 또는 값이 올바르지 않습니다.");
        if (r.Start.Year is < 2000 or > 2099 || r.Time.Ticks % TimeSpan.TicksPerSecond != 0) return I18n.T("2000~2099년의 날짜와 초 단위 시각을 선택하세요.");
        if (!DateRules.TryReadCanonical(r.Dates, out dates) ||
            r.OnlyDates && r.Dates.Length == 0 || !r.Calendar && (r.Dates.Length != 0 || r.SkipUntil != null) ||
            r.SkipUntil is { Year: < 2000 or > 2100 })
            return I18n.T("예외 날짜와 건너뛰기 기간을 확인하세요.");
        if (r.Days is < 1 or > 127 || r.Interval is < 1 or > 3650 || r.Minutes is < 1 or > 525600) return I18n.T("요일, 반복 간격 또는 경과 분을 확인하세요.");
        if (r.Trigger == Trigger.Hotkey)
        {
            var k = InputKeys.Chord(r.Hotkey);
            if (!InputKeys.Valid(k) || k.Length < 2 || k.Count(x => x is not (16 or 17 or 18 or 91)) != 1)
                return I18n.T("Ctrl+Alt+M처럼 보조 키와 일반 키 하나를 지정하세요.");
            if (!r.Monitor) return I18n.T("단축키는 모니터 전원에만 사용할 수 있습니다.");
        }
        if (r.Action == ActionKind.Wake && !r.Calendar) return I18n.T("깨우기는 날짜와 시각이 필요합니다.");
        if (r.Elevated && r.Action is not (ActionKind.Launch or ActionKind.RestartApp)) return I18n.T("이 작업은 승격할 수 없습니다.");
        if (r.Force && r.Action is not (ActionKind.CloseApp or ActionKind.RestartApp)) return I18n.T("종료 대상이 없습니다.");
        if (r.Display != null && (!r.Monitor || !DisplayTargets.Valid(r.Display))) return I18n.T("화면 지정은 모니터 예약에서만 사용할 수 있습니다.");
        if (r.PhysicalClick && r.Action != ActionKind.Click) return I18n.T("동작 또는 값이 올바르지 않습니다.");
        var v = r.Value;
        switch (r.Action)
        {
            case ActionKind.Click:
                var xy = v.Split('.');
                return xy.Length == 2 && int.TryParse(xy[0], out _) && int.TryParse(xy[1], out _) ? null : I18n.T("X.Y 형식의 화면 좌표를 입력하세요.");
            case ActionKind.Volume: return int.TryParse(v, out var vol) && vol is >= 0 and <= 100 ? null : I18n.T("볼륨은 0~100 정수입니다.");
            case ActionKind.Keys: return InputKeys.Sequence(v) == null ? I18n.T("Ctrl.C 또는 Ctrl.C/3/1 형식의 유효한 키와 횟수·초를 입력하세요.") : null;
            case ActionKind.RandomShutdown: return int.TryParse(v, out var n) && n is >= 1 and <= 100000 ? null : I18n.T("지연 상한을 1~100000분으로 지정하세요.");
            case ActionKind.Notice: return string.IsNullOrWhiteSpace(v) ? I18n.T("알림 문구를 입력하세요.") : null;
            case ActionKind.Sound: return LocalFile(v, ".wav") ? null : I18n.T("로컬 WAV 파일을 지정하세요.");
            case ActionKind.Launch:
            case ActionKind.CloseApp:
            case ActionKind.RestartApp:
                return LocalFile(v, ".exe") ? null : I18n.T("로컬 EXE 파일의 전체 경로를 지정하세요.");
            default: return v.Length != 0 ? I18n.T("이 동작은 값이 필요하지 않습니다.") : null;
        }
    }

    // Scoped to one check. Calendar triggers can intersect across trigger types, while
    // idle and boot conditions cannot. All-screen rules must see every named screen.
    internal sealed class Activations(Preferences settings)
    {
        readonly Dictionary<(string Group, Trigger Kind, long At), List<(Schedule Rule, DateOnly[] Dates)>> groups = [];
        readonly HashSet<string> hotkeys = [];

        // Callers supply validated schedules. Only successful candidates take precedence over later ones.
        public string? TryAdd(Schedule rule, DateOnly[]? dates = null, (DateTimeOffset Now, TimeZoneInfo Zone)? future = null,
            Snapshot? basis = null)
        {
            string Conflict() => I18n.T("‘{0}’ 예약이 같은 대상의 다른 예약과 겹칩니다.", rule.Name);
            if (rule.Trigger == Trigger.Hotkey)
            {
                // A key combination is registered once, even for different screens.
                var keys = InputKeys.Chord(rule.Hotkey);
                if (settings.IgnoreKana && keys.Contains(21)) return I18n.T("한영 키 제외 설정을 확인하세요.");
                return hotkeys.Add(string.Join(",", keys)) ? null : Conflict();
            }
            List<(Schedule Rule, DateOnly[] Dates)>? candidates = null;
            if (Planner.ConflictGroup(rule) is { } group)
            {
                var key = (group, rule.Calendar ? Trigger.Weekly : rule.Trigger, rule.Calendar ? rule.Time.Ticks : rule.Minutes);
                if (!groups.TryGetValue(key, out candidates)) groups[key] = candidates = [];
                dates ??= rule.Dates.Length == 0 ? [] : DateRules.Listed(rule.Dates).ToArray();
                foreach (var prior in candidates)
                {
                    if (group == Planner.DisplayGroup && !DisplayTargets.Overlap(prior.Rule.Display, rule.Display)) continue;
                    if (Planner.Overlap(prior.Rule, rule, prior.Dates, dates)) return Conflict();
                }
            }
            if (future is { } at && rule.Calendar && !Planner.Available(basis, rule, at.Now, at.Zone).Any())
                return I18n.T("미래의 시각을 선택하세요.");
            candidates?.Add((rule, dates!));
            return null;
        }
    }

    // Both import modes must agree with the service before presenting the final
    // confirmation. Keep the existing wire JSON limit separate from the 1 MiB file cap.
    public const int RuleJsonLimit = 400_000;

    // Mirror the stored revisions before measuring. The submitted records still carry
    // their original revisions for identity and unchanged-record checks.
    public static Schedule[] WithRevisions(State before, Schedule[] rules)
    {
        var local = before.Rules.ToDictionary(r => r.Id);
        return rules.Select(r =>
        {
            if (local.TryGetValue(r.Id, out var old))
                return old == r ? old : r with { Revision = checked(old.Revision + 1) };
            // A recreated hotkey must not match a registration from before a deletion.
            return r with { Revision = r.Trigger == Trigger.Hotkey ? checked((int)before.Version + 1) : 1 };
        }).ToArray();
    }

    // Reserve the cost of turning every remaining enabled rule off. A revision
    // can grow by one digit and JSON "false" is one character longer than "true".
    // No reserve is deducted from the normal 400,000-character allowance.
    static int OffCost(Schedule[] rules)
    {
        int extra = 0;
        foreach (var rule in rules)
        {
            if (!rule.Enabled) continue;
            extra++;
            if (rule.Revision is 9 or 99 or 999 or 9_999 or 99_999 or 999_999 or 9_999_999 or 99_999_999 or 999_999_999)
                extra++;
        }
        return extra;
    }

    // Compare the caller's original records before revision stamping. This
    // exception cannot be combined with changes to IDs, settings or content.
    static bool OnlyTurningOff(Schedule[] previous, Schedule[] submitted)
    {
        if (previous.Length != submitted.Length) return false;
        bool changed = false;
        for (int i = 0; i < previous.Length; i++)
        {
            var old = previous[i];
            if (old == submitted[i]) continue;
            if (!old.Enabled || submitted[i] != (old with { Enabled = false })) return false;
            changed = true;
        }
        return changed;
    }

    static int Excess(Schedule[] rules, Schedule[]? previous, Schedule[]? disableRequest = null)
    {
        int length = Json.Write(rules).Length;
        if (length <= RuleJsonLimit) return 0;
        if (previous == null) return length - RuleJsonLimit;
        // A format-1 export may have been saved at the limit and then turned
        // off. Reimport into an empty profile gets exactly one character per
        // disabled row. Revisions are generated locally, never copied from JSON.
        if (previous.Length == 0 && length - RuleJsonLimit <= rules.Count(r => !r.Enabled)) return 0;
        if (rules.SequenceEqual(previous) || disableRequest != null && OnlyTurningOff(previous, disableRequest)) return 0;

        // A legacy excess can shrink in steps. Do not let an operator use the
        // space for a new or re-enabled action while still above the limit.
        int oldLength = Json.Write(previous).Length;
        if (length < oldLength && length + OffCost(rules) <= oldLength + OffCost(previous))
        {
            var local = previous.ToDictionary(r => r.Id);
            if (rules.All(r => local.TryGetValue(r.Id, out var old) && (!r.Enabled || old.Enabled))) return 0;
        }
        return length - RuleJsonLimit;
    }

    public static bool Fits(Schedule[] rules) => Excess(rules, null) == 0;
    public static bool Fits(Schedule[] rules, Schedule[] previous) => Excess(rules, previous) == 0;
    public static (Schedule[] Rules, int Excess) PrepareEdit(State before, Schedule[] submitted,
        Preferences settings, Operation operation)
    {
        var stored = WithRevisions(before, submitted);
        var disable = operation == Operation.Save && settings == before.Settings ? submitted : null;
        return (stored, Excess(stored, before.Rules, disable));
    }

    public static string? PreviewError(Schedule[] rules, Preferences settings, State? before = null,
        Operation operation = Operation.Save)
    {
        if (All(rules, settings) is { } error) return error;
        int excess = before == null ? Excess(rules, null) : PrepareEdit(before, rules, settings, operation).Excess;
        if (excess <= 0) return null;
        if (before != null && rules.Any(r => !r.Enabled && before.Rules.Any(old => old.Id == r.Id && old.Enabled)))
            return I18n.T("적용 후 예약 용량이 한도를 {0}자 초과합니다. 예약 끄기를 먼저 저장한 뒤 다른 내용을 변경하세요.", excess);
        return I18n.T("적용 후 예약 용량이 한도를 {0}자 초과합니다. 예약 수나 예외 날짜를 줄이세요.", excess);
    }

    public static string? All(Schedule[] rules, Preferences settings) => All(rules, settings, new(settings));

    internal static string? All(Schedule[] rules, Preferences settings, Activations enabled)
    {
        if (rules.Length > 256 || settings.StartWait is < 0 or > 86400) return I18n.T("예약은 256개, 시작 지연은 86,400초까지 가능합니다.");
        var ids = new HashSet<Guid>();
        foreach (var r in rules)
        {
            if (r == null || !ids.Add(r.Id)) return I18n.T("예약 ID가 중복되거나 비어 있습니다.");
            if (Rule(r, out var dates) is { } error) return error;
            if (r.Enabled && enabled.TryAdd(r, dates) is { } problem) return problem;
        }
        return null;
    }
}
