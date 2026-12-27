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
            var runtime = InstallationFiles.Runtime;
            var (size, mode) = await Task.Run(() => InstallationFiles.Measure(root, runtime is true));
            if (!CanRefresh) return;
            InstallInfo.Text = T(".NET {0} · {1}", Environment.Version, InstallationFiles.RuntimeText) +
                (mode.Length > 0 ? " · " + mode : "") +
                (size != null ? "  ·  " + T("앱 폴더 {0:N1} MiB", size.Value / 1048576.0) : "") +
                (runtime == false && size != null ? " " + T("(공용 런타임 제외)") : "");
        }
        finally { measuring = false; }
    }
}

internal static class InstallationFiles
{
    // Use the actual loaded assemblies. A shared installation may have an
    // unrelated file left over from an interrupted installation.
    internal static bool? Runtime => IsBundled(AppContext.BaseDirectory,
        typeof(object).Assembly.Location, typeof(System.Windows.Window).Assembly.Location);

    internal static string RuntimeText => Runtime switch
    {
        true => T("앱 전용"),
        false => T("공용"),
        _ => T("런타임 위치 확인 불가")
    };

    internal static bool? IsBundled(string folder, string core, string desktop)
    {
        if (!Path.IsPathFullyQualified(folder) || !Path.IsPathFullyQualified(core) || !Path.IsPathFullyQualified(desktop)) return null;
        string root = Path.TrimEndingDirectorySeparator(folder);
        bool Local(string file) => string.Equals(root, Path.GetDirectoryName(file), StringComparison.OrdinalIgnoreCase);
        bool bundled = Local(core);
        return bundled == Local(desktop) ? bundled : null;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    static extern uint GetCompressedFileSizeW(string path, out uint high);
    [DllImport("wofutil.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern int WofIsExternalFile(string path, out int external, out uint provider, out ulong info, ref uint length);

    internal static string StorageText(string? core, string? desktop) => (core, desktop) switch
    {
        (null, _) or (_, null) => T("주요 런타임 파일 압축 확인 불가"),
        _ when core != desktop => T("주요 런타임 파일 압축 상태 다름"),
        ("none", _) => T("주요 런타임 파일 압축 안 함"),
        _ => T("주요 런타임 파일 {0}", core)
    };

    static string? Probe(string path)
    {
        try
        {
            uint length = 8;
            if (WofIsExternalFile(path, out int external, out uint provider, out ulong info, ref length) != 0) return null;
            if (external == 0) return "none";
            if (provider != 2 || length < 4) return null;
            return (uint)info switch { 0 => "XPRESS4K", 1 => "LZX", _ => null };
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        { return null; }
    }

    internal static (long? Bytes, string Mode) Measure(string root, bool bundled)
    {
        long bytes = 0;
        string mode = "";
        try
        {
            if (!Path.IsPathFullyQualified(root) || root.StartsWith(@"\\", StringComparison.Ordinal)) return (null, "");
            if (bundled)
                mode = StorageText(Probe(Path.Combine(root, "System.Private.CoreLib.dll")),
                    Probe(Path.Combine(root, "PresentationFramework.dll")));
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
                    if (++visited > 4096) return (null, mode);
                    if (item.LinkTarget != null) continue;
                    if (item is DirectoryInfo sub)
                    {
                        if (!sub.Attributes.HasFlag(FileAttributes.ReparsePoint)) dirs.Push(sub.FullName);
                        continue;
                    }
                    uint low = GetCompressedFileSizeW(item.FullName, out uint high);
                    if (low == uint.MaxValue && Marshal.GetLastWin32Error() != 0) return (null, mode);
                    bytes = checked(bytes + (((long)high << 32) | low));
                }
            }
            return (bytes, mode);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or
            NotSupportedException or OverflowException or DllNotFoundException or EntryPointNotFoundException)
        {
            return (null, mode);
        }
    }
}
