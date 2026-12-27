using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using WinAutoTask.Core;

namespace WinAutoTask.Windows;

public static class Transport
{
    public const string ServiceName = "WinAutoTask";
    // An isolated demo profile allows end-to-end checks without touching a user's preview DB.
    public static string SandboxId => Guid.TryParse(Environment.GetEnvironmentVariable("WAT_TEST_PROFILE"), out var id) ? id.ToString("N") : "";
    public static string Pipe(bool demo)
    {
        if (!demo) return "WinAutoTask.Control.v1";
        using var id = WindowsIdentity.GetCurrent();
        return "WinAutoTask.Sandbox.v1." + id.User!.Value + SandboxId;
    }
    public static string Sibling(string name) => Path.Combine(AppContext.BaseDirectory, "WinAutoTask." + name + ".exe");
    const int MaxFrame = 1024 * 1024;
    static ArrayBufferWriter<byte>? spareSnapshot;

    public static async Task WriteAsync<T>(Stream stream, T message, CancellationToken ct)
    {
        if (message is Response { View: not null })
        {
            // A full schedule list exceeds the large-object threshold. Lease at most
            // one reusable buffer. In-flight writes never share it, even on cancellation.
            var buffer = Interlocked.Exchange(ref spareSnapshot, null) ?? new(8192);
            try
            {
                using (var writer = new Utf8JsonWriter(buffer))
                    JsonSerializer.Serialize(writer, message, Json.Options);
                await WriteFrame(stream, buffer.WrittenMemory, ct).ConfigureAwait(false);
            }
            finally
            {
                buffer.Clear();
                if (buffer.Capacity <= MaxFrame / 2) Interlocked.CompareExchange(ref spareSnapshot, buffer, null);
            }
            return;
        }
        await WriteFrame(stream, JsonSerializer.SerializeToUtf8Bytes(message, Json.Options), ct).ConfigureAwait(false);
    }
    static async Task WriteFrame(Stream stream, ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        if (data.Length > MaxFrame) throw new InvalidDataException("Message too large");
        var size = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(size, data.Length);
        await stream.WriteAsync(size, ct);
        await stream.WriteAsync(data, ct);
        await stream.FlushAsync(ct);
    }
    public static async Task<T> ReadAsync<T>(Stream stream, CancellationToken ct)
    {
        byte[] len = new byte[4];
        await stream.ReadExactlyAsync(len, ct);
        int size = BinaryPrimitives.ReadInt32LittleEndian(len);
        if (size is <= 0 or > MaxFrame) throw new InvalidDataException();
        bool large = size >= 65536;
        byte[] data = large ? ArrayPool<byte>.Shared.Rent(size) : new byte[size];
        try
        {
            await stream.ReadExactlyAsync(data.AsMemory(0, size), ct).ConfigureAwait(false);
            return JsonSerializer.Deserialize<T>(data.AsSpan(0, size), Json.Options) ?? throw new JsonException();
        }
        finally
        {
            if (large) ArrayPool<byte>.Shared.Return(data, clearArray: true);
        }
    }
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool GetNamedPipeServerProcessId(SafePipeHandle h, out int pid);
    [DllImport("kernel32.dll", SetLastError = true)] public static extern bool GetNamedPipeClientProcessId(SafePipeHandle h, out int pid);
    [DllImport("kernel32.dll")] public static extern int WTSGetActiveConsoleSessionId();
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)] static extern IntPtr OpenSCManager(string? machine, string? database, uint access);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr OpenService(IntPtr scm, string name, uint access);
    [DllImport("advapi32.dll")] static extern bool QueryServiceStatusEx(IntPtr svc, int level, [Out] int[] buffer, int size, out int required);
    [DllImport("advapi32.dll")] static extern bool CloseServiceHandle(IntPtr handle);
    public static int ServicePid()
    {
        var scm = OpenSCManager(null, null, 1);
        if (scm == 0) return -1;
        var svc = OpenService(scm, ServiceName, 4);
        try
        {
            if (svc == 0) return Marshal.GetLastWin32Error() == 1060 ? 0 : -1;
            var status = new int[9];
            return QueryServiceStatusEx(svc, 0, status, 36, out _) && status[7] > 0 ? status[7] : -1;
        }
        finally { if (svc != 0) CloseServiceHandle(svc); CloseServiceHandle(scm); }
    }

    public static Task<Response> Call(Request request, bool demo = false, int timeout = 3500, CancellationToken ct = default) =>
        Call(request, demo, timeout, ct, null);

    internal static async Task<Response> Call(Request request, bool demo, int timeout, CancellationToken ct, CallTiming? timing)
    {
        var stage = CallStage.Connect;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout);
        try
        {
            using var pipe = new NamedPipeClientStream(".", Pipe(demo), PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize, PipeOptions.Asynchronous |
                (demo ? PipeOptions.CurrentUserOnly : PipeOptions.None), TokenImpersonationLevel.Identification, HandleInheritability.None);
            if (timing != null) timing.Connect = Stopwatch.GetTimestamp();
            await pipe.ConnectAsync(Math.Min(timeout, 1600), deadline.Token).ConfigureAwait(false);
            stage = CallStage.Verify;
            if (timing != null) timing.Verify = Stopwatch.GetTimestamp();
            if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out int pid) || (!demo && pid != ServicePid()))
                throw new UnauthorizedAccessException("서비스 ID 확인 실패");
            if (demo)
            {
                using var p = Process.GetProcessById(pid);
                if (!string.Equals(p.MainModule?.FileName, Sibling("Service"), StringComparison.OrdinalIgnoreCase))
                    throw new UnauthorizedAccessException("모의 엔진 경로 확인 실패");
            }
            if (request.Op == Operation.Read) request = request with { Version = Request.ReadRevision };
            return await Exchange(pipe, request, deadline.Token, ct, timing).ConfigureAwait(false);
        }
        catch (Exception e) when (CallFault.Mark(e, stage, ct)) { throw; }
    }
    // Everything after the server is verified. caller is the caller's own token, so its cancellation is not reported as a timeout.
    public static Task<Response> Exchange(Stream stream, Request request, CancellationToken deadline, CancellationToken caller = default) =>
        Exchange(stream, request, deadline, caller, null);

    internal static async Task<Response> Exchange(Stream stream, Request request, CancellationToken deadline, CancellationToken caller, CallTiming? timing)
    {
        var stage = CallStage.Write;
        try
        {
            if (timing != null) timing.Write = Stopwatch.GetTimestamp();
            await WriteAsync(stream, request, deadline).ConfigureAwait(false);
            stage = CallStage.Read;
            if (timing != null) timing.Read = Stopwatch.GetTimestamp();
            return await ReadAsync<Response>(stream, deadline).ConfigureAwait(false);
        }
        catch (Exception e) when (CallFault.Mark(e, stage, caller)) { throw; }
    }
}

// Only the health task requests timestamps. No callbacks or extra deadlines during a call.
internal sealed class CallTiming
{
    internal long Begin, End;
    internal long? Connect, Verify, Write, Read;
}

public enum CallStage { Connect, Verify, Write, Read }

// Records where a call failed on the exception itself, so callers keep catching the same exception types.
public static class CallFault
{
    const string StageKey = "WinAutoTask.CallStage", TimeoutKey = "WinAutoTask.CallTimedOut";
    // Used as an exception filter. It always returns false, and the innermost stage is kept.
    internal static bool Mark(Exception e, CallStage stage, CancellationToken caller)
    {
        if (e.Data.Contains(StageKey)) return false;
        e.Data[StageKey] = stage;
        e.Data[TimeoutKey] = e is TimeoutException || e is OperationCanceledException && !caller.IsCancellationRequested;
        return false;
    }
    public static CallStage? Stage(Exception e) => e.Data[StageKey] as CallStage?;
    public static bool TimedOut(Exception e) => e.Data[TimeoutKey] is true;
    // True only when the request cannot have reached the service, so sending it again cannot run anything twice.
    public static bool Undelivered(Exception e) => Stage(e) is CallStage.Connect or CallStage.Verify;
    // A short log code without message text, for example read-timeout or connect-UnauthorizedAccessException.
    public static string Describe(Exception e) =>
        (Stage(e)?.ToString().ToLowerInvariant() ?? "local") + "-" + (TimedOut(e) ? "timeout" : e.GetType().Name);
}

// Counts consecutive failures of one repeated call, spaces out connection attempts and limits log lines and alerts.
// Times are milliseconds from one clock that never goes back. Not thread-safe. Use it from one UI thread.
public sealed class LinkMonitor(string name)
{
    public const int LogInterval = 300000, AlertAfter = 60000, AlertInterval = 3600000;
    // Connection attempts are not delayed at first, then wait 5 seconds and later 15 seconds.
    public const int SlowAfter = 30000, SlowestAfter = 300000, SlowRetry = 5000, SlowestRetry = 15000;
    int hidden, worst, process;
    long since, pace;
    long? logged, alerted;
    bool written, announced;
    public int Failures { get; private set; }
    public long NextTry { get; private set; }
    // Returns a log line, or null while an earlier line still covers this failure.
    public string? Fail(string what, long now)
    {
        if (Failures++ == 0) since = pace = now;
        long elapsed = now - pace;
        NextTry = elapsed < SlowAfter ? now : now + (elapsed < SlowestAfter ? SlowRetry : SlowestRetry);
        worst = Math.Max(worst, Failures);
        if (logged is { } at && now - at < LogInterval) { hidden++; return null; }
        string line = $"{name}-failed:{what}:streak-{Failures}:worst-{worst}:hidden-{hidden}";
        logged = now; written = true;
        hidden = worst = 0;
        return line;
    }
    // Returns a log line only when this outage was logged. announce is true only when the user was alerted about it.
    public string? Recover(long now, out bool announce)
    {
        announce = announced;
        string? line = written ? $"{name}-recovered:streak-{Failures}:down-{(now - since) / 1000}s" : null;
        Failures = 0; NextTry = 0;
        written = announced = false;
        return line;
    }
    // A stopped service is never contacted. A newly started one is tried at once and again without delay while it starts.
    public bool Due(int servicePid, long now)
    {
        bool changed = servicePid != process;
        process = servicePid;
        if (servicePid <= 0) return false;
        if (changed) { pace = now; NextTry = 0; }
        return now >= NextTry;
    }
    public void Hurry() => NextTry = 0;
    // The service treats the tray as gone 4 seconds after its last request. A normal wait of 1.5 seconds, a 2 second
    // timeout and this early retry stay just inside that limit.
    public int Interval(long now, int normal) => Failures switch
    {
        0 => normal,
        1 => Math.Min(normal, 250),
        _ => now - since < SlowAfter ? 1500 : 3000
    };
    // True once per outage of a minute or more, and at most once an hour.
    public bool Alert(long now)
    {
        if (Failures == 0 || announced || now - since < AlertAfter || alerted is { } at && now - at < AlertInterval) return false;
        alerted = now;
        return announced = true;
    }
}

// Runs one request at a time. Requests with follow set that arrive meanwhile share exactly one more run right after it.
// Only a new service signal can warrant an immediate read after a timeout.
// The caller builds a new pulse. Never hold or replay a failed request here.
public sealed class SerialRequests(Func<Task<bool>> send, Func<bool>? retryWatch = null)
{
    bool busy, again, changed;
    public async Task Request(bool follow, bool watchSignal = false)
    {
        if (busy) { again |= follow; changed |= watchSignal; return; }
        busy = true;
        try
        {
            bool retried = false;
            do
            {
                again = changed = false;
                if (!await send())
                {
                    if (!changed || retried || retryWatch?.Invoke() != true) return;
                    retried = true;
                }
            } while (again || changed);
        }
        finally { busy = again = changed = false; }
    }
}

// Arguments the tray passes to the settings window. Pausing and resuming are separate so a late click never does the opposite.
public static class DesktopCommand
{
    public const string Home = "--home", Add = "--add", History = "--history", Settings = "--settings",
        Pause = "--pause", Resume = "--resume", Diagnostics = "--diagnostics";
    // While the service holds automation with an alert, resuming is not the next step. Checking the cause is.
    public static string Toggle(bool paused, bool held) => held ? Diagnostics : paused ? Resume : Pause;
    // Picks the one command to send after the window that is still opening with current.
    // Opening another page never replaces a waiting pause or resume. The latest of those two wins.
    public static string? Queue(string? current, string? queued, string next)
    {
        if (next is Pause or Resume) return next == current ? null : next;
        return queued is Pause or Resume || next == current ? queued : next;
    }
}
