using System.IO;
using System.Runtime.InteropServices;
using static WinAutoTask.Core.I18n;

namespace WinAutoTask.Desktop;

public partial class MainWindow
{
    bool measuring;

    // Do this once, off the UI thread, and only on opening Settings. A shared
    // runtime can support multiple products, so it is not charged to this folder.
    async void ShowInstallation()
    {
        if (measuring || InstallInfo.Text.Length > 0) return;
        measuring = true;
        try
        {
            var root = AppContext.BaseDirectory;
            bool bundled = File.Exists(Path.Combine(root, "coreclr.dll"));
            string kind = bundled ? T("앱 전용") : T("공용");
            var (size, mode) = await Task.Run(() => InstallationFiles.Measure(root));
            if (!CanRefresh) return;
            InstallInfo.Text = T(".NET {0} · {1}", Environment.Version, kind) +
                (mode.Length > 0 ? " · " + mode : "") +
                (size != null ? "  ·  " + T("앱 폴더 {0:N1} MiB", size.Value / 1048576.0) : "") +
                (bundled ? "" : " " + T("(공용 런타임 제외)"));
        }
        finally { measuring = false; }
    }
}

internal static class InstallationFiles
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    static extern uint GetCompressedFileSizeW(string path, out uint high);
    [DllImport("wofutil.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern int WofIsExternalFile(string path, out int external, out uint provider, out ulong info, ref uint length);

    internal static (long? Bytes, string Mode) Measure(string root)
    {
        long bytes = 0;
        try
        {
            if (!Path.IsPathFullyQualified(root) || root.StartsWith(@"\\", StringComparison.Ordinal)) return (null, "");
            var options = new EnumerationOptions
            {
                AttributesToSkip = 0,
                IgnoreInaccessible = false
            };
            // WOF-compressed files are reparse points too. Include the files but
            // never traverse directory links or arbitrary trees beside a portable app.
            var dirs = new Stack<string>();
            dirs.Push(root);
            int visited = 0;
            while (dirs.TryPop(out var dir))
            {
                foreach (var item in new DirectoryInfo(dir).EnumerateFileSystemInfos("*", options))
                {
                    if (++visited > 4096) return (null, "");
                    if (item.LinkTarget != null) continue;
                    if (item is DirectoryInfo sub)
                    {
                        if (!sub.Attributes.HasFlag(FileAttributes.ReparsePoint)) dirs.Push(sub.FullName);
                        continue;
                    }
                    uint low = GetCompressedFileSizeW(item.FullName, out uint high);
                    if (low == uint.MaxValue && Marshal.GetLastWin32Error() != 0) return (null, "");
                    bytes = checked(bytes + (((long)high << 32) | low));
                }
            }
            uint length = 8;
            string mode = "";
            if (WofIsExternalFile(Path.Combine(root, "System.Private.CoreLib.dll"), out int external,
                out uint provider, out ulong info, ref length) >= 0 && external != 0 && provider == 2 && length >= 4)
                mode = (uint)info switch { 0 => "XPRESS4K", 1 => "LZX", _ => "" };
            return (bytes, mode);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or
            NotSupportedException or OverflowException or DllNotFoundException or EntryPointNotFoundException)
        {
            return (null, "");
        }
    }
}
