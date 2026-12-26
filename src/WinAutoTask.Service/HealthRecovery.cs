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

public enum RestartStep { Start, Wait, Exhausted, Invalid, StartedSince, StartModeChanged, Disabled, Rebooted, Unconfirmed }

// Uptime can exceed the previous boot's uptime by the time the task first runs.
// Query only when recovering. A clock correction or sleep does not change this ID.
internal static class HealthBoot
{
    [StructLayout(LayoutKind.Sequential, Size = 32)]
    struct BootEnvironment { public Guid Identifier; }

    [DllImport("ntdll.dll")]
    static extern int NtQuerySystemInformation(int kind, out BootEnvironment info, int size, out int returned);

    internal static Guid Current()
    {
        const int systemBootEnvironmentInformation = 90;
        return NtQuerySystemInformation(systemBootEnvironmentInformation, out var info, Marshal.SizeOf<BootEnvironment>(), out int bytes) == 0
            && bytes >= 16 ? info.Identifier : Guid.Empty;
    }
}

// A stop requested by the health check whose restart has not been confirmed. A stopped service without this record
// was stopped by someone else and stays stopped.
public sealed record PendingRestart(long Requested, int StartMode, int Attempts, long LastUptime, Guid BootId)
{
    public const int MaxStarts = 5;
    const int DisabledMode = 4;
    static readonly CultureInfo C = CultureInfo.InvariantCulture;

    // Older records keep the hourly count in health-retry. Once an hourly start
    // is due, put its count and LastUptime in the same atomic replacement.
    internal int HourlyAttempts { get; init; }
    internal int HourlyCount(SlowRetry? retry) =>
        Math.Max(HourlyAttempts, retry?.Requested == Requested ? retry.Attempts : 0);
    public override string ToString() => string.Create(C, $"{Requested}|{StartMode}|{Attempts}|{LastUptime}|{BootId:N}") +
        (HourlyAttempts == 0 ? "" : "|" + HourlyAttempts.ToString(C));
    public static PendingRestart? Parse(string? text)
    {
        var f = (text ?? "").Trim().Split('|');
        // A four-field record from an older task proves neither boot identity nor stop acceptance.
        int hourly = 0;
        return f.Length is 5 or 6 && HealthPolicy.TryParseSeconds(f[0], out long requested) &&
            int.TryParse(f[1], NumberStyles.None, C, out int mode) && mode is 2 or 3 &&
            int.TryParse(f[2], NumberStyles.None, C, out int attempts) && attempts <= MaxStarts + 1 &&
            long.TryParse(f[3], NumberStyles.None, C, out long uptime) && Guid.TryParseExact(f[4], "N", out var boot) && boot != Guid.Empty &&
            (f.Length == 5 || mode == 2 && attempts >= MaxStarts && int.TryParse(f[5], NumberStyles.None, C, out hourly) &&
                hourly is > 0 and <= SlowRetry.MaxStarts + 1)
            ? new PendingRestart(requested, mode, attempts, uptime, boot) { HourlyAttempts = hourly } : null;
    }
    // Only a confirmed stop publishes watchdog-restart. The service consumes it on startup.
    internal bool Matches(string? marker) => HealthPolicy.TryParseSeconds(marker, out long token) && token == Requested;

    public static RestartStep Next(PendingRestart? pending, string? marker, int startMode, long uptime, Guid bootId)
    {
        if (pending == null) return RestartStep.Invalid;
        if (!pending.Matches(marker)) return RestartStep.StartedSince;
        if (startMode == DisabledMode) return RestartStep.Disabled;
        if (startMode != pending.StartMode) return RestartStep.StartModeChanged;
        if (pending.BootId == Guid.Empty || bootId == Guid.Empty) return RestartStep.Invalid;
        if (bootId != pending.BootId || uptime < pending.LastUptime) return RestartStep.Rebooted;
        if (pending.Attempts >= MaxStarts) return RestartStep.Exhausted;
        return pending.Attempts == 0 || uptime - pending.LastUptime >= HealthBackoff.Seconds(pending.Attempts)
            ? RestartStep.Start : RestartStep.Wait;
    }
    // A timeout or unknown failure is not proof of acceptance either. Only a still-running
    // instance may be considered for a separate, verified forced end.
    public static bool StoppedElsewhere(int error, bool running) => error == 1115 || error != 0 && !running;
}

// A crash during preparation leaves no authority to restart. Publish by rename only
// after SCM accepted STOP or we successfully terminated the verified, hung process.
internal sealed class HealthRestartFiles(string root, Action<int>? delay = null)
{
    internal string Pending { get; } = Path.Combine(root, "health-restart");
    internal string Marker { get; } = Path.Combine(root, "watchdog-restart");
    internal string Retry { get; } = Path.Combine(root, "health-retry");
    internal string History { get; } = Path.Combine(root, "health-recovery");
    string Prepared => Pending + ".tmp";
    string PreparedMarker => Marker + ".tmp";
    // A veto only. A failed publication records the request for diagnostics.
    // An intervening start that cannot remove a locked request writes an empty veto.
    string Blocked => Pending + ".blocked";

    // A sharing error must never look like a missing marker or an empty budget.
    static string? Read(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length >= 4096) throw new IOException("Oversized health record.");
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
        catch (FileNotFoundException) { return null; }
    }

    internal PendingRestart? Current() => PendingRestart.Parse(Read(Pending));
    internal long[] Recent(long now) => HealthPolicy.Recent((Read(History) ?? "").Split('\n'), now);

    internal bool PrepareStop(PendingRestart request, SlowRetry? retry, long[] recent, Func<bool> ready)
    {
        if (!HealthPolicy.CanRecover(recent)) return false;
        Prepare(request);
        // Optional evidence. Its absence disables only hourly starts.
        if (retry != null)
        {
            try { File.WriteAllText(Retry, retry.ToString()); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        // Stage the budget too. Charge only at the point of issuing STOP, including
        // refused requests, so repeated SCM failures are still bounded.
        string temp = History + ".tmp";
        File.WriteAllLines(temp, recent.Append(request.Requested).Select(HealthPolicy.Seconds));
        if (!ready() || !OwnsPreparation(request)) return false;
        File.Move(temp, History, true);
        return true;
    }

    internal void Prepare(PendingRestart request)
    {
        File.Delete(Pending);
        File.Delete(Marker);
        File.Delete(Blocked);
        TryDelete(Retry);
        // Reserve both small files before touching a running service, even on a full disk.
        File.WriteAllText(PreparedMarker, HealthPolicy.Seconds(request.Requested));
        File.WriteAllText(Pending, request.ToString());
    }

    // The only publication point. Until then even a complete pending record is inert.
    internal void Accept() => File.Move(PreparedMarker, Marker);

    bool OwnsPreparation(PendingRestart request)
    {
        if (File.Exists(Blocked) || Read(Pending) != request.ToString()) return false;
        if (!request.Matches(Read(PreparedMarker))) throw new IOException("Missing or changed prepared marker.");
        return true;
    }

    // Only the live caller that succeeded at STOP (or forced termination) can
    // retry this rename. Never replay a preparation in a later health process.
    internal bool Confirm(PendingRestart request, Func<bool> stillOwned)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                if (!stillOwned() || !OwnsPreparation(request)) return false;
                Accept();
                return true;
            }
            catch (Exception e) when (attempt < 3 && (e is IOException io && StorageErrors.Sharing(io) ||
                e is UnauthorizedAccessException))
            {
                int ms = 40 << attempt;
                if (delay == null) Thread.Sleep(ms); else delay(ms);
            }
        }
    }

    internal void LostConfirmation(PendingRestart request) => File.WriteAllText(Blocked, request.ToString());
    internal bool WarningFor(PendingRestart request) => File.Exists(Blocked) && Read(Blocked) == request.ToString();

    internal RestartStep Next(PendingRestart? request, int startMode, long uptime, Guid bootId)
    {
        if (request == null) return RestartStep.Invalid;
        if (File.Exists(Blocked))
            return Read(Blocked) == request.ToString() && request.StartMode == startMode &&
                request.BootId == bootId && uptime >= request.LastUptime
                ? RestartStep.Unconfirmed : RestartStep.Invalid;
        return PendingRestart.Next(request, Read(Marker), startMode, uptime, bootId);
    }

    internal bool Confirmed(PendingRestart request) => !File.Exists(Blocked) && request.Matches(Read(Marker));

    internal SlowRetry? RetryFor(PendingRestart request)
    {
        var retry = SlowRetry.Parse(Read(Retry));
        if (retry == null || retry.Requested != request.Requested) return null;
        return retry with { Attempts = request.HourlyCount(retry) };
    }

    // Replace requires the original record. Never recreate one consumed by a
    // concurrent service start. A crash before the replacement keeps the old count.
    internal bool Update(PendingRestart request, Func<bool>? ready = null)
    {
        File.WriteAllText(Prepared, request.ToString());
        if (ready != null && !ready()) return false;
        File.Replace(Prepared, Pending, null);
        return true;
    }

    internal bool RecordStart(PendingRestart request, SlowRetry? retry, long uptime, Func<bool> ready)
    {
        var next = retry == null ? request with { Attempts = request.Attempts + 1, LastUptime = uptime }
            : request with { HourlyAttempts = retry.Attempts + 1, LastUptime = uptime };
        return Update(next, () => ready() && Current() == request && Confirmed(request) &&
            (retry == null || RetryFor(request) == retry));
    }

    // A service starting via SCM or by hand cancels even an in-flight handoff.
    // Leave watchdog-restart for RestartHistory to count and consume.
    internal void Started()
    {
        TryDelete(Prepared);
        TryDelete(PreparedMarker);
        try
        {
            File.Delete(Pending);
            TryDelete(Blocked);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            try { File.WriteAllText(Blocked, ""); }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException) { }
        }
        TryDelete(Retry);
    }

    static void TryDelete(string file)
    {
        try { File.Delete(file); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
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
        if (pending.HourlyCount(retry) >= MaxStarts) return RetryStep.Ended;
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
