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
    [DllImport("kernel32.dll")] static extern ulong GetTickCount64();
    // Same boot clock as LASTINPUTINFO, queued window messages and the service's recovery boundary.
    public static long Uptime => (long)GetTickCount64();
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
    static long idleSince;
    static readonly int session = Process.GetCurrentProcess().SessionId;
    public static bool Available => Transport.WTSGetActiveConsoleSessionId() == session && !IsLocked();
    static uint? LastTick()
    {
        var info = new LastInput { Size = 8 };
        return GetLastInputInfo(ref info) ? info.Tick : null;
    }
    public static bool SameInput(string inputEpoch) =>
        uint.TryParse(inputEpoch, out uint expected) && LastTick() == expected;
    public static void ResetIdle() => stamp = 0;
    public static Session Read(string? error)
    {
        if (!Available || LastTick() is not uint tick)
        {
            stamp = 0;
            return new(session, true, null, "", "", error);
        }
        long now = Uptime;
        uint elapsed = Planner.IdleDelta((uint)now, tick);
        // A new session or a gap starts a fresh observation even if the raw
        // last-input tick is older. Keep that origin across subsequent pulses.
        if (stamp == 0 || now - stamp > 15000 || elapsed > now || (tick != input && elapsed > now - stamp + 1500))
            idleSince = now;
        else if (tick != input) idleSince = now - elapsed;
        stamp = now; input = tick;
        return new(session, false, (now - idleSince) / 1000, input.ToString(), "", error) { IdleSinceTick = idleSince };
    }

    static readonly SemaphoreSlim inputGate = new(1, 1);
    static async Task<Result> InputAction(Rule rule, ActionGuard guard)
    {
        if (!inputGate.Wait(0)) return Result.Skip(Busy);
        try
        {
            var hwnd = GetForegroundWindow();
            if (hwnd == 0) return Result.Skip(Invalid);
            bool SameWindow() => GetForegroundWindow() == hwnd;
            if (rule.Action == ActionKind.Click) return Click(rule, guard, SameWindow);
            return await ActionSteps.Keys(guard, rule.Value, SameWindow,
                (key, up) => Send(new() { Type = 1, Key = (ushort)key, Flags = up ? 2u : 0u }), Task.Delay);
        }
        finally { inputGate.Release(); }
    }
    // The cursor is moved once. If it is anywhere else at the last check, the user may be moving it, so nothing is clicked.
    // The button events carry no coordinates and act at the cursor.
    static Result Click(Rule rule, ActionGuard guard, Func<bool> sameWindow)
    {
        if (ClickTarget.Parse(rule.Value) is not { } point || ClickTarget.Survey() is not { } screens) return Result.Skip(Invalid);
        if (ClickTarget.Refusal(point, rule.PhysicalClick, screens) is { } reason)
        {
            if (reason == ClickScale) AgentLog.Note("click-held:scale");
            return Result.Skip(reason);
        }
        return ClickTarget.ClickInPixels(() => ActionSteps.Click(guard, sameWindow,
            () => SetCursorPos(point.X, point.Y),
            () => GetCursorPos(out var cursor) && cursor == point,
            up => Send(new() { MouseFlags = up ? 4u : 2u })));
    }

    const uint Synchronize = 0x00100000, QueryLimited = 0x1000, TerminateAccess = 0x0001;
    const int MaxTargets = 32;
    [DllImport("kernel32.dll", SetLastError = true)] static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool QueryFullProcessImageNameW(SafeProcessHandle h, int flags, char[] buffer, ref int size);
    [DllImport("kernel32.dll")] static extern uint WaitForSingleObject(SafeProcessHandle h, uint milliseconds);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool TerminateProcess(SafeProcessHandle h, uint code);
    // Only one elevation prompt may be pending. A timed-out prompt stays with the user and is never answered here.
    static readonly SemaphoreSlim elevation = new(1, 1);
    sealed record Target(Process App, SafeProcessHandle Handle, bool CanTerminate) : ActionSteps.IAppTarget, IDisposable
    {
        public bool Exited => Handle.IsClosed || WaitForSingleObject(Handle, 0) == 0;
        public bool RequestClose()
        {
            try { return App.CloseMainWindow(); }
            catch (InvalidOperationException) { return false; }
            catch (System.ComponentModel.Win32Exception) { return false; }
        }
        public bool Terminate() => CanTerminate && TerminateProcess(Handle, 1);
        public void Dispose() { Handle.Dispose(); App.Dispose(); }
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
    static List<Target> FindTargets(string file, CancellationToken ct, out string? unresolved)
    {
        unresolved = null;
        List<Target> targets = [];
        Process?[] list = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(file));
        try
        {
            for (int i = 0; i < list.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                var proc = list[i]!;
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
                    int error = Marshal.GetLastPInvokeError();
                    if (error != 87) unresolved = error == 5 ? Permission : Invalid;
                    handle.Dispose();
                    continue;
                }
                string? image = ImagePath(handle);
                if (image == null && WaitForSingleObject(handle, 0) != 0) unresolved = Permission;
                if (!string.Equals(image, file, StringComparison.OrdinalIgnoreCase)) { handle.Dispose(); continue; }
                if (targets.Count >= MaxTargets) { unresolved = Invalid; handle.Dispose(); continue; }
                targets.Add(new(proc, handle, canTerminate));
                list[i] = null; // Target owns both handles until the batch ends.
            }
        }
        catch
        {
            foreach (var t in targets) t.Dispose();
            throw;
        }
        finally { foreach (var p in list) p?.Dispose(); }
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
    static async Task<Result> ApplicationAction(Rule r, ActionGuard guard)
    {
        string file = Path.GetFullPath(r.Value);
        if (!File.Exists(file) || file.StartsWith(AppContext.BaseDirectory, StringComparison.OrdinalIgnoreCase)) return Result.Fail(Missing);
        if (r.Action is ActionKind.CloseApp or ActionKind.RestartApp)
        {
            var targets = FindTargets(file, guard.Token, out var unresolved);
            try
            {
                if (await ActionSteps.CloseTargets(guard, targets, r.Force, r.Action == ActionKind.RestartApp,
                    (ms, token) => WaitExit(targets, ms, token), unresolved) is { } stopped) return stopped;
                if (r.Action == ActionKind.CloseApp) return Result.Ok(Done);
            }
            finally { foreach (var t in targets) t.Dispose(); }
        }
        if (r.Elevated && !elevation.Wait(0)) return guard.Interrupted(Result.Skip(Busy));
        Process? started;
        try
        {
            var info = new ProcessStartInfo(file)
            {
                WorkingDirectory = Path.GetDirectoryName(file)!,
                UseShellExecute = r.Elevated,
                Verb = r.Elevated ? "runas" : ""
            };
            if (guard.Begin() is { } blocked) return blocked;
            try { started = Process.Start(info); }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or UnauthorizedAccessException
                or FileNotFoundException or DirectoryNotFoundException)
            {
                guard.Record(false, LaunchUnverified);
                throw;
            }
            guard.Record(true, LaunchUnverified);
        }
        finally { if (r.Elevated) elevation.Release(); }
        // The process object is disposed right after the watch, which also removes its exit wait registration.
        // No process object means ShellExecute handed the request to an existing process.
        using (started)
            return started == null ? AgentMessages.Launch(null, null) : await WatchLaunch(started, guard.Deadline, guard.Token).ConfigureAwait(false);
    }
    public static async Task<Result> Execute(Rule r, ActionGuard guard, DisplayRequests.PendingOff? off)
    {
        if (guard.Check() is { } stopped) return stopped;
        if (Validation.Rule(r) != null) return Result.Skip(Invalid);
        switch (r.Action)
        {
            case ActionKind.MonitorOn or ActionKind.MonitorOff:
                bool on = r.Action == ActionKind.MonitorOn;
                bool CanSend()
                {
                    uint? last = off?.CheckInput == true ? LastTick() : null;
                    return on || off?.CanSend(Uptime, last) == true;
                }
                if (r.Display is not { } screen) return guard.Begin(CanSend, KeepDisplay) ?? Screens.Request(on);
                if (!CanSend()) return Result.Skip(KeepDisplay);
                // Target calls back after the final topology lookup, just before SetVCPFeature.
                Result? blocked = null;
                var result = Screens.Target(screen, on, () => (blocked = guard.Begin(CanSend, KeepDisplay)) == null);
                return blocked ?? result;
            case ActionKind.Keys or ActionKind.Click: return await InputAction(r, guard);
            case ActionKind.CloseApp or ActionKind.RestartApp or ActionKind.Launch: return await ApplicationAction(r, guard);
            case ActionKind.Volume:
                return Audio.Set(int.Parse(r.Value), guard);
            case ActionKind.Sound:
            {
                if (!File.Exists(r.Value)) return Result.Fail(Missing);
                // Mute and level are read before playback and never changed. Without an output the WAV is not played.
                var output = Audio.Read();
                if (output == null) return AgentMessages.Sound(null);
                using var player = new SoundPlayer(r.Value);
                bool playing = false;
                using var stop = guard.Token.Register(() => { if (Volatile.Read(ref playing)) player.Stop(); });
                if (guard.Begin() is { } silent) return silent;
                Volatile.Write(ref playing, true);
                try
                {
                    guard.Token.ThrowIfCancellationRequested();
                    player.PlaySync();
                }
                finally { Volatile.Write(ref playing, false); }
                guard.Token.ThrowIfCancellationRequested();
                return AgentMessages.Sound(output);
            }
            case ActionKind.LogOff:
                if (guard.Begin() is { } held) return held;
                return ExitWindowsEx(0, 0) ? Result.Unknown(Submitted) : Result.Fail(Fail);
            default: return Result.Skip(Invalid);
        }
    }
}
