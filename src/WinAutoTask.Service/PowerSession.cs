using System.Diagnostics;
using System.Runtime.InteropServices;
using WinAutoTask.Core;
using WinAutoTask.Windows;

namespace WinAutoTask.Service;

// Sample at the warning, confirmation and handoff only. No WTS work on idle
// pulses. Reconnecting the same sign-in or reusing the tray PID changes the stamp.
internal readonly record struct PowerConsole(long SignIn, long Connected, long AgentStarted)
{
    const int WtsSessionInfoEx = 25;
    [DllImport("wtsapi32.dll", EntryPoint = "WTSQuerySessionInformationW")]
    static extern bool WTSQuerySessionInformation(nint server, int session, int kind, out nint buffer, out int bytes);
    [DllImport("wtsapi32.dll")] static extern void WTSFreeMemory(nint buffer);

    // WTSINFOEXW level 1 on x64/Arm64. The union is 8-byte aligned. Skip
    // WinStationName[33], UserName[21] and DomainName[18] without copying names.
    [StructLayout(LayoutKind.Explicit)]
    internal struct Info
    {
        [FieldOffset(0)] public int Level;
        [FieldOffset(8)] public int SessionId;
        [FieldOffset(12)] public int State;
        [FieldOffset(16)] public int Flags;
        [FieldOffset(86)] public ushort FirstUserChar;
        [FieldOffset(168)] public long LogonTime;
        [FieldOffset(176)] public long ConnectTime;

        internal readonly bool Unlocked(int session) =>
            Level == 1 && SessionId == session && State == 0 /* WTSActive */ && Flags == 1 /* UNLOCK */ &&
            FirstUserChar != 0 && LogonTime > 0;
    }

    internal static PowerConsole? Read(Peer peer)
    {
        if (!peer.Agent || peer.SessionId <= 0) return null;
        // Direct in-process callers provide their own trusted session identity.
        // PipeHost.TrySession never admits a pipe agent without a positive PID.
        if (peer.ProcessId == 0) return new(peer.LogonId, 0, 0);
        if (peer.LogonId == 0 || peer.SessionId != Transport.WTSGetActiveConsoleSessionId()) return null;
        try
        {
            using var tray = Process.GetProcessById(peer.ProcessId);
            long started = tray.StartTime.ToFileTimeUtc();
            if (!WTSQuerySessionInformation(0, peer.SessionId, WtsSessionInfoEx, out var buffer, out int bytes) || buffer == 0) return null;
            try
            {
                if (bytes < Marshal.SizeOf<Info>()) return null;
                var info = Marshal.PtrToStructure<Info>(buffer);
                if (!info.Unlocked(peer.SessionId) || tray.HasExited || peer.SessionId != Transport.WTSGetActiveConsoleSessionId()) return null;
                return new(info.LogonTime, info.ConnectTime, started);
            }
            finally { WTSFreeMemory(buffer); }
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception
            or UnauthorizedAccessException or System.Security.SecurityException) { return null; }
    }
}

public sealed partial class Coordinator
{
    const string NoConsole = "응답 가능한 콘솔 세션 없음", LockedConsole = "PC 잠금으로 건너뜀";
    const string IdleChanged = "중지 또는 유휴 조건 변경";
    internal Func<Peer, PowerConsole?> ReadPowerConsole { get; set; } = PowerConsole.Read;
    Peer activeTray;
    long pulseSequence;

    // Use the pipe identity, never a name or a session number from the request.
    // PID zero is reserved for trusted in-process callers, as in PowerConsole.Read.
    static bool Identified(Peer peer) => peer.Agent && peer.SessionId > 0 &&
        (peer.ProcessId == 0 || peer.ProcessId > 0 && peer.LogonId != 0);
    static bool SameTray(Peer tray, Peer peer) => peer.SessionId == tray.SessionId &&
        peer.ProcessId == tray.ProcessId && peer.LogonId == tray.LogonId;

    sealed record JobSession(Peer Tray, bool Locked, string? Input)
    {
        public bool Matches(Peer peer) => SameTray(Tray, peer);
    }

    sealed class WarningSession(Peer tray, PowerConsole console)
    {
        public Peer Tray => tray;
        public PowerConsole Console => console;
        public string? Revoked;

        // Operator permission is evaluated separately and is always false on Confirm.
        public bool Matches(Peer peer) => SameTray(tray, peer);
    }

    // Check the previous heartbeat before replacing it. A new tray's first
    // pulse (-1) or a brief lock must revoke approval even if followed by a
    // current, unlocked pulse before the scheduler gets to run.
    void ObserveJobPulse(Peer peer, Session session, long version)
    {
        foreach (var (id, j) in pending)
        {
            if (j.Owner is not { } owner || j.Canceled || j.Sent && !j.Prompt) continue;
            // An unchanged notice can await acknowledgment of a schedule edit.
            // A new connection (-1) is never an acknowledgment.
            string? reason = session.Locked != owner.Locked ? LockedConsole :
                !owner.Matches(peer) || version < 0 || version != State.Generation && j.O.Rule.Action != ActionKind.Notice
                    ? AgentMessages.Pause :
                !j.Prompt && !Online ? NoConsole :
                !SameInput(j, session) ? IdleChanged : null;
            if (reason == null) continue;
            if (j.Work == null) Complete(id, Result.Skip(reason));
            else if (!j.Work.IsCompleted && !j.Cancel.IsCancellationRequested)
            {
                // The worker checks Revoked under gate. SystemActions also
                // checks the token immediately before issuing the OS request.
                if (j.Warning is { } warning) warning.Revoked = reason;
                j.Cancel.Cancel();
            }
        }
    }

    string? CheckWarning(Job j, Peer peer, PowerConsole? current)
    {
        if (j.Warning is not { } warning || !warning.Matches(peer)) return AgentMessages.Pause;
        if (warning.Revoked != null) return warning.Revoked;
        if (!Online || current == null) return NoConsole;
        if (active!.Locked) return LockedConsole;
        if (active.Id != peer.SessionId || agentGeneration != State.Generation || current != warning.Console)
            return AgentMessages.Pause;
        if (!StillIdle(j)) return IdleChanged;
        return null;
    }

    // idleEpoch is a deduplication cursor. It can advance to another episode
    // while a warning is still visible or the worker is checking the console.
    static bool SameInput(Job j, Session session) => j.O.Rule.Trigger != Trigger.Idle ||
        j.Owner?.Input is { Length: > 0 } input && input == session.InputEpoch &&
        session.IdleSeconds >= j.O.Rule.Minutes * 60L;
    bool StillIdle(Job j) => j.O.Rule.Trigger != Trigger.Idle ||
        Online && j.Owner?.Matches(activeTray) == true && SameInput(j, active!);

    // Only one power job can hold the slot. Bind the sample to this delivery,
    // since confirmation and deferral both replace its token.
    readonly record struct ConsoleSample(Guid Token, PowerConsole? Console);
    Guid? ConsoleToken(Request req, Peer peer, DateTimeOffset now)
    {
        if (pending.Count == 0 || blocked) return null;
        if (req.Op == Operation.Confirm)
            return req.Result == null && req.Token is { } token && pending.TryGetValue(token, out var job) &&
                job is { Prompt: true, Sent: true, Canceled: false } && !job.Cancel.IsCancellationRequested && job.Expires > now &&
                job.Warning?.Matches(peer) == true ? token : null;
        if (req.Op != Operation.Pulse || active!.Locked || req.Version != State.Generation) return null;
        foreach (var (id, j) in pending)
            if ((j.Prompt || j.Approved && j.O.Rule.Action == ActionKind.LogOff) && ReadyForTray(j, peer, active, now))
                return EarlierTrayWork(j, req, peer, now) ? null : id;
        return null;
    }

    static readonly TimeSpan ConsoleLimit = TimeSpan.FromMilliseconds(500);
    int readingConsole;
    async Task<PowerConsole?> ProbeConsole(Peer peer, CancellationToken cancel = default, long? queued = null)
    {
        long start = queued ?? clock.GetTimestamp();
        if (cancel.IsCancellationRequested || clock.GetElapsedTime(start) >= ConsoleLimit ||
            Interlocked.CompareExchange(ref readingConsole, 1, 0) != 0) return null;

        // WTS is synchronous and cannot be interrupted. Only the reader releases
        // the slot. Measure at capture, even if the caller resumes much later.
        PowerConsole? Read()
        {
            try
            {
                if (cancel.IsCancellationRequested || clock.GetElapsedTime(start) >= ConsoleLimit) return null;
                var sample = ReadPowerConsole(peer);
                return clock.GetElapsedTime(start) < ConsoleLimit ? sample : null;
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                Audit.Log("Console unavailable " + e.GetType().Name);
                return null;
            }
            finally { Volatile.Write(ref readingConsole, 0); }
        }

        // A blocked pool must not starve the read behind the synchronous Pulse.
        Task<PowerConsole?> read;
        try { read = Task.Factory.StartNew(Read, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default); }
        catch (TaskSchedulerException)
        {
            Volatile.Write(ref readingConsole, 0);
            return null;
        }
        try
        {
            var left = ConsoleLimit - clock.GetElapsedTime(start);
            // WaitAsync rounds down to whole milliseconds. The reader enforces the exact limit.
            var wait = TimeSpan.FromMilliseconds(Math.Max(0, Math.Ceiling(left.TotalMilliseconds)));
            var sample = await read.WaitAsync(wait, clock, cancel).ConfigureAwait(false);
            return cancel.IsCancellationRequested ? null : sample;
        }
        catch (Exception e) when (e is TimeoutException or OperationCanceledException) { return null; }
    }

    // Task.Run may sit in the pool while a lock, tray exit or console switch
    // occurs. Probe on the worker, then include any pulse received during the
    // probe. Never hold the scheduler lock across a system action (e.g. sleep).
    async Task<Result> RunWorker(Job j, CancellationToken cancel, long queued)
    {
        var warning = j.Warning;
        var rule = j.O.Rule;
        if (rule.Power && rule.Warn && warning == null) return Result.Skip("전원 확인 무효");
        var current = warning == null ? null : await ProbeConsole(warning.Tray, cancel, queued).ConfigureAwait(false);
        lock (gate)
        {
            if (cancel.IsCancellationRequested || j.Canceled || blocked)
                return Result.Skip(warning?.Revoked ?? "변경 또는 중지됨");
            if (warning != null && CheckWarning(j, warning.Tray, current) is { } reason) return Result.Skip(reason);
            if (!StillIdle(j)) return Result.Skip(IdleChanged);
            if (j.NoInputSince is long boundary && (!Online || !IdleForRecovery(active!, boundary)))
                return Result.Skip(AgentMessages.KeepDisplay);
            if (!ScreenApproved(rule)) return Result.Skip(AgentMessages.ScreenApproval);
            if (rule.Monitor && ApprovedDisplays() == null) return Result.Skip(AgentMessages.LayoutChanged);
            if (j.DisplayCatchUp && DisplayDueSoon(rule, Now, WorkerReplySeconds)) return Result.Skip("동시 예약 충돌");
            var now = Now;
            if (ClockDiscontinuity(now, awake(), uptime())) return Result.Skip("시각 변경 또는 복귀로 취소");
            if (now < j.Target || Planner.TooLate(j.Target, now)) return Result.Skip("실행 시각 경과");
        }
        if (cancel.IsCancellationRequested) return Result.Skip(warning?.Revoked ?? "변경 또는 중지됨");
        try { return await execute(rule, cancel).ConfigureAwait(false); }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            // The executor may already have handed the request to Windows.
            return Result.Unknown(AgentMessages.DeliveryUnknown);
        }
    }
}
