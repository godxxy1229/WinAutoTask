using System.Security.Principal;

namespace WinAutoTask.Setup;

/// <summary>Setup steps called by the Inno Setup script. Each step only touches WinAutoTask resources.</summary>
public sealed class SetupWorkflow(SetupLayout layout, SetupLog log, SetupMachine? system = null, SetupObserver? state = null)
{
    readonly SetupMachine machine = system ?? new WindowsSetupMachine(layout);
    // A replaced machine must never be reported with the state of the real PC.
    readonly SetupObserver? observer = state ?? (system == null ? new SetupObserver(layout) : null);

    // Progress of this step, reported once when the setup run ends here.
    string app = "unchanged", service = "unchanged", cause = "none";
    string? before;
    // Set once this step starts to stop or replace anything. From then on the result states what is really there.
    bool pauseSet, touched, keptStopped, reviewStop;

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
                catch (SetupReviewException) when (cause == "none")
                {
                    cause = "review";
                    throw;
                }
                finally { Report(); }
                break;
            case "uninstall": Uninstall(); break;
            default: throw new ArgumentException("Unknown command", nameof(command));
        }
    }

    void Report()
    {
        if (touched) Observe();
        if (service == "stopped")
        {
            if (reviewStop)
                log.Write("Service stop: review. The service ran before setup. Check its startup type and whether the stop was intentional before starting it. Resume automation separately.");
            else if (keptStopped)
                log.Write("Service stop: preserved. Setup kept the previous service stop or disabled startup.");
        }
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
        bool pending = File.Exists(layout.PendingFile) || File.Exists(ServicePolicy.PathIn(layout.DataRoot));
        var recovery = pending ? "pending" : reviewStop && now == "stopped" ? "review" : "complete";
        log.Write($"State: service={now} tasks={tasks} recovery={recovery}");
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
        if (!forUninstall) CheckVersions();
        machine.ServiceIsOurs();
        machine.RequireOwnTasks();
        log.Write("Checks passed.");
    }

    /// <summary>Reject a known downgrade or damaged version note. Legacy installations can have neither version.</summary>
    void CheckVersions()
    {
        // An interrupted update leaves the previous version only in its backup.
        var pending = SetupBackup.Pending(layout);
        var installed = machine.ProgramVersion(pending?.AppCopy ?? layout.AppDirectory);
        if (installed != null && machine.PackageVersion is { } package && package.CompareTo(installed) < 0)
            throw new SetupDowngradeException(installed, package);
        // Validate the note that preparation will actually use before stopping anything.
        // An interrupted write in the live folder is repaired from the pending copy.
        var data = SetupVersion.OfData(pending?.DataCopy ?? layout.DataDirectory);
        pending?.CheckOrigin(installed, data);
    }

    /// <summary>Before files are copied: stop everything, pause, and back up data and the previous program files.</summary>
    public void Prepare()
    {
        Check(false);
        machine.SecureData();
        log.FileReady = true;
        ServicePolicy? restored = null;
        if (SetupBackup.Pending(layout) is { } interrupted)
        {
            log.Write("A previous setup did not finish. Restoring its backup first.");
            before = interrupted.Before;
            // Leave the old service stopped. It may be the reason for this repair, and it is replaced next.
            restored = RestorePending(interrupted, preparing: true);
        }
        bool hadService = machine.ServiceIsOurs();
        var policy = hadService ? restored ?? SavePolicy() : null;
        touched = true;
        try
        {
            if (hadService) machine.BlockStarts();
            machine.QuiesceTasks();
            if (hadService) machine.StopService();
            machine.ClosePrograms();
            before ??= PauseState();
            WritePauseMarker();
            // Last point where the previous version is still complete.
            FileLocks.RequireFree(layout);
            var backup = SetupBackup.Create(layout, hadService, DateTime.UtcNow, before, machine, policy);
            // The policy is already in the published backup.
            if (hadService) File.Delete(ServicePolicy.PathIn(layout.DataRoot));
            log.Write($"Backup created: {Path.GetFileName(backup.Directory)} " +
                $"package={machine.PackageVersion?.ToString() ?? SetupBackup.UnknownVersion} service={(hadService ? 1 : 0)}");
        }
        catch
        {
            log.Write("Preparation failed. Restoring the previous state.");
            // Report the failure that stopped the update. A second failure here is logged and marks the result unverified.
            try
            {
                if (SetupBackup.Pending(layout) is { } backup)
                {
                    RestorePending(backup);
                }
                else if (policy != null)
                {
                    RecoverRegistration(policy);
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

    // Written before the first SCM change, even if setup is interrupted before publishing a backup.
    ServicePolicy SavePolicy()
    {
        var saved = ServicePolicy.Read(layout.DataRoot);
        var policy = machine.CapturePolicy();
        if (saved is { Step: RegistrationStep.RestorePolicy } && RetryPolicy(saved, policy)) return saved;
        if (saved is { Step: RegistrationStep.Start } && RetryStart(saved, policy))
            policy = policy with { WasRunning = true };
        if (!policy.ShouldStart && (reviewStop || saved?.ReviewStop == true)) policy = policy with { ReviewStop = true };
        policy.Save(layout.DataRoot);
        return policy;
    }

    bool RetryPolicy(ServicePolicy saved, ServicePolicy current)
    {
        bool preparing = !saved.Restoring && saved.BeforeStart == null;
        var stamp = preparing ? null : StartupStamp.Read(layout);
        bool changed = stamp != null && saved.BeforeStart != null && stamp != saved.BeforeStart;
        bool same = saved.SameRecovery(current);
        bool disabled = current.Start == ServiceStart.Disabled;
        // Setup clears the actions while blocking starts. Restored actions and an
        // unchanged stamp cannot distinguish an interrupted restore from a manual stop.
        bool blocked = current.Actions.Length == 0 && (current.ResetSeconds == 0 || current.ResetSeconds == saved.ResetSeconds)
            && (!current.OnNonCrash || preparing && saved.OnNonCrash);
        bool retry = disabled && (current.WasRunning
            ? preparing && saved.WasRunning && (blocked || same)
            : blocked && !same && (preparing || stamp != null && stamp == saved.BeforeStart));
        reviewStop = !retry && saved.ShouldStart && !current.WasRunning &&
            (same && current.Start == saved.Start || disabled && !changed && (same || blocked));
        string activity = stamp == null || saved.BeforeStart == null ? "unknown" : changed ? "changed" : "unchanged";
        log.Write($"Service recovery: step=RestorePolicy prior={saved.Start} running={saved.WasRunning} current={current.Start} " +
            $"active={current.WasRunning} recoveryMatch={same} activity={activity} decision={(retry ? "retry" : "keep")}");
        return retry;
    }

    bool RetryStart(ServicePolicy saved, ServicePolicy current)
    {
        keptStopped = !current.WasRunning;
        if (!saved.ShouldStart || current.WasRunning || current.Start != saved.Start || !saved.SameRecovery(current)) return false;
        // A legacy retry has no baseline. Never infer that a stopped service failed to
        // start merely from the absence of a running process or an unchanged start type.
        if (saved.BeforeStart != null && saved.BeforeStart == StartupStamp.Read(layout))
        {
            keptStopped = false;
            return true;
        }
        reviewStop = true;
        return false;
    }

    void NoteStop(ServicePolicy policy)
    {
        keptStopped = !policy.ShouldStart;
        reviewStop |= policy.ReviewStop;
    }

    void RecoverRegistration(ServicePolicy policy)
    {
        NoteStop(policy);
        var marker = ServicePolicy.PathIn(layout.DataRoot);
        if (policy.Step == RegistrationStep.TasksOnly)
        {
            keptStopped = true;
            machine.RegisterTasks();
            File.Delete(marker);
            return;
        }
        bool ready = false;
        try
        {
            machine.RegisterTasks();
            ready = true;
        }
        finally
        {
            // Once the old files are complete, a Scheduler error must not strand the old
            // service disabled. Leave the registration marker for a retry in that case.
            bool start = policy.ShouldStart;
            if (policy.Step == RegistrationStep.RestorePolicy)
            {
                // Capture before SCM can start the service, including a queued recovery.
                var stamp = start ? StartupStamp.Read(layout) : null;
                machine.RestorePolicy(policy);
                if (start)
                {
                    try { (policy with { Step = RegistrationStep.Start, BeforeStart = stamp }).Save(layout.DataRoot); }
                    catch
                    {
                        reviewStop = true;
                        throw;
                    }
                }
            }
            else
            {
                // Never reapply the old startup type on a start-only retry.
                start = RetryStart(policy, machine.CapturePolicy());
            }
            if (start) StartAndNote();
            if (service != "starting")
            {
                if (ready) File.Delete(marker);
                else (policy with { Step = RegistrationStep.TasksOnly, ReviewStop = reviewStop }).Save(layout.DataRoot);
            }
        }
    }

    internal void CheckPayload(SetupBackup backup)
    {
        var package = machine.PackageVersion;
        if (package == null || machine.ProgramVersion(layout.AppDirectory)?.CompareTo(package) != 0)
            throw new SetupReviewException("The installed service version does not match the setup helper.");
        backup.CheckOrigin(machine.ProgramVersion(backup.AppCopy), SetupVersion.OfData(backup.DataCopy));
        if (backup.HadService) _ = backup.PreviousPolicy(layout);
    }

    /// <summary>After files are copied: secure folders, register the service and tasks, and start paused.</summary>
    public void Install(SetupCommand command)
    {
        RequireInstalledHelper();
        machine.RequireTrustedData();
        var backup = SetupBackup.Pending(layout) ?? throw new SetupReviewException("Installation requires a prepared backup.");
        FolderSecurity.RejectLinksInside(layout.AppDirectory);
        FolderSecurity.Apply(layout.AppDirectory, FolderSecurity.ProgramFolderAcl());
        if (FolderSecurity.HasUnexpectedWriters(layout.AppDirectory)) throw new SetupReviewException("The program folder still allows other accounts to write.");
        foreach (var program in SetupLayout.ProgramNames)
        {
            if (!File.Exists(Path.Combine(layout.AppDirectory, program))) throw new InvalidOperationException("Incomplete package: " + program);
        }
        CheckPayload(backup);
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
        TaskRegistration.PrepareFolders();
        FinishInstall(backup);
    }

    internal void FinishInstall(SetupBackup backup)
    {
        before = backup.Before;
        var policy = backup.HadService ? backup.PreviousPolicy(layout) : ServicePolicy.Default();
        NoteStop(policy);
        try
        {
            machine.AllowProbe();
            StartInstalledService();
            // The explicit installation needs a paused engine check even on a stopped installation.
            // Return it to the operator's state before enabling either recovery path.
            if (!policy.ShouldStart)
            {
                machine.BlockStarts();
                machine.StopService();
                service = "stopped";
            }
            machine.RegisterTasks();
            if (policy.ShouldStart && !machine.ServiceIsActive()) throw new EngineStartException();
            machine.RestorePolicy(policy);
            Commit();
        }
        catch
        {
            // Re-close the start window immediately. Rollback runs in a different process and
            // independently enforces the same guard, including when this process was killed.
            if (File.Exists(layout.PendingFile))
            {
                try { machine.BlockStarts(); }
                catch (Exception e) { log.Write("Could not disable service startup: " + e.Message); }
            }
            throw;
        }
        touched = pauseSet = true;
        app = "installed";
        log.Write("Installed. Automation is paused until an operator resumes it.");
        Report();
    }

    /// <summary>Keeps the data copy, drops the previous program files and clears the pending marker.</summary>
    internal void Commit()
    {
        var backup = SetupBackup.Pending(layout);
        if (backup == null) return;
        backup.MarkCommitted(layout, machine.PackageVersion);
        CleanUp(() =>
        {
            if (SetupBackup.KeepPreviousData(layout, backup.Directory, machine, log) is { } name)
                log.Write("Data from before the version change is kept separately: " + name);
        });
        // Pruning protects every unfinished source independently, even if the separate copy failed.
        CleanUp(() => SetupBackup.Prune(layout, SetupLayout.KeptBackups, backup.Directory));
    }

    void CleanUp(Action step)
    {
        try
        {
            step();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or SetupReviewException)
        {
            log.Write("Completed backup cleanup deferred until pruning. " + e.GetType().Name);
        }
    }

    /// <summary>Notes the newest version that may write this data, before its service starts. Rollback restores the old note.</summary>
    internal void RecordDataVersion()
    {
        if (machine.PackageVersion is not { } package || package.CompareTo(SetupVersion.OfData(layout.DataDirectory)) <= 0) return;
        var marker = Path.Combine(layout.DataDirectory, SetupLayout.DataVersionName);
        var temporary = Path.Combine(layout.BackupRoot, "data-version.tmp");
        SetupBackup.WriteThrough(temporary, package.ToString());
        File.Move(temporary, marker, true);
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
            if (ServicePolicy.Read(layout.DataRoot) is { } policy && machine.ServiceIsOurs())
            {
                touched = true;
                if (policy.Step == RegistrationStep.RestorePolicy)
                {
                    var current = machine.CapturePolicy();
                    if (!RetryPolicy(policy, current))
                    {
                        policy = current with { Step = RegistrationStep.TasksOnly, ReviewStop = reviewStop || policy.ReviewStop };
                        policy.Save(layout.DataRoot);
                    }
                }
                RecoverRegistration(policy);
                return;
            }
            log.Write("Nothing to restore.");
            return;
        }
        before = backup.Before;
        // No recorded failure means the update was canceled or stopped before the install step finished.
        cause = backup.Cause ?? "stopped";
        RestorePending(backup);
    }

    /// <summary>During a repair keep startup blocked across both the restore and the next backup.</summary>
    ServicePolicy? RestorePending(SetupBackup backup, bool preparing = false)
    {
        if (SetupLayout.IsUnder(AppContext.BaseDirectory, layout.AppDirectory)) throw new SetupReviewException("Rollback must run from the setup temporary folder.");
        app = "unverified";
        backup.CheckOrigin(machine.ProgramVersion(backup.AppCopy), SetupVersion.OfData(backup.DataCopy));
        var policy = backup.HadService ? backup.PreviousPolicy(layout) : null;
        bool ours = machine.ServiceIsOurs();
        touched = true;
        if (ours) machine.BlockStarts();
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
        if (policy != null)
        {
            if (!ours) machine.RegisterService();
            // Retain only the registration work across a failure after clearing pending.
            // A retry must never replay restored data over later edits.
            policy = policy with { Restoring = true, BeforeStart = StartupStamp.Read(layout) };
            policy.Save(layout.DataRoot);
        }
        else
        {
            machine.UnregisterTasks();
            if (ours) machine.DeleteService();
            File.Delete(ServicePolicy.PathIn(layout.DataRoot));
        }
        // Clear this before the service starts. If the start fails and the service runs again later,
        // the next setup must not replace newer schedules with this backup.
        backup.MarkRestored(layout);
        app = backup.HadService ? "restored" : "not-installed";
        log.Write("Previous state restored from " + Path.GetFileName(backup.Directory) + ".");
        CleanUp(() => backup.PruneChangedData(layout, log));
        if (!preparing && policy != null) RecoverRegistration(policy);
        if (!preparing) CleanUp(() => backup.PruneDuplicatePrograms(layout));
        return policy;
    }

    internal void StartInstalledService()
    {
        StartAndNote();
        if (service != "running" || !machine.ConfirmPausedEngine() || !machine.ServiceIsActive()) throw new EngineStartException();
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
        var policy = ours && SetupBackup.Pending(layout) == null ? SavePolicy() : null;
        try
        {
            if (ours) machine.BlockStarts();
            machine.QuiesceTasks();
            if (ours) machine.StopService();
            machine.ClosePrograms();
            machine.UnregisterTasks();
            if (Directory.Exists(layout.DataDirectory)) WritePauseMarker();
            if (ours) machine.DeleteService();
        }
        catch
        {
            if (policy != null)
            {
                try { RecoverRegistration(policy); }
                catch (Exception e) { log.Write("Registration recovery failed: " + e.Message); }
            }
            throw;
        }
        if (Directory.Exists(layout.DataRoot)) File.Delete(ServicePolicy.PathIn(layout.DataRoot));
        log.Write("Unregistered. Data, backups and the operators group were kept.");
    }

    void WritePauseMarker()
    {
        if (!Directory.Exists(layout.DataDirectory)) return;
        FolderSecurity.RejectLinkedPath(layout.DataDirectory);
        if (File.Exists(layout.PauseMarker) && File.GetAttributes(layout.PauseMarker).HasFlag(FileAttributes.ReparsePoint))
            throw new SetupReviewException("The pause marker is a link.");
        // Keep an unrecognized recovery marker for the service to diagnose.
        if (!File.Exists(layout.PauseMarker) || SetupBackup.IsNormalPause(layout.PauseMarker))
        {
            SetupBackup.WriteThrough(layout.PauseMarker, SetupLayout.PauseReason);
        }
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
