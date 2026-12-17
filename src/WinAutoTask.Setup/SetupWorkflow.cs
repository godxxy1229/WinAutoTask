using System.Security.Principal;

namespace WinAutoTask.Setup;

/// <summary>Setup steps called by the Inno Setup script. Each step only touches WinAutoTask resources.</summary>
public sealed class SetupWorkflow(SetupLayout layout, SetupLog log)
{
    static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(90);
    static readonly TimeSpan CloseGrace = TimeSpan.FromSeconds(10);

    public void Run(SetupCommand command)
    {
        switch (command.Verb)
        {
            case "check": Check(command.ForUninstall); break;
            case "prepare":
                if (ResolveOperator(command) == null && command.CurrentOperator)
                    log.Write("No interactive operator selected. Assign membership in WinAutoTask Operators before using the desktop.");
                Prepare();
                break;
            case "install": Install(command); break;
            case "compact" when command.Storage is { } mode: PayloadCompression.Run(layout, log, mode); break;
            case "rollback": Rollback(); break;
            case "uninstall": Uninstall(); break;
            default: throw new ArgumentException("Unknown command", nameof(command));
        }
    }

    /// <summary>Read-only checks that existing resources belong to this installation.</summary>
    public void Check(bool forUninstall)
    {
        if (forUninstall) RequireInstalledHelper();
        FolderSecurity.RejectLinkedPath(layout.AppDirectory);
        FolderSecurity.RejectLinksInside(layout.AppDirectory);
        RequireRecognizableAppDirectory();
        FolderSecurity.RequireTrustedExistingDataRoot(layout.DataRoot);
        log.FileReady = Directory.Exists(layout.DataRoot);
        ServiceRegistration.IsOurs(layout);
        TaskRegistration.RequireOwnedOrAbsent(layout);
        log.Write("Checks passed.");
    }

    /// <summary>Before files are copied: stop everything, pause, and back up data and the previous program files.</summary>
    public void Prepare()
    {
        Check(false);
        FolderSecurity.Apply(layout.DataRoot, FolderSecurity.DataFolderAcl());
        log.FileReady = true;
        if (SetupBackup.Pending(layout) != null)
        {
            log.Write("A previous setup did not finish. Restoring its backup first.");
            Rollback();
        }
        bool hadService = ServiceRegistration.IsOurs(layout);
        bool restart = hadService && ServiceRegistration.IsActive();
        try
        {
            TaskRegistration.Quiesce(layout);
            ServiceRegistration.StopAndWait(StopTimeout);
            RunningPrograms.Close(layout, CloseGrace);
            WritePauseMarker();
            var backup = SetupBackup.Create(layout, hadService, DateTime.UtcNow);
            log.Write("Backup created: " + Path.GetFileName(backup.Directory));
        }
        catch
        {
            log.Write("Preparation failed. Restoring the previous state.");
            if (SetupBackup.Pending(layout) != null) Rollback();
            else if (hadService)
            {
                try { TaskRegistration.Register(layout); }
                finally { if (restart) ServiceRegistration.Start(); }
            }
            throw;
        }
    }

    /// <summary>After files are copied: secure folders, register the service and tasks, and start paused.</summary>
    public void Install(SetupCommand command)
    {
        RequireInstalledHelper();
        FolderSecurity.RejectLinksInside(layout.AppDirectory);
        FolderSecurity.Apply(layout.AppDirectory, FolderSecurity.ProgramFolderAcl());
        if (FolderSecurity.HasUnexpectedWriters(layout.AppDirectory)) throw new SetupReviewException("The program folder still allows other accounts to write.");
        foreach (var program in SetupLayout.ProgramNames)
        {
            if (!File.Exists(Path.Combine(layout.AppDirectory, program))) throw new InvalidOperationException("Incomplete package: " + program);
        }
        FolderSecurity.Apply(layout.DataRoot, FolderSecurity.DataFolderAcl());
        log.FileReady = true;
        Directory.CreateDirectory(layout.DataDirectory);
        FolderSecurity.RejectLinksInside(layout.DataRoot);
        if (FolderSecurity.HasUnexpectedWriters(layout.DataRoot)) throw new SetupReviewException("The data folder still allows other accounts to write.");
        WritePauseMarker();

        ServiceRegistration.IsOurs(layout);
        ServiceRegistration.CreateOrUpdate(layout);
        OperatorGroup.Ensure(ResolveOperator(command));
        TaskRegistration.Register(layout);
        ServiceRegistration.Start();
        Commit();
        log.Write("Installed. Automation is paused until an operator resumes it.");
    }

    /// <summary>Keeps the data copy, drops the previous program files and clears the pending marker.</summary>
    void Commit()
    {
        var backup = SetupBackup.Pending(layout);
        if (backup == null) return;
        File.Delete(layout.PendingFile);
        try
        {
            if (Directory.Exists(backup.AppCopy)) Directory.Delete(backup.AppCopy, true);
            // Do not evict a rollback source on a failed upgrade or a clock rollback.
            SetupBackup.Prune(layout, SetupLayout.KeptBackups, backup.Directory);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or SetupReviewException)
        {
            log.Write("Completed backup cleanup deferred until pruning.");
        }
    }

    /// <summary>Restores the pending backup. Without a previous service, removes what this setup registered.</summary>
    public void Rollback()
    {
        if (SetupLayout.IsUnder(AppContext.BaseDirectory, layout.AppDirectory)) throw new SetupReviewException("Rollback must run from the setup temporary folder.");
        FolderSecurity.RequireTrustedExistingDataRoot(layout.DataRoot);
        log.FileReady = Directory.Exists(layout.DataRoot);
        var backup = SetupBackup.Pending(layout);
        if (backup == null)
        {
            log.Write("Nothing to restore.");
            return;
        }
        bool ours = ServiceRegistration.IsOurs(layout);
        TaskRegistration.Quiesce(layout);
        if (ours) ServiceRegistration.StopAndWait(StopTimeout);
        RunningPrograms.Close(layout, CloseGrace);
        backup.Restore(layout, log);
        WritePauseMarker();
        if (backup.HadService)
        {
            if (!ours) ServiceRegistration.CreateOrUpdate(layout);
            TaskRegistration.Register(layout);
            ServiceRegistration.Start();
        }
        else
        {
            TaskRegistration.Unregister(layout);
            if (ours) ServiceRegistration.Delete();
        }
        File.Delete(layout.PendingFile);
        log.Write("Previous state restored from " + Path.GetFileName(backup.Directory) + ".");
    }

    /// <summary>Unregisters the service and tasks. Data, backups and the operators group are kept.</summary>
    public void Uninstall()
    {
        Check(true);
        bool ours = ServiceRegistration.IsOurs(layout);
        TaskRegistration.Quiesce(layout);
        if (ours) ServiceRegistration.StopAndWait(StopTimeout);
        RunningPrograms.Close(layout, CloseGrace);
        TaskRegistration.Unregister(layout);
        if (ours) ServiceRegistration.Delete();
        if (Directory.Exists(layout.DataDirectory)) WritePauseMarker();
        log.Write("Unregistered. Data, backups and the operators group were kept.");
    }

    void WritePauseMarker()
    {
        if (!Directory.Exists(layout.DataDirectory)) return;
        FolderSecurity.RejectLinkedPath(layout.DataDirectory);
        if (File.Exists(layout.PauseMarker) && File.GetAttributes(layout.PauseMarker).HasFlag(FileAttributes.ReparsePoint))
            throw new SetupReviewException("The pause marker is a link.");
        // Keep an unrecognized recovery marker for the service to diagnose.
        if (File.Exists(layout.PauseMarker))
        {
            if (new FileInfo(layout.PauseMarker).Length > 7) return;
            var flag = File.ReadAllBytes(layout.PauseMarker);
            if (flag is not [1] && !flag.AsSpan().SequenceEqual("install"u8)) return;
        }
        File.WriteAllText(layout.PauseMarker, SetupLayout.PauseReason);
    }

    void RequireInstalledHelper()
    {
        if (!SetupLayout.SamePath(AppContext.BaseDirectory, layout.AppDirectory))
            throw new SetupReviewException("This command must run from the installed program folder.");
    }

    void RequireRecognizableAppDirectory()
    {
        if (!Directory.Exists(layout.AppDirectory) || !Directory.EnumerateFileSystemEntries(layout.AppDirectory).Any()) return;
        bool known = SetupLayout.ProgramNames.Any(p => File.Exists(Path.Combine(layout.AppDirectory, p))) ||
            Directory.EnumerateFiles(layout.AppDirectory, "unins*.dat").Any();
        if (!known) throw new SetupReviewException("The program folder contains files from another product.");
    }

    static SecurityIdentifier? ResolveOperator(SetupCommand command)
    {
        if (command.Operator != null) return OperatorGroup.Resolve(command.Operator);
        if (!command.CurrentOperator) return null;
        using var identity = WindowsIdentity.GetCurrent();
        return identity.User is { } user && !user.IsWellKnown(WellKnownSidType.LocalSystemSid) ? user : null;
    }
}
