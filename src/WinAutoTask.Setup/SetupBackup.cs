using System.Globalization;

namespace WinAutoTask.Setup;

/// <summary>Backup taken before files are replaced: a copy of the data folder and the previous program files.</summary>
public sealed record SetupBackup(string Directory, bool HadService)
{
    public string DataCopy => Path.Combine(Directory, "Data");
    public string AppCopy => Path.Combine(Directory, "App");
    string StateFile => Path.Combine(Directory, "state");

    public static SetupBackup Create(SetupLayout layout, bool hadService, DateTime utcNow)
    {
        System.IO.Directory.CreateDirectory(layout.BackupRoot);
        var stamp = utcNow.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        var name = stamp;
        for (int i = 1; System.IO.Directory.Exists(Path.Combine(layout.BackupRoot, name)); i++) name = stamp + "-" + i.ToString(CultureInfo.InvariantCulture);
        var backup = new SetupBackup(Path.Combine(layout.BackupRoot, name), hadService);
        System.IO.Directory.CreateDirectory(backup.Directory);
        File.WriteAllText(backup.StateFile, hadService ? "service=1" : "service=0");
        if (System.IO.Directory.Exists(layout.DataDirectory)) CopyTree(layout.DataDirectory, backup.DataCopy);
        File.WriteAllText(layout.PendingFile, name);
        if (System.IO.Directory.Exists(layout.AppDirectory)) MoveTree(layout.AppDirectory, backup.AppCopy, SetupLayout.IsInnoUninstallerFile);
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
    public void Restore(SetupLayout layout)
    {
        if (System.IO.Directory.Exists(AppCopy))
        {
            if (System.IO.Directory.Exists(layout.AppDirectory)) DeleteContents(layout.AppDirectory, SetupLayout.IsInnoUninstallerFile);
            MoveTree(AppCopy, layout.AppDirectory, _ => false);
        }
        if (System.IO.Directory.Exists(DataCopy))
        {
            if (System.IO.Directory.Exists(layout.DataDirectory)) System.IO.Directory.Delete(layout.DataDirectory, true);
            CopyTree(DataCopy, layout.DataDirectory);
        }
    }

    /// <summary>Keeps the newest backups and deletes older backup folders created by setup.</summary>
    public static void Prune(SetupLayout layout, int keep)
    {
        if (!System.IO.Directory.Exists(layout.BackupRoot)) return;
        var old = new DirectoryInfo(layout.BackupRoot).GetDirectories()
            .Where(d => SetupLayout.IsBackupName(d.Name) && !d.Attributes.HasFlag(FileAttributes.ReparsePoint))
            .OrderByDescending(d => d.Name, StringComparer.Ordinal).Skip(keep);
        foreach (var directory in old) directory.Delete(true);
    }

    public static void CopyTree(string source, string target)
    {
        System.IO.Directory.CreateDirectory(target);
        foreach (var file in System.IO.Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var to = Path.Combine(target, Path.GetRelativePath(source, file));
            System.IO.Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            File.Copy(file, to, true);
        }
    }

    public static void MoveTree(string source, string target, Func<string, bool> keep)
    {
        foreach (var file in System.IO.Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories).ToArray())
        {
            var relative = Path.GetRelativePath(source, file);
            if (keep(relative)) continue;
            var to = Path.Combine(target, relative);
            System.IO.Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            File.Move(file, to, true);
        }
        RemoveEmptyFolders(source);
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
