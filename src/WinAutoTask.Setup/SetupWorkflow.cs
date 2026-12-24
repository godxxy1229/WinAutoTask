using System.Security.Principal;

namespace WinAutoTask.Setup;

/// <summary>Setup steps called by the Inno Setup script. Each step only touches WinAutoTask resources.</summary>
public sealed class SetupWorkflow(SetupLayout layout, SetupLog log, SetupMachine? system = null, SetupObserver? state = null)
{
    readonly SetupMachine machine = system ?? new SetupMachine(layout);
    // A replaced machine must never be reported with the state of the real PC.
    readonly SetupObserver? observer = state ?? (system == null ? new SetupObserver(layout) : null);

    // Progress of this step, reported once when the setup run ends here.
    string app = "unchanged", service = "unchanged", cause = "none";
    string? before;
    // Set once this step starts to stop or replace anything. From then on the result states what is really there.
    bool pauseSet, touched;

    public void Run(SetupCommand command)
    {
        switch (command.Verb)
        {
            case "check": Check(command.ForUninstall); break;
            case "prepare":
                try
                {
                    if (ResolveOperator(command) == null && command.CurrentOperator)
                        log.Write("No interactive operator selected. Assign membership in WinAutoTask Operators before using the desktop.");
                    Prepare();
                }
                catch (Exception e)
                {
                    cause = SetupResult.CauseOf(e);
                    Report();
                    throw;
                }
                break;
            // The installer runs rollback after these fail, and rollback reports the result.
            case "install": KeepCause(() => Install(command)); break;
            case "compact" when command.Storage is { } mode: KeepCause(() => PayloadCompression.Run(layout, log, mode)); break;
            case "rollback":
                try { Rollback(); }
                finally { Report(); }
                break;
            case "uninstall": Uninstall(); break;
            default: throw new ArgumentException("Unknown command", nameof(command));
        }
    }

    void Report()
    {
        if (touched) Observe();
        log.Write(new SetupResult(app, service, Automation(), before ?? PauseState(), cause).ToString());
    }

    /// <summary>Replaces the expected service state with the current one, and logs the tasks and an unfinished recovery.</summary>
    void Observe()
    {
        string Read(Func<string> query)
        {
            try { return query(); }
            catch (Exception e)
            {
                log.Write("State could not be read: " + e.GetType().Name);
                return "unverified";
            }
        }
        // Without an observer, only a started service can still be starting.
        var now = Read(() => observer?.Service() ??
            (!machine.ServiceIsOurs() ? "absent" : !machine.ServiceIsActive() ? "stopped" : service == "starting" ? service : "running"));
        var tasks = observer == null ? "unverified" : Read(observer.Tasks);
        log.Write($"State: service={now} tasks={tasks} recovery={(File.Exists(layout.PendingFile) ? "pending" : "complete")}");
        // Without a previous installation there was no service either.
        if (now == "absent" && (app == "not-installed" || app == "unchanged")) return;
        service = now;
    }

    string PauseState() => !Directory.Exists(layout.DataDirectory) ? "new" : File.Exists(layout.PauseMarker) ? "paused" : "running";

    string Automation()
    {
        var now = PauseState();
        if (now == "new") return "none";
        if (pauseSet) return now == "paused" ? "paused" : "unverified";
        return now == (before ?? now) ? "unchanged" : "unverified";
    }

    void KeepCause(Action step)
    {
        try { step(); }
        catch (Exception e)
        {
            try { SetupBackup.Pending(layout)?.RecordCause(SetupResult.CauseOf(e)); }
            catch (Exception note) when (note is IOException or UnauthorizedAccessException or SetupReviewException) { }
            throw;
        }
    }

    /// <summary>Read-only checks that existing resources belong to this installation.</summary>
    public void Check(bool forUninstall)
    {
        if (forUninstall) RequireInstalledHelper();
        FolderSecurity.RejectLinkedPath(layout.AppDirectory);
        FolderSecurity.RejectLinksInside(layout.AppDirectory);
        RequireRecognizableAppDirectory();
        machine.RequireTrustedData();
        log.FileReady = Directory.Exists(layout.DataRoot);
        if (!forUninstall) RejectDowngrade();
        machine.ServiceIsOurs();
        machine.RequireOwnTasks();
        log.Write("Checks passed.");
    }

    /// <summary>An older version may not read data that the installed version saved. An unknown version is not blocked.</summary>
    void RejectDowngrade()
    {
        // An interrupted update leaves the previous version only in its backup.
        var installed = machine.ProgramVersion(SetupBackup.Pending(layout)?.AppCopy ?? layout.AppDirectory);
        if (installed != null && machine.PackageVersion is { } package && package.CompareTo(installed) < 0)
            throw new SetupDowngradeException(installed, package);
    }

    /// <summary>Before files are copied: stop everything, pause, and back up data and the previous program files.</summary>
    public void Prepare()
    {
        Check(false);
        machine.SecureData();
        log.FileReady = true;
        bool restart = false;
        if (SetupBackup.Pending(layout) is { } interrupted)
        {
            log.Write("A previous setup did not finish. Restoring its backup first.");
            before = interrupted.Before;
            // Leave the old service stopped. It may be the reason for this repair, and it is replaced next.
            restart = RestorePending(interrupted);
        }
        bool hadService = machine.ServiceIsOurs();
        restart |= hadService && machine.ServiceIsActive();
        touched = true;
        try
        {
            machine.QuiesceTasks();
            machine.StopService();
            machine.ClosePrograms();
            before ??= PauseState();
            WritePauseMarker();
            // Last point where the previous version is still complete.
            FileLocks.RequireFree(layout);
            var backup = SetupBackup.Create(layout, hadService, DateTime.UtcNow, before);
            log.Write("Backup created: " + Path.GetFileName(backup.Directory));
        }
        catch
        {
            log.Write("Preparation failed. Restoring the previous state.");
            // Report the failure that stopped the update. A second failure here is logged and marks the result unverified.
            try
            {
                if (SetupBackup.Pending(layout) is { } backup)
                {
                    if (RestorePending(backup)) StartAndNote();
                }
                else if (hadService)
                {
                    try { machine.RegisterTasks(); }
                    finally { if (restart) StartAndNote(); }
                }
            }
            catch (Exception recovery)
            {
                if (service != "stopped") app = "unverified";
                log.Write("Recovery failed: " + recovery.GetType().Name + ": " + recovery.Message);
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
        RecordDataVersion();

        machine.ServiceIsOurs();
        machine.RegisterService();
        OperatorGroup.Ensure(ResolveOperator(command));
        machine.RegisterTasks();
        StartInstalledService();
        before = SetupBackup.Pending(layout)?.Before;
        Commit();
        app = "installed";
        log.Write("Installed. Automation is paused until an operator resumes it.");
        Report();
    }

    /// <summary>Keeps the data copy, drops the previous program files and clears the pending marker.</summary>
    internal void Commit()
    {
        var backup = SetupBackup.Pending(layout);
        if (backup == null) return;
        File.Delete(layout.PendingFile);
        bool kept = CleanUp(() =>
        {
            if (ReplacedVersion(backup) is { } version) backup.RecordPrevious(version);
            if (SetupBackup.KeepPreviousData(layout, backup.Directory) is { } name)
                log.Write("Data from before the version change is kept separately: " + name);
        });
        CleanUp(() =>
        {
            if (Directory.Exists(backup.AppCopy)) Directory.Delete(backup.AppCopy, true);
            // Until the separate copy exists, an older backup may hold the only data the previous version can read.
            // Do not evict a rollback source on a failed upgrade or a clock rollback.
            if (kept) SetupBackup.Prune(layout, SetupLayout.KeptBackups, backup.Directory);
        });
    }

    bool CleanUp(Action step)
    {
        try
        {
            step();
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or SetupReviewException)
        {
            log.Write("Completed backup cleanup deferred until pruning. " + e.GetType().Name);
            return false;
        }
    }

    /// <summary>
    /// The version whose data this update replaced, "unknown" when nothing recorded it, or null when the version
    /// did not go up. A reinstall must not push out the copy that an earlier version can still read.
    /// </summary>
    string? ReplacedVersion(SetupBackup backup)
    {
        var database = new FileInfo(Path.Combine(backup.DataCopy, "state.db"));
        if (!database.Exists || database.Length == 0) return null;
        // An older setup can run over newer data without converting it, so the newer of the two wrote the data.
        var program = machine.ProgramVersion(backup.AppCopy);
        var data = SetupVersion.OfData(backup.DataCopy);
        var previous = data?.CompareTo(program) > 0 ? data : program;
        if (previous == null) return SetupBackup.UnknownVersion;
        return previous.CompareTo(machine.PackageVersion) < 0 ? previous.ToString() : null;
    }

    /// <summary>Notes the newest version that may write this data, before its service starts. Rollback restores the old note.</summary>
    internal void RecordDataVersion()
    {
        if (machine.PackageVersion is not { } package || package.CompareTo(SetupVersion.OfData(layout.DataDirectory)) <= 0) return;
        SetupBackup.WriteThrough(Path.Combine(layout.DataDirectory, SetupLayout.DataVersionName), package.ToString());
    }

    /// <summary>Restores the pending backup. Without a previous service, removes what this setup registered.</summary>
    public void Rollback()
    {
        app = "unverified";
        machine.RequireTrustedData();
        log.FileReady = Directory.Exists(layout.DataRoot);
        var backup = SetupBackup.Pending(layout);
        if (backup == null)
        {
            app = "unchanged";
            log.Write("Nothing to restore.");
            return;
        }
        before = backup.Before;
        // No recorded failure means the update was canceled or stopped before the install step finished.
        cause = backup.Cause ?? "stopped";
        if (RestorePending(backup)) StartAndNote();
    }

    /// <summary>Restores files, data and registration, and leaves the service stopped. Returns whether a service was installed before.</summary>
    bool RestorePending(SetupBackup backup)
    {
        if (SetupLayout.IsUnder(AppContext.BaseDirectory, layout.AppDirectory)) throw new SetupReviewException("Rollback must run from the setup temporary folder.");
        app = "unverified";
        bool ours = machine.ServiceIsOurs();
        touched = true;
        machine.QuiesceTasks();
        if (ours) machine.StopService();
        machine.ClosePrograms();
        WritePauseMarker();
        // Files that already match need no replacement, so a remaining lock is not a failure yet.
        // Neither is a check that could not run. The recovery itself decides file by file.
        try
        {
            if (FileLocks.WaitUntilFree(layout) is { } blocked) log.Write("Program files are still in use. " + blocked);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or AggregateException)
        {
            log.Write("Program files could not be checked. Continuing the recovery. " + e.GetType().Name);
        }
        backup.Restore(layout, log);
        WritePauseMarker();
        if (backup.HadService)
        {
            if (!ours) machine.RegisterService();
            machine.RegisterTasks();
        }
        else
        {
            machine.UnregisterTasks();
            if (ours) machine.DeleteService();
        }
        // Clear this before the service starts. If the start fails and the service runs again later,
        // the next setup must not replace newer schedules with this backup.
        File.Delete(layout.PendingFile);
        app = backup.HadService ? "restored" : "not-installed";
        log.Write("Previous state restored from " + Path.GetFileName(backup.Directory) + ".");
        CleanUp(() => backup.PruneChangedData(layout, log));
        return backup.HadService;
    }

    internal void StartInstalledService()
    {
        StartAndNote();
        if (service != "running" || !machine.ConfirmPausedEngine()) throw new EngineStartException();
    }

    void StartAndNote()
    {
        service = "stopped";
        service = machine.StartService() ? "running" : "starting";
    }

    /// <summary>Unregisters the service and tasks. Data, backups and the operators group are kept.</summary>
    public void Uninstall()
    {
        Check(true);
        bool ours = machine.ServiceIsOurs();
        machine.QuiesceTasks();
        if (ours) machine.StopService();
        machine.ClosePrograms();
        machine.UnregisterTasks();
        if (ours) machine.DeleteService();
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
            var flag = new FileInfo(layout.PauseMarker).Length > 7 ? [] : File.ReadAllBytes(layout.PauseMarker);
            if (flag is not [1] && !flag.AsSpan().SequenceEqual("install"u8))
            {
                pauseSet = true;
                return;
            }
        }
        SetupBackup.WriteThrough(layout.PauseMarker, SetupLayout.PauseReason);
        pauseSet = true;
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
