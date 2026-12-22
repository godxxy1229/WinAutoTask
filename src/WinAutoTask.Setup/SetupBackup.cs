using System.Globalization;

namespace WinAutoTask.Setup;

/// <summary>Backup taken before files are replaced: a copy of the data folder and the previous program files.</summary>
public sealed record SetupBackup(string Directory, bool HadService)
{
    internal const string UnknownVersion = "unknown";
    const string PreviousFile = "previous";

    public string DataCopy => Path.Combine(Directory, "Data");
    public string AppCopy => Path.Combine(Directory, "App");
    string StateFile => Path.Combine(Directory, "state");
    string StorageFile => Path.Combine(Directory, "storage");
    string BeforeFile => Path.Combine(Directory, "before");
    string CauseFile => Path.Combine(Directory, "cause");

    /// <summary>Automation before the update started: running, paused, new, or unknown for a backup made by an older setup.</summary>
    public string Before => ReadWord(BeforeFile) ?? "unknown";

    /// <summary>Why the update failed, or null when it ended without a recorded failure, such as a cancel or a power loss.</summary>
    public string? Cause => ReadWord(CauseFile);

    public void RecordCause(string cause) => File.WriteAllText(CauseFile, cause);

    /// <summary>Marks the data of a completed update for <see cref="KeepPreviousData"/>. The mark stays until that copy exists.</summary>
    internal void RecordPrevious(string version) => WriteThrough(Path.Combine(Directory, PreviousFile), version);

    public static SetupBackup Create(SetupLayout layout, bool hadService, DateTime utcNow, string before = "unknown")
    {
        System.IO.Directory.CreateDirectory(layout.BackupRoot);
        var stamp = utcNow.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        var name = stamp;
        for (int i = 1; System.IO.Directory.Exists(Path.Combine(layout.BackupRoot, name)); i++) name = stamp + "-" + i.ToString(CultureInfo.InvariantCulture);
        var backup = new SetupBackup(Path.Combine(layout.BackupRoot, name), hadService);
        System.IO.Directory.CreateDirectory(backup.Directory);
        bool hasPrograms = System.IO.Directory.Exists(layout.AppDirectory);
        try
        {
            File.WriteAllText(backup.StateFile, hadService ? "service=1" : "service=0");
            File.WriteAllText(backup.BeforeFile, before);
            if (System.IO.Directory.Exists(layout.DataDirectory)) CopyTree(layout.DataDirectory, backup.DataCopy);
            // Keep the old programs intact until every file has been copied. Moving them
            // one by one can leave an incomplete rollback source after a sharing violation.
            if (hasPrograms && PayloadCompression.InstalledMode(layout.AppDirectory) is { } mode)
                File.WriteAllText(backup.StorageFile, mode.ToString());
            if (hasPrograms) CopyTree(layout.AppDirectory, backup.AppCopy, SetupLayout.IsInnoUninstallerFile);
            string marker = Path.Combine(backup.Directory, "pending.tmp");
            WriteThrough(marker, name);
            File.Move(marker, layout.PendingFile);
        }
        catch
        {
            // Nothing was replaced yet. A partial copy must not keep a full disk full.
            try { System.IO.Directory.Delete(backup.Directory, true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            throw;
        }
        if (hasPrograms) DeleteContents(layout.AppDirectory, SetupLayout.IsInnoUninstallerFile);
        return backup;
    }

    public static SetupBackup? Pending(SetupLayout layout)
    {
        if (!File.Exists(layout.PendingFile)) return null;
        var name = File.ReadAllText(layout.PendingFile).Trim();
        if (!SetupLayout.IsBackupName(name)) throw new SetupReviewException("The pending backup marker is not valid.");
        var directory = Path.Combine(layout.BackupRoot, name);
        if (!System.IO.Directory.Exists(directory)) throw new SetupReviewException("The pending backup folder is missing.");
        var state = Path.Combine(directory, "state");
        return new SetupBackup(directory, File.Exists(state) && File.ReadAllText(state).Trim() == "service=1");
    }

    /// <summary>Puts the previous program files and data back. New program files are removed first.</summary>
    public void Restore(SetupLayout layout, SetupLog? log = null)
    {
        if (System.IO.Directory.Exists(AppCopy))
        {
            if (System.IO.Directory.Exists(layout.AppDirectory)) DeleteContents(layout.AppDirectory, SetupLayout.IsInnoUninstallerFile);
            CopyTree(AppCopy, layout.AppDirectory);
            if (File.Exists(StorageFile) && Enum.TryParse<PayloadCompression.Mode>(File.ReadAllText(StorageFile), out var mode)
                && Enum.IsDefined(mode))
            {
                var result = PayloadCompression.Apply(AppCopy, layout.AppDirectory, mode, PayloadCompression.Compress);
                log?.Write($"Rollback storage {mode}: {result.Packed} compressed, {result.Skipped} skipped.");
            }
        }
        if (System.IO.Directory.Exists(DataCopy))
        {
            // A locked DB can make a recursive delete fail after deleting the pause.
            // Keep the marker in place throughout cleanup and copying, including retries.
            System.IO.Directory.CreateDirectory(layout.DataDirectory);
            FolderSecurity.RejectLinksInside(layout.DataDirectory);
            WriteThrough(layout.PauseMarker, SetupLayout.PauseReason);
            bool IsMarker(string name) => name.Equals(Path.GetFileName(layout.PauseMarker), StringComparison.OrdinalIgnoreCase);
            DeleteContents(layout.DataDirectory, IsMarker);
            CopyTree(DataCopy, layout.DataDirectory, IsMarker);
        }
    }

    /// <summary>Writes a small marker that must survive a power loss right after this call.</summary>
    internal static void WriteThrough(string path, string text)
    {
        using var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read, 1, FileOptions.WriteThrough);
        file.Write(System.Text.Encoding.ASCII.GetBytes(text));
        file.Flush(true);
    }

    static string? ReadWord(string path)
    {
        if (!File.Exists(path) || new FileInfo(path).Length > 64) return null;
        var word = File.ReadAllText(path).Trim();
        return System.Text.RegularExpressions.Regex.IsMatch(word, "^[a-z0-9-]+$") ? word : null;
    }

    /// <summary>Keeps the newest backups and deletes older backup folders created by setup.</summary>
    public static void Prune(SetupLayout layout, int keep, string committedDirectory)
    {
        if (!System.IO.Directory.Exists(layout.BackupRoot)) return;
        if (keep < 1 || Pending(layout) != null || !File.Exists(Path.Combine(committedDirectory, "state"))) return;
        var old = new DirectoryInfo(layout.BackupRoot).GetDirectories()
            .Where(d => SetupLayout.IsBackupName(d.Name) && !d.Attributes.HasFlag(FileAttributes.ReparsePoint)
                && File.Exists(Path.Combine(d.FullName, "state")) && !SetupLayout.SamePath(d.FullName, committedDirectory))
            .OrderByDescending(d => d.Name, StringComparer.Ordinal).Skip(keep - 1);
        foreach (var directory in old)
        {
            DeleteOwned(directory);
        }
    }

    /// <summary>
    /// Keeps one copy of the data from before the last version change, apart from the backup that every setup replaces.
    /// Returns the new folder name, or null when there was nothing to keep.
    /// </summary>
    internal static string? KeepPreviousData(SetupLayout layout, string committedDirectory)
    {
        var root = new DirectoryInfo(layout.BackupRoot);
        var folders = root.GetDirectories().Where(d => !d.Attributes.HasFlag(FileAttributes.ReparsePoint)).ToArray();
        // A copy that failed last time is retried from its own backup.
        var source = folders.Where(d => SetupLayout.IsBackupName(d.Name) && File.Exists(Path.Combine(d.FullName, PreviousFile)))
            .OrderByDescending(d => SetupLayout.SamePath(d.FullName, committedDirectory))
            .ThenByDescending(d => d.Name, StringComparer.Ordinal).FirstOrDefault();
        if (source == null) return null;
        var mark = Path.Combine(source.FullName, PreviousFile);
        var older = folders.Where(d => SetupLayout.IsPreviousDataName(d.Name)).ToArray();
        var version = SetupVersion.Parse(File.ReadAllText(mark))?.ToString() ?? UnknownVersion;
        string? name = null;
        // Data of an unknown version never replaces a copy with a known one.
        if (version != UnknownVersion || older.Length == 0)
        {
            var stage = new DirectoryInfo(Path.Combine(root.FullName, "previous.tmp"));
            if (stage.Exists) DeleteOwned(stage);
            // Optional measurement logs can be large and are not needed to go back.
            CopyTree(Path.Combine(source.FullName, "Data"), Path.Combine(stage.FullName, "Data"),
                file => file.StartsWith("measure" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
            var full = $"previous-{version}-{source.Name}";
            name = full;
            for (int i = 1; System.IO.Directory.Exists(Path.Combine(root.FullName, name)); i++) name = full + "-" + i.ToString(CultureInfo.InvariantCulture);
            System.IO.Directory.Move(stage.FullName, Path.Combine(root.FullName, name));
            // The new copy is complete, so an older one is no longer needed.
            foreach (var directory in older) DeleteOwned(directory);
        }
        File.Delete(mark);
        return name;
    }

    static void DeleteOwned(DirectoryInfo directory)
    {
        FolderSecurity.RejectLinksInside(directory.FullName);
        directory.Delete(true);
    }

    public static void CopyTree(string source, string target, Func<string, bool>? skip = null)
    {
        System.IO.Directory.CreateDirectory(target);
        foreach (var file in System.IO.Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(source, file);
            if (skip?.Invoke(relative) == true) continue;
            var to = Path.Combine(target, relative);
            System.IO.Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            File.Copy(file, to, true);
        }
    }

    static void DeleteContents(string root, Func<string, bool> keep)
    {
        foreach (var file in System.IO.Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).ToArray())
        {
            if (keep(Path.GetRelativePath(root, file))) continue;
            File.SetAttributes(file, FileAttributes.Normal);
            File.Delete(file);
        }
        RemoveEmptyFolders(root);
    }

    static void RemoveEmptyFolders(string root)
    {
        foreach (var directory in System.IO.Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories).OrderByDescending(d => d.Length).ToArray())
        {
            if (!System.IO.Directory.EnumerateFileSystemEntries(directory).Any()) System.IO.Directory.Delete(directory);
        }
    }
}
