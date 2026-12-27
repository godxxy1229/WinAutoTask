using System.Diagnostics;
using System.Globalization;
using System.Security.Principal;
using System.ServiceProcess;
using Microsoft.Win32;
using Microsoft.Win32.TaskScheduler;
using WinAutoTask.Core;
using WinAutoTask.Windows;
using Task = System.Threading.Tasks.Task;

namespace WinAutoTask.Service;

// Pure decisions for the health task. Timestamps are invariant UTC unix seconds.
public static class HealthPolicy
{
    public const int FailuresBeforeRestart = 3;
    public const long FailureWindowSeconds = 100;
    public const int MaxRecoveries = 3;
    public const long RecoveryWindowSeconds = 3600;
    public const long ClockSkewSeconds = 300;
    public static readonly TimeSpan StartupGrace = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan MaintenanceLimit = TimeSpan.FromHours(2);
    static readonly CultureInfo C = CultureInfo.InvariantCulture;

    public static string Seconds(long unix) => unix.ToString(C);
    public static bool TryParseSeconds(string? text, out long unix) =>
        long.TryParse(text?.Trim(), NumberStyles.None, C, out unix) && unix > 0;
    public static string Checkpoint(int pid, int failures, long now) =>
        pid.ToString(C) + "|" + failures.ToString(C) + "|" + Seconds(now);
    // Consecutive failures for the same service instance within the window. Anything else starts again at one.
    public static int NextFailures(string? prior, int pid, long now)
    {
        var fields = (prior ?? "").Trim().Split('|');
        if (fields.Length == 3 && int.TryParse(fields[0], NumberStyles.None, C, out int owner) && owner == pid &&
            int.TryParse(fields[1], NumberStyles.None, C, out int n) && n is > 0 and < 1000 &&
            TryParseSeconds(fields[2], out long at) && now - at is >= 0 and < FailureWindowSeconds)
            return n + 1;
        return 1;
    }
    // Recent forced recoveries. Entries outside the window or ahead of the clock beyond skew are ignored.
    public static long[] Recent(IEnumerable<string> lines, long now) =>
        lines.Select(l => TryParseSeconds(l, out long t) ? t : 0)
            .Where(t => t > 0 && t >= now - RecoveryWindowSeconds && t <= now + ClockSkewSeconds)
            .Order().TakeLast(MaxRecoveries).ToArray();
    public static bool CanRecover(IReadOnlyCollection<long> recent) => recent.Count < MaxRecoveries;
    public static bool MaintenanceActive(DateTime? writtenUtc, DateTime nowUtc) =>
        writtenUtc is { } w && nowUtc - w < MaintenanceLimit && w - nowUtc < TimeSpan.FromSeconds(ClockSkewSeconds);
    // Executable part of a service ImagePath. Quoted or unquoted, with optional arguments.
    public static string? ImageExecutable(string? imagePath)
    {
        var text = Environment.ExpandEnvironmentVariables(imagePath ?? "").Trim();
        if (text.Length == 0) return null;
        if (text[0] == '"')
        {
            int end = text.IndexOf('"', 1);
            return end > 1 ? text[1..end] : null;
        }
        int exe = text.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        if (exe < 0) return null;
        int stop = exe + 4;
        return stop == text.Length || text[stop] == ' ' ? text[..stop] : null;
    }
    public static bool SamePath(string? a, string? b)
    {
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b)) return false;
        try { return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
    }
}

// Executed by the product-owned health task as SYSTEM. Never starts a deliberately stopped service. It only finishes a
// restart that it requested itself, as recorded in PendingRestart. SlowRetry allows hourly starts after the quick ones failed.
internal static class Health
{
    static readonly string Root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "WinAutoTask", "Data");
    static readonly HealthRestartFiles Restart = new(Root);
    static readonly string PendingPath = Restart.Pending, AgentPath = Path.Combine(Root, "health-agent");
    static readonly TimeSpan AgentWatch = TimeSpan.FromSeconds(5);
    static string Self => Environment.ProcessPath ?? "";
    static long Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    static long Uptime => Environment.TickCount64 / 1000;
    // Only an administrator can opt the machine in. Check at the original stop
    // and again before a retry, so enabling the policy cannot revive an old stop.
    static bool HourlyRecovery()
    {
        try { return Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Policies\WinAutoTask", "HourlyRecovery", null) is 1; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return false; }
    }
    static long Boot => Now - Uptime;
    static long Image => new DateTimeOffset(File.GetLastWriteTimeUtc(Self)).ToUnixTimeSeconds();

    public static async Task<int> Check()
    {
        var observation = new HealthObservation();
        int code = await CheckOnce(observation);
        // Code 4 rejects a caller other than the installed health task.
        if (code != 4) Publish(code);
        // Keep the existing external code for a recovery requiring operator attention.
        if (code == HealthNoticeFile.Unconfirmed) code = 3;
        Measurement.HealthExit(code);
        observation.Publish();
        return code;
    }
    // Leaves the finding where the tray and the settings window can read it while the service is down. Never changes the result.
    static void Publish(int code)
    {
        try
        {
            var (result, pending) = HealthNoticeFile.Recovery(code, Restart);
            var retry = pending == null || !HourlyRecovery() ? null : Restart.RetryFor(pending);
            var slow = pending == null ? RetryStep.Unavailable : SlowRetry.Next(pending, retry, Boot, Image, Uptime);
            long now = Now;
            var recent = result == 3 && pending == null ? Restart.Recent(now) : [];
            var notice = HealthNoticeFile.Describe(result, pending, retry, slow, recent, ElevatedSession(), now, Uptime);
            if (notice.Empty) { if (File.Exists(HealthNotice.DefaultPath)) TryDelete(HealthNotice.DefaultPath); }
            else if (HealthNotice.Load()?.Covers(notice) != true) HealthNoticeFile.Write(HealthNotice.DefaultPath, notice);
        }
        catch { /* The next run publishes again. */ }
    }
    // Console session whose current sign-in made the agent exit because of its administrator rights, or zero.
    static int ElevatedSession()
    {
        if (!File.Exists(AgentPath)) return 0;
        int session = Transport.WTSGetActiveConsoleSessionId();
        return session > 0 && SessionInfo.SignIn(session) is { } signIn &&
            AgentLaunch.Find(AgentLaunch.Read(ReadLines(AgentPath)), session, signIn)?.Exit == AgentExit.Elevated ? session : 0;
    }

    static async Task<int> CheckOnce(HealthObservation observation)
    {
        using (var id = WindowsIdentity.GetCurrent())
            if (!id.IsSystem) return 4;
        if (!HealthPolicy.SamePath(Self, Transport.Sibling("Service"))) return 4;
        if (InMaintenance())
        {
            DropPending("maintenance");
            return 0;
        }
        using var control = new ServiceController(Transport.ServiceName);
        try
        {
            // Stopping, paused or starting: an operator, the installer or SCM owns the transition.
            // Stopped: the same, unless this check requested the stop and its restart is still pending.
            if (control.Status == ServiceControllerStatus.Stopped) return FinishRestart(control, observation);
            if (control.Status != ServiceControllerStatus.Running) return 0;
        }
        catch (InvalidOperationException) { return 1; }
        DropPending("service is running");
        int pid = Transport.ServicePid();
        if (pid <= 0 || !Directory.Exists(Root)) return 1;
        return await Probe(pid, Path.Combine(Root, "health.txt"), observation,
            timing => Transport.Call(new(Operation.Health), false, 4500, default, timing), EnsureAgent,
            (now, first) => Recover(control, pid, now, first, observation));
    }

    internal static async Task<int> Probe(int pid, string checkpoint, HealthObservation observation,
        Func<CallTiming, Task<Response>> call, System.Action ensureAgent, Func<long, bool, int> recover)
    {
        var timing = observation.Timing;
        timing.Begin = Stopwatch.GetTimestamp();
        try
        {
            var response = await call(timing);
            timing.End = Stopwatch.GetTimestamp();
            observation.At = Now;
            observation.Stage = CallStage.Read;
            observation.Result = response.Error == null ? ProbeResult.Reply : ProbeResult.ErrorReply;
            try { if (File.Exists(checkpoint)) File.Delete(checkpoint); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                observation.CheckpointError = true;
                return 2;
            }
            // A storage fault answers the pipe. A restart would not repair it, so the service handles it itself.
            if (response.Error != null) return 2;
            ensureAgent();
            return 0;
        }
        catch (Exception error)
        {
            timing.End = Stopwatch.GetTimestamp();
            long now = Now;
            int failures = HealthPolicy.NextFailures(ReadText(checkpoint), pid, now);
            observation.At = now;
            observation.Failures = failures;
            try
            {
                try { File.WriteAllText(checkpoint, HealthPolicy.Checkpoint(pid, failures, now)); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    observation.CheckpointError = true;
                    return 2;
                }
                if (failures < HealthPolicy.FailuresBeforeRestart) return 1;
                observation.Stages |= RecoveryStage.Entered;
                try { return recover(now, failures == HealthPolicy.FailuresBeforeRestart); }
                catch (Exception e) when (IsRecoveryError(e)) { return RecoveryError(e); }
            }
            finally { observation.Fault(error); }
        }
    }
    static bool IsRecoveryError(Exception e) =>
        e is InvalidOperationException or System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException;
    static int RecoveryError(Exception e)
    {
        Audit.Open(Root);
        Audit.Log("Health recovery error " + e.GetType().Name);
        return 1;
    }

    static int Recover(ServiceController control, int pid, long now, bool first, HealthObservation observation)
    {
        Audit.Open(Root);
        if (InMaintenance()) return 0;
        control.Refresh();
        if (control.Status != ServiceControllerStatus.Running || Transport.ServicePid() != pid) return 1;
        if (!HealthPolicy.SamePath(HealthPolicy.ImageExecutable(ServiceImagePath()), Self))
        {
            if (first) Audit.Log("Health: service image mismatch. No action.");
            return 5;
        }
        using var process = Open(pid);
        // Holding the process handle prevents PID reuse between the checks below and any stop.
        if (process == null || !HealthPolicy.SamePath(ImageOf(process), Self) || Transport.ServicePid() != pid)
        {
            if (first) Audit.Log("Health: process identity mismatch. No action.");
            return 5;
        }
        if (DateTime.Now - process.StartTime < HealthPolicy.StartupGrace) return 1;
        var recent = Restart.Recent(now);
        if (!HealthPolicy.CanRecover(recent))
        {
            if (first) Audit.Log("Health: recovery limit reached. Manual check required.");
            return 3;
        }
        var boot = HealthBoot.Current();
        if (boot == Guid.Empty || control.StartType is not (ServiceStartMode.Automatic or ServiceStartMode.Manual))
        {
            if (first) Audit.Log("Health: cannot confirm boot or startup type. Check the service manually.");
            return 1;
        }
        var pending = new PendingRestart(now, (int)control.StartType, 0, Uptime, boot);
        SlowRetry? retry = null;
        try { if (HourlyRecovery()) retry = new(now, Boot, Image, 0); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        if (!Restart.PrepareStop(pending, retry, recent, () =>
        {
            control.Refresh();
            return !InMaintenance() && control.Status == ServiceControllerStatus.Running &&
                Transport.ServicePid() == pid && (int)control.StartType == pending.StartMode;
        })) return 1;
        int refused = 0;
        try
        {
            observation.Stages |= RecoveryStage.Stop;
            control.Stop(false);
            observation.Stages |= RecoveryStage.StopReturned;
        }
        catch (InvalidOperationException e)
        {
            observation.Stages |= RecoveryStage.StopRefused;
            refused = ErrorCode(e);
            if (refused == 0) refused = -1;
            control.Refresh();
            if (PendingRestart.StoppedElsewhere(refused, control.Status == ServiceControllerStatus.Running))
            {
                Audit.Log("Health: another stop is in progress. No action.");
                ForgetRestart();
                return 1;
            }
        }
        if (refused == 0 && ConfirmStop(control, pending, pid, observation) is int failure) return failure;
        Audit.Log("Health: service unresponsive. Graceful restart requested.");
        bool exited = process.WaitForExit(refused == 0 ? 15000 : 2000);
        if (!exited)
        {
            control.Refresh();
            if (!InMaintenance() && Transport.ServicePid() == pid && (int)control.StartType == pending.StartMode &&
                (control.Status == ServiceControllerStatus.Running || refused == 0 && control.Status == ServiceControllerStatus.StopPending))
            {
                Audit.Log("Health: graceful stop timed out. Ending process.");
                try
                {
                    observation.Stages |= RecoveryStage.Force;
                    process.Kill(false);
                    observation.Stages |= RecoveryStage.ForceReturned;
                }
                catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    if (refused != 0) return 1;
                }
                if (refused != 0 && ConfirmStop(control, pending, pid, observation) is int forcedFailure) return forcedFailure;
                exited = process.WaitForExit(10000);
            }
            if (!exited)
            {
                Audit.Log("Health: process did not exit.");
                // An accepted stop can still finish later, and then the restart is due. Otherwise this instance keeps running.
                control.Refresh();
                if (Transport.ServicePid() == pid && control.Status == ServiceControllerStatus.Running) ForgetRestart();
                return 1;
            }
        }
        // Start explicitly. SCM failure actions may also fire after a forced end, so an already running service is fine.
        try { control.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(20)); }
        catch (System.ServiceProcess.TimeoutException) { }
        control.Refresh();
        if (control.Status != ServiceControllerStatus.Stopped) return 1;
        observation.Stages |= RecoveryStage.Stopped;
        return InMaintenance() ? DropPending("maintenance") : FinishRestart(control, observation);
    }

    // Called only after an accepted STOP or a successful forced end. Publication
    // errors must never fall through to the refused-STOP path.
    static int? ConfirmStop(ServiceController control, PendingRestart pending, int pid, HealthObservation observation) =>
        ConfirmStop(Restart, pending, () =>
        {
            control.Refresh();
            if (InMaintenance() || (int)control.StartType != pending.StartMode) return false;
            var boot = HealthBoot.Current();
            if (boot == Guid.Empty) throw new InvalidOperationException("Boot identity unavailable.");
            if (boot != pending.BootId) return false;
            if (control.Status == ServiceControllerStatus.Stopped) return true;
            if (control.Status is not (ServiceControllerStatus.Running or ServiceControllerStatus.StopPending)) return false;
            int owner = Transport.ServicePid();
            if (owner > 0) return owner == pid;
            // The original process can exit between the status and PID reads.
            control.Refresh();
            if (control.Status is ServiceControllerStatus.Running or ServiceControllerStatus.StopPending)
                throw new InvalidOperationException("Service process identity unavailable.");
            return control.Status == ServiceControllerStatus.Stopped;
        }, RecoveryEvent, observation);

    internal static int? ConfirmStop(HealthRestartFiles files, PendingRestart pending, Func<bool> stillOwned, Action<string> alert,
        HealthObservation? observation = null)
    {
        try
        {
            if (files.Confirm(pending, stillOwned))
            {
                if (observation != null) observation.Stages |= RecoveryStage.Confirmed;
                return null;
            }
            Audit.Log("Health: stop confirmation superseded. No action.");
            return 1;
        }
        catch (Exception e) when (IsRecoveryError(e))
        {
            if (observation != null) observation.Stages |= RecoveryStage.ConfirmationError;
            Audit.Log("Health: stop accepted but restart confirmation could not be published. " + e.GetType().Name);
            try { files.LostConfirmation(pending); }
            catch (Exception write) when (IsRecoveryError(write)) { Audit.Log("Health: confirmation warning unavailable."); }
            alert(HealthNotice.ConfirmationWarning + "\r\n" +
                "The health check issued a stop but could not save restart confirmation. Check the service manually.");
            return HealthNoticeFile.Unconfirmed;
        }
    }

    // Starts the stopped service only when the last stop was requested by this check and nothing has changed since.
    static int FinishRestart(ServiceController control, HealthObservation observation)
    {
        if (!File.Exists(PendingPath)) return 0;
        try
        {
            // A file that cannot be read right now is not evidence. The next run checks again.
            var pending = Restart.Current();
            var boot = HealthBoot.Current();
            if (boot == Guid.Empty) return 1;
            var step = Restart.Next(pending, (int)control.StartType, Uptime, boot);
            if (step == RestartStep.Unconfirmed) return HealthNoticeFile.Unconfirmed;
            if (step == RestartStep.Wait) return 1;
            SlowRetry? retry = null;
            if (step == RestartStep.Exhausted)
            {
                if (!HourlyRecovery()) TryDelete(Restart.Retry);
                else retry = Restart.RetryFor(pending!);
                var slow = SlowRetry.Next(pending!, retry, Boot, Image, Uptime);
                if (slow != RetryStep.Start) return ReportExhausted(pending!, retry, slow);
            }
            else if (step != RestartStep.Start) return DropPending(step.ToString());
            Audit.Open(Root);
            if (!HealthPolicy.SamePath(HealthPolicy.ImageExecutable(ServiceImagePath()), Self))
            {
                Audit.Log("Health: service image mismatch. No action.");
                ForgetRestart();
                return 5;
            }
            // Maintenance can begin while this run is under way.
            if (InMaintenance()) return DropPending("maintenance");
            return StartPending(control, pending!, retry, observation);
        }
        catch (Exception e) when (IsRecoveryError(e)) { return RecoveryError(e); }
    }

    static int StartPending(ServiceController control, PendingRestart pending, SlowRetry? retry, HealthObservation observation)
    {
        // Recheck after staging, then replace just before SCM. A blocked write
        // costs no attempt, but a start that ends this process still counts.
        if (!Restart.RecordStart(pending, retry, Uptime, () =>
        {
            control.Refresh();
            return !InMaintenance() && control.Status == ServiceControllerStatus.Stopped &&
                (int)control.StartType == pending.StartMode && (retry == null || HourlyRecovery());
        })) return Restart.Current() == pending ? DropPending("service state changed") : 1;
        observation.Stages |= RecoveryStage.Charged;
        try
        {
            observation.StartedAt = Now;
            observation.Stages |= RecoveryStage.Start;
            control.Start();
            observation.Stages |= RecoveryStage.StartReturned;
            control.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(30));
            observation.RunningAt = Now;
            observation.Stages |= RecoveryStage.Running;
            Restart.Started();
            Audit.Log("Health: service restarted.");
            return 1;
        }
        catch (Exception e) when (e is InvalidOperationException or System.ServiceProcess.TimeoutException)
        {
            var attempt = retry == null ? "Attempt " + (pending.Attempts + 1) + " of " + PendingRestart.MaxStarts
                : "Hourly attempt " + (retry.Attempts + 1) + " of " + SlowRetry.MaxStarts;
            Audit.Log("Health: restart pending " + e.GetType().Name + " " + ErrorCode(e) + ". " + attempt + ".");
            return retry == null ? 1 : 3;
        }
    }

    // The record stays, so every later run reports code 3 until the service starts or an operator steps in.
    // One event follows the quick starts and one more the last hourly start.
    static int ReportExhausted(PendingRestart pending, SlowRetry? retry, RetryStep slow)
    {
        bool ended = slow == RetryStep.Ended && retry!.Attempts == SlowRetry.MaxStarts;
        if (pending.Attempts > PendingRestart.MaxStarts && !ended) return 3;
        Restart.Update(pending with { Attempts = PendingRestart.MaxStarts + 1,
            HourlyAttempts = ended ? SlowRetry.MaxStarts + 1 : pending.HourlyAttempts });
        bool more = slow == RetryStep.Wait;
        Audit.Open(Root);
        Audit.Log("Health: start limit reached. " + (more ? "Hourly attempts follow." : "Manual check required."));
        RecoveryEvent("상태 확인 작업이 응답 없는 서비스를 중지한 뒤 다시 시작하지 못했습니다. 서비스를 직접 시작하세요.\r\n" +
                (more ? "그동안 한 시간에 한 번, 최대 " + SlowRetry.MaxStarts + "회 자동으로 시도합니다. 계속 중지해 두려면 시작 유형을 '사용 안 함'으로 바꾸세요.\r\n" : "") +
                "The health check stopped an unresponsive service and could not start it again. Start the service manually.\r\n" +
                (more ? "Until then it tries once an hour, at most " + SlowRetry.MaxStarts + " times. To keep the service stopped, set its startup type to Disabled.\r\n" : "") +
                "attempts=" + (PendingRestart.MaxStarts + (ended ? SlowRetry.MaxStarts : 0)));
        return 3;
    }

    static void RecoveryEvent(string message)
    {
        try { EventLog.WriteEntry("WinAutoTask", message, EventLogEntryType.Error, 102); }
        catch (Exception e) { Audit.Log("Event log unavailable " + e.GetType().Name); }
    }

    static int DropPending(string reason)
    {
        if (!File.Exists(PendingPath)) return 0;
        Restart.Started();
        Audit.Open(Root);
        Audit.Log("Health: pending restart cleared (" + reason + ").");
        return 0;
    }
    static void ForgetRestart()
    {
        Restart.Started();
        TryDelete(Restart.Marker);
    }
    static int ErrorCode(Exception e) => e.InnerException is System.ComponentModel.Win32Exception w ? w.NativeErrorCode : -1;

    static bool InMaintenance()
    {
        var flag = Path.Combine(Root, "maintenance");
        try { return File.Exists(flag) && HealthPolicy.MaintenanceActive(File.GetLastWriteTimeUtc(flag), DateTime.UtcNow); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return true; }
    }
    static string? ServiceImagePath()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + Transport.ServiceName);
            return key?.GetValue("ImagePath", null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
        }
        catch (Exception e) when (e is System.Security.SecurityException or IOException or UnauthorizedAccessException) { return null; }
    }
    static Process? Open(int pid)
    {
        try
        {
            var p = Process.GetProcessById(pid);
            _ = p.SafeHandle;
            return p;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { return null; }
    }
    static string? ImageOf(Process p)
    {
        try { return p.MainModule?.FileName; }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { return null; }
    }
    static string? ReadText(string file)
    {
        try { return File.Exists(file) && new FileInfo(file).Length < 4096 ? File.ReadAllText(file) : null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }
    static string[] ReadLines(string file) => ReadText(file)?.Split('\n', StringSplitOptions.RemoveEmptyEntries) ?? [];
    static void TryDelete(string file)
    {
        try { File.Delete(file); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
    // Starts the product agent in the console session when no verified agent runs there. An agent task that runs in
    // another session, such as a disconnected one, does not count.
    static void EnsureAgent()
    {
        try
        {
            int session = Transport.WTSGetActiveConsoleSessionId();
            // Nobody is signed in at the console. The logon trigger handles the next sign-in.
            if (session <= 0 || SessionInfo.SignIn(session) is not { } signIn) return;
            string agent = Transport.Sibling("Agent");
            var launches = AgentLaunch.Read(ReadLines(AgentPath));
            var last = AgentLaunch.Find(launches, session, signIn);
            if (AgentAge(agent, session) is { } age)
            {
                if (last != null && age >= AgentLaunch.Settled) SaveLaunches(AgentLaunch.Replace(launches, session, null));
                return;
            }
            if (last?.Due(Uptime) == false) return;
            using var ts = new TaskService();
            using var task = ts.GetTask(@"\WinAutoTask\Agent");
            if (task == null || !task.Enabled) return;
            var definition = task.Definition;
            if (definition.Actions.Count != 1 || definition.Actions[0] is not ExecAction action || !HealthPolicy.SamePath(action.Path, agent)) return;
            // Recorded before the launch. Without a record, a failing agent would be started again every minute.
            var launch = new AgentLaunch(session, signIn, (last?.Count ?? 0) + 1, Uptime);
            SaveLaunches(AgentLaunch.Replace(launches, session, launch));
            Audit.Open(Root);
            string result;
            try
            {
                // Any other policy could end or queue behind the agent of another signed-in user.
                if (task.State == TaskState.Running && definition.Settings.MultipleInstances != TaskInstancesPolicy.Parallel)
                    result = "task is busy in another session";
                else
                {
                    task.RunEx(TaskRunFlags.UseSessionId, session, null)?.Dispose();
                    var (running, exit) = WatchAgent(agent, session);
                    if (exit != null && !running) SaveLaunches(AgentLaunch.Replace(launches, session, launch = launch with { Exit = exit }));
                    result = running ? "running" : exit == AgentExit.Elevated ? "exited, elevated sign-in" :
                        exit != null ? "exited with code " + exit : "not seen";
                }
            }
            catch (Exception e) { result = "failed " + e.GetType().Name + " " + e.HResult.ToString("X8"); }
            Audit.Log("Health: agent launch " + launch.Count + " in session " + session + ", " + result +
                (result == "running" ? "." : ". Next attempt after " + (launch.Delay + 30) / 60 + " min."));
        }
        catch { /* Task Scheduler or session state is unavailable. The next run checks again. */ }
    }
    static void SaveLaunches(AgentLaunch[] launches) => File.WriteAllLines(AgentPath, launches.Select(l => l.ToString()));
    // Age of the verified agent in a session, or null when none runs there.
    static TimeSpan? AgentAge(string agent, int session)
    {
        TimeSpan? age = null;
        foreach (var p in Process.GetProcessesByName("WinAutoTask.Agent"))
            using (p)
            {
                if (p.SessionId != session || !HealthPolicy.SamePath(ImageOf(p), agent)) continue;
                try { age = DateTime.Now - p.StartTime; }
                catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { age ??= TimeSpan.Zero; }
            }
        return age;
    }
    // Observes a new agent for a few seconds. An agent that exits at once is only visible while its process handle is held.
    static (bool Running, int? Exit) WatchAgent(string agent, int session)
    {
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < AgentWatch)
        {
            using var process = FindAgent(agent, session);
            if (process == null) { Thread.Sleep(25); continue; }
            var left = AgentWatch - clock.Elapsed;
            if (!process.WaitForExit(left > TimeSpan.Zero ? left : TimeSpan.Zero)) return (true, null);
            // The logon trigger may have started another agent at the same moment.
            return (AgentAge(agent, session) != null, process.ExitCode);
        }
        return (AgentAge(agent, session) != null, null);
    }
    static Process? FindAgent(string agent, int session)
    {
        Process? found = null;
        foreach (var p in Process.GetProcessesByName("WinAutoTask.Agent"))
        {
            try
            {
                if (found == null && p.SessionId == session)
                {
                    _ = p.SafeHandle;
                    // The image is unreadable while a process starts or ends. Only a known other path is excluded.
                    if (ImageOf(p) is not { } image || HealthPolicy.SamePath(image, agent)) found = p;
                }
            }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            if (found != p) p.Dispose();
        }
        return found;
    }
}
internal static class Audit
{
    static string? path;
    static readonly object Gate = new();
    public static void Start(string root)
    {
        new HealthRestartFiles(root).Started();
        path = Path.Combine(root, "service.log");
        try
        {
            for (int i = 2; i <= 4; ++i) File.Delete(path + "." + i);
            if (File.Exists(path + ".1") && new FileInfo(path + ".1").Length > Limit) File.Delete(path + ".1");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        Log("start");
    }
    // Attaches without writing a start entry. Used by helper processes such as the health task.
    public static void Open(string root) => path ??= Path.Combine(root, "service.log");
    internal const int Limit = 512 * 1024;
    // Only fixed event names and numeric counters may reach this sink.
    public static void Log(string text)
    {
        if (path == null) return;
        lock (Gate)
        {
            try
            {
                string line = $"{DateTimeOffset.UtcNow:O} {text}\n";
                var current = new FileInfo(path);
                if (current.Exists && current.Length + System.Text.Encoding.UTF8.GetByteCount(line) > Limit)
                {
                    if (current.Length > Limit) current.Delete(); // Oversize file from a previous version.
                    else File.Move(path, path + ".1", true);
                }
                File.AppendAllText(path, line);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
