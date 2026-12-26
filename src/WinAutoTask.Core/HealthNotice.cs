using System.Globalization;
using static WinAutoTask.Core.I18n;

namespace WinAutoTask.Core;

/// <summary>What the health check is doing about a service that stopped responding.</summary>
public enum RecoveryState
{
    None,
    /// <summary>The check stopped the service and its first starts are still in progress.</summary>
    Starting,
    /// <summary>The first starts failed. One more start follows at most every hour.</summary>
    Retrying,
    /// <summary>The starts failed and no further one follows.</summary>
    Stopped,
    /// <summary>The service process runs without responding and was restarted too often within an hour.</summary>
    Limited,
    /// <summary>The check issued a stop but could not publish confirmation. Automatic starts are unsafe.</summary>
    Unconfirmed
}

/// <summary>
/// The last finding of the health check. The tray and the settings window read it when the service cannot answer.
/// Times are UTC unix seconds and zero means unknown. The file exists only while there is something to report.
/// </summary>
public sealed record HealthNotice(long Checked, RecoveryState State = RecoveryState.None, int Attempts = 0, long Last = 0, long Next = 0, int ElevatedSession = 0)
{
    // The check rewrites an unchanged file after RefreshSeconds, so an older one means that the check no longer runs.
    public const long RefreshSeconds = 600, StaleSeconds = 900;
    public const string ConfirmationWarning = "자동 재시작 보류 · 서비스 중지 확인 기록을 저장하지 못했습니다.";
    const int MaxLength = 256;
    static readonly CultureInfo C = CultureInfo.InvariantCulture;
    public static readonly string DefaultPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "WinAutoTask", "Data", "health-notice");

    public bool Empty => State == RecoveryState.None && ElevatedSession == 0;
    /// <summary>True while the file on disk still says the same and is recent enough to be left alone.</summary>
    public bool Covers(HealthNotice newer) => State == newer.State && Attempts == newer.Attempts && ElevatedSession == newer.ElevatedSession &&
        Math.Abs(Last - newer.Last) <= 5 && Math.Abs(Next - newer.Next) <= 5 && newer.Checked - Checked is >= 0 and < RefreshSeconds;
    public bool Stale(DateTimeOffset now) => Math.Abs(now.ToUnixTimeSeconds() - Checked) > StaleSeconds;

    public override string ToString() => string.Create(C, $"{Checked}|{(int)State}|{Attempts}|{Last}|{Next}|{ElevatedSession}");
    public static HealthNotice? Parse(string? text)
    {
        var f = (text ?? "").Trim().Split('|');
        var n = new long[6];
        if (f.Length != n.Length) return null;
        for (int i = 0; i < n.Length; i++)
            // The limit keeps every value a valid date and count.
            if (!long.TryParse(f[i], NumberStyles.None, C, out n[i]) || n[i] > int.MaxValue * 8L) return null;
        return n[0] == 0 || n[1] > (int)RecoveryState.Unconfirmed || n[2] > 1000 || n[5] > int.MaxValue ||
            n[1] == (int)RecoveryState.Unconfirmed && (n[2] != 0 || n[3] != 0 || n[4] != 0) ? null
            : new(n[0], (RecoveryState)n[1], (int)n[2], n[3], n[4], (int)n[5]);
    }
    /// <summary>Reads the file without locking it. Null when there is none or it cannot be read.</summary>
    public static HealthNotice? Load(string? path = null)
    {
        path ??= DefaultPath;
        try
        {
            if (!File.Exists(path)) return null;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length > MaxLength) return null;
            using var reader = new StreamReader(stream);
            return Parse(reader.ReadToEnd());
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return null; }
    }

    // A process that runs again ends every stopped state before the next check removes the file.
    bool Applies(bool serviceRunning) => State != RecoveryState.None && serviceRunning == (State == RecoveryState.Limited);
    string Headline => State switch
    {
        RecoveryState.Starting => T("자동 복구 중 · 서비스 시작 대기"),
        RecoveryState.Limited => T("서비스가 반복해서 응답하지 않아 자동 재시작을 잠시 멈췄습니다."),
        RecoveryState.Unconfirmed => T(ConfirmationWarning),
        _ => T("자동 복구 {0}회 실패 · 서비스 시작 필요", Attempts)
    };
    /// <summary>One line for the tray. Null when the recovery has nothing to add to the connection state.</summary>
    public string? Summary(bool serviceRunning, DateTimeOffset now) => !Applies(serviceRunning) ? null :
        Last == 0 ? Headline : Headline.TrimEnd('.') + " · " + T("마지막 시도 {0}", At(Last, now));
    /// <summary>Lines for the settings window. The first one is the state and the others are its times and the next step.</summary>
    public string[] Recovery(bool serviceRunning, DateTimeOffset now)
    {
        if (!Applies(serviceRunning)) return [];
        List<string> lines = [Headline], times = [];
        if (Last > 0) times.Add(T("마지막 시도 {0}", At(Last, now)));
        // A next time is only a promise while the check itself is known to run.
        bool stale = Stale(now);
        if (stale) times.Add(T("자동 점검이 {0} 이후 확인되지 않음", At(Checked, now)));
        else if (State == RecoveryState.Stopped) times.Add(T("자동 시도 종료"));
        else if (Next > 0) times.Add(T("다음 자동 시도 {0} 이후", At(Next, now)));
        if (times.Count > 0) lines.Add(string.Join(" · ", times));
        if (State == RecoveryState.Unconfirmed)
            lines.Add(T("관리자 계정으로 Windows 서비스 목록에서 WinAutoTask의 상태를 확인하고 필요한 경우에만 시작하세요."));
        if (State is RecoveryState.Retrying or RecoveryState.Stopped)
            lines.Add(T("관리자 계정으로 Windows 서비스 목록에서 WinAutoTask를 시작하세요."));
        if (State == RecoveryState.Retrying && !stale)
            lines.Add(T("계속 중지해 두려면 서비스의 시작 유형을 ‘사용 안 함’으로 바꾸세요."));
        return [.. lines];
    }
    /// <summary>
    /// Why the tray does not start in this sign-in. Another session has its own rights, and a session number can be used
    /// again by a later sign-in, so neither another session nor an outdated finding gives any lines.
    /// </summary>
    public string[] Tray(int session, DateTimeOffset now) => ElevatedSession == 0 || ElevatedSession != session || Stale(now) ? [] :
    [
        T("트레이가 시작되지 않음 · 종료 코드 {0}", AgentExit.Elevated),
        T("현재 로그인은 모든 프로그램을 관리자 권한으로 실행하므로 트레이를 시작하지 않습니다. 일반 권한으로 실행되는 계정으로 로그인하세요.")
    ];
    static string At(long unix, DateTimeOffset now)
    {
        var at = DateTimeOffset.FromUnixTimeSeconds(unix).ToLocalTime();
        return at.ToString(at.Date == now.ToLocalTime().Date ? "HH:mm" : "MM.dd HH:mm", C);
    }
}
