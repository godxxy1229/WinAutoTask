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
    internal Func<Peer, PowerConsole?> ReadPowerConsole { get; set; } = PowerConsole.Read;

    sealed class WarningSession(Peer tray, PowerConsole console)
    {
        public Peer Tray => tray;
        public PowerConsole Console => console;
        public string? Revoked;

        // Operator permission is evaluated separately and is always false on Confirm.
        public bool Matches(Peer peer) => peer.SessionId == tray.SessionId &&
            peer.ProcessId == tray.ProcessId && peer.LogonId == tray.LogonId;
    }

    // Check the previous heartbeat before replacing it. A new tray's first
    // pulse (-1) or a brief lock must revoke approval even if followed by a
    // current, unlocked pulse before the scheduler gets to run.
    void ObservePowerPulse(Peer peer, Session session, long version)
    {
        foreach (var (id, j) in pending)
        {
            if (j.Warning is not { } warning || j.Canceled || j.Sent && !j.Prompt) continue;
            string? reason = session.Locked ? LockedConsole :
                !warning.Matches(peer) || version != State.Generation ? AgentMessages.Pause :
                !j.Prompt && !Online ? NoConsole : null;
            if (reason == null) continue;
            if (j.Work == null) Complete(id, Result.Skip(reason));
            else if (!j.Work.IsCompleted && warning.Revoked == null)
            {
                // The worker checks Revoked under gate. SystemActions also
                // checks the token immediately before issuing the OS request.
                warning.Revoked = reason;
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
        return null;
    }

    bool StillIdle(Schedule r) => r.Trigger != Trigger.Idle ||
        Online && active?.IdleSeconds >= r.Minutes * 60L &&
        idleEpoch.GetValueOrDefault(r.Id) == active.Id + "/" + active.InputEpoch;

    // Task.Run may sit in the pool while a lock, tray exit or console switch
    // occurs. Probe on the worker, then include any pulse received during the
    // probe. Never hold the scheduler lock across a system action (e.g. sleep).
    Task<Result> RunPower(Job j, CancellationToken cancel)
    {
        var warning = j.Warning;
        if (j.O.Rule.Warn && warning == null) return Task.FromResult(Result.Skip("전원 확인 무효"));
        var current = cancel.IsCancellationRequested || warning == null ? null : ReadPowerConsole(warning.Tray);
        lock (gate)
        {
            if (cancel.IsCancellationRequested || j.Canceled || blocked)
                return Task.FromResult(Result.Skip(warning?.Revoked ?? "변경 또는 중지됨"));
            if (warning != null && CheckWarning(j, warning.Tray, current) is { } reason) return Task.FromResult(Result.Skip(reason));
            if (!StillIdle(j.O.Rule)) return Task.FromResult(Result.Skip("중지 또는 유휴 조건 변경"));
            var now = Now;
            if (ClockDiscontinuity(now, awake(), uptime())) return Task.FromResult(Result.Skip("시각 변경 또는 복귀로 취소"));
            if (now < j.Target || Planner.TooLate(j.Target, now)) return Task.FromResult(Result.Skip("실행 시각 경과"));
        }
        return execute(j.O.Rule, cancel);
    }
}
