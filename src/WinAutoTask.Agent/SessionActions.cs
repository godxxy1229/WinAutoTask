using System.Diagnostics;
using Microsoft.Win32.SafeHandles;
using System.Media;
using System.Runtime.InteropServices;
using WinAutoTask.Core;
using WinAutoTask.Windows;
using static WinAutoTask.Core.AgentMessages;
using Rule = WinAutoTask.Core.Schedule;
namespace WinAutoTask.Agent;

internal static class SessionActions
{
    [StructLayout(LayoutKind.Sequential)]
    struct LastInput { public uint Size, Tick; }
    [DllImport("user32.dll")] static extern bool GetLastInputInfo(ref LastInput info);
    [DllImport("user32.dll")] static extern nint OpenInputDesktop(uint flags, bool inherit, uint access);
    [DllImport("user32.dll")] static extern bool CloseDesktop(nint handle);
    [DllImport("user32.dll")] static extern bool GetUserObjectInformationW(nint handle, int index, [Out] byte[] value, int capacity, out int needed);
    [DllImport("user32.dll")] static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] static extern bool ExitWindowsEx(uint flags, uint reason);
    [DllImport("user32.dll")] static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] static extern bool GetCursorPos(out Point point);
    [DllImport("user32.dll")] static extern uint SendInput(uint count, Input[] input, int size);
    // Windows x64 and Arm64 INPUT layout. Both unions begin at byte 8.
    [StructLayout(LayoutKind.Explicit, Size = 40)]
    struct Input
    {
        [FieldOffset(0)] public uint Type;
        [FieldOffset(8)] public ushort Key;
        [FieldOffset(12)] public uint Flags;
        [FieldOffset(20)] public uint MouseFlags;
    }
    static bool Send(Input input) => SendInput(1, [input], Marshal.SizeOf<Input>()) == 1;
    static bool IsLocked()
    {
        var desktop = OpenInputDesktop(0, false, 1);
        if (desktop == 0) return true;
        try
        {
            byte[] buffer = new byte[512];
            return !GetUserObjectInformationW(desktop, 2, buffer, buffer.Length, out var bytes)
                || !System.Text.Encoding.Unicode.GetString(buffer, 0, bytes).TrimEnd('\0').Equals("Default", StringComparison.OrdinalIgnoreCase);
        }
        finally { CloseDesktop(desktop); }
    }
    static long stamp;
    static uint input;
    static long? idle;
    static readonly int session = Process.GetCurrentProcess().SessionId;
    public static bool Available => Transport.WTSGetActiveConsoleSessionId() == session && !IsLocked();
    public static Session Read(string? error)
    {
        var info = new LastInput { Size = 8 };
        long now = Environment.TickCount64;
        if (!Available || !GetLastInputInfo(ref info))
        {
            stamp = 0; idle = null;
            return new(session, true, null, "", "", error);
        }
        uint elapsed = Planner.IdleDelta((uint)now, info.Tick);
        if (stamp == 0 || now - stamp > 15000 || elapsed > now || (info.Tick != input && elapsed > now - stamp + 1500))
            idle = 0;
        else if (info.Tick != input) idle = elapsed;
        else idle += now - stamp;
        stamp = now; input = info.Tick;
        return new(session, false, idle / 1000, input.ToString(), "", error);
    }

    static readonly SemaphoreSlim inputGate = new(1, 1);
    static async Task<Result> InputAction(Rule rule, CancellationToken ct)
    {
        if (!inputGate.Wait(0)) return Result.Skip(Busy);
        try
        {
            var hwnd = GetForegroundWindow();
            if (hwnd == 0 || IsLocked()) return Result.Skip(Invalid);
            ct.ThrowIfCancellationRequested();
            if (rule.Action == ActionKind.Click) return Click(rule, hwnd);
            if (InputKeys.Sequence(rule.Value) is not { } seq) return Result.Fail(Invalid);
            for (int n = 0; n < seq.Count; n++)
            {
                if (n != 0) await Task.Delay(seq.DelayMs, ct);
                if (!Available || GetForegroundWindow() != hwnd) return Result.Skip(Invalid);
                Stack<int> held = [];
                try
                {
                    foreach (int k in seq.Keys)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (!Send(new() { Type = 1, Key = (ushort)k })) return Result.Fail(Permission);
                        held.Push(k);
                    }
                    await Task.Delay(15, ct);
                }
                finally
                {
                    while (held.TryPop(out int k)) Send(new() { Type = 1, Key = (ushort)k, Flags = 2 });
                }
            }
            return Result.Ok(Done);
        }
        finally { inputGate.Release(); }
    }
    // The cursor is moved once. If it is anywhere else at the last check, the user may be moving it, so nothing is clicked.
    // The button events carry no coordinates and act at the cursor.
    static Result Click(Rule rule, nint window)
    {
        if (ClickTarget.Parse(rule.Value) is not { } point || ClickTarget.Survey() is not { } screens) return Result.Skip(Invalid);
        if (ClickTarget.Refusal(point, rule.PhysicalClick, screens) is { } reason)
        {
            if (reason == ClickScale) AgentLog.Note("click-held:scale");
            return Result.Skip(reason);
        }
        if (!ClickTarget.InPixels(() => SetCursorPos(point.X, point.Y) && GetForegroundWindow() == window && Available
            && GetCursorPos(out var cursor) && cursor == point)) return Result.Skip(Invalid);
        if (!Send(new() { MouseFlags = 2 })) return Result.Fail(Permission);
        return Send(new() { MouseFlags = 4 }) ? Result.Ok(Done) : Result.Unknown(AgentMessages.Timeout);
    }

    const uint Synchronize = 0x00100000, QueryLimited = 0x1000, TerminateAccess = 0x0001;
    const int MaxTargets = 32, CloseWaitMs = 10000, KillWaitMs = 2000;
    [DllImport("kernel32.dll", SetLastError = true)] static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool QueryFullProcessImageNameW(SafeProcessHandle h, int flags, char[] buffer, ref int size);
    [DllImport("kernel32.dll")] static extern uint WaitForSingleObject(SafeProcessHandle h, uint milliseconds);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool TerminateProcess(SafeProcessHandle h, uint code);
    // Only one elevation prompt may be pending. A timed-out prompt stays with the user and is never answered here.
    static readonly SemaphoreSlim elevation = new(1, 1);
    sealed record Target(int Id, SafeProcessHandle Handle, bool CanTerminate)
    {
        public bool Exited => Handle.IsClosed || WaitForSingleObject(Handle, 0) == 0;
    }
    static string? ImagePath(SafeProcessHandle handle)
    {
        var buffer = new char[1024];
        for (int attempt = 0; attempt < 2; attempt++)
        {
            int size = buffer.Length;
            if (QueryFullProcessImageNameW(handle, 0, buffer, ref size)) return new string(buffer, 0, size);
            if (Marshal.GetLastPInvokeError() != 122) return null;
            buffer = new char[32768];
        }
        return null;
    }
    // Opens a handle per matching process. The handle keeps the process ID from being reused while we work with it.
    // Access failures are isolated to that process and reported separately.
    static List<Target> FindTargets(string file, CancellationToken ct, out bool denied)
    {
        denied = false;
        List<Target> targets = [];
        Process[] list;
        try { list = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(file)); }
        catch (InvalidOperationException) { return targets; }
        try
        {
            foreach (var proc in list)
            {
                ct.ThrowIfCancellationRequested();
                int pid;
                try
                {
                    pid = proc.Id;
                    if (pid == Environment.ProcessId || proc.SessionId != session) continue;
                }
                catch (InvalidOperationException) { continue; }
                bool canTerminate = true;
                var handle = OpenProcess(Synchronize | QueryLimited | TerminateAccess, false, pid);
                if (handle.IsInvalid)
                {
                    handle.Dispose();
                    canTerminate = false;
                    handle = OpenProcess(Synchronize | QueryLimited, false, pid);
                }
                if (handle.IsInvalid)
                {
                    if (Marshal.GetLastPInvokeError() == 5) denied = true;
                    handle.Dispose();
                    continue;
                }
                string? image = ImagePath(handle);
                if (image == null) { denied |= WaitForSingleObject(handle, 0) != 0; handle.Dispose(); continue; }
                if (!string.Equals(image, file, StringComparison.OrdinalIgnoreCase) || targets.Count >= MaxTargets) { handle.Dispose(); continue; }
                targets.Add(new(pid, handle, canTerminate));
            }
        }
        catch
        {
            foreach (var t in targets) t.Handle.Dispose();
            throw;
        }
        finally { foreach (var p in list) p.Dispose(); }
        return targets;
    }
    static async Task<bool> WaitExit(List<Target> targets, int milliseconds, CancellationToken ct)
    {
        long end = Environment.TickCount64 + milliseconds;
        while (!targets.All(t => t.Exited))
        {
            if (Environment.TickCount64 >= end) return false;
            await Task.Delay(100, ct);
        }
        return true;
    }
    static void RequestClose(Target target)
    {
        try
        {
            using var proc = Process.GetProcessById(target.Id);
            proc.CloseMainWindow();
        }
        catch (ArgumentException) { }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
    }
    // Returns null when every target has exited and the caller may continue.
    static async Task<Result?> CloseTargets(Rule r, List<Target> targets, CancellationToken ct)
    {
        foreach (var t in targets) RequestClose(t);
        if (await WaitExit(targets, CloseWaitMs, ct)) return null;
        ct.ThrowIfCancellationRequested();
        if (!r.Force || !Available) return Result.Unknown(AgentMessages.Timeout);
        bool refused = false;
        foreach (var t in targets.Where(t => !t.Exited))
            refused |= !t.CanTerminate || !TerminateProcess(t.Handle, 1);
        if (await WaitExit(targets, KillWaitMs, ct)) return null;
        return refused ? Result.Fail(Permission) : Result.Unknown(AgentMessages.Timeout);
    }
    // A launch is watched briefly. A stub that hands off to a running instance, a quick tool or a crash at startup ends inside it.
    // The watch returns early on exit and always leaves time to report before the service deadline. Anything that prevents
    // watching is reported as unconfirmed.
    const int LaunchWatchMs = 3000, LaunchReportMs = 250;
    static async Task<Result> WatchLaunch(Process process, DateTimeOffset deadline, CancellationToken ct)
    {
        double window = Math.Min(LaunchWatchMs, (deadline - DateTimeOffset.UtcNow).TotalMilliseconds - LaunchReportMs);
        if (window < 500)
        {
            AgentLog.Note("launch-unverified:no-time");
            return AgentMessages.Launch(null, null);
        }
        try
        {
            using (var watch = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                watch.CancelAfter(TimeSpan.FromMilliseconds(window));
                try { await process.WaitForExitAsync(watch.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return AgentMessages.Launch(false, null); }
            }
            int? code = null;
            try { code = process.ExitCode; }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
            AgentLog.Note("launch-exited:" + (code == null ? "unknown" : code == 0 ? "zero" : "error"));
            return AgentMessages.Launch(true, code);
        }
        // An elevated launch can return a handle that may not be waited on.
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            AgentLog.Note("launch-unverified:" + ex.GetType().Name);
            return AgentMessages.Launch(null, null);
        }
    }
    static async Task<Result> ApplicationAction(Rule r, DateTimeOffset deadline, CancellationToken ct)
    {
        string file = Path.GetFullPath(r.Value);
        if (!File.Exists(file) || file.StartsWith(AppContext.BaseDirectory, StringComparison.OrdinalIgnoreCase)) return Result.Fail(Missing);
        if (r.Action is ActionKind.CloseApp or ActionKind.RestartApp)
        {
            var targets = FindTargets(file, ct, out bool denied);
            try
            {
                if (targets.Count == 0 && denied) return Result.Skip(Permission);
                if (targets.Count == 0 && r.Action == ActionKind.CloseApp) return Result.Skip(Missing);
                if (targets.Count > 0)
                {
                    if (!Available) return Result.Skip(Pause);
                    if (await CloseTargets(r, targets, ct) is { } stopped) return stopped;
                }
                if (r.Action == ActionKind.CloseApp) return Result.Ok(Done);
            }
            finally { foreach (var t in targets) t.Handle.Dispose(); }
        }
        ct.ThrowIfCancellationRequested();
        if (!Available) return Result.Skip(Pause);
        if (r.Elevated && !elevation.Wait(0)) return Result.Skip(Busy);
        Process? started;
        try
        {
            started = Process.Start(new ProcessStartInfo(file)
            {
                WorkingDirectory = Path.GetDirectoryName(file)!,
                UseShellExecute = r.Elevated,
                Verb = r.Elevated ? "runas" : ""
            });
        }
        finally { if (r.Elevated) elevation.Release(); }
        // The process object is disposed right after the watch, which also removes its exit wait registration.
        // No process object means ShellExecute handed the request to an existing process.
        using (started)
            return started == null ? AgentMessages.Launch(null, null) : await WatchLaunch(started, deadline, ct).ConfigureAwait(false);
    }
    // deadline is when the report must be ready. ct is cancelled at that time or when the session changes.
    public static async Task<Result> Execute(Rule r, DateTimeOffset deadline, CancellationToken ct, long? noInputSince = null)
    {
        ct.ThrowIfCancellationRequested();
        if (!Available || Validation.Rule(r) != null) return Result.Skip(Invalid);
        switch (r.Action)
        {
            case ActionKind.MonitorOn or ActionKind.MonitorOff:
                if (r.Action == ActionKind.MonitorOff && noInputSince is long boundary)
                {
                    var info = new LastInput { Size = 8 };
                    if (!GetLastInputInfo(ref info) || !IdleSince(Environment.TickCount64, boundary, info.Tick))
                        return Result.Skip(KeepDisplay);
                }
                ct.ThrowIfCancellationRequested();
                // One chosen screen goes through DDC/CI only. A screen that cannot be identified is held, never broadcast.
                if (r.Display is { } screen)
                {
                    // A DDC/CI query can outlive the dispatch. Repeat the session, deadline and
                    // recovery input checks at the last possible point before sending power.
                    bool CanSend()
                    {
                        if (!Available) return false;
                        if (r.Action == ActionKind.MonitorOff && noInputSince is long start)
                        {
                            var last = new LastInput { Size = 8 };
                            if (!GetLastInputInfo(ref last) || !IdleSince(Environment.TickCount64, start, last.Tick)) return false;
                        }
                        ct.ThrowIfCancellationRequested();
                        return DateTimeOffset.UtcNow < deadline;
                    }
                    return Screens.Target(screen, r.Action == ActionKind.MonitorOn, CanSend);
                }
                return Screens.Request(r.Action == ActionKind.MonitorOn);
            case ActionKind.Keys or ActionKind.Click: return await InputAction(r, ct);
            case ActionKind.CloseApp or ActionKind.RestartApp or ActionKind.Launch: return await ApplicationAction(r, deadline, ct);
            case ActionKind.Volume:
                int percent = int.Parse(r.Value);
                return AgentMessages.Volume(percent, Audio.Set(percent / 100f));
            case ActionKind.Sound:
                if (!File.Exists(r.Value)) return Result.Fail(Missing);
                // Mute and level are read before playback and never changed. Without an output the WAV is not played.
                var output = Audio.Read();
                if (output == null) return AgentMessages.Sound(null);
                ct.ThrowIfCancellationRequested();
                using (var player = new SoundPlayer(r.Value))
                using (ct.Register(player.Stop)) { player.PlaySync(); }
                ct.ThrowIfCancellationRequested();
                return AgentMessages.Sound(output);
            case ActionKind.LogOff: return ExitWindowsEx(0, 0) ? Result.Unknown(Submitted) : Result.Fail(Fail);
            default: return Result.Skip(Invalid);
        }
    }
}
