using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace WinAutoTask.Setup;

/// <summary>
/// Finds programs that still use the installed files. Nothing is opened for writing, because Windows
/// expands a compressed program file as soon as it is opened that way.
/// </summary>
internal static class FileLocks
{
    internal const int SharingViolation = unchecked((int)0x80070020);
    const int LockViolation = unchecked((int)0x80070021);

    /// <summary>Throws while the installed files can still be left as they are.</summary>
    internal static void RequireFree(SetupLayout layout)
    {
        if (WaitUntilFree(layout) is { } blocked) throw new IOException("Program files are still in use. " + blocked, SharingViolation);
    }

    /// <summary>Waits for short-lived locks. Returns what still blocks the files, or null when they are free.</summary>
    internal static string? WaitUntilFree(SetupLayout layout)
    {
        var watch = Stopwatch.StartNew();
        while (true)
        {
            var blocked = Find(layout.AppDirectory);
            if (blocked == null || watch.Elapsed >= layout.LockGrace) return blocked;
            Thread.Sleep(250);
        }
    }

    static string? Find(string root)
    {
        if (!Directory.Exists(root)) return null;
        var programs = new List<string>();
        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(root, file);
            if (SetupLayout.IsInnoUninstallerFile(relative)) continue;
            // A reader that shares reading still prevents deletion, so ask for the file alone.
            try { using var handle = File.OpenHandle(file, FileMode.Open, FileAccess.Read, FileShare.None); }
            catch (IOException e) when (e.HResult is SharingViolation or LockViolation)
            {
                return Users(file) is { } users ? relative + ": " + users : relative;
            }
            if (Path.GetExtension(file).ToLowerInvariant() is ".exe" or ".dll") programs.Add(file);
        }
        // A loaded program holds no file handle, so ask Windows which processes use it.
        // Each answer takes a while on a busy PC, and the service is stopped meanwhile. Ask in parallel.
        string? found = null;
        Parallel.ForEach(programs, (file, loop) =>
        {
            if (Users(file) is not { } users) return;
            Interlocked.CompareExchange(ref found, Path.GetRelativePath(root, file) + ": " + users, null);
            loop.Stop();
        });
        return found;
    }

    /// <summary>
    /// Names and IDs of other processes that use this file, or null when there are none or Windows cannot tell.
    /// Restart Manager gives the same answer but expands compressed files while it looks. This handle reads attributes only.
    /// </summary>
    static string? Users(string file)
    {
        const uint readAttributes = 0x80, shareAll = 7, openExisting = 3;
        const int processIdsUsingFile = 47; // FileProcessIdsUsingFileInformation: a count, then the IDs
        const int most = 1024;
        using var handle = Native.CreateFile(file, readAttributes, shareAll, IntPtr.Zero, openExisting, 0, IntPtr.Zero);
        if (handle.IsInvalid) return null;
        int size = IntPtr.Size * (most + 1);
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (Native.NtQueryInformationFile(handle, out _, buffer, size, processIdsUsingFile) != 0) return null;
            var names = new List<string>();
            for (int i = 0, count = Math.Min(Marshal.ReadInt32(buffer), most); i < count; i++)
            {
                int id = (int)Marshal.ReadIntPtr(buffer, IntPtr.Size * (i + 1));
                if (id == Environment.ProcessId) continue;
                try
                {
                    using var process = Process.GetProcessById(id);
                    names.Add(process.ProcessName + " (" + id + ")");
                }
                // It ended in the meantime.
                catch (Exception e) when (e is ArgumentException or InvalidOperationException) { }
                catch (System.ComponentModel.Win32Exception) { names.Add("process (" + id + ")"); }
            }
            return names.Count == 0 ? null : string.Join(", ", names.Take(5));
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    static class Native
    {
        [StructLayout(LayoutKind.Sequential)]
        internal struct IoStatus { public IntPtr Status, Information; }

        [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
        internal static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);

        [DllImport("ntdll.dll")]
        internal static extern int NtQueryInformationFile(SafeFileHandle file, out IoStatus status, IntPtr buffer, int size, int kind);
    }
}
