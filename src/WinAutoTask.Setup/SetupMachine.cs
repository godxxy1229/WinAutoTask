using System.Diagnostics;

namespace WinAutoTask.Setup;

internal sealed class EngineStartException() : Exception("The new scheduling service did not confirm its paused state.");

/// <summary>Service, task, process and permission steps on this PC. Tests replace them so no real service is touched.</summary>
public class SetupMachine(SetupLayout layout)
{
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

    // SCM Running precedes the worker's store open and pipe initialization.
    // Launch only the installed service's local read-only check during setup.
    public virtual bool ConfirmPausedEngine()
    {
        var elapsed = Stopwatch.StartNew();
        while (elapsed.Elapsed < TimeSpan.FromSeconds(30))
        {
            using var probe = Process.Start(new ProcessStartInfo(layout.ServiceExe, "--check --strict")
            {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = layout.AppDirectory,
                RedirectStandardOutput = true
            });
            if (probe == null) return false;
            if (!probe.WaitForExit(5000))
            {
                if (!probe.HasExited) probe.Kill();
                return false;
            }
            // A protected instance must remain repairable through Diagnostics.
            if (probe.ExitCode is 4 or 6)
                return probe.StandardOutput.ReadToEnd().Contains(" paused=True ", StringComparison.Ordinal);
            if (probe.ExitCode != 2 || !ServiceIsActive()) return false;
            Thread.Sleep(500);
        }
        return false;
    }

    public virtual void RequireOwnTasks() => TaskRegistration.RequireOwnedOrAbsent(layout);
    public virtual void QuiesceTasks() => TaskRegistration.Quiesce(layout);
    public virtual void RegisterTasks() => TaskRegistration.Register(layout);
    public virtual void UnregisterTasks() => TaskRegistration.Unregister(layout);
    public virtual void ClosePrograms() => RunningPrograms.Close(layout, CloseGrace);
}
