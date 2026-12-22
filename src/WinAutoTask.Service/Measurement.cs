using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace WinAutoTask.Service;

// Formatting and gating for opt-in idle measurement (O2). Pure and culture invariant.
public static class MeasurePolicy
{
    public const long FlushIntervalMs = 60000;
    public const long MaxFileBytes = 32L * 1024 * 1024;
    // Longest time a finished helper waits for its own row. The service is waiting for that helper to exit.
    public const int ReportLimitMs = 250;
    // One row per finished run. Health, reconcile and display use the same columns in separate files.
    public const string RunHeader = "utc,pid,exit,wall_ms,cpu_ms,user_ms,peak_ws_mib,private_mib,handles,threads";
    public const string HealthHeader = RunHeader;
    public const string ServiceHeader = "utc,pid,event,uptime_s,ready_ms,cpu_ms,private_mib,ws_mib,handles,threads,gc_heap_mib,gen0,gen1,gen2,accepted,served,request_faults,accept_faults,active,peak_active";
    static readonly CultureInfo C = CultureInfo.InvariantCulture;
    public static string Mib(long bytes) => (bytes / 1048576.0).ToString("0.00", C);
    public static string Row(params object?[] fields) =>
        string.Join(",", fields.Select(f => f switch
        {
            null => "",
            DateTimeOffset t => t.UtcDateTime.ToString("O", C),
            IFormattable x => x.ToString(null, C),
            _ => f.ToString()!.Replace(",", ";", StringComparison.Ordinal)
        }));
    // A periodic snapshot is due on the first call and then once per interval. Tick counts are monotonic.
    public static bool Due(long lastTick, long nowTick) => lastTick == long.MinValue || nowTick - lastTick >= FlushIntervalMs;
}

internal enum AppendResult { Written, Busy, Refused }

// Appends whole rows to one size-limited file. Never creates the folder, because the folder is the opt-in switch.
internal static class MeasureLog
{
    const int RetryDelayMs = 20;
    static readonly UTF8Encoding Utf8 = new(false);

    // Helpers can finish at the same moment, so a sharing conflict is retried up to the given number of attempts.
    public static AppendResult Append(string file, string header, string row, int attempts = 1)
    {
        while (true)
        {
            try { return Write(file, header, row); }
            catch (IOException e) when ((e.HResult & 0xFFFF) is 32 or 33)
            {
                if (--attempts <= 0) return AppendResult.Busy;
                Thread.Sleep(RetryDelayMs);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return AppendResult.Refused; }
        }
    }
    static AppendResult Write(string file, string header, string row)
    {
        var info = new FileInfo(file);
        if (info.Exists && (info.Attributes & FileAttributes.ReparsePoint) != 0) return AppendResult.Refused;
        // The open handle excludes other writers, so only the first one sees an empty file and adds the header.
        using var stream = new FileStream(file, FileMode.Append, FileAccess.Write, FileShare.Read, 1);
        var bytes = Utf8.GetBytes((stream.Length == 0 ? header + "\n" : "") + row + "\n");
        if (stream.Length + bytes.Length > MeasurePolicy.MaxFileBytes) return AppendResult.Refused;
        stream.Write(bytes);
        return AppendResult.Written;
    }
}

// Opt-in counters. Enabled only when Data\measure exists before the process starts.
// When disabled, skip all counter work on the IPC path.
// Only numeric counters are written. Failures never change the caller's result.
internal static class Measurement
{
    static readonly string Folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "WinAutoTask", "Data", "measure");
    static readonly bool Requested = Exists(Folder);
    static volatile bool active;
    static long accepted, served, requestFaults, acceptFaults, current, peak, readyMs = -1, lastFlush = long.MinValue;
    static readonly object Gate = new();

    public static void Accepted()
    {
        if (!active) return;
        Interlocked.Increment(ref accepted);
        long now = Interlocked.Increment(ref current), seen;
        while (now > (seen = Interlocked.Read(ref peak)) && Interlocked.CompareExchange(ref peak, now, seen) != seen) { }
    }
    public static void AcceptFault() { if (active) Interlocked.Increment(ref acceptFaults); }
    public static void Served() { if (active) Interlocked.Increment(ref served); }
    public static void RequestFault() { if (active) Interlocked.Increment(ref requestFaults); }
    public static void Closed() { if (!active) return; Interlocked.Decrement(ref current); Flush("tick"); }

    // Called once when the production listener starts.
    public static void Ready()
    {
        if (!Requested) return;
        active = true;
        try { using var self = Process.GetCurrentProcess(); Interlocked.Exchange(ref readyMs, (long)Age(self).TotalMilliseconds); }
        catch (Exception e) when (e is InvalidOperationException or NotSupportedException or System.ComponentModel.Win32Exception) { }
        Flush("ready", true);
    }
    public static void Stopped() { if (active) Flush("stop", true); }

    static void Flush(string kind, bool force = false)
    {
        long now = Environment.TickCount64;
        if (!active || (!force && !MeasurePolicy.Due(Interlocked.Read(ref lastFlush), now))) return;
        lock (Gate)
        {
            if (!force && !MeasurePolicy.Due(lastFlush, now)) return;
            Interlocked.Exchange(ref lastFlush, now);
            try
            {
                using var self = Process.GetCurrentProcess();
                var row = MeasurePolicy.Row(DateTimeOffset.UtcNow, self.Id, kind,
                    (long)Age(self).TotalSeconds, Interlocked.Read(ref readyMs), (long)self.TotalProcessorTime.TotalMilliseconds,
                    MeasurePolicy.Mib(self.PrivateMemorySize64), MeasurePolicy.Mib(self.WorkingSet64), self.HandleCount, self.Threads.Count,
                    MeasurePolicy.Mib(GC.GetTotalMemory(false)), GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2),
                    Interlocked.Read(ref accepted), Interlocked.Read(ref served), Interlocked.Read(ref requestFaults), Interlocked.Read(ref acceptFaults),
                    Interlocked.Read(ref current), Interlocked.Read(ref peak));
                // A periodic row that meets another reader is skipped. The folder being gone, not writable or full ends measurement in this process.
                if (MeasureLog.Append(Path.Combine(Folder, "service.csv"), MeasurePolicy.ServiceHeader, row, force ? 5 : 1) == AppendResult.Refused) active = false;
            }
            catch (Exception e) when (e is InvalidOperationException or NotSupportedException or System.ComponentModel.Win32Exception) { }
        }
    }

    // One row per finished run, written just before the process exits. Exit codes pass through unchanged.
    // A run that is killed or crashes leaves no row. Measure-Idle.ps1 reports those from the outside.
    public static void HealthExit(int code) { if (Requested) Report(Folder, "health.csv", code); }
    public static int ReconcileExit(int code)
    {
        // Code 3 rejects a caller other than the installed service. No reconcile work ran.
        if (code != 3 && Requested) Report(Folder, "reconcile.csv", code);
        return code;
    }
    public static int DisplayExit(int code)
    {
        if (Requested) Report(Folder, "display.csv", code);
        return code;
    }

    internal static void Report(string folder, string name, int code, int limitMs = MeasurePolicy.ReportLimitMs)
    {
        try
        {
            using var self = Process.GetCurrentProcess();
            var row = MeasurePolicy.Row(DateTimeOffset.UtcNow, self.Id, code,
                (long)Age(self).TotalMilliseconds, (long)self.TotalProcessorTime.TotalMilliseconds,
                (long)self.UserProcessorTime.TotalMilliseconds, MeasurePolicy.Mib(self.PeakWorkingSet64), MeasurePolicy.Mib(self.PrivateMemorySize64),
                self.HandleCount, self.Threads.Count);
            // Slow storage must not hold the process open. Past the limit the row is given up and the process exits.
            var writer = new Thread(() =>
            {
                try { MeasureLog.Append(Path.Combine(folder, name), MeasurePolicy.RunHeader, row, 5); }
                catch (Exception) { }
            })
            { IsBackground = true, Name = "WinAutoTask measure" };
            writer.Start();
            writer.Join(limitMs);
        }
        catch (Exception) { }
    }

    // UTC keeps the age correct when daylight saving time changes during a long run.
    static TimeSpan Age(Process self) => DateTime.UtcNow - self.StartTime.ToUniversalTime();
    static bool Exists(string path)
    {
        try { return Directory.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return false; }
    }
}
