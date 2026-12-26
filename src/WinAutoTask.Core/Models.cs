using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace WinAutoTask.Core;

public enum Trigger { Weekly, EveryNDays, Once, AfterBoot, Idle, Hotkey }
public enum ActionKind
{
    MonitorOff, MonitorOn, Wake, Sleep, Hibernate, Shutdown, Restart, LogOff, RandomShutdown,
    Launch, CloseApp, RestartApp, Keys, Click, Volume, Sound, Notice, SyncTime
}
public enum Outcome { Success, Failed, Skipped, Unconfirmed }
public enum Operation { Read, Save, Pause, Resume, Reconcile, Settings, Backup, Pulse, Report, Confirm, Health, VerifyDisplay, RevokeDisplay, Restore, AcceptClock, Watch, Replace }
public enum DisplayMode { SignedOut, Locked, Interactive }

public sealed record Schedule
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string Name { get; init; } = "";
    public bool Enabled { get; init; }
    // An incomplete import used editor defaults. Export those values with their review requirement.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool RequiresReview { get; init; }
    public Trigger Trigger { get; init; }
    public DateOnly Start { get; init; } = DateOnly.FromDateTime(DateTime.Today);
    public TimeOnly Time { get; init; } = new(9, 0);
    public int Days { get; init; } = 127;
    public int Interval { get; init; } = 1;
    public int Minutes { get; init; } = 90;
    public string Hotkey { get; init; } = "";
    public ActionKind Action { get; init; }
    public string Value { get; init; } = "";
    public bool Warn { get; init; } = true;
    public bool Elevated { get; init; }
    public bool Force { get; init; }
    public int Revision { get; init; }
    // A canonical value keeps record comparisons stable across JSON round trips.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool OnlyDates { get; init; }
    [JsonIgnore] public string Dates
    {
        get => CalendarDates ?? "";
        init => CalendarDates = value == "" ? null : value ?? throw new JsonException();
    }
    // An ordinary schedule can still be imported by strict format-1 readers.
    [JsonPropertyName("Dates"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CalendarDates { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? SkipUntil { get; init; }
    // Written by the Home delay together with SkipUntil. It holds what to put back and is valid for one revision only.
    // Local to this PC and never exported. See DisplayDelay.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DelayMark? Delay { get; init; }
    // A physical screen ID from DisplayTargets for monitor actions. Null keeps the all-screen command and the format-1 layout.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Display { get; init; }
    // Set only when an operator confirms in the editor that Value is a physical pixel for a click. Local to this PC and never
    // exported. Agents up to 0.2.0-beta.14 read Value in scaled coordinates. They reject a message with this unknown member,
    // so a confirmed click never runs there at another position.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool PhysicalClick { get; init; }
    [JsonIgnore] public bool Calendar => Trigger is Trigger.Weekly or Trigger.EveryNDays or Trigger.Once;
    [JsonIgnore]
    public bool Power => Action is ActionKind.Shutdown or ActionKind.Restart or ActionKind.LogOff
        or ActionKind.Hibernate or ActionKind.Sleep or ActionKind.RandomShutdown;
    [JsonIgnore] public bool Monitor => Action is ActionKind.MonitorOn or ActionKind.MonitorOff;
    [JsonIgnore] public bool NeedsRegistration => Calendar && (Power || Action == ActionKind.Wake);
    [JsonIgnore] public string Label => Korean.ActionName(Action);
    [JsonIgnore]
    public string When => Trigger switch
    {
        Trigger.Weekly => $"{Korean.Week(Days)}  {Time:HH:mm:ss}",
        Trigger.Once => $"{Start:yyyy-MM-dd}  {Time:HH:mm:ss}",
        Trigger.EveryNDays => I18n.T("{0}일마다  {1:HH:mm:ss}",Interval,Time),
        Trigger.AfterBoot => I18n.T("부팅 {0}분 후",Minutes),
        Trigger.Idle => I18n.T("입력 없음 {0}분",Minutes),
        _ => Hotkey.Replace('.', '+')
    };
}

public static class Korean
{
    private static readonly string[] Actions = ["모니터 끄기","모니터 켜기","PC 깨우기","절전","최대 절전","시스템 종료",
        "다시 시작","로그오프","임의 지연 종료","프로그램 실행","프로그램 종료","프로그램 재시작","키 조합 입력","마우스 클릭",
        "볼륨 설정","WAV 재생","알림 표시","시간 동기화"];
    public static string ActionName(ActionKind k) => I18n.T(Enum.IsDefined(k) ? Actions[(int)k] : "알 수 없음");
    public static string TriggerName(Trigger t) => t switch
    {
        Trigger.Weekly => I18n.T("요일별"),
        Trigger.EveryNDays => I18n.T("N일마다"),
        Trigger.Once => I18n.T("한 번"),
        Trigger.AfterBoot => I18n.T("부팅 후"),
        Trigger.Idle => I18n.T("입력 없음"),
        _ => I18n.T("단축키")
    };
    public static string Week(int mask) => mask switch
    {
        127 => I18n.T("매일"),
        31 => I18n.T("평일"),
        96 => I18n.T("주말"),
        _ => string.Join("·", "월화수목금토일".Select((day,i)=>(day,i)).Where(p=>(mask & (1<<p.i))!=0).Select(p=>I18n.T(p.day.ToString())))
    };
    public static string Result(Outcome s) => s switch
    {
        Outcome.Success => I18n.T("성공"),
        Outcome.Failed => I18n.T("실패"),
        Outcome.Skipped => I18n.T("건너뜀"),
        _ => I18n.T("결과 미확인")
    };
}

public sealed record Preferences(int StartWait = 0, bool DoubleClick = false, bool EarlyNotice = false, bool IgnoreKana = true);
public sealed record Configuration(int Format, Preferences Settings, Schedule[] Rules);
public sealed record Entry(DateTimeOffset Due, DateTimeOffset At, Guid Id, ActionKind Kind, Outcome Status, string Reason, bool Sent, bool Demo)
{
    public bool Intentional { get; init; }
    public bool DisplayRecovery { get; init; }
    // Derived text follows the viewing user's locale, never the service account.
    [JsonIgnore] public string Label => Korean.ActionName(Kind);
    [JsonIgnore] public string Result => Intentional ? I18n.T("계획된 건너뜀") : Korean.Result(Status);
    [JsonIgnore] public string AtLocal => At.ToLocalTime().ToString("MM.dd HH:mm:ss");
    [JsonIgnore] public string DueLocal => Due.ToLocalTime().ToString("MM.dd HH:mm:ss");
    [JsonIgnore] public string Delivery => I18n.T(Demo ? "모의 실행" : DisplayRecovery ? "모니터 복구" : Sent ? "요청 전달" : "미전달");
}
public sealed record Session(int Id, bool Locked, long? IdleSeconds, string InputEpoch, string DisplayId, string? HotkeyError = null)
{
    // Milliseconds in the same boot-relative clock as Environment.TickCount64.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public long? IdleSinceTick { get; init; }
}
public sealed record Dispatch(Guid Token, Guid ScheduleId, int Generation, DateTimeOffset Expires, Schedule Rule,
    bool Prompt = false, bool Deferred = false, bool Early = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? NoInputSince = null);
public sealed record Result(Outcome Status, string Reason, bool Sent = false)
{
    public static Result Skip(string reason) => new(Outcome.Skipped, reason);
    public static Result Fail(string reason) => new(Outcome.Failed, reason);
    public static Result Ok(string reason) => new(Outcome.Success, reason, true);
    public static Result Unknown(string reason) => new(Outcome.Unconfirmed, reason, true);
}
public sealed record State
{
    public long Version { get; init; }
    public int Generation { get; init; }
    public bool Paused { get; init; } = true;
    public DateTimeOffset? Until { get; init; }
    public Preferences Settings { get; init; } = new();
    public Schedule[] Rules { get; init; } = [];
    public string[] VerifiedDisplays { get; init; } = [];
    // Local, explicitly opted-in policy. Not part of a portable Configuration.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool RecoverMonitor { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public DateTimeOffset? RecoveryFrom { get; init; }
}
public enum EditKind { Added, Edited, Enabled, Disabled, Skipped, Removed }
public sealed record LastEdit(Guid Id, DateTimeOffset At, EditKind Kind);
public sealed record Incidents(int Failed, int Skipped, int Unknown);
public sealed record Diagnostics(string Mode, string Detail, long UptimeSeconds, long SystemUptimeSeconds, double CpuPercent,
    long PrivateBytes, int Handles, int Threads, DateTimeOffset? LastBackup, string[] Backups, int RecentFailures, bool CanRestore,
    DateTimeOffset? LastRecovery = null, DateTimeOffset? LastDisplayRecovery = null, int? BackupRuleCount = null);
public sealed record Snapshot(State Data, DateTimeOffset Started, DateTimeOffset Now, bool Demo, bool CanEdit,
    bool AgentOnline, string[] Issues, Entry[] History, string DisplayId, int ExternalCount, string? AgentError, bool ClockHold = false, Diagnostics? Diagnostics = null,
    Incidents? Attention = null, LastEdit[]? Edits = null,
    // Requested end of a timed pause that is overdue because the tray has not confirmed the paused generation.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? ResumeWaitingSince = null,
    // Last tray check-in seen by this service instance.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? LastAgentResponse = null,
    // Why an overdue timed pause has not ended. One of tray-confirmation, cancel-unconfirmed, task-scheduler or pending.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ResumeHoldReason = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool AgentLocked = false,
    // Service-local, only until the first edit or resume after an installation.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? BeforeInstall = null,
    // A diagnostic connection can succeed without a readable configuration.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool DataUnavailable = false)
{
    // Optional live observations. None of these belong to the saved or exported configuration.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool PauseSavePending { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public DateTimeOffset? PendingResumeAt { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public DateTimeOffset? RequestedResumeAt { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool CanOverridePending { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool AutoMonitorOnRecovery { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool MonitorOnlyAfterResume { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool HistoryTruncated { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? HasMoreHistory { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public CalendarClaims[]? ClaimedSlots { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public StorageReport? Storage { get; init; }

    // Older clients reject unknown JSON fields. Only the local transport needs this downgrade.
    public Snapshot Legacy() => this with
    {
        PauseSavePending = false, PendingResumeAt = null, RequestedResumeAt = null, CanOverridePending = false, AutoMonitorOnRecovery = false,
        MonitorOnlyAfterResume = false, HistoryTruncated = false, HasMoreHistory = null,
        ClaimedSlots = null, Storage = null
    };
}
public sealed record StorageReport(long? DatabaseBytes, long? BackupBytes, long? BackupMilliseconds);
// Day numbers are local calendar labels for this rule's current time. Only the service ledger is authoritative.
public sealed record CalendarClaims(Guid Id, int[] Days, bool Incomplete = false, TimeOnly? Time = null)
{
    // The same schedule identity can survive a time edit. Keep other times compact
    // and separate so a preview of Tuesday 09:01 never consumes Tuesday 09:02.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public long[]? Other { get; init; }
    public static long Slot(int day, TimeOnly time) => day * 86400L + time.Ticks / TimeSpan.TicksPerSecond;
}
// A key press tied to the schedule revision that was registered when the key was pressed.
// A message without a revision reads as 0, which never matches a saved schedule.
public sealed record HotkeyPress(Guid Id, int Revision)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public long? PressedAtTick { get; init; }
}
public sealed record Request(Operation Op)
{
    // A read does not carry an edit version. Advertise the snapshot schema in the existing field.
    public const int ReadRevision = 29;
    public Guid RequestId { get; init; } = Guid.NewGuid();
    public long Version { get; init; } = -1;
    public Schedule[]? Rules { get; init; }
    public Preferences? Settings { get; init; }
    public DateTimeOffset? Until { get; init; }
    public Session? Session { get; init; }
    // Older trays send schedule IDs here without a revision. Still readable, but never executed.
    public Guid[]? Keys { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public HotkeyPress[]? Pressed { get; init; }
    // Job token for Confirm/Report. On Pulse only, a non-null value opts into hotkey deltas.
    public Guid? Token { get; init; }
    public Result? Result { get; init; }
    public bool Defer { get; init; }
    public int Page { get; init; }
    public Outcome? Filter { get; init; }
    public bool AttentionOnly { get; init; }
    public bool? RecoverMonitor { get; init; }
    public string? DisplayId { get; init; }
    public string? BackupName { get; init; }
}
public sealed record Response(string? Error = null, Snapshot? View = null, Dispatch[]? Jobs = null, int Generation = 0,
    Schedule[]? Hotkeys = null, bool Paused = true, bool DoubleClick = false, bool CanEdit = false, long Signal = 0, bool FastPulse = false, bool MonitorOnly = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Alert = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public Guid? HotkeyVersion { get; init; }
}
public static class Json
{
    public static readonly JsonSerializerOptions Options = new()
    {
        MaxDepth = 16,
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) },
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };
    public static T Read<T>(string text) => JsonSerializer.Deserialize<T>(text, Options) ?? throw new JsonException();
    public static string Write<T>(T value) => JsonSerializer.Serialize(value, Options);
}
