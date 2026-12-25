using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.Win32.TaskScheduler;

namespace WinAutoTask.Setup;

/// <summary>
/// Runs the installed service's read-only state check once as LocalSystem, for setup sessions the control pipe refuses.
/// The task has no trigger, a fixed command, a random name and an administrators-only ACL, and it is deleted after each run.
/// It cannot change schedules or resume automation.
/// </summary>
internal static class SystemProbe
{
    internal const string TaskPrefix = "SetupCheck-";
    internal const string Author = "WinAutoTask.Setup.v1";
    const string OutputPrefix = "setup-check-";
    // Full access for SYSTEM and Administrators only. Nothing is inherited from the task folder.
    internal const string Access = "D:P(A;;FA;;;SY)(A;;FA;;;BA)";
    // Task Scheduler reports these instead of an exit code: running, not run yet, queued.
    const int ResultRunning = 0x41301, ResultNotRun = 0x41303, ResultQueued = 0x41325;

    internal static string OutputFile(SetupLayout layout, string id) => Path.Combine(layout.DataRoot, OutputPrefix + id + ".txt");

    /// <summary>The exit code alone cannot tell whether a protected service is paused, so the printed line is kept in the protected data folder.</summary>
    internal static string CommandArguments(SetupLayout layout, string id)
    {
        var output = OutputFile(layout, id);
        // Both paths are fixed machine folders. Refuse anything cmd.exe would expand inside quotes.
        if ((layout.ServiceExe + output).AsSpan().ContainsAny('"', '%')) throw new SetupReviewException("Unsupported character in an installation path.");
        return "/d /s /c \"" + SetupLayout.Quote(layout.ServiceExe) + " " + EngineProbe.Arguments + " > " + SetupLayout.Quote(output) + "\"";
    }

    internal static TaskDefinition Define(TaskService service, SetupLayout layout, string id)
    {
        var definition = service.NewTask();
        definition.RegistrationInfo.Author = Author;
        definition.RegistrationInfo.Description = "WinAutoTask setup state check (temporary, read-only)";
        definition.Principal.UserId = "SYSTEM";
        definition.Principal.LogonType = TaskLogonType.ServiceAccount;
        definition.Settings.ExecutionTimeLimit = TimeSpan.FromMinutes(1);
        definition.Settings.DisallowStartIfOnBatteries = false;
        definition.Settings.StopIfGoingOnBatteries = false;
        definition.Settings.MultipleInstances = TaskInstancesPolicy.IgnoreNew;
        // Tasks run below normal priority by default, which slows a cold start further.
        definition.Settings.Priority = ProcessPriorityClass.Normal;
        definition.Actions.Add(new ExecAction(Path.Combine(Environment.SystemDirectory, "cmd.exe"), CommandArguments(layout, id), layout.AppDirectory));
        return definition;
    }

    internal static bool Finished(TaskState state, int result) =>
        state == TaskState.Ready && result is not (ResultRunning or ResultNotRun or ResultQueued);

    // Registered task state, exit code and the redirected line are sampled
    // separately. A newly launched task can look Ready before the exit code
    // is published. Poll this same instance, never launch a second action here.
    internal static ProbeRun? Observe(TaskState state, int result, Func<string> read, bool deadline = false)
    {
        if (!Finished(state, result)) return null;
        string line;
        try { line = read(); }
        catch (IOException e) when ((e.HResult & 0xffff) is 32 or 33) { return null; }
        // Strict code zero is an active engine, never a successful install.
        // An empty file or a different state with zero is an incomplete sample.
        if (result == 0)
        {
            if (string.IsNullOrWhiteSpace(line)) return null;
            // If the line and the exit code never converge, return a definitive
            // refusal. An actual active response is refused immediately.
            if (!deadline && (EngineProbe.IsPaused(line, "paused") || EngineProbe.IsPaused(line, "protected") ||
                line.TrimEnd('\r', '\n') == "state=disconnected")) return null;
        }
        return new ProbeRun(result, line);
    }

    internal static ProbeRun Run(SetupLayout layout, TimeSpan limit)
    {
        var watch = Stopwatch.StartNew();
        var id = Guid.NewGuid().ToString("N");
        FolderSecurity.RejectLinkedPath(layout.DataRoot);
        using var service = new TaskService();
        using var folder = Folder(service) ?? throw new InvalidOperationException("The WinAutoTask task folder is missing.");
        using var definition = Define(service, layout, id);
        // Create fails if the name exists, so another account's task is never reused.
        var name = TaskPrefix + id;
        var task = folder.RegisterTaskDefinition(name, definition, TaskCreation.Create, "SYSTEM", null, TaskLogonType.ServiceAccount, Access);
        // TaskScheduler 2.12.2 gives RunningTask the same IRegisteredTask RCW.
        // RunningTask.Dispose also releases that wrapper, so release exactly one owner.
        var owner = task;
        try
        {
            owner = task.Run();
            string Read() => ReadOutput(OutputFile(layout, id));
            while (true)
            {
                bool deadline = watch.Elapsed >= limit;
                var state = task.State;
                if (state == TaskState.Ready && Observe(state, task.LastTaskResult, Read, deadline) is { } completed)
                    return completed;
                if (deadline)
                {
                    task.Stop();
                    return new(null, "");
                }
                Thread.Sleep(100);
            }
        }
        finally
        {
            // The answer above stays valid. The next setup or uninstall removes a check that could not be deleted.
            try { folder.DeleteTask(name, false); }
            catch (Exception e) when (IsCleanupFailure(e)) { }
            finally
            {
                try { owner.Dispose(); }
                finally { DeleteOutput(OutputFile(layout, id)); }
            }
        }
    }

    static bool IsCleanupFailure(Exception e) => e is COMException or IOException or UnauthorizedAccessException;

    /// <summary>Removes checks left behind when an earlier setup was ended by force. A failure never blocks setup or rollback.</summary>
    internal static void RemoveLeftovers(SetupLayout layout)
    {
        try { RemoveOwnChecks(layout); }
        catch (Exception e) when (IsCleanupFailure(e)) { Console.WriteLine("Leftover state check kept: " + e.GetType().Name); }
    }

    static void RemoveOwnChecks(SetupLayout layout)
    {
        using var service = new TaskService();
        using var folder = Folder(service);
        if (folder != null)
        {
            foreach (var task in folder.Tasks.ToArray())
            {
                if (!IsOurs(task.Name, task.Definition.RegistrationInfo.Author)) continue;
                if (task.State == TaskState.Running) task.Stop();
                folder.DeleteTask(task.Name, false);
            }
        }
        if (!Directory.Exists(layout.DataRoot)) return;
        foreach (var file in Directory.EnumerateFiles(layout.DataRoot, OutputPrefix + "*.txt")) DeleteOutput(file);
    }

    internal static bool IsOurs(string name, string? author) =>
        author == Author && Regex.IsMatch(name, "^" + TaskPrefix + "[0-9a-f]{32}$");

    static TaskFolder? Folder(TaskService service)
    {
        try { return service.GetFolder("\\" + SetupLayout.TaskFolderName); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }

    static string ReadOutput(string path)
    {
        var file = new FileInfo(path);
        return file.Exists && file.Length <= 4096 && !file.Attributes.HasFlag(FileAttributes.ReparsePoint) ? File.ReadAllText(path) : "";
    }

    static void DeleteOutput(string path)
    {
        // A stopped check may hold the file briefly. The next setup or uninstall removes it.
        try { File.Delete(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
