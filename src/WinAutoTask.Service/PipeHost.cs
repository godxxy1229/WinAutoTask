using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Data.Sqlite;
using Microsoft.Win32.SafeHandles;
using WinAutoTask.Core;
using WinAutoTask.Windows;

namespace WinAutoTask.Service;

public enum PipeFault { Client, Busy, Storage, DiskFull, Unauthorized, Dead }

// Connection errors have a bounded retry delay. Fatal listener errors have a separate restart threshold.
public static class PipeFaults
{
    public const int MaxConsecutiveFailures = 12;
    internal static int CountFailures(int count, PipeFault kind) =>
        kind is PipeFault.Client or PipeFault.Busy ? 0 : count+1;
    public static readonly TimeSpan Drain = TimeSpan.FromSeconds(3);
    const int DiskFull = unchecked((int)0x80070070), HandleDiskFull = unchecked((int)0x80070027);
    public static bool IsBusy(SqliteException e) => (e.SqliteErrorCode & 0xFF) is 5 or 6;
    public static PipeFault Classify(Exception e) => e switch
    {
        SqliteException s => IsBusy(s) ? PipeFault.Busy : PipeFault.Storage,
        UnauthorizedAccessException or System.Security.SecurityException => PipeFault.Unauthorized,
        IOException io when io.HResult is DiskFull or HandleDiskFull => PipeFault.DiskFull,
        ObjectDisposedException or OutOfMemoryException or InvalidProgramException => PipeFault.Dead,
        IOException or OperationCanceledException or InvalidDataException or ArgumentException
            or System.Text.Json.JsonException or System.ComponentModel.Win32Exception or InvalidOperationException => PipeFault.Client,
        _ => PipeFault.Dead
    };
    // 100 ms doubling to a 5 s ceiling. Attempt 1 is the first failure.
    public static TimeSpan Backoff(int attempt) =>
        TimeSpan.FromMilliseconds(Math.Min(5000, 100L << Math.Clamp(attempt - 1, 0, 6)));
}

internal sealed class PipeHost(Coordinator coordinator, bool demo)
{
    readonly SemaphoreSlim slots = new(12);
    readonly object track = new();
    readonly HashSet<Task> inflight = [];
    long last = Environment.TickCount64;
    public long LastContact => Interlocked.Read(ref last);
    NamedPipeServerStream Create()
    {
        string name = Transport.Pipe(demo);
        if (demo) return new(name, PipeDirection.InOut, 16, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var acl = new PipeSecurity();
        acl.AddAccessRule(new(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
        acl.AddAccessRule(new(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        acl.AddAccessRule(new(new SecurityIdentifier(WellKnownSidType.InteractiveSid, null),
            PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize, AccessControlType.Allow));
        return NamedPipeServerStreamAcl.Create(name, PipeDirection.InOut, 16, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 8192, 8192, acl);
    }
    // The client grants Identification only. Name lookup via LSA and lazy loading
    // assemblies may fail inside RunAsClient. Capture the token there, then check
    // its enabled SIDs in the normal server context, never the server's identity.
    internal static WindowsIdentity CaptureClient(NamedPipeServerStream pipe)
    {
        WindowsIdentity? client = null;
        try
        {
            pipe.RunAsClient(() => client = WindowsIdentity.GetCurrent(ifImpersonating: true));
            return client ?? throw new UnauthorizedAccessException();
        }
        catch { client?.Dispose(); throw; }
    }
    internal static bool IsOperator(WindowsIdentity client) => OperatorAccess.Check(client);
    // TOKEN_STATISTICS.AuthenticationId identifies the logon, unlike the account SID
    // or the short-lived impersonation token. Never accept it from the request.
    [StructLayout(LayoutKind.Explicit, Size = 56)]
    struct TokenStatistics
    {
        [FieldOffset(8)] public long AuthenticationId;
    }
    [DllImport("advapi32.dll")]
    static extern bool GetTokenInformation(SafeAccessTokenHandle token, int kind, out TokenStatistics data, int length, out int returned);

    static long LogonId(WindowsIdentity client)
    {
        const int statistics = 10;
        int size = Marshal.SizeOf<TokenStatistics>();
        return GetTokenInformation(client.AccessToken, statistics, out var data, size, out int bytes) && bytes >= size
            ? data.AuthenticationId : 0;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool ProcessIdToSessionId(int processId, out int sessionId);

    // Query this PID directly. Process.SessionId materializes system-wide process
    // information on the hot path. Identity and permissions are never cached.
    internal static bool TrySession(int pid, out int session)
    {
        session = -1;
        if (pid <= 0 || !ProcessIdToSessionId(pid, out var id) || id < 0) return false;
        session = id;
        return true;
    }

    Peer Identify(NamedPipeServerStream pipe, Request req)
    {
        if (demo) return new(true);
        using var client = CaptureClient(pipe);
        // These three operations require a verified Agent and never grant edits.
        bool edit = req.Op is not (Operation.Watch or Operation.Report or Operation.Confirm) && IsOperator(client);
        if (req.Op is not (Operation.Pulse or Operation.Report or Operation.Confirm or Operation.Watch)) return new(edit);
        if (!Transport.GetNamedPipeClientProcessId(pipe.SafePipeHandle, out int id)) return new(edit);
        try
        {
            using var p = Process.GetProcessById(id);
            if (!TrySession(id, out int session)) return new(edit);
            bool agent = session == Transport.WTSGetActiveConsoleSessionId() &&
                string.Equals(p.MainModule?.FileName, Transport.Sibling("Agent"), StringComparison.OrdinalIgnoreCase);
            // TrySession requires a positive PID. A missing logon ID blocks warned
            // power actions only, leaving unrelated tray operations available.
            return new(edit, agent, session, id, agent && req.Op != Operation.Watch ? LogonId(client) : 0);
        }
        // The client exited or its image cannot be read. It is not trusted as the agent.
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { return new(edit); }
    }
    public async Task Listen(CancellationToken ct, Func<NamedPipeServerStream>? createPipe = null)
    {
        using var drain = new CancellationTokenSource();
        int failures = 0, consecutive = 0;
        if (!demo && createPipe == null) Measurement.Ready();
        try
        {
            while (!ct.IsCancellationRequested)
            {
                try { await slots.WaitAsync(ct); }
                catch (OperationCanceledException) { break; }
                NamedPipeServerStream? pipe = null;
                try
                {
                    pipe = createPipe == null ? Create() : createPipe();
                    await pipe.WaitForConnectionAsync(ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { pipe?.Dispose(); slots.Release(); break; }
                catch (Exception e)
                {
                    pipe?.Dispose();
                    slots.Release();
                    var kind = PipeFaults.Classify(e);
                    Measurement.AcceptFault();
                    failures = Math.Min(failures + 1, PipeFaults.MaxConsecutiveFailures);
                    consecutive = PipeFaults.CountFailures(consecutive,kind);
                    if (failures == 1 || consecutive == PipeFaults.MaxConsecutiveFailures) Audit.Log("Pipe accept " + kind + " n=" + failures);
                    // A listener that cannot create or accept instances is unusable. Let the host exit so health recovery can restart it.
                    if (consecutive >= PipeFaults.MaxConsecutiveFailures) throw new IOException("Pipe listener unavailable (" + kind + ").", e);
                    try { await Task.Delay(PipeFaults.Backoff(failures), ct); }
                    catch (OperationCanceledException) { break; }
                    continue;
                }
                failures = consecutive = 0;
                Measurement.Accepted();
                var connected = pipe;
                var work = Task.Run(() => Serve(connected, drain.Token));
                lock (track) inflight.Add(work);
                _ = work.ContinueWith(t => { lock (track) inflight.Remove(t); }, TaskScheduler.Default);
            }
        }
        finally
        {
            Task[] remaining;
            lock (track) remaining = inflight.ToArray();
            if (remaining.Length > 0)
            {
                drain.CancelAfter(PipeFaults.Drain);
                try { await Task.WhenAll(remaining).WaitAsync(PipeFaults.Drain + TimeSpan.FromMilliseconds(500)); }
                catch (TimeoutException) { Audit.Log("Pipe drain timeout n=" + remaining.Count(t => !t.IsCompleted)); }
                catch (Exception) { }
            }
            Measurement.Stopped();
        }
    }
    async Task Serve(NamedPipeServerStream pipe, CancellationToken drain)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(drain);
        deadline.CancelAfter(2000);
        try
        {
            var req = await Transport.ReadAsync<Request>(pipe, deadline.Token);
            deadline.CancelAfter(10000);
            Peer peer;
            try { peer = Identify(pipe, req); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                // Identity could not be established. Deny without touching state.
                Audit.Log("Pipe peer rejected " + e.GetType().Name);
                await Reply(pipe, "권한 없음", deadline.Token);
                return;
            }
            Interlocked.Exchange(ref last, Environment.TickCount64);
            Response result;
            try { result = req.Op == Operation.Watch ? await coordinator.Watch(req.Version,peer,deadline.Token) : coordinator.Handle(req, peer); }
            catch (SqliteException e)
            {
                coordinator.StorageError(e);
                result = new(PipeFaults.IsBusy(e) ? "저장소 사용 중 · 잠시 후 다시 시도하세요." : "저장소 오류 · 복구 상태를 확인하세요.");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Raised by the store, not by the pipe. Same policy as the scheduling loop.
                if (e is IOException io) coordinator.StorageError(io);
                else coordinator.StopOnFault();
                result = new("저장소 오류 · 복구 상태를 확인하세요.");
            }
            if (req.Op == Operation.Read && req.Version != Request.ReadRevision && result.View is { } view)
                result = result with { View = view.Legacy() };
            await Transport.WriteAsync(pipe, result, deadline.Token);
            Measurement.Served();
        }
        catch (Exception e)
        {
            Measurement.RequestFault();
            switch (PipeFaults.Classify(e))
            {
                case PipeFault.Storage or PipeFault.Busy when e is SqliteException s: coordinator.StorageError(s); break;
                case PipeFault.DiskFull: coordinator.StopOnFault(); break;
                case PipeFault.Unauthorized or PipeFault.Dead: Audit.Log("Pipe request " + e.GetType().Name); break;
                default: break; // Client disconnects, timeouts and malformed frames end only this connection.
            }
        }
        finally
        {
            try { pipe.Dispose(); } catch (IOException) { }
            slots.Release();
            Measurement.Closed();
        }
    }
    static async Task Reply(NamedPipeServerStream pipe, string error, CancellationToken ct)
    {
        try { if (pipe.IsConnected) await Transport.WriteAsync(pipe, new Response(error), ct); }
        catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException) { }
    }
}
