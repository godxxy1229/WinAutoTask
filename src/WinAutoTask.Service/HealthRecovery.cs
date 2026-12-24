using System.Globalization;
using System.Runtime.InteropServices;
using WinAutoTask.Core;

namespace WinAutoTask.Service;

// State kept between runs of the health task. Uptime values are seconds since boot, so clock changes have no effect.
internal static class HealthBackoff
{
    public const long Cap = 3600;
    // 1, 2, 4 ... minutes, at most one hour. The task runs once a minute, and the 30 seconds taken off
    // keep a run that starts slightly early from missing its turn.
    public static long Seconds(int failures) => Math.Min(Cap, 60L << Math.Clamp(failures - 1, 0, 10)) - 30;
}

public enum RestartStep { Start, Wait, Exhausted, Invalid, StartedSince, StartModeChanged, Disabled, Rebooted }

// A stop requested by the health check whose restart has not been confirmed. A stopped service without this record
// was stopped by someone else and stays stopped.
public sealed record PendingRestart(long Requested, int StartMode, int Attempts, long LastUptime)
{
    public const int MaxStarts = 5;
    const int DisabledMode = 4;
    static readonly CultureInfo C = CultureInfo.InvariantCulture;

    public override string ToString() => string.Create(C, $"{Requested}|{StartMode}|{Attempts}|{LastUptime}");
    public static PendingRestart? Parse(string? text)
    {
        var f = (text ?? "").Trim().Split('|');
        return f.Length == 4 && HealthPolicy.TryParseSeconds(f[0], out long requested) &&
            int.TryParse(f[1], NumberStyles.None, C, out int mode) && int.TryParse(f[2], NumberStyles.None, C, out int attempts) &&
            attempts <= MaxStarts + 1 && long.TryParse(f[3], NumberStyles.None, C, out long uptime)
            ? new(requested, mode, attempts, uptime) : null;
    }
    // marker is the watchdog-restart file. The service deletes it on every start, so a missing or different marker
    // means the service ran again and a later stop was not requested here.
    public static RestartStep Next(PendingRestart? pending, string? marker, int startMode, long uptime)
    {
        if (pending == null) return RestartStep.Invalid;
        if (!HealthPolicy.TryParseSeconds(marker, out long token) || token != pending.Requested) return RestartStep.StartedSince;
        if (startMode == DisabledMode) return RestartStep.Disabled;
        if (startMode != pending.StartMode) return RestartStep.StartModeChanged;
        if (uptime < pending.LastUptime) return RestartStep.Rebooted;
        if (pending.Attempts >= MaxStarts) return RestartStep.Exhausted;
        return pending.Attempts == 0 || uptime - pending.LastUptime >= HealthBackoff.Seconds(pending.Attempts)
            ? RestartStep.Start : RestartStep.Wait;
    }
    // The stop request was refused because the service was already stopping (1061), stopped (1062) or Windows is shutting
    // down (1115). That stop belongs to someone else. A service that still runs merely refused the request.
    public static bool StoppedElsewhere(int error, bool running) => error == 1115 || !running && error is 1061 or 1062;
}

public enum RetryStep { Unavailable, Wait, Start, Ended }

// Evidence for hourly starts after the quick ones failed. It is written together with PendingRestart, before the stop.
// A stop without it, such as one recorded by an older version, is only reported. The caller first confirms with
// PendingRestart.Next that the marker, the start type and the uptime still match, so an operator's stop never gets here.
public sealed record SlowRetry(long Requested, long Boot, long Image, int Attempts)
{
    // One day. A restart of Windows starts an automatic service anyway.
    public const int MaxStarts = 24;
    public const long Interval = 3600;
    const int AutomaticMode = 2;
    static readonly CultureInfo C = CultureInfo.InvariantCulture;

    public override string ToString() => string.Create(C, $"{Requested}|{Boot}|{Image}|{Attempts}");
    public static SlowRetry? Parse(string? text)
    {
        var f = (text ?? "").Trim().Split('|');
        return f.Length == 4 && HealthPolicy.TryParseSeconds(f[0], out long requested) && HealthPolicy.TryParseSeconds(f[1], out long boot) &&
            HealthPolicy.TryParseSeconds(f[2], out long image) && int.TryParse(f[3], NumberStyles.None, C, out int attempts) && attempts <= MaxStarts + 1
            ? new(requested, boot, image, attempts) : null;
    }
    // boot is the boot time by the current clock and image the write time of the service file. A large clock change looks
    // like another boot. Both end the hourly starts, because the stop can no longer be tied to this check.
    public static RetryStep Next(PendingRestart pending, SlowRetry? retry, long boot, long image, long uptime)
    {
        if (retry == null || retry.Requested != pending.Requested || pending.StartMode != AutomaticMode || uptime < pending.LastUptime ||
            Math.Abs(boot - retry.Boot) > HealthPolicy.ClockSkewSeconds || image != retry.Image) return RetryStep.Unavailable;
        if (retry.Attempts >= MaxStarts) return RetryStep.Ended;
        return uptime - pending.LastUptime >= Interval ? RetryStep.Start : RetryStep.Wait;
    }
}

// Agent launches by the health check for one sign-in. The sign-in time separates users that reuse a session number.
public sealed record AgentLaunch(int Session, long SignIn, int Count, long LastUptime, int? Exit = null)
{
    const int MaxEntries = 8;
    static readonly CultureInfo C = CultureInfo.InvariantCulture;
    // An agent that ran this long is healthy. Its next exit is handled as a first failure.
    public static readonly TimeSpan Settled = TimeSpan.FromMinutes(5);

    // An elevated sign-in keeps its rights until the user signs out, so quick retries cannot help.
    public long Delay => Exit == AgentExit.Elevated ? HealthBackoff.Cap - 30 : HealthBackoff.Seconds(Count);
    public bool Due(long uptime) => uptime < LastUptime || uptime - LastUptime >= Delay;

    public override string ToString() => string.Create(C, $"{Session}|{SignIn}|{Count}|{LastUptime}|{Exit}");
    static AgentLaunch? Parse(string line)
    {
        var f = line.Trim().Split('|');
        if (f.Length != 5 || !int.TryParse(f[0], NumberStyles.None, C, out int session) || !long.TryParse(f[1], NumberStyles.None, C, out long signIn) ||
            !int.TryParse(f[2], NumberStyles.None, C, out int count) || count == 0 || !long.TryParse(f[3], NumberStyles.None, C, out long uptime)) return null;
        return new(session, signIn, count, uptime, int.TryParse(f[4], NumberStyles.AllowLeadingSign, C, out int exit) ? exit : null);
    }
    public static AgentLaunch[] Read(IEnumerable<string> lines) => lines.Select(Parse).OfType<AgentLaunch>().ToArray();
    public static AgentLaunch? Find(IEnumerable<AgentLaunch> all, int session, long signIn) =>
        all.LastOrDefault(l => l.Session == session && l.SignIn == signIn);
    // A session number belongs to one sign-in at a time, so a new entry replaces every older one for that session.
    public static AgentLaunch[] Replace(IEnumerable<AgentLaunch> all, int session, AgentLaunch? entry) =>
        [.. all.Where(l => l.Session != session).TakeLast(MaxEntries - 1), .. entry == null ? [] : new[] { entry }];
}

internal static class SessionInfo
{
    const int WtsSessionInfo = 24;
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct WtsInfo
    {
        public int State, SessionId, IncomingBytes, OutgoingBytes, IncomingFrames, OutgoingFrames, IncomingCompressedBytes, OutgoingCompressedBytes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string WinStationName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 17)] public string Domain;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 21)] public string UserName;
        public long ConnectTime, DisconnectTime, LastInputTime, LogonTime, CurrentTime;
    }
    [DllImport("wtsapi32.dll", EntryPoint = "WTSQuerySessionInformationW", SetLastError = true)]
    static extern bool WTSQuerySessionInformation(IntPtr server, int session, int kind, out IntPtr buffer, out int bytes);
    [DllImport("wtsapi32.dll")] static extern void WTSFreeMemory(IntPtr buffer);

    // Sign-in time of the user in a session, or null at the sign-in screen. The user name is never kept or logged.
    public static long? SignIn(int session)
    {
        if (!WTSQuerySessionInformation(IntPtr.Zero, session, WtsSessionInfo, out var buffer, out int bytes)) return null;
        try
        {
            if (bytes < Marshal.SizeOf<WtsInfo>()) return null;
            var info = Marshal.PtrToStructure<WtsInfo>(buffer);
            return string.IsNullOrEmpty(info.UserName) ? null : Math.Max(0, info.LogonTime);
        }
        finally { WTSFreeMemory(buffer); }
    }
}
