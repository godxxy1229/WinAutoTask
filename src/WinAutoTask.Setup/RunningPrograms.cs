using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace WinAutoTask.Setup;

/// <summary>Closes WinAutoTask programs started from the installation folder so their files can be replaced.</summary>
public static class RunningPrograms
{
    public static void Close(SetupLayout layout, TimeSpan grace)
    {
        foreach (var file in SetupLayout.ProgramNames.Where(n => !n.StartsWith("WinAutoTask.Service", StringComparison.Ordinal)))
        {
            foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(file)))
            {
                using (process)
                {
                    string? path;
                    try { path = process.MainModule?.FileName; }
                    catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { continue; }
                    if (!SetupLayout.SamePath(path, Path.Combine(layout.AppDirectory, file))) continue;
                    try
                    {
                        if (process.CloseMainWindow() && process.WaitForExit((int)grace.TotalMilliseconds)) continue;
                        process.Kill();
                        process.WaitForExit((int)grace.TotalMilliseconds);
                    }
                    catch (InvalidOperationException) { }
                }
            }
        }
        // The simulation window starts its engine again while it is open, so engines come last.
        CloseEngines(layout, grace);
    }

    /// <summary>
    /// Ends simulation engines, which would otherwise hold the files for another minute. Other helpers may be
    /// changing a display or a task, so they only get time to finish. The Windows service is stopped separately.
    /// </summary>
    static void CloseEngines(SetupLayout layout, TimeSpan grace)
    {
        var watch = Stopwatch.StartNew();
        uint Left() => (uint)Math.Max(0, (grace - watch.Elapsed).TotalMilliseconds);
        var others = new List<SafeProcessHandle>();
        try
        {
            foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(layout.ServiceExe)))
            {
                int id = process.Id;
                process.Dispose();
                // One handle for every step, so a reused process ID can never be ended by mistake.
                const uint query = 0x1000, synchronize = 0x100000, terminate = 1;
                var handle = Native.OpenProcess(query | synchronize | terminate, false, id);
                if (handle.IsInvalid)
                {
                    handle.Dispose();
                    handle = Native.OpenProcess(query | synchronize, false, id);
                }
                if (handle.IsInvalid || !SetupLayout.SamePath(ImagePath(handle), layout.ServiceExe)) handle.Dispose();
                else if (IsSimulation(CommandLine(handle)) && Native.TerminateProcess(handle, 0))
                {
                    using (handle) _ = Native.WaitForSingleObject(handle, Left());
                }
                else others.Add(handle);
            }
            foreach (var handle in others) _ = Native.WaitForSingleObject(handle, Left());
        }
        finally { others.ForEach(h => h.Dispose()); }
    }

    /// <summary>True only for the exact command line that the simulation window uses.</summary>
    internal static bool IsSimulation(string? commandLine)
    {
        var line = commandLine?.Trim() ?? "";
        int end = line.StartsWith('"') ? line.IndexOf('"', 1) + 1 : line.IndexOf(".exe", StringComparison.OrdinalIgnoreCase) + 4;
        return end >= 4 && end < line.Length && line[end..].Trim() == "--sandbox";
    }

    static string? ImagePath(SafeProcessHandle process)
    {
        var path = new char[32768];
        int length = path.Length;
        return Native.QueryFullProcessImageName(process, 0, path, ref length) ? new string(path, 0, length) : null;
    }

    static string? CommandLine(SafeProcessHandle process)
    {
        const int commandLine = 60; // ProcessCommandLineInformation, a UNICODE_STRING followed by its text
        _ = Native.NtQueryInformationProcess(process, commandLine, IntPtr.Zero, 0, out int size);
        if (size is <= 0 or > 128 * 1024) return null;
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (Native.NtQueryInformationProcess(process, commandLine, buffer, size, out _) != 0) return null;
            int bytes = (ushort)Marshal.ReadInt16(buffer);
            var text = Marshal.ReadIntPtr(buffer, IntPtr.Size);
            return text == IntPtr.Zero ? null : Marshal.PtrToStringUni(text, bytes / 2);
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    static class Native
    {
        [DllImport("kernel32.dll", SetLastError = true)]
        internal static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int id);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool TerminateProcess(SafeProcessHandle process, uint exitCode);

        [DllImport("kernel32.dll", SetLastError = true)]
        internal static extern uint WaitForSingleObject(SafeProcessHandle process, uint milliseconds);

        [DllImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool QueryFullProcessImageName(SafeProcessHandle process, uint flags, [Out] char[] path, ref int length);

        [DllImport("ntdll.dll")]
        internal static extern int NtQueryInformationProcess(SafeProcessHandle process, int kind, IntPtr buffer, int size, out int needed);
    }
}
