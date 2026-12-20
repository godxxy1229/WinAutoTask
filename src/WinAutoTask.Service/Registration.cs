using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.TaskScheduler;
using WinAutoTask.Core;
using WinAutoTask.Windows;
using Task = Microsoft.Win32.TaskScheduler.Task;
namespace WinAutoTask.Service;

public sealed record Registration(string[] Errors, int Count);
public interface IRegistrar
{
    Registration Apply(State state);
}

public sealed class SandboxRegistrar : IRegistrar
{
    public Registration Apply(State state) => new([], 0);
}

public sealed class Registrar : IRegistrar
{
    // Task actions are fixed signals, never commands from the user's TXT or UI.
    const string Owner = "WinAutoTask.Managed.v1";
    public const string HelperArgument = "--reconcile";
    // A hung Task Scheduler call is abandoned after this bound. The helper also exits on its own shortly after.
    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(45);
    const int MaxPayload = 4 * 1024 * 1024;
    static readonly UTF8Encoding Utf8 = new(false);
    static readonly object Gate = new();
    static Thread? inProcess;
    readonly string path = Environment.ProcessPath!;
    readonly bool isolate;
    public Registrar() : this(true) { }
    public Registrar(bool isolate) => this.isolate = isolate;

    public Registration Apply(State state) => isolate && CanIsolate() ? ApplyIsolated(state) : ApplyBounded(state);

    // Only the installed service binary, running as SYSTEM, starts a helper copy of itself.
    bool CanIsolate()
    {
        using var id = WindowsIdentity.GetCurrent();
        return id.IsSystem && SamePath(path, Transport.Sibling("Service"));
    }
    static bool SamePath(string? a, string? b)
    {
        if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return false;
        try { return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
    }

    Registration ApplyIsolated(State state)
    {
        var start = new ProcessStartInfo(path)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            StandardInputEncoding = Utf8,
            StandardOutputEncoding = Utf8,
            WorkingDirectory = Environment.SystemDirectory
        };
        start.ArgumentList.Add(HelperArgument);
        Process? process;
        try { process = Process.Start(start); }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException or IOException)
        { return new(["Windows 예약 대조 도구 실행 실패"], -1); }
        if (process == null) return new(["Windows 예약 대조 도구 실행 실패"], -1);
        using (process)
        {
            string payload = Json.Write(state);
            // Writes run off-thread. Ending a stuck helper breaks the pipe and releases them.
            var writer = System.Threading.Tasks.Task.Run(() =>
            {
                try { using var input = process.StandardInput; input.Write(payload); }
                catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException) { }
            });
            using var output = process.StandardOutput;
            var reader = output.ReadToEndAsync();
            if (!process.WaitForExit(Limit))
            {
                End(process);
                Audit.Log("Reconcile helper timeout");
                return new(["Windows 예약 응답 없음 · 대조 중단됨"], -1);
            }
            string text;
            try
            {
                if (!reader.Wait(TimeSpan.FromSeconds(5))) return new(["Windows 예약 대조 결과 없음"], -1);
                text = reader.Result;
            }
            catch (AggregateException) { return new(["Windows 예약 대조 결과 없음"], -1); }
            _ = writer.Wait(TimeSpan.FromSeconds(1));
            if (process.ExitCode != 0) return new(["Windows 예약 대조 실패 · 코드 " + process.ExitCode], -1);
            return ParseResult(text) ?? new(["Windows 예약 대조 결과 형식 오류"], -1);
        }
    }
    static void End(Process process)
    {
        try { process.Kill(true); process.WaitForExit(5000); }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException or NotSupportedException) { }
    }
    // Validates helper output before it reaches operator-visible issues.
    public static Registration? ParseResult(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > MaxPayload) return null;
        try
        {
            var result = Json.Read<Registration>(text.Trim());
            if (result.Errors == null || result.Errors.Length > 1024 || result.Count is < -1 or > 100000 ||
                result.Errors.Any(e => string.IsNullOrEmpty(e) || e.Length > 300 || e.Any(char.IsControl))) return null;
            return result;
        }
        catch (Exception e) when (e is System.Text.Json.JsonException or NotSupportedException or ArgumentException) { return null; }
    }

    // Fallback when isolation is impossible (no SYSTEM token or not the installed binary). One worker at a time.
    Registration ApplyBounded(State state)
    {
        Registration? result = null;
        ExceptionDispatchInfo? error = null;
        Thread worker;
        lock (Gate)
        {
            if (inProcess is { IsAlive: true }) return new(["Windows 예약 응답 지연 · 이전 대조 대기 중"], -1);
            worker = inProcess = new Thread(() =>
            {
                try { result = ApplyLocal(state); }
                catch (Exception e) { error = ExceptionDispatchInfo.Capture(e); }
            })
            { IsBackground = true, Name = "WinAutoTask reconcile" };
            worker.SetApartmentState(ApartmentState.MTA);
            worker.Start();
        }
        if (!worker.Join(Limit)) return new(["Windows 예약 응답 없음 · 대조 중단됨"], -1);
        error?.Throw();
        return result!;
    }

    // Entry point for "WinAutoTask.Service.exe --reconcile". Reads one State from stdin and writes one Registration to stdout.
    public static int RunHelper()
    {
        using (var id = WindowsIdentity.GetCurrent())
            if (!id.IsSystem) return 3;
        if (!SamePath(Environment.ProcessPath, Transport.Sibling("Service"))) return 3;
        using var guard = new Timer(_ => Environment.Exit(5), null, Limit + TimeSpan.FromSeconds(10), Timeout.InfiniteTimeSpan);
        State state;
        try
        {
            using var input = new StreamReader(Console.OpenStandardInput(), Utf8, false);
            var buffer = new char[MaxPayload + 1];
            int length = 0, n;
            while (length < buffer.Length && (n = input.Read(buffer, length, buffer.Length - length)) > 0) length += n;
            if (length == 0 || length > MaxPayload) return 4;
            state = Json.Read<State>(new string(buffer, 0, length));
        }
        catch (Exception e) when (e is IOException or System.Text.Json.JsonException or NotSupportedException or ArgumentException) { return 4; }
        Registration result;
        try { result = new Registrar(false).ApplyLocal(state); }
        catch (Exception) { result = new(["Windows 예약 상태 확인 실패"], -1); }
        try
        {
            using var output = new StreamWriter(Console.OpenStandardOutput(), Utf8);
            output.Write(Json.Write(result));
            output.Flush();
            return 0;
        }
        catch (IOException) { return 2; }
    }

    static string[] Names(TaskFolder folder)
    {
        var names = new List<string>();
        using var tasks = folder.Tasks;
        foreach (var task in tasks)
            using (task) names.Add(task.Name);
        return names.ToArray();
    }
    internal static bool RequiresNextSlot(Schedule r, DateTimeOffset now) =>
        r.NeedsRegistration && (r.Dates.Length != 0 || r.SkipUntil > now);

    // A recurring Windows trigger would still wake the PC on an excluded day.
    // Register only the next eligible date and advance the trigger after the slot.
    internal static Schedule? ForWindows(Schedule r, DateTimeOffset now, TimeZoneInfo zone)
    {
        if (!r.Enabled || !r.NeedsRegistration) return null;
        var next = Planner.Next(r, now, zone).FirstOrDefault();
        if (next.Rule == null) return null;
        if (!RequiresNextSlot(r, now)) return r;
        var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(next.Due, zone).Date);
        return r with { Trigger = Core.Trigger.Once, Start = day };
    }
    internal Registration ApplyLocal(State state)
    {
        var errors = new List<string>();
        using var ts = new TaskService();
        using var folder = ts.GetFolder(@"\WinAutoTask\Schedules");
        if (folder == null) return new(["예약 폴더 없음 · 설치 복구 필요"], -1);
        var now = DateTimeOffset.UtcNow;
        var wanted = state.Rules.Where(_ => !state.Paused).Select(r => ForWindows(r, now, TimeZoneInfo.Local))
            .OfType<Schedule>().ToDictionary(r => r.Id.ToString("N"));
        var current = new HashSet<string>();
        foreach (var name in Names(folder))
        {
            using Task? task = ts.GetTask(folder.Path + @"\" + name);
            if (task == null) continue;
            var def = task.Definition;
            if (def.RegistrationInfo.Author != Owner || !Guid.TryParseExact(name, "N", out _) ||
                def.Actions.Count != 1 || def.Actions[0] is not ExecAction owned ||
                !string.Equals(owned.Path, path, StringComparison.OrdinalIgnoreCase) || owned.Arguments != "--signal")
            { errors.Add("소유권 불일치 · " + name); continue; }
            if (!wanted.TryGetValue(name, out var r))
            {
                try { folder.DeleteTask(name, false); } catch { errors.Add("해제 실패 · " + name); }
                continue;
            }
            if (Matches(def, r) && task.Enabled) current.Add(name);
        }
        foreach (var (id, r) in wanted)
        {
            if (current.Contains(id)) continue;
            try
            {
                using var definition = ts.NewTask();
                definition.RegistrationInfo.Author = Owner;
                definition.RegistrationInfo.Description = "WinAutoTask · " + r.Revision;
                definition.Settings.WakeToRun = r.Action == ActionKind.Wake;
                definition.Settings.StartWhenAvailable = false;
                definition.Settings.DisallowStartIfOnBatteries = false;
                definition.Settings.StopIfGoingOnBatteries = false;
                definition.Settings.ExecutionTimeLimit = TimeSpan.FromMinutes(1);
                definition.Actions.Add(new ExecAction(path, "--signal"));
                Microsoft.Win32.TaskScheduler.Trigger t = r.Trigger switch
                {
                    Core.Trigger.Weekly => new WeeklyTrigger((DaysOfTheWeek)((r.Days << 1 & 127) | (r.Days >> 6)), 1),
                    Core.Trigger.EveryNDays => new DailyTrigger((short)r.Interval),
                    _ => new TimeTrigger()
                };
                t.StartBoundary = r.Start.ToDateTime(r.Time);
                definition.Triggers.Add(t);
                using var registered = folder.RegisterTaskDefinition(id, definition, TaskCreation.CreateOrUpdate,
                    "SYSTEM", null, TaskLogonType.ServiceAccount);
            }
            catch { errors.Add("등록 실패 · " + r.Name); }
        }
        int count = 0;
        using (var tasks = folder.Tasks)
            foreach (var task in tasks)
            {
                using (task)
                {
                    if (!task.Enabled) continue;
                    count++;
                    if (!wanted.TryGetValue(task.Name, out var r)) { errors.Add("활성 작업 남음 · " + task.Name); continue; }
                    if (!Matches(task.Definition, r) || task.NextRunTime == DateTime.MinValue) errors.Add("등록 확인 필요 · " + r.Name);
                }
            }
        if (count != wanted.Count) errors.Add("Windows 예약 수 불일치");
        return new(errors.Distinct().ToArray(), count);
    }
    bool Matches(TaskDefinition d, Schedule r)
    {
        if (d.Actions.Count != 1 || d.Actions[0] is not ExecAction action ||
            !string.Equals(action.Path, path, StringComparison.OrdinalIgnoreCase) || action.Arguments != "--signal" ||
            d.Settings.WakeToRun != (r.Action == ActionKind.Wake) || d.Settings.StartWhenAvailable ||
            d.Triggers.Count != 1 || d.Triggers[0].StartBoundary != r.Start.ToDateTime(r.Time) || !d.Triggers[0].Enabled) return false;
        return d.Triggers[0] switch
        {
            WeeklyTrigger w => r.Trigger == Core.Trigger.Weekly && w.WeeksInterval == 1 &&
                (int)w.DaysOfWeek == ((r.Days << 1 & 127) | (r.Days >> 6)),
            DailyTrigger t => r.Trigger == Core.Trigger.EveryNDays && t.DaysInterval == r.Interval,
            TimeTrigger => r.Trigger == Core.Trigger.Once,
            _ => false
        };
    }
}
