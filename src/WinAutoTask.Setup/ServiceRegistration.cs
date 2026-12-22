using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace WinAutoTask.Setup;

/// <summary>Registers and controls the WinAutoTask Windows service through the Service Control Manager API.</summary>
public static class ServiceRegistration
{
    const uint ScManagerAllAccess = 0xF003F;
    const uint ServiceAllAccess = 0xF01FF;
    const uint ServiceWin32OwnProcess = 0x10;
    const uint ServiceAutoStart = 2;
    const uint ServiceErrorNormal = 1;
    const uint ServiceNoChange = 0xFFFFFFFF;
    const uint ControlStop = 1;
    const int StateStopped = 1;
    const int StateRunning = 4;
    const int ErrorServiceDoesNotExist = 1060;
    const int ErrorServiceNotActive = 1062;
    const int ErrorServiceAlreadyRunning = 1056;
    const int ErrorProcessAborted = 1067;

    /// <summary>Registered executable of the service, or null when the service is absent.</summary>
    public static string? RegisteredExecutable()
    {
        using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + SetupLayout.ServiceName);
        return key == null ? null : SetupLayout.ImageExecutable(key.GetValue("ImagePath", null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string);
    }

    /// <summary>Throws when a service with our name exists but points somewhere else.</summary>
    public static bool IsOurs(SetupLayout layout)
    {
        var registered = RegisteredExecutable();
        if (registered == null) return false;
        if (!SetupLayout.SamePath(registered, layout.ServiceExe))
            throw new SetupReviewException("Service " + SetupLayout.ServiceName + " is registered for another program.");
        return true;
    }

    public static void CreateOrUpdate(SetupLayout layout)
    {
        using var manager = OpenManager();
        var handle = Native.OpenService(manager, SetupLayout.ServiceName, ServiceAllAccess);
        if (handle.IsInvalid)
        {
            handle.Dispose();
            handle = Native.CreateService(manager, SetupLayout.ServiceName, SetupLayout.ServiceDisplayName, ServiceAllAccess,
                ServiceWin32OwnProcess, ServiceAutoStart, ServiceErrorNormal, layout.ServiceCommandLine, null, IntPtr.Zero, null, null, null);
            if (handle.IsInvalid) throw Fail("CreateService");
        }
        else if (!Native.ChangeServiceConfig(handle, ServiceWin32OwnProcess, ServiceAutoStart, ServiceNoChange, layout.ServiceCommandLine,
            null, IntPtr.Zero, null, null, null, SetupLayout.ServiceDisplayName))
        {
            throw Fail("ChangeServiceConfig");
        }
        using (handle) Configure(handle);
    }

    static void Configure(SafeHandle service)
    {
        var description = new Native.ServiceDescription { Description = SetupLayout.ServiceDescription };
        if (!Native.ChangeServiceConfig2(service, 1, ref description)) throw Fail("Service description");
        var sidInfo = new Native.ServiceSidInfo { SidType = 1 };
        if (!Native.ChangeServiceConfig2(service, 5, ref sidInfo)) throw Fail("Service SID type");
        var actions = SetupLayout.RecoveryDelays.Select(d => new Native.ScAction { Type = 1, Delay = (uint)d.TotalMilliseconds }).ToArray();
        var size = Marshal.SizeOf<Native.ScAction>();
        var buffer = Marshal.AllocHGlobal(size * actions.Length);
        try
        {
            for (int i = 0; i < actions.Length; i++) Marshal.StructureToPtr(actions[i], buffer + i * size, false);
            var failure = new Native.ServiceFailureActions
            {
                ResetPeriod = (uint)SetupLayout.RecoveryReset.TotalSeconds,
                ActionCount = (uint)actions.Length,
                Actions = buffer,
            };
            if (!Native.ChangeServiceConfig2(service, 2, ref failure)) throw Fail("Service recovery");
        }
        finally { Marshal.FreeHGlobal(buffer); }
        var flag = new Native.ServiceFailureActionsFlag { OnNonCrashFailures = 1 };
        if (!Native.ChangeServiceConfig2(service, 4, ref flag)) throw Fail("Service recovery flag");
    }

    public static bool IsActive()
    {
        using var manager = OpenManager();
        using var service = OpenExisting(manager);
        return Query(service).CurrentState != StateStopped;
    }

    public static void Start()
    {
        using var manager = OpenManager();
        using var service = OpenExisting(manager);
        var wait = Stopwatch.StartNew();
        const int StopPending = 3;
        while (Query(service).CurrentState == StopPending && wait.Elapsed < TimeSpan.FromSeconds(30))
            Thread.Sleep(250);
        if (!Native.StartService(service, 0, IntPtr.Zero) && Marshal.GetLastWin32Error() != ErrorServiceAlreadyRunning) throw Fail("StartService");
    }

    /// <summary>Starts the service and checks that it reaches Running. Returns false while a slow start is still in progress.</summary>
    public static bool StartAndConfirm(TimeSpan timeout)
    {
        Start();
        using var manager = OpenManager();
        using var service = OpenExisting(manager);
        var wait = Stopwatch.StartNew();
        while (true)
        {
            int state = Query(service).CurrentState;
            if (state == StateRunning) return true;
            if (state == StateStopped) throw new Win32Exception(ErrorProcessAborted, "The service stopped while starting.");
            if (wait.Elapsed > timeout) return false;
            Thread.Sleep(250);
        }
    }

    /// <summary>Stops the service and waits for its process to exit. Returns false when it was not registered.</summary>
    public static bool StopAndWait(TimeSpan timeout)
    {
        using var manager = OpenManager();
        using var service = Native.OpenService(manager, SetupLayout.ServiceName, ServiceAllAccess);
        if (service.IsInvalid)
        {
            if (Marshal.GetLastWin32Error() == ErrorServiceDoesNotExist) return false;
            throw Fail("OpenService");
        }
        var status = Query(service);
        if (status.CurrentState == StateStopped) return true;
        int processId = (int)status.ProcessId;
        var plain = new Native.ServiceStatus();
        if (!Native.ControlService(service, ControlStop, ref plain) && Marshal.GetLastWin32Error() != ErrorServiceNotActive) throw Fail("Stop service");
        var watch = Stopwatch.StartNew();
        while (Query(service).CurrentState != StateStopped)
        {
            if (watch.Elapsed > timeout) throw new TimeoutException("The service did not stop in time.");
            Thread.Sleep(500);
        }
        if (processId > 0)
        {
            try
            {
                using var process = Process.GetProcessById(processId);
                process.WaitForExit((int)Math.Max(1000, (timeout - watch.Elapsed).TotalMilliseconds));
            }
            catch (ArgumentException) { }
        }
        return true;
    }

    public static void Delete()
    {
        using var manager = OpenManager();
        using var service = OpenExisting(manager);
        if (!Native.DeleteService(service)) throw Fail("DeleteService");
    }

    static Native.ServiceStatusProcess Query(SafeHandle service)
    {
        if (!Native.QueryServiceStatusEx(service, 0, out var status, Marshal.SizeOf<Native.ServiceStatusProcess>(), out _)) throw Fail("QueryServiceStatusEx");
        return status;
    }

    static ServiceHandle OpenManager()
    {
        var manager = Native.OpenSCManager(null, null, ScManagerAllAccess);
        return manager.IsInvalid ? throw Fail("OpenSCManager") : manager;
    }

    static ServiceHandle OpenExisting(ServiceHandle manager)
    {
        var service = Native.OpenService(manager, SetupLayout.ServiceName, ServiceAllAccess);
        return service.IsInvalid ? throw Fail("OpenService") : service;
    }

    static Win32Exception Fail(string step)
    {
        var error = new Win32Exception(Marshal.GetLastWin32Error());
        return new Win32Exception(error.NativeErrorCode, step + ": " + error.Message);
    }

    public sealed class ServiceHandle() : Microsoft.Win32.SafeHandles.SafeHandleZeroOrMinusOneIsInvalid(true)
    {
        protected override bool ReleaseHandle() => Native.CloseServiceHandle(handle);
    }

    static class Native
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct ServiceDescription { public string? Description; }

        [StructLayout(LayoutKind.Sequential)]
        public struct ServiceSidInfo { public uint SidType; }

        [StructLayout(LayoutKind.Sequential)]
        public struct ScAction { public int Type; public uint Delay; }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct ServiceFailureActions
        {
            public uint ResetPeriod;
            public string? RebootMessage;
            public string? Command;
            public uint ActionCount;
            public IntPtr Actions;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct ServiceFailureActionsFlag { public int OnNonCrashFailures; }

        [StructLayout(LayoutKind.Sequential)]
        public struct ServiceStatus
        {
            public int ServiceType, CurrentState, ControlsAccepted, Win32ExitCode, ServiceSpecificExitCode, CheckPoint, WaitHint;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct ServiceStatusProcess
        {
            public int ServiceType, CurrentState, ControlsAccepted, Win32ExitCode, ServiceSpecificExitCode, CheckPoint, WaitHint;
            public uint ProcessId, ServiceFlags;
        }

        [DllImport("advapi32.dll", EntryPoint = "OpenSCManagerW", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern ServiceHandle OpenSCManager(string? machine, string? database, uint access);

        [DllImport("advapi32.dll", EntryPoint = "OpenServiceW", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern ServiceHandle OpenService(ServiceHandle manager, string name, uint access);

        [DllImport("advapi32.dll", EntryPoint = "CreateServiceW", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern ServiceHandle CreateService(ServiceHandle manager, string name, string display, uint access, uint type, uint start,
            uint errorControl, string binaryPath, string? loadOrderGroup, IntPtr tagId, string? dependencies, string? account, string? password);

        [DllImport("advapi32.dll", EntryPoint = "ChangeServiceConfigW", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool ChangeServiceConfig(SafeHandle service, uint type, uint start, uint errorControl, string binaryPath,
            string? loadOrderGroup, IntPtr tagId, string? dependencies, string? account, string? password, string display);

        [DllImport("advapi32.dll", EntryPoint = "ChangeServiceConfig2W", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool ChangeServiceConfig2(SafeHandle service, uint level, ref ServiceDescription info);

        [DllImport("advapi32.dll", EntryPoint = "ChangeServiceConfig2W", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool ChangeServiceConfig2(SafeHandle service, uint level, ref ServiceSidInfo info);

        [DllImport("advapi32.dll", EntryPoint = "ChangeServiceConfig2W", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool ChangeServiceConfig2(SafeHandle service, uint level, ref ServiceFailureActions info);

        [DllImport("advapi32.dll", EntryPoint = "ChangeServiceConfig2W", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool ChangeServiceConfig2(SafeHandle service, uint level, ref ServiceFailureActionsFlag info);

        [DllImport("advapi32.dll", EntryPoint = "StartServiceW", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool StartService(SafeHandle service, int argumentCount, IntPtr arguments);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool ControlService(SafeHandle service, uint control, ref ServiceStatus status);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool QueryServiceStatusEx(SafeHandle service, int level, out ServiceStatusProcess status, int size, out int needed);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool DeleteService(SafeHandle service);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool CloseServiceHandle(IntPtr handle);
    }
}
