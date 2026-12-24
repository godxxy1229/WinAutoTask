using System.Globalization;

namespace WinAutoTask.Setup;

/// <summary>Backup taken before files are replaced: a copy of the data folder and the previous program files.</summary>
public sealed record SetupBackup(string Directory, bool HadService)
{
    internal const string UnknownVersion = "unknown";
    const string PreviousFile = "previous";
    const string SourceFile = "source";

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
        if (hasPrograms) DeleteContents(layout.AppDirectory, SetupLayout.IsInnoUninstallerFile, layout.LockGrace);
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

    /// <summary>
    /// Puts the previous program files and data back. Files that already match are left alone, so a program that
    /// only reads one of them cannot block the recovery. Safe to repeat after any interruption.
    /// </summary>
    public void Restore(SetupLayout layout, SetupLog? log = null)
    {
        if (System.IO.Directory.Exists(AppCopy))
        {
            RestorePrograms(layout.AppDirectory, log);
            if (File.Exists(StorageFile) && Enum.TryParse<PayloadCompression.Mode>(File.ReadAllText(StorageFile), out var mode)
                && Enum.IsDefined(mode))
            {
                var result = PayloadCompression.Apply(AppCopy, layout.AppDirectory, mode, PayloadCompression.Compress);
                log?.Write($"Rollback storage {mode}: {result.Packed} compressed, {result.Skipped} skipped.");
            }
        }
        if (System.IO.Directory.Exists(DataCopy)) RestoreData(layout, log);
    }

    /// <summary>Restores every file it can before it reports the first one that failed.</summary>
    void RestorePrograms(string target, SetupLog? log)
    {
        System.IO.Directory.CreateDirectory(target);
        Exception? failure = null;
        int kept = 0, failed = 0;
        void Try(string name, Action step)
        {
            try { step(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                failure ??= e;
                if (failed++ < 5) log?.Write("Not restored yet: " + name + " (" + e.GetType().Name + ")");
            }
        }
        foreach (var name in Files(target))
        {
            if (!SetupLayout.IsInnoUninstallerFile(name) && !File.Exists(Path.Combine(AppCopy, name)))
                Try(name, () => Delete(Path.Combine(target, name)));
        }
        foreach (var name in Files(AppCopy))
        {
            Try(name, () =>
            {
                string from = Path.Combine(AppCopy, name), to = Path.Combine(target, name);
                // A backup file that cannot be read must not cost the current one.
                using (Open(from)) { }
                if (Same(from, to)) { kept++; return; }
                System.IO.Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                if (File.Exists(to)) Delete(to);
                File.Copy(from, to);
            });
        }
        if (failure != null)
        {
            log?.Write($"{failed} program files could not be restored. The backup is kept for the next attempt.");
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
        }
        RemoveEmptyFolders(target);
        if (kept > 0) log?.Write($"{kept} program files already matched the previous version.");
    }

    void RestoreData(SetupLayout layout, SetupLog? log)
    {
        System.IO.Directory.CreateDirectory(layout.DataDirectory);
        FolderSecurity.RejectLinksInside(layout.DataDirectory);
        bool IsMarker(string name) => name.Equals(Path.GetFileName(layout.PauseMarker), StringComparison.OrdinalIgnoreCase);
        if (KeepChangedData(layout, DateTime.UtcNow, log) is { } changed)
            log?.Write("Data changed after the backup. The changed data was kept before restoring the backup: " + changed);
        // A locked DB can make the cleanup fail. Keep the marker in place throughout, including retries.
        WriteThrough(layout.PauseMarker, SetupLayout.PauseReason);
        var stage = new DirectoryInfo(Path.Combine(layout.BackupRoot, "restore.tmp"));
        if (stage.Exists) DeleteOwned(stage);
        stage.Create();
        // Copy first and only rename at the end, so an interruption leaves whole files.
        var replaced = Files(DataCopy).Where(n => !IsMarker(n) && !Same(Path.Combine(DataCopy, n), Path.Combine(layout.DataDirectory, n))).ToArray();
        foreach (var name in replaced) CopyFile(DataCopy, stage.FullName, name);
        // Remove the current files first. A log left by the current database must never meet the restored one.
        foreach (var name in Files(layout.DataDirectory))
        {
            if (!IsMarker(name) && !File.Exists(Path.Combine(DataCopy, name))) Delete(Path.Combine(layout.DataDirectory, name));
        }
        foreach (var name in replaced)
        {
            var live = Path.Combine(layout.DataDirectory, name);
            if (File.Exists(live)) Delete(live);
        }
        foreach (var name in replaced)
        {
            var live = Path.Combine(layout.DataDirectory, name);
            System.IO.Directory.CreateDirectory(Path.GetDirectoryName(live)!);
            File.Move(Path.Combine(stage.FullName, name), live);
        }
        RemoveEmptyFolders(layout.DataDirectory);
        DeleteOwned(stage);
    }

    /// <summary>
    /// Copies the current data aside when it is not what this backup holds, for example after schedules were edited
    /// between an interrupted update and its repair. Returns the new folder name, or null when nothing new was found.
    /// </summary>
    string? KeepChangedData(SetupLayout layout, DateTime utcNow, SetupLog? log)
    {
        bool Unchanged(string name) => Same(Path.Combine(DataCopy, name), Path.Combine(layout.DataDirectory, name));
        // Setup itself writes these two.
        var changed = Files(layout.DataDirectory).Where(n => !n.Equals(Path.GetFileName(layout.PauseMarker), StringComparison.OrdinalIgnoreCase)
            && !n.Equals(SetupLayout.DataVersionName, StringComparison.OrdinalIgnoreCase) && !Unchanged(n)).ToArray();
        if (changed.Length == 0) return null;
        var root = new DirectoryInfo(layout.BackupRoot);
        var older = ChangedCopies(layout);
        // A recovery that stopped after this step finds its own copy here.
        if (older.Any(c => changed.All(n => Same(Path.Combine(c.Folder.FullName, "Data", n), Path.Combine(layout.DataDirectory, n))))) return null;
        var stage = new DirectoryInfo(Path.Combine(root.FullName, "changed.tmp"));
        if (stage.Exists) DeleteOwned(stage);
        var data = Path.Combine(stage.FullName, "Data");
        CopyTree(layout.DataDirectory, data, n => IsMeasurement(n) && Unchanged(n));
        // Put back by hand, this copy must open paused.
        var marker = Path.Combine(data, Path.GetFileName(layout.PauseMarker));
        if (!File.Exists(marker)) WriteThrough(marker, SetupLayout.PauseReason);
        // The clock can be set back between attempts, so the order within one recovery is counted.
        var source = Path.GetFileName(Directory);
        int order = older.Where(c => c.Source == source).Select(c => c.Order).DefaultIfEmpty().Max() + 1;
        WriteThrough(Path.Combine(stage.FullName, SourceFile), source + " " + order.ToString(CultureInfo.InvariantCulture));
        var full = "changed-" + utcNow.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        var name = full;
        for (int i = 1; System.IO.Directory.Exists(Path.Combine(root.FullName, name)); i++) name = full + "-" + i.ToString(CultureInfo.InvariantCulture);
        System.IO.Directory.Move(stage.FullName, Path.Combine(root.FullName, name));
        return name;
    }

    /// <summary>
    /// Removes copies of changed data that the finished recovery replaced. Until a recovery finishes, every copy stays:
    /// an earlier one may be the only complete copy. The first copy made during this recovery is never removed.
    /// </summary>
    internal void PruneChangedData(SetupLayout layout, SetupLog? log = null)
    {
        if (File.Exists(layout.PendingFile) || !System.IO.Directory.Exists(layout.BackupRoot)) return;
        var source = Path.GetFileName(Directory);
        var copies = ChangedCopies(layout);
        var own = copies.Where(c => c.Source == source).OrderBy(c => c.Order).ToArray();
        if (own.Length == 0) return;
        var kept = own.Take(1).Concat(own.TakeLast(SetupLayout.KeptChangedData)).Select(c => c.Folder.FullName).ToHashSet();
        foreach (var copy in copies.Where(c => !kept.Contains(c.Folder.FullName)))
        {
            try
            {
                DeleteOwned(copy.Folder);
                log?.Write("Removed an older copy of changed data: " + copy.Folder.Name);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or SetupReviewException)
            {
                log?.Write("An older copy of changed data could not be removed: " + copy.Folder.Name + " (" + e.GetType().Name + ")");
            }
        }
    }

    /// <summary>Complete copies only. Each names the backup whose recovery made it, and its place in that recovery.</summary>
    static (DirectoryInfo Folder, string? Source, int Order)[] ChangedCopies(SetupLayout layout) =>
        new DirectoryInfo(layout.BackupRoot).GetDirectories()
            .Where(d => SetupLayout.IsChangedDataName(d.Name) && !d.Attributes.HasFlag(FileAttributes.ReparsePoint))
            .Select(d =>
            {
                var file = new FileInfo(Path.Combine(d.FullName, SourceFile));
                var words = file.Exists && file.Length <= 64 ? File.ReadAllText(file.FullName).Split(' ') : [];
                return words.Length == 2 && int.TryParse(words[1], NumberStyles.None, CultureInfo.InvariantCulture, out int order)
                    ? (d, words[0], order) : (d, (string?)null, 0);
            }).ToArray();

    static bool IsMeasurement(string name) => name.StartsWith("measure" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    static string[] Files(string root) => System.IO.Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
        .Select(f => Path.GetRelativePath(root, f)).ToArray();

    static FileStream Open(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.SequentialScan);

    /// <summary>
    /// Compares contents, also while another program reads the file. A file that cannot be read counts as different:
    /// a program file is then replaced, and changed data has to be copied first, which fails before anything is lost.
    /// </summary>
    static bool Same(string left, string right)
    {
        try { return Equal(left, right); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    static bool Equal(string left, string right)
    {
        if (!File.Exists(left) || !File.Exists(right)) return false;
        using var a = Open(left);
        using var b = Open(right);
        if (a.Length != b.Length) return false;
        byte[] x = new byte[81920], y = new byte[81920];
        while (true)
        {
            int read = a.ReadAtLeast(x, x.Length, false);
            if (read != b.ReadAtLeast(y, y.Length, false) || !x.AsSpan(0, read).SequenceEqual(y.AsSpan(0, read))) return false;
            if (read < x.Length) return true;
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
                IsMeasurement);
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
            CopyFile(source, target, relative);
        }
    }

    static void CopyFile(string source, string target, string name)
    {
        var to = Path.Combine(target, name);
        System.IO.Directory.CreateDirectory(Path.GetDirectoryName(to)!);
        File.Copy(Path.Combine(source, name), to, true);
    }

    /// <summary>Retries for a while, because a virus scanner can hold a file for a moment.</summary>
    static void DeleteContents(string root, Func<string, bool> keep, TimeSpan wait)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        foreach (var file in System.IO.Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).ToArray())
        {
            if (keep(Path.GetRelativePath(root, file))) continue;
            while (true)
            {
                try
                {
                    Delete(file);
                    break;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException && watch.Elapsed < wait) { Thread.Sleep(100); }
            }
        }
        RemoveEmptyFolders(root);
    }

    static void Delete(string file)
    {
        // Only a read-only file needs this. The folder may allow deletion of a file that refuses the change.
        if (File.GetAttributes(file).HasFlag(FileAttributes.ReadOnly)) File.SetAttributes(file, FileAttributes.Normal);
        File.Delete(file);
    }

    static void RemoveEmptyFolders(string root)
    {
        foreach (var directory in System.IO.Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories).OrderByDescending(d => d.Length).ToArray())
        {
            if (!System.IO.Directory.EnumerateFileSystemEntries(directory).Any()) System.IO.Directory.Delete(directory);
        }
    }
}
