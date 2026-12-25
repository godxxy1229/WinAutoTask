using System.Security.Principal;
using Microsoft.Win32.TaskScheduler;

namespace WinAutoTask.Setup;

/// <summary>Registers the logon agent and health tasks, and removes only tasks that belong to this installation.</summary>
public static class TaskRegistration
{
    public const string AgentTask = "Agent";
    public const string HealthTask = "Health";

    static TaskFolder? Folder(TaskService service, string path)
    {
        try { return service.GetFolder(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    static string? ActionPath(Microsoft.Win32.TaskScheduler.Task task) =>
        task.Definition.Actions.Count > 0 && task.Definition.Actions[0] is ExecAction exec ? exec.Path : null;

    static bool Owned(Microsoft.Win32.TaskScheduler.Task task, SetupLayout layout) => task.Name switch
    {
        AgentTask => SetupLayout.SamePath(ActionPath(task), layout.AgentExe),
        HealthTask => SetupLayout.SamePath(ActionPath(task), layout.ServiceExe),
        _ => false,
    };

    /// <summary>Throws when a task with one of our names exists but runs another program.</summary>
    public static void RequireOwnedOrAbsent(SetupLayout layout)
    {
        using var service = new TaskService();
        var folder = Folder(service, "\\" + SetupLayout.TaskFolderName);
        if (folder == null) return;
        foreach (var name in new[] { AgentTask, HealthTask })
        {
            var task = folder.Tasks.FirstOrDefault(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase));
            if (task != null && !Owned(task, layout)) throw new SetupReviewException("Scheduled task " + name + " belongs to another program.");
        }
    }

    /// <summary>Stops running agents and disables the health task so nothing restarts the service during file replacement.</summary>
    public static void Quiesce(SetupLayout layout)
    {
        using var service = new TaskService();
        var folder = Folder(service, "\\" + SetupLayout.TaskFolderName);
        if (folder == null) return;
        foreach (var task in folder.Tasks.ToArray())
        {
            if (!Owned(task, layout)) continue;
            bool active = task.State is TaskState.Running or TaskState.Queued;
            if (task.Name == HealthTask) task.Enabled = false;
            if (active || task.State is TaskState.Running or TaskState.Queued) task.Stop();
        }
    }

    // Both the service's first reconciliation and the LocalSystem probe need these folders.
    internal static void PrepareFolders()
    {
        using var service = new TaskService();
        using var folder = EnsureFolders(service);
    }

    static TaskFolder EnsureFolders(TaskService service)
    {
        var folder = Folder(service, "\\" + SetupLayout.TaskFolderName) ?? service.RootFolder.CreateFolder(SetupLayout.TaskFolderName, (string?)null, false);
        using var schedules = Folder(service, folder.Path + @"\" + SetupLayout.ScheduleFolderName)
            ?? folder.CreateFolder(SetupLayout.ScheduleFolderName, (string?)null, false);
        return folder;
    }

    public static void Register(SetupLayout layout)
    {
        RequireOwnedOrAbsent(layout);
        using var service = new TaskService();
        using var folder = EnsureFolders(service);
        using var agent = service.NewTask();
        agent.RegistrationInfo.Description = "WinAutoTask logon agent";
        agent.Principal.GroupId = UsersGroupName();
        agent.Principal.RunLevel = TaskRunLevel.LUA;
        agent.Settings.ExecutionTimeLimit = TimeSpan.Zero;
        agent.Settings.DisallowStartIfOnBatteries = false;
        agent.Settings.StopIfGoingOnBatteries = false;
        agent.Settings.MultipleInstances = TaskInstancesPolicy.Parallel;
        agent.Settings.RestartCount = 3;
        agent.Settings.RestartInterval = TimeSpan.FromMinutes(1);
        agent.Triggers.Add(new LogonTrigger());
        agent.Actions.Add(new ExecAction(layout.AgentExe, null, layout.AppDirectory));
        using var registeredAgent = folder.RegisterTaskDefinition(AgentTask, agent, TaskCreation.CreateOrUpdate, agent.Principal.GroupId, null, TaskLogonType.Group);

        EnsureHealth(boundary =>
        {
            using var health = HealthDefinition(service, layout, boundary);
            using var registered = folder.RegisterTaskDefinition(HealthTask, health, TaskCreation.CreateOrUpdate, "SYSTEM", null, TaskLogonType.ServiceAccount);
        }, () =>
        {
            using var task = service.GetTask(folder.Path + @"\" + HealthTask);
            return task != null && Owned(task, layout) && task.Enabled ? task.NextRunTime : DateTime.MinValue;
        }, () => DateTime.UtcNow, Thread.Sleep);
    }

    static TaskDefinition HealthDefinition(TaskService service, SetupLayout layout, DateTime boundary)
    {
        var health = service.NewTask();
        health.RegistrationInfo.Description = "WinAutoTask service health check";
        health.Principal.UserId = "SYSTEM";
        health.Principal.LogonType = TaskLogonType.ServiceAccount;
        health.Settings.Enabled = true;
        health.Settings.ExecutionTimeLimit = TimeSpan.FromSeconds(50);
        health.Settings.DisallowStartIfOnBatteries = false;
        health.Settings.StopIfGoingOnBatteries = false;
        health.Settings.MultipleInstances = TaskInstancesPolicy.IgnoreNew;
        var timer = new TimeTrigger(boundary);
        timer.Repetition.Interval = TimeSpan.FromMinutes(1);
        timer.Repetition.Duration = TimeSpan.Zero;
        health.Triggers.Add(timer);
        health.Actions.Add(new ExecAction(layout.ServiceExe, "--health", layout.AppDirectory));
        return health;
    }

    internal static void EnsureHealth(Action<DateTime> register, Func<DateTime> nextRun, Func<DateTime> utcNow, Action<TimeSpan> wait)
    {
        // A fixed UTC epoch keeps the repeating trigger eligible after correcting a fast install clock.
        // Allow for Scheduler propagation, then re-register once, offset from the previous minute edge.
        var epoch = new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        DateTime next = default;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            register(epoch.AddSeconds(30 * attempt));
            for (int read = 0; read < 3; read++)
            {
                if (read > 0) wait(TimeSpan.FromMilliseconds(250));
                next = nextRun();
                if (HealthDueSoon(next, utcNow())) return;
            }
        }
        throw new SetupReviewException($"Health task has no run in the next two minutes (next={next:O}).");
    }

    internal static bool HealthDueSoon(DateTime next, DateTime utcNow)
    {
        if (next == DateTime.MinValue) return false;
        bool Soon(DateTime utc) => utc > utcNow && utc - utcNow <= TimeSpan.FromMinutes(2);
        if (next.Kind == DateTimeKind.Utc) return Soon(next);
        // Task Scheduler returns local wall time. Both offsets are possible during the fall transition.
        var local = DateTime.SpecifyKind(next, DateTimeKind.Unspecified);
        var zone = TimeZoneInfo.Local;
        if (zone.IsInvalidTime(local)) return false;
        return zone.IsAmbiguousTime(local)
            ? zone.GetAmbiguousTimeOffsets(local).Any(offset => Soon(new DateTimeOffset(local, offset).UtcDateTime))
            : Soon(local.ToUniversalTime());
    }

    /// <summary>Removes the agent, health and managed schedule tasks, then empty folders. Foreign tasks are kept.</summary>
    public static void Unregister(SetupLayout layout)
    {
        using var service = new TaskService();
        var folder = Folder(service, "\\" + SetupLayout.TaskFolderName);
        if (folder == null) return;
        var schedules = Folder(service, "\\" + SetupLayout.TaskFolderName + "\\" + SetupLayout.ScheduleFolderName);
        if (schedules != null)
        {
            foreach (var task in schedules.Tasks.ToArray())
            {
                if (task.Definition.RegistrationInfo.Author == SetupLayout.ManagedAuthor && SetupLayout.SamePath(ActionPath(task), layout.ServiceExe))
                    schedules.DeleteTask(task.Name, false);
            }
            if (schedules.Tasks.Count == 0 && schedules.SubFolders.Count == 0) folder.DeleteFolder(SetupLayout.ScheduleFolderName, false);
        }
        foreach (var task in folder.Tasks.ToArray())
        {
            if (!Owned(task, layout)) continue;
            if (task.State == TaskState.Running) task.Stop();
            folder.DeleteTask(task.Name, false);
        }
        if (folder.Tasks.Count == 0 && folder.SubFolders.Count == 0) service.RootFolder.DeleteFolder(SetupLayout.TaskFolderName, false);
    }

    static string UsersGroupName() =>
        new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null).Translate(typeof(NTAccount)).Value;
}
