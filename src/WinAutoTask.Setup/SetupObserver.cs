using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.TaskScheduler;

namespace WinAutoTask.Setup;

/// <summary>Reads what Windows reports after a recovery. It changes nothing, and every answer is one ASCII word.</summary>
public class SetupObserver(SetupLayout layout)
{
    /// <summary>running, starting, stopping, stopped or absent.</summary>
    public virtual string Service()
    {
        const uint connect = 1, queryStatus = 4;
        const int doesNotExist = 1060;
        using var manager = Native.OpenSCManager(null, null, connect);
        if (manager.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
        using var service = Native.OpenService(manager, SetupLayout.ServiceName, queryStatus);
        if (service.IsInvalid)
        {
            int error = Marshal.GetLastWin32Error();
            return error == doesNotExist ? "absent" : throw new Win32Exception(error);
        }
        if (!Native.QueryServiceStatus(service, out var status)) throw new Win32Exception(Marshal.GetLastWin32Error());
        return status.CurrentState switch { 1 => "stopped", 2 => "starting", 3 => "stopping", _ => "running" };
    }

    /// <summary>ready, disabled, incomplete or absent for the logon and health tasks of this installation.</summary>
    public virtual string Tasks()
    {
        using var service = new TaskService();
        TaskFolder? folder;
        try { folder = service.GetFolder("\\" + SetupLayout.TaskFolderName); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { folder = null; }
        if (folder == null) return "absent";
        var tasks = folder.Tasks.ToArray();
        bool? Enabled(string name, string program) => tasks.FirstOrDefault(t => t.Name.Equals(name, StringComparison.OrdinalIgnoreCase)
            && t.Definition.Actions.FirstOrDefault() is ExecAction action && SetupLayout.SamePath(action.Path, program))?.Enabled;
        return (Enabled(TaskRegistration.AgentTask, layout.AgentExe), Enabled(TaskRegistration.HealthTask, layout.ServiceExe)) switch
        {
            (null, null) => "absent",
            (null, _) or (_, null) => "incomplete",
            (true, true) => "ready",
            _ => "disabled",
        };
    }

    static class Native
    {
        [StructLayout(LayoutKind.Sequential)]
        internal struct Status { public int ServiceType, CurrentState, ControlsAccepted, Win32ExitCode, ServiceSpecificExitCode, CheckPoint, WaitHint; }

        [DllImport("advapi32.dll", EntryPoint = "OpenSCManagerW", CharSet = CharSet.Unicode, SetLastError = true)]
        internal static extern ServiceRegistration.ServiceHandle OpenSCManager(string? machine, string? database, uint access);

        [DllImport("advapi32.dll", EntryPoint = "OpenServiceW", CharSet = CharSet.Unicode, SetLastError = true)]
        internal static extern ServiceRegistration.ServiceHandle OpenService(ServiceRegistration.ServiceHandle manager, string name, uint access);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool QueryServiceStatus(ServiceRegistration.ServiceHandle service, out Status status);
    }
}
