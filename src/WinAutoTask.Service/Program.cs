using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.WindowsServices;
using System.Diagnostics;
using System.Security.Principal;
using System.Runtime.InteropServices;
using WinAutoTask.Core;
using WinAutoTask.Windows;

namespace WinAutoTask.Service;

internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        bool demo = args is ["--sandbox"];
        if (args is ["--health"]) return await Health.Check();
        if (args is [Registrar.HelperArgument]) return Measurement.ReconcileExit(Registrar.RunHelper());
        if (args is ["--signal"])
        {
            try { return (await Transport.Call(new(Operation.Health))).Error == null ? 0 : 2; }
            catch { return 2; }
        }
        if (args is ["--check"] or ["--check", "--strict"])
        {
            bool strict = args.Length == 2;
            try
            {
                var response = await Transport.Call(new(Operation.Read));
                if (response.Error != null || response.View is not { } view)
                {
                    Console.Error.WriteLine("WinAutoTask: request rejected");
                    return 3;
                }
                if (strict)
                {
                    var (code, line) = StatusRules.Strict(view);
                    Console.WriteLine(line);
                    return code;
                }
                Console.WriteLine($"connected=true operator={view.CanEdit} paused={view.Data.Paused} agent={view.AgentOnline} mode={view.Diagnostics?.Mode} build={Environment.OSVersion.Version.Build} sqlite={PlatformVersions.WindowsSqlite()}");
                return 0;
            }
            catch (Exception e)
            {
                if (strict) Console.WriteLine("state=disconnected");
                Console.Error.WriteLine("WinAutoTask: " + e.GetType().Name);
                return 2;
            }
        }
        if (args is ["--display", string mode, string key, .. var screen] && screen.Length <= 1 && mode is "on" or "off")
        {
            if (!WindowsIdentity.GetCurrent().IsSystem) return 3;
            return Measurement.DisplayExit((int)(screen is [var target]
                ? Screens.VerifiedTarget(key, target, mode == "on") : Screens.VerifiedPower(key, mode == "on")));
        }
        if (!demo && (!WindowsServiceHelpers.IsWindowsService() || !WindowsIdentity.GetCurrent().IsSystem))
        {
            Console.Error.WriteLine("서비스 설치 후 사용하세요. 모의 실행은 WinAutoTask.Desktop.exe --demo");
            return 1;
        }
        using var mutex = new Mutex(false, demo ? @"Local\" + Transport.Pipe(true) : @"Global\WinAutoTask.Service", out bool created);
        if (!created) return 2;
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            DisableDefaults = true,
            ContentRootPath = AppContext.BaseDirectory,
            ApplicationName = "WinAutoTask.Service"
        });
        builder.Services.AddLogging();
        if (!demo) builder.Services.AddWindowsService(o => o.ServiceName = Transport.ServiceName);
        builder.Services.AddHostedService(p => new Worker(demo, p.GetRequiredService<IHostApplicationLifetime>()));
        using var host = builder.Build();
        await host.RunAsync();
        return Environment.ExitCode;
    }
}
internal sealed class Worker(bool demo, IHostApplicationLifetime lifetime) : BackgroundService
{
    [DllImport("kernel32.dll")] static extern bool QueryUnbiasedInterruptTime(out ulong time);
    [DllImport("kernel32.dll")] static extern ulong GetTickCount64();
    static long Awake() => QueryUnbiasedInterruptTime(out ulong ticks) ? (long)(ticks / 10000) : Environment.TickCount64;
    static long Uptime() => (long)GetTickCount64();
    long progress = Awake();
    protected override async Task ExecuteAsync(CancellationToken stopping)
    {
        var root = Path.Combine(Environment.GetFolderPath(demo ? Environment.SpecialFolder.LocalApplicationData :
            Environment.SpecialFolder.CommonApplicationData), "WinAutoTask", demo ? "Sandbox" : "Data");
        if (demo && Transport.SandboxId != "") root = Path.Combine(Path.GetTempPath(), "wat-smoke-" + Transport.SandboxId);
        using var watch = new Timer(_ =>
        {
            if (!stopping.IsCancellationRequested && Awake() - Interlocked.Read(ref progress) > 60000)
                Environment.Exit(12);
        }, null, TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(10));
        RestartHistory? history=null;
        try
        {
            Directory.CreateDirectory(root);
            Audit.Start(root);
            history=demo?null:new RestartHistory(root);
            int failures=history?.BeginSafely(DateTimeOffset.UtcNow,Uptime())??0;
            long Space()
            {
                try { return new DriveInfo(Path.GetPathRoot(root)!).AvailableFreeSpace; }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return -1; }
            }
            long available = Space();
            using var store = new Store(root,demo,DateTimeOffset.UtcNow,Uptime(),true);
            store.CleanTemporary();
            string? hardware = demo ? null : Screens.Fingerprint();
            Coordinator? current = null;
            await using var engine = new Coordinator(store, demo, demo ? new SandboxRegistrar() : new Registrar(), TimeProvider.System,
                Uptime, (r, ct) => SystemActions.Run(r, r.Monitor ? current?.ApprovedDisplays() : null, ct), hardware, Awake, failures, available<100*1024*1024, history?.Unavailable == true, available < 0);
            current = engine;
            var displays = demo ? null : new DisplayWatch(() => Task.Run(Screens.Fingerprint), hardware, engine.DisplaysFound, Awake, Uptime);
            // The disposable test process reports aggregate GC counters only. A real
            // Windows service never enables this path and never forces a collection.
            using var samples = demo && Transport.SandboxId != "" &&
                Environment.GetEnvironmentVariable("WAT_TEST_GC") == "1" && Console.IsOutputRedirected
                ? SandboxMemory.Start() : null;
            var server = new PipeHost(engine, demo);
            var events = demo ? null : new StatusEvents(StatusEvents.WriteSystem);
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(stopping);
            var listener = server.Listen(cancel.Token);
            long last = Environment.TickCount64, beat = last, sampled = 0;
            try
            {
                while (!stopping.IsCancellationRequested)
                {
                    if (listener.IsCompleted) { await listener; break; }
                    if (demo && Environment.TickCount64 - server.LastContact > (Transport.SandboxId == "" ? 60000 : 12000)) break;
                    var now = Environment.TickCount64;
                    // Resume from system sleep is not an unresponsive scheduling thread.
                    Interlocked.Exchange(ref progress, Awake());
                    if ((now - last) >= 30000)
                    {
                        engine.DiskStatus(Space());
                        last = now;
                    }
                    // The restart history spans ten minutes. Keep disk checks independent.
                    if (history != null && now - beat >= 120000)
                    {
                        try { history.Beat(DateTimeOffset.UtcNow); beat = now; }
                        catch(Exception e) when(e is IOException or UnauthorizedAccessException)
                        {
                            beat = now - 90000; // retry in 30 seconds
                            Audit.Log("Restart sentinel unavailable");
                        }
                    }
                    displays?.Poll();
                    engine.SafeTick();
                    if (events != null && now - sampled >= 1000) { sampled = now; events.Sample(engine.Status, now); }
                    await Task.Delay(engine.DelayMilliseconds, stopping);
                }
            }
            finally
            {
                cancel.Cancel();
                try { await listener.WaitAsync(TimeSpan.FromSeconds(5)); }
                catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
                catch (TimeoutException) when (stopping.IsCancellationRequested) { Audit.Log("Pipe drain deadline on stop"); }
                if (stopping.IsCancellationRequested) engine.FlushPausedCursor();
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
        catch (Exception e)
        {
            try
            {
                string message = "WinAutoTask engine stopped (" + e.GetType().Name + ").";
                if (!demo) EventLog.WriteEntry("WinAutoTask", message, EventLogEntryType.Error, 101);
                else Console.Error.WriteLine(message);
            }
            catch { }
            Environment.ExitCode = 11;
            if (!demo) Environment.Exit(11);
        }
        finally {
            if(stopping.IsCancellationRequested && Environment.ExitCode==0)
                try{history?.CleanStop();}catch(Exception e) when(e is IOException or UnauthorizedAccessException){}
            Audit.Log("stop " + Environment.ExitCode); lifetime.StopApplication();
        }
    }
}
internal static class SystemActions
{
    [DllImport("powrprof.dll", SetLastError = true)]
    static extern bool SetSuspendState(bool hibernate, bool force, bool disableWake);
    public static async Task<Result> Run(Schedule r, string? hardware, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (r.Action is ActionKind.Sleep or ActionKind.Hibernate)
            return SetSuspendState(r.Action == ActionKind.Hibernate, false, false) ? Result.Ok("절전 API 응답") : Result.Fail("전원 요청 거부");
        var start = new ProcessStartInfo { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Environment.SystemDirectory };
        switch (r.Action)
        {
            case ActionKind.MonitorOn or ActionKind.MonitorOff when hardware != null:
                start.FileName = Environment.ProcessPath!;
                start.ArgumentList.Add("--display"); start.ArgumentList.Add(r.Action == ActionKind.MonitorOn ? "on" : "off"); start.ArgumentList.Add(hardware);
                if (r.Display != null) start.ArgumentList.Add(r.Display);
                break;
            // The screens changed after the scheduler checked them. The new set has no approval.
            case ActionKind.MonitorOn or ActionKind.MonitorOff: return Result.Skip(AgentMessages.LayoutChanged);
            case ActionKind.SyncTime:
                start.FileName = Path.Combine(Environment.SystemDirectory, "w32tm.exe"); start.ArgumentList.Add("/resync"); break;
            case ActionKind.Shutdown or ActionKind.Restart or ActionKind.RandomShutdown:
                start.FileName = Path.Combine(Environment.SystemDirectory, "shutdown.exe");
                start.ArgumentList.Add(r.Action == ActionKind.Restart ? "/r" : "/s"); start.ArgumentList.Add("/t"); start.ArgumentList.Add("0"); break;
            default: return Result.Skip("지원하지 않는 시스템 동작");
        }
        ct.ThrowIfCancellationRequested();
        using var p = Process.Start(start);
        if (p == null) return Result.Fail("시스템 도구 실행 실패");
        try { await p.WaitForExitAsync(ct); }
        catch (OperationCanceledException)
        {
            if ((r.Monitor || r.Action==ActionKind.SyncTime) && !p.HasExited) p.Kill();
            return Result.Unknown(r.Monitor ? AgentMessages.PanelTimeout : "시스템 응답 없음");
        }
        if (r.Monitor) return DisplayResult(p.ExitCode, r.Display != null);
        if (p.ExitCode != 0) return Result.Fail("시스템 도구 오류 " + p.ExitCode);
        return r.Power ? Result.Unknown("전원 요청 전달") : Result.Ok("시간 서비스 응답");
    }
    // An accepted DDC/CI command is still unconfirmed because the screen may ignore it.
    internal static Result DisplayResult(int code, bool oneScreen) => (Screens.HelperExit)code switch
    {
        Screens.HelperExit.Sent => Result.Unknown(AgentMessages.Panel),
        Screens.HelperExit.Partial => Result.Unknown(AgentMessages.PanelPartial),
        Screens.HelperExit.NoReply => Result.Fail(oneScreen ? AgentMessages.ScreenNoReply : AgentMessages.ScreensNoReply),
        Screens.HelperExit.Missing => Result.Skip(AgentMessages.ScreenMissing),
        Screens.HelperExit.LayoutChanged => Result.Skip(AgentMessages.LayoutChanged),
        _ => Result.Fail("시스템 도구 오류 " + code)
    };
}
