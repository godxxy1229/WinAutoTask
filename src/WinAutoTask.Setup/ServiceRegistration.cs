using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace WinAutoTask.Setup;

/// <summary>Registers and controls the WinAutoTask Windows service through the Service Control Manager API.</summary>
public static class ServiceRegistration
{
    const uint ScManagerAllAccess = 0xF003F;
    const uint ServiceAllAccess = 0xF01FF;
    const uint ServiceWin32OwnProcess = 0x10;
    const uint ServiceErrorNormal = 1;
    const uint ServiceNoChange = 0xFFFFFFFF;
    const uint ControlStop = 1;
    const int StateStopped = 1;
    const int StartPending = 2;
    const int StopPending = 3;
    const int ErrorCannotAcceptControl = 1061;
    const int StateRunning = 4;
    const int ErrorServiceDoesNotExist = 1060;
    const int ErrorServiceNotActive = 1062;
    const int ErrorServiceAlreadyRunning = 1056;
    const int ErrorProcessAborted = 1067;

    /// <summary>Registered executable of the service, or null when the service is absent.</summary>
    public static string? RegisteredExecutable()
    {
        using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + SetupLayout.ServiceName);
        return key == null ? null : SetupLayout.ImageExecutable(key.GetValue("ImagePath", null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string)
            ?? throw new SetupReviewException("The registered service has no valid executable.");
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
        using var handle = Native.OpenService(manager, SetupLayout.ServiceName, ServiceAllAccess);
        if (handle.IsInvalid)
        {
            if (Marshal.GetLastWin32Error() != ErrorServiceDoesNotExist) throw Fail("OpenService");
            using var created = Native.CreateService(manager, SetupLayout.ServiceName, SetupLayout.ServiceDisplayName, ServiceAllAccess,
                ServiceWin32OwnProcess, (uint)ServiceStart.Disabled, ServiceErrorNormal, layout.ServiceCommandLine, null, IntPtr.Zero, null, null, null);
            if (created.IsInvalid) throw Fail("CreateService");
            Configure(created);
            return;
        }
        if (!Native.ChangeServiceConfig(handle, ServiceWin32OwnProcess, (uint)ServiceStart.Disabled, ServiceNoChange, layout.ServiceCommandLine,
            null, IntPtr.Zero, null, null, null, SetupLayout.ServiceDisplayName))
        {
            throw Fail("ChangeServiceConfig");
        }
        Configure(handle);
    }

    static void Configure(SafeHandle service)
    {
        SetRecovery(service, null);
        var description = new Native.ServiceDescription { Description = SetupLayout.ServiceDescription };
        if (!Native.ChangeServiceConfig2(service, 1, ref description)) throw Fail("Service description");
        var sidInfo = new Native.ServiceSidInfo { SidType = 1 };
        if (!Native.ChangeServiceConfig2(service, 5, ref sidInfo)) throw Fail("Service SID type");
    }

    internal static ServicePolicy ReadPolicy()
    {
        using var manager = OpenManager();
        using var service = OpenExisting(manager);
        const int capacity = 8192; // Maximum size of a service configuration buffer.
        var buffer = Marshal.AllocHGlobal(capacity);
        try
        {
            if (!Native.QueryServiceConfig(service, buffer, capacity, out _)) throw Fail("Service startup type");
            // QUERY_SERVICE_CONFIG starts with dwServiceType and dwStartType on both architectures.
            var start = (ServiceStart)Marshal.ReadInt32(buffer, sizeof(uint));
            if (!Enum.IsDefined(start)) throw new SetupReviewException("Unexpected service startup type.");
            if (!Native.QueryServiceConfig2(service, 4, buffer, capacity, out _)) throw Fail("Service recovery flag");
            bool nonCrash = Marshal.ReadInt32(buffer) != 0;
            if (!Native.QueryServiceConfig2(service, 2, buffer, capacity, out _)) throw Fail("Service recovery");
            var failure = Marshal.PtrToStructure<Native.ServiceFailureActions>(buffer);
            int size = Marshal.SizeOf<Native.ScAction>();
            if (failure.ActionCount > capacity / size) throw new SetupReviewException("Too many service recovery actions.");
            var actions = new RecoveryAction[failure.ActionCount];
            for (int i = 0; i < actions.Length; i++)
            {
                var action = Marshal.PtrToStructure<Native.ScAction>(failure.Actions + i * size);
                if (action.Type is not (0 or 1)) throw new SetupReviewException("Unexpected service recovery action. Check the service recovery settings.");
                actions[i] = new(action.Type == 1, action.Delay);
            }
            return new(start, IsActiveState(Query(service).CurrentState), failure.ResetPeriod, nonCrash, actions);
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    // Removing failure actions cannot cancel a restart SCM already queued. Disable startup first,
    // even for a stopped service, and keep it disabled throughout file and data replacement.
    internal static void BlockStarts()
    {
        using var manager = OpenManager();
        using var service = OpenExisting(manager);
        SetStart(service, ServiceStart.Disabled);
        SetRecovery(service, null);
    }

    internal static void AllowProbe()
    {
        using var manager = OpenManager();
        using var service = OpenExisting(manager);
        SetStart(service, ServiceStart.Manual);
    }

    internal static void RestorePolicy(ServicePolicy policy)
    {
        using var manager = OpenManager();
        using var service = OpenExisting(manager);
        SetRecovery(service, policy);
        SetStart(service, policy.Start);
    }

    static void SetStart(SafeHandle service, ServiceStart start)
    {
        if (!Native.ChangeServiceConfig(service, ServiceNoChange, (uint)start, ServiceNoChange, null,
            null, IntPtr.Zero, null, null, null, null)) throw Fail("Service startup type");
    }

    static void SetRecovery(SafeHandle service, ServicePolicy? policy)
    {
        var actions = policy?.Actions ?? [];
        var size = Marshal.SizeOf<Native.ScAction>();
        // cActions=0 deletes actions only with a NON-null lpsaActions. Null leaves them unchanged.
        var buffer = Marshal.AllocHGlobal(size * Math.Max(1, actions.Length));
        try
        {
            for (int i = 0; i < actions.Length; i++)
                Marshal.StructureToPtr(new Native.ScAction { Type = actions[i].Restart ? 1 : 0, Delay = actions[i].Delay }, buffer + i * size, false);
            var failure = new Native.ServiceFailureActions
            {
                ResetPeriod = policy?.ResetSeconds ?? 0,
                ActionCount = (uint)actions.Length,
                Actions = buffer,
            };
            if (!Native.ChangeServiceConfig2(service, 2, ref failure)) throw Fail("Service recovery");
        }
        finally { Marshal.FreeHGlobal(buffer); }
        var flag = new Native.ServiceFailureActionsFlag { OnNonCrashFailures = policy?.OnNonCrash == true ? 1 : 0 };
        if (!Native.ChangeServiceConfig2(service, 4, ref flag)) throw Fail("Service recovery flag");
    }

    public static bool IsActive()
    {
        using var manager = OpenManager();
        using var service = OpenExisting(manager);
        return IsActiveState(Query(service).CurrentState);
    }

    internal static bool IsActiveState(int state) => state is not (StateStopped or StopPending);

    public static void Start()
    {
        using var manager = OpenManager();
        using var service = OpenExisting(manager);
        var wait = Stopwatch.StartNew();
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
        var watch = Stopwatch.StartNew();
        SafeProcessHandle? process = null;
        uint waitForPid = 0;
        int State()
        {
            var status = Query(service);
            // Hold the process itself before asking it to exit. A PID can be reused after Stopped.
            if (process == null && waitForPid == 0 && status.CurrentState != StateStopped && status.ProcessId != 0)
            {
                process = Native.OpenProcess(0x100000, false, status.ProcessId); // SYNCHRONIZE
                if (process.IsInvalid)
                {
                    // An S4U installer can control the service but lack SYNCHRONIZE on
                    // the SYSTEM process. Never request broader access or skip the exit check.
                    int error = Marshal.GetLastWin32Error();
                    if (error == 5) waitForPid = status.ProcessId;
                    else if (error != 87) throw Fail("Open service process");
                    process.Dispose();
                    process = null;
                }
            }
            return status.CurrentState;
        }
        int Stop()
        {
            var plain = new Native.ServiceStatus();
            return Native.ControlService(service, ControlStop, ref plain) ? 0 : Marshal.GetLastWin32Error();
        }
        bool Exited(TimeSpan left)
        {
            if (waitForPid != 0)
                return WaitForPidExit(timeout, () => IsPresent(waitForPid), () => watch.Elapsed, Thread.Sleep);
            return process == null || (Native.WaitForSingleObject(process, (uint)left.TotalMilliseconds) switch
            {
                0 => true, 258 => false, _ => throw Fail("Wait for service process")
            });
        }
        try
        {
            WaitForStop(timeout, State, Stop, Exited, () => watch.Elapsed, Thread.Sleep);
            return true;
        }
        finally { process?.Dispose(); }
    }

    // Only used after SCM reports Stopped and access to the original handle was denied.
    // A reused PID delays the upgrade or times it out. We never control a process by PID.
    internal static bool IsPresent(uint pid)
    {
        var processes = Process.GetProcesses();
        try
        {
            if (!processes.Any(p => p.Id == Environment.ProcessId))
                throw new InvalidOperationException("Cannot verify service process exit.");
            return processes.Any(p => p.Id == pid);
        }
        finally { foreach (var p in processes) p.Dispose(); }
    }

    internal static bool WaitForPidExit(TimeSpan timeout, Func<bool> present, Func<TimeSpan> elapsed, Action<TimeSpan> wait)
    {
        var interval = TimeSpan.FromMilliseconds(250);
        while (present())
        {
            var left = timeout - elapsed();
            if (left <= TimeSpan.Zero) return false;
            wait(left < interval ? left : interval);
        }
        return true;
    }

    internal static void WaitForStop(TimeSpan timeout, Func<int> query, Func<int> stop, Func<TimeSpan, bool> exited,
        Func<TimeSpan> elapsed, Action<TimeSpan> wait)
    {
        bool requested = false;
        int state = query();
        while (state != StateStopped)
        {
            if (elapsed() >= timeout) throw new TimeoutException("The service did not stop in time.");
            if (!requested && state is not (StartPending or StopPending))
            {
                int error = stop();
                if (error is not (0 or ErrorCannotAcceptControl or ErrorServiceNotActive))
                    throw new Win32Exception(error, "Stop service: " + new Win32Exception(error).Message);
                requested = error == 0;
                // Another caller may have stopped it between Query and ControlService.
                state = query();
                if (state == StateStopped) break;
            }
            var left = timeout - elapsed();
            if (left <= TimeSpan.Zero) throw new TimeoutException("The service did not stop in time.");
            wait(left < TimeSpan.FromMilliseconds(500) ? left : TimeSpan.FromMilliseconds(500));
            state = query();
        }
        if (!exited(TimeSpan.FromTicks(Math.Max(0, (timeout - elapsed()).Ticks))))
            throw new TimeoutException("The service process did not exit in time.");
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
        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint processId);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern uint WaitForSingleObject(SafeProcessHandle process, uint milliseconds);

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
        public static extern bool ChangeServiceConfig(SafeHandle service, uint type, uint start, uint errorControl, string? binaryPath,
            string? loadOrderGroup, IntPtr tagId, string? dependencies, string? account, string? password, string? display);

        [DllImport("advapi32.dll", EntryPoint = "QueryServiceConfigW", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool QueryServiceConfig(SafeHandle service, IntPtr buffer, int size, out int needed);

        [DllImport("advapi32.dll", EntryPoint = "QueryServiceConfig2W", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool QueryServiceConfig2(SafeHandle service, uint level, IntPtr buffer, int size, out int needed);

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
