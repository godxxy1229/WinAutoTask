using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace WinAutoTask.Setup;

/// <summary>Fixed machine-wide locations and names shared by every setup step.</summary>
public sealed record SetupLayout(string AppDirectory, string DataRoot)
{
    public const string ServiceName = "WinAutoTask";
    public const string ServiceDisplayName = "WinAutoTask";
    public const string ServiceDescription = "Local WinAutoTask schedule engine";
    public const string OperatorsGroup = "WinAutoTask Operators";
    public const string OperatorsComment = "Manage schedules on this computer";
    public const string TaskFolderName = "WinAutoTask";
    public const string ScheduleFolderName = "Schedules";
    public const string ManagedAuthor = "WinAutoTask.Managed.v1";
    public const string PauseReason = "install";
    /// <summary>File in the data folder that names the newest version that may have written it.</summary>
    public const string DataVersionName = "data-version";
    public const int KeptBackups = 1;
    /// <summary>
    /// Copies of data that changed after a backup, counted once a recovery has finished. The first copy of that
    /// recovery is always kept as well, so repeated attempts cannot replace it.
    /// </summary>
    public const int KeptChangedData = 1;

    /// <summary>How long setup waits for another program to release an installed file.</summary>
    public TimeSpan LockGrace { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>SCM recovery: reset after one day, restart after 5, 30 and 120 seconds.</summary>
    public static readonly TimeSpan RecoveryReset = TimeSpan.FromDays(1);
    public static readonly TimeSpan[] RecoveryDelays = [TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(120)];

    public static readonly string[] ProgramNames = ["WinAutoTask.Service.exe", "WinAutoTask.Agent.exe", "WinAutoTask.Desktop.exe"];

    public string DataDirectory => Path.Combine(DataRoot, "Data");
    public string PauseMarker => Path.Combine(DataDirectory, "paused");
    public string BackupRoot => Path.Combine(DataRoot, "Backup");
    public string PendingFile => Path.Combine(BackupRoot, "pending");
    public string LogFile => Path.Combine(DataRoot, "setup.log");
    public string ServiceExe => Path.Combine(AppDirectory, "WinAutoTask.Service.exe");
    public string AgentExe => Path.Combine(AppDirectory, "WinAutoTask.Agent.exe");
    public string DesktopExe => Path.Combine(AppDirectory, "WinAutoTask.Desktop.exe");
    public string HelperExe => Path.Combine(AppDirectory, "WinAutoTask.Setup.exe");
    public string ServiceCommandLine => Quote(ServiceExe);

    public static SetupLayout Machine() => new(
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WinAutoTask"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "WinAutoTask"));

    public static string Quote(string path) => "\"" + path + "\"";

    public static bool SamePath(string? left, string? right) =>
        left != null && right != null &&
        string.Equals(Normalize(left), Normalize(right), StringComparison.OrdinalIgnoreCase);

    static string Normalize(string path) => Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar);

    public static bool IsUnder(string path, string root)
    {
        var full = Normalize(path);
        var parent = Normalize(root) + Path.DirectorySeparatorChar;
        return full.StartsWith(parent, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Extracts the executable from a service ImagePath, with or without quotes and arguments.</summary>
    public static string? ImageExecutable(string? imagePath)
    {
        if (string.IsNullOrWhiteSpace(imagePath)) return null;
        var raw = Environment.ExpandEnvironmentVariables(imagePath.Trim());
        if (raw.StartsWith('"'))
        {
            int end = raw.IndexOf('"', 1);
            return end > 1 ? raw[1..end] : null;
        }
        int exe = raw.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        return exe > 0 ? raw[..(exe + 4)] : raw;
    }

    /// <summary>Per-service SID (NT SERVICE\name), computed so it can be used before the service exists.</summary>
    public static SecurityIdentifier ServiceSid(string serviceName)
    {
        var hash = SHA1.HashData(Encoding.Unicode.GetBytes(serviceName.ToUpperInvariant()));
        var parts = Enumerable.Range(0, 5).Select(i => BitConverter.ToUInt32(hash, i * 4).ToString(System.Globalization.CultureInfo.InvariantCulture));
        return new SecurityIdentifier("S-1-5-80-" + string.Join('-', parts));
    }

    /// <summary>Inno Setup uninstaller files that must stay in the application folder.</summary>
    public static bool IsInnoUninstallerFile(string relativePath) =>
        !relativePath.Contains(Path.DirectorySeparatorChar) &&
        System.Text.RegularExpressions.Regex.IsMatch(relativePath, @"^unins\d{3}\.(exe|dat|msg)$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    public static bool IsBackupName(string name) =>
        System.Text.RegularExpressions.Regex.IsMatch(name, @"^\d{8}T\d{6}Z(-\d+)?$");

    /// <summary>
    /// Data kept from before the last version change. Setups up to beta.14 delete every folder that matches IsBackupName
    /// except their own, so this name must never match it.
    /// </summary>
    public static bool IsPreviousDataName(string name) => PreviousDataVersion(name) != null;

    internal static string? PreviousDataVersion(string name)
    {
        var match = System.Text.RegularExpressions.Regex.Match(name, @"^previous-([0-9A-Za-z.-]+)-\d{8}T\d{6}Z(-\d+)*$");
        var release = match.Groups[1].Value;
        return release == SetupBackup.UnknownVersion || SetupVersion.ParseMarker(release) != null ? release : null;
    }

    /// <summary>Data that changed after a backup, kept before that backup was restored. No setup may match it as a backup.</summary>
    public static bool IsChangedDataName(string name) =>
        System.Text.RegularExpressions.Regex.IsMatch(name, @"^changed-\d{8}T\d{6}Z(-\d+)?$");
}
