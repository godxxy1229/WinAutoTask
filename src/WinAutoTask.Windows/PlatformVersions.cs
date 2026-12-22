using System.Runtime.InteropServices;

namespace WinAutoTask.Windows;

public static class PlatformVersions
{
    // Same Windows component used by the service. No connection or access to user data.
    [DllImport("winsqlite3.dll", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern IntPtr sqlite3_libversion();

    public static string WindowsSqlite()
    {
        try { return Marshal.PtrToStringAnsi(sqlite3_libversion()) ?? "?"; }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return "?";
        }
    }
}
