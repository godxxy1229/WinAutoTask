using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace WinAutoTask.Setup;

internal sealed class EngineStartException(string? detail = null)
    : Exception("The new scheduling service did not confirm its paused state." + (detail == null ? "" : " " + detail));

/// <summary>Service, task, process and permission steps on this PC. Tests replace them so no real service is touched.</summary>
public abstract class SetupMachine(SetupLayout layout)
{
    // Test machines supply their own service operations and must never fall through to the real SCM.
    internal virtual ServicePolicy CapturePolicy() => ServicePolicy.Default(ServiceIsActive());
    internal virtual void BlockStarts() { }
    internal virtual void AllowProbe() { }
    internal virtual void RestorePolicy(ServicePolicy policy) { }

    static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(90);
    static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(60);
    static readonly TimeSpan CloseGrace = TimeSpan.FromSeconds(10);

    public virtual SetupVersion? PackageVersion => SetupVersion.Package;
    public virtual SetupVersion? ProgramVersion(string directory) => SetupVersion.OfPrograms(directory);
    public virtual void RequireTrustedData() => FolderSecurity.RequireTrustedExistingDataRoot(layout.DataRoot);
    public virtual void SecureData() => FolderSecurity.Apply(layout.DataRoot, FolderSecurity.DataFolderAcl());
    public virtual bool ServiceIsOurs() => ServiceRegistration.IsOurs(layout);
    public virtual bool ServiceIsActive() => ServiceRegistration.IsActive();
    public virtual void RegisterService() => ServiceRegistration.CreateOrUpdate(layout);
    public virtual void DeleteService() => ServiceRegistration.Delete();
    public virtual void StopService() => ServiceRegistration.StopAndWait(StopTimeout);

    /// <summary>Returns false when the service is still starting. Throws when it stopped again.</summary>
    public virtual bool StartService() => ServiceRegistration.StartAndConfirm(StartTimeout);

    /// <summary>
    /// Launches only the installed service's local read-only check. A session that the control pipe refuses, such as SSH,
    /// runs the same check through LocalSystem. Setup never continues without a paused answer from the new service.
    /// </summary>
    public virtual bool ConfirmPausedEngine()
    {
        var route = EngineProbe.CurrentRoute();
        var name = route == ProbeRoute.Caller ? "route=caller " : "route=local-system ";
        // Written at once, so the choice stays visible if setup ends during the check.
        Note("Engine check: " + name.TrimEnd());
        var elapsed = Stopwatch.StartNew();
        EngineCheck check;
        try
        {
            check = EngineProbe.Confirm(limit => route == ProbeRoute.Caller ? EngineProbe.RunAsCaller(layout, limit) : SystemProbe.Run(layout, limit),
                ServiceIsActive, () => elapsed.Elapsed, Thread.Sleep);
        }
        catch (Exception e) when (route == ProbeRoute.LocalSystem && e is COMException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            throw new EngineStartException(name + "error=" + e.GetType().Name + " 0x" + e.HResult.ToString("X8", CultureInfo.InvariantCulture));
        }
        if (!check.Confirmed) throw new EngineStartException(name + check);
        Note("Engine check passed: " + name + check);
        return true;
    }

    // Install has already secured the data folder when it asks for this check.
    void Note(string message)
    {
        var log = new SetupLog(layout) { FileReady = true };
        log.Write(message);
        log.Flush();
    }

    public virtual void RequireOwnTasks() => TaskRegistration.RequireOwnedOrAbsent(layout);
    public virtual void QuiesceTasks()
    {
        TaskRegistration.Quiesce(layout);
        SystemProbe.RemoveLeftovers(layout);
    }
    public virtual void RegisterTasks() => TaskRegistration.Register(layout);
    public virtual void UnregisterTasks() => TaskRegistration.Unregister(layout);
    public virtual void ClosePrograms() => RunningPrograms.Close(layout, CloseGrace);
}

internal sealed class WindowsSetupMachine(SetupLayout layout) : SetupMachine(layout)
{
    internal override ServicePolicy CapturePolicy() => ServiceRegistration.ReadPolicy();
    internal override void BlockStarts() => ServiceRegistration.BlockStarts();
    internal override void AllowProbe() => ServiceRegistration.AllowProbe();
    internal override void RestorePolicy(ServicePolicy policy) => ServiceRegistration.RestorePolicy(policy);
}
