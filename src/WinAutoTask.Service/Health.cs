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

// Executed by the product-owned health task as SYSTEM. Never starts a deliberately stopped service.
internal static class Health
{
    static readonly string Root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "WinAutoTask", "Data");
    static string Self => Environment.ProcessPath ?? "";
    static long Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    public static async Task<int> Check()
    {
        int code = await CheckOnce();
        Measurement.HealthExit(code);
        return code;
    }

    static async Task<int> CheckOnce()
    {
        using (var id = WindowsIdentity.GetCurrent())
            if (!id.IsSystem) return 4;
        if (!HealthPolicy.SamePath(Self, Transport.Sibling("Service"))) return 4;
        if (InMaintenance()) return 0;
        using var control = new ServiceController(Transport.ServiceName);
        try
        {
            // Stopped, stopping, paused or starting: an operator, the installer or SCM owns the transition.
            if (control.Status != ServiceControllerStatus.Running) return 0;
        }
        catch (InvalidOperationException) { return 1; }
        int pid = Transport.ServicePid();
        if (pid <= 0 || !Directory.Exists(Root)) return 1;
        var checkpoint = Path.Combine(Root, "health.txt");
        try
        {
            var response = await Transport.Call(new(Operation.Health), false, 4500);
            try { if (File.Exists(checkpoint)) File.Delete(checkpoint); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return 2; }
            // A storage fault answers the pipe. A restart would not repair it, so the service handles it itself.
            if (response.Error != null) return 2;
            EnsureAgent();
            return 0;
        }
        catch (Exception)
        {
            long now = Now;
            int failures = HealthPolicy.NextFailures(ReadText(checkpoint), pid, now);
            try { File.WriteAllText(checkpoint, HealthPolicy.Checkpoint(pid, failures, now)); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return 2; }
            if (failures < HealthPolicy.FailuresBeforeRestart) return 1;
            try { return Recover(control, pid, now, failures == HealthPolicy.FailuresBeforeRestart); }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException)
            {
                Audit.Open(Root);
                Audit.Log("Health recovery error " + e.GetType().Name);
                return 1;
            }
        }
    }

    static int Recover(ServiceController control, int pid, long now, bool first)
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
        var historyPath = Path.Combine(Root, "health-recovery");
        var recent = HealthPolicy.Recent(ReadLines(historyPath), now);
        if (!HealthPolicy.CanRecover(recent))
        {
            if (first) Audit.Log("Health: recovery limit reached. Manual check required.");
            return 3;
        }
        File.WriteAllLines(historyPath, recent.Append(now).TakeLast(HealthPolicy.MaxRecoveries).Select(HealthPolicy.Seconds));
        var marker = Path.Combine(Root, "watchdog-restart");
        File.WriteAllText(marker, HealthPolicy.Seconds(now));
        Audit.Log("Health: service unresponsive. Graceful restart requested.");
        bool requested = true;
        try { control.Stop(false); }
        catch (InvalidOperationException) { requested = false; }
        bool exited = process.WaitForExit(requested ? 15000 : 2000);
        if (!exited)
        {
            control.Refresh();
            if (Transport.ServicePid() == pid && control.Status is ServiceControllerStatus.StopPending or ServiceControllerStatus.Running)
            {
                Audit.Log("Health: graceful stop timed out. Ending process.");
                try { process.Kill(false); } catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                exited = process.WaitForExit(10000);
            }
            if (!exited)
            {
                Audit.Log("Health: process did not exit.");
                if (Transport.ServicePid() == pid) TryDelete(marker);
                return 1;
            }
        }
        // Start explicitly. SCM failure actions may also fire after a forced end, so an already running service is fine.
        try { control.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(20)); }
        catch (System.ServiceProcess.TimeoutException) { }
        control.Refresh();
        if (control.Status != ServiceControllerStatus.Stopped) return 1;
        if (InMaintenance() || control.StartType == ServiceStartMode.Disabled)
        {
            Audit.Log("Health: restart skipped (maintenance or disabled).");
            return 1;
        }
        try
        {
            control.Start();
            control.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(30));
            Audit.Log("Health: service restarted.");
        }
        catch (Exception e) when (e is InvalidOperationException or System.ServiceProcess.TimeoutException)
        {
            Audit.Log("Health: restart pending " + e.GetType().Name);
        }
        return 1;
    }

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
    // Starts the product agent in the console session when no verified agent runs there.
    static void EnsureAgent()
    {
        try
        {
            int session = Transport.WTSGetActiveConsoleSessionId();
            if (session <= 0) return;
            string agent = Transport.Sibling("Agent");
            var processes = Process.GetProcessesByName("WinAutoTask.Agent");
            try { if (processes.Any(p => p.SessionId == session && HealthPolicy.SamePath(ImageOf(p), agent))) return; }
            finally { foreach (var p in processes) p.Dispose(); }
            using var ts = new TaskService();
            using var task = ts.GetTask(@"\WinAutoTask\Agent");
            if (task == null || !task.Enabled || task.State == TaskState.Running) return;
            var actions = task.Definition.Actions;
            if (actions.Count == 1 && actions[0] is ExecAction action && HealthPolicy.SamePath(action.Path, agent))
                task.RunEx(TaskRunFlags.UseSessionId, session, null)?.Dispose();
        }
        catch { /* No interactive desktop before sign-in. The logon trigger handles this case. */ }
    }
}
internal static class Audit
{
    static string? path;
    static readonly object Gate = new();
    public static void Start(string root)
    {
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
