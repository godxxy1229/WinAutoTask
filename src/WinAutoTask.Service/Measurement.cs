using System.Diagnostics;
using System.Globalization;

namespace WinAutoTask.Service;

// Formatting and gating for opt-in idle measurement (O2). Pure and culture invariant.
public static class MeasurePolicy
{
    public const long FlushIntervalMs = 60000;
    public const long MaxFileBytes = 32L * 1024 * 1024;
    public const string HealthHeader = "utc,pid,exit,wall_ms,cpu_ms,user_ms,peak_ws_mib,private_mib,handles,threads";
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
        try { using var self = Process.GetCurrentProcess(); Interlocked.Exchange(ref readyMs, (long)(DateTime.Now - self.StartTime).TotalMilliseconds); }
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
                Append("service.csv", MeasurePolicy.ServiceHeader, MeasurePolicy.Row(DateTimeOffset.UtcNow, self.Id, kind,
                    (long)(DateTime.Now - self.StartTime).TotalSeconds, Interlocked.Read(ref readyMs), (long)self.TotalProcessorTime.TotalMilliseconds,
                    MeasurePolicy.Mib(self.PrivateMemorySize64), MeasurePolicy.Mib(self.WorkingSet64), self.HandleCount, self.Threads.Count,
                    MeasurePolicy.Mib(GC.GetTotalMemory(false)), GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2),
                    Interlocked.Read(ref accepted), Interlocked.Read(ref served), Interlocked.Read(ref requestFaults), Interlocked.Read(ref acceptFaults),
                    Interlocked.Read(ref current), Interlocked.Read(ref peak)));
            }
            catch (Exception e) when (e is InvalidOperationException or NotSupportedException or System.ComponentModel.Win32Exception) { }
        }
    }

    // One row per health task run, written just before the process exits.
    public static void HealthExit(int code)
    {
        if (!Requested) return;
        try
        {
            using var self = Process.GetCurrentProcess();
            Append("health.csv", MeasurePolicy.HealthHeader, MeasurePolicy.Row(DateTimeOffset.UtcNow, self.Id, code,
                (long)(DateTime.Now - self.StartTime).TotalMilliseconds, (long)self.TotalProcessorTime.TotalMilliseconds,
                (long)self.UserProcessorTime.TotalMilliseconds, MeasurePolicy.Mib(self.PeakWorkingSet64), MeasurePolicy.Mib(self.PrivateMemorySize64),
                self.HandleCount, self.Threads.Count));
        }
        catch (Exception e) when (e is InvalidOperationException or NotSupportedException or System.ComponentModel.Win32Exception) { }
    }

    static void Append(string name, string header, string row)
    {
        var file = Path.Combine(Folder, name);
        try
        {
            var info = new FileInfo(file);
            if (info.Exists && (info.Length + row.Length + 1 > MeasurePolicy.MaxFileBytes ||
                (info.Attributes & FileAttributes.ReparsePoint) != 0)) return;
            File.AppendAllText(file, (info.Exists ? "" : header + "\n") + row + "\n");
        }
        // The folder was removed or is not writable. Stop measuring in this process.
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { active = false; }
    }
    static bool Exists(string path)
    {
        try { return Directory.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return false; }
    }
}
