using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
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
    public static async Task WriteAsync<T>(Stream stream, T message, CancellationToken ct)
    {
        var data = Encoding.UTF8.GetBytes(Json.Write(message));
        if (data.Length > 1048576) throw new InvalidDataException("Message too large");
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
        if (size is <= 0 or > 1048576) throw new InvalidDataException();
        byte[] data = new byte[size];
        await stream.ReadExactlyAsync(data, ct);
        return Json.Read<T>(Encoding.UTF8.GetString(data));
    }
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool GetNamedPipeServerProcessId(SafePipeHandle h, out int pid);
    [DllImport("kernel32.dll", SetLastError = true)] public static extern bool GetNamedPipeClientProcessId(SafePipeHandle h, out int pid);
    [DllImport("kernel32.dll")] public static extern int WTSGetActiveConsoleSessionId();
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)] static extern IntPtr OpenSCManager(string? machine, string? database, uint access);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)] static extern IntPtr OpenService(IntPtr scm, string name, uint access);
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

    public static async Task<Response> Call(Request request, bool demo = false, int timeout = 3500, CancellationToken ct = default)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout);
        using var pipe = new NamedPipeClientStream(".", Pipe(demo), PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize, PipeOptions.Asynchronous |
            (demo ? PipeOptions.CurrentUserOnly : PipeOptions.None), TokenImpersonationLevel.Identification, HandleInheritability.None);
        await pipe.ConnectAsync(Math.Min(timeout, 1600), deadline.Token).ConfigureAwait(false);
        if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out int pid) || (!demo && pid != ServicePid()))
            throw new UnauthorizedAccessException("서비스 ID 확인 실패");
        if (demo)
        {
            using var p = Process.GetProcessById(pid);
            if (!string.Equals(p.MainModule?.FileName, Sibling("Service"), StringComparison.OrdinalIgnoreCase))
                throw new UnauthorizedAccessException("모의 엔진 경로 확인 실패");
        }
        await WriteAsync(pipe, request, deadline.Token).ConfigureAwait(false);
        return await ReadAsync<Response>(pipe, deadline.Token).ConfigureAwait(false);
    }
}
