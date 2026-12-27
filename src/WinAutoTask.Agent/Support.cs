using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.ComponentModel;
using WinAutoTask.Core;
using WinAutoTask.Windows;

namespace WinAutoTask.Agent;

// Throttled local diagnostics. Only short codes built from constants, enum names and exception type names are written.
static class AgentLog
{
    const long MaxBytes = 262144;
    static readonly AgentLogQueue queue = new(Append);
    static string? file;

    public static void Note(string code) => queue.Post(code, DateTimeOffset.UtcNow, Environment.TickCount64);
    public static void Write(string code) => queue.Post(code, DateTimeOffset.UtcNow);

    // Only the worker resolves the local path or touches the file.
    static string Locate()
    {
        var root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify);
        if (!Path.IsPathFullyQualified(root) || root[0] is '\\' or '/' || new DriveInfo(root).DriveType == DriveType.Network)
            throw new IOException();
        return Path.Combine(root, "WinAutoTask", "Logs", "agent.log");
    }
    static void Append(string line)
    {
        var path = file ??= Locate();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var info = new FileInfo(path);
        if (info.Exists && info.Length > MaxBytes - System.Text.Encoding.UTF8.GetByteCount(line))
            File.Move(path, path + ".1", true);
        File.AppendAllText(path, line);
    }
}

static class Outcomes
{
    // 1223 means the user declined the UAC prompt. The prompt is never bypassed.
    public static Result From(Exception ex) => ex switch
    {
        Win32Exception { NativeErrorCode: 1223 } => Result.Skip(AgentMessages.Cancel),
        Win32Exception { NativeErrorCode: 5 or 740 } or UnauthorizedAccessException => Result.Fail(AgentMessages.Permission),
        Win32Exception { NativeErrorCode: 2 or 3 } or FileNotFoundException or DirectoryNotFoundException => Result.Fail(AgentMessages.Missing),
        _ => Result.Fail(AgentMessages.Fail)
    };
}

// Opens the settings window once per cold start. Clicks during startup are coalesced into one follow-up request,
// and a pause or resume among them is kept. A lone launch only needs a timer to release its handle.
sealed class Launcher(Action failed) : IDisposable
{
    const int ReadyLimit = 15000;
    System.Windows.Forms.Timer? retry;
    Process? pending;
    string? current, queued;
    long since;
    public void Open(string arg)
    {
        if (Starting())
        {
            queued = DesktopCommand.Queue(current, queued, arg);
            CheckLater();
            return;
        }
        // A request still waiting for this moment is older than this click, but a waiting pause or resume is kept.
        arg = DesktopCommand.Queue(null, queued, arg) ?? arg;
        queued = null;
        if (retry != null) retry.Enabled = false;
        Start(arg);
    }
    void CheckLater()
    {
        if (retry == null)
        {
            retry = new();
            retry.Tick += (_, _) => Tick();
        }
        retry.Interval = queued != null ? 300 : (int)Math.Max(1, ReadyLimit - (Environment.TickCount64 - since));
        retry.Start();
    }
    void Tick()
    {
        if (queued != null && Starting()) return;
        retry!.Enabled = false;
        if (queued == null) { Release(); return; }
        var next = queued;
        queued = null;
        Start(next);
    }
    bool Starting()
    {
        if (pending == null) return false;
        bool ready;
        try
        {
            pending.Refresh();
            ready = Environment.TickCount64 - since >= ReadyLimit || pending.HasExited || pending.MainWindowHandle != 0;
        }
        catch (InvalidOperationException) { ready = true; }
        catch (Win32Exception) { ready = true; }
        if (!ready) return true;
        Release();
        return false;
    }
    void Release()
    {
        pending?.Dispose();
        pending = null; current = null;
    }
    void Start(string arg)
    {
        try
        {
            pending = Process.Start(new ProcessStartInfo(Transport.Sibling("Desktop"), ("--live " + arg).Trim()) { UseShellExecute = false });
            current = arg; since = Environment.TickCount64;
            if (pending != null) CheckLater();
        }
        catch (Exception ex)
        {
            Release();
            AgentLog.Note("open-failed:" + ex.GetType().Name);
            failed();
        }
    }
    public void Dispose() { retry?.Dispose(); Release(); }
}

enum TrayState { Connecting, Active, Paused, Warning, Offline }

// Draws tray icons from the same clock and check design as the application icon. Each state has its own color and mark.
static class TrayArt
{
    [DllImport("user32.dll")] static extern bool DestroyIcon(nint handle);
    public static Icon Create(TrayState state, int size)
    {
        size = Math.Clamp(size, 16, 256);
        using var bitmap = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.Clear(Color.Transparent);
            g.ScaleTransform(size / 40f, size / 40f);
            var back = state switch
            {
                TrayState.Active => Color.FromArgb(0x19, 0x5C, 0xBE),
                TrayState.Paused => Color.FromArgb(0x5B, 0x65, 0x76),
                TrayState.Warning => Color.FromArgb(0x9A, 0x5B, 0x00),
                TrayState.Offline => Color.FromArgb(0xB3, 0x26, 0x1E),
                _ => Color.FromArgb(0x4F, 0x79, 0xB5)
            };
            using (var path = new GraphicsPath())
            using (var brush = new SolidBrush(back))
            {
                path.AddArc(0, 0, 20, 20, 180, 90); path.AddArc(20, 0, 20, 20, 270, 90);
                path.AddArc(20, 20, 20, 20, 0, 90); path.AddArc(0, 20, 20, 20, 90, 90);
                path.CloseFigure();
                g.FillPath(brush, path);
            }
            using var pen = new Pen(Color.White, size <= 20 ? 3.2f : 2.7f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
            g.DrawArc(pen, 8.05f, 8.05f, 24f, 24f, -5.02f, -259.96f);
            g.DrawLines(pen, [new(20, 12), new(20, 20), new(24, 22)]);
            switch (state)
            {
                case TrayState.Active: g.DrawLines(pen, [new(23, 29), new(27, 33), new(35, 24)]); break;
                case TrayState.Paused: g.DrawLine(pen, 26, 25, 26, 35); g.DrawLine(pen, 32.5f, 25, 32.5f, 35); break;
                case TrayState.Warning:
                    g.DrawLine(pen, 30, 23, 30, 29.5f);
                    using (var dot = new SolidBrush(Color.White)) g.FillEllipse(dot, 28.2f, 32.2f, 3.6f, 3.6f);
                    break;
                case TrayState.Offline: g.DrawLine(pen, 25, 25, 35, 35); g.DrawLine(pen, 35, 25, 25, 35); break;
                default:
                    using (var dot = new SolidBrush(Color.White))
                        foreach (float x in new[] { 23f, 29f, 35f }) g.FillEllipse(dot, x - 1.8f, 29.2f, 3.6f, 3.6f);
                    break;
            }
        }
        nint handle = bitmap.GetHicon();
        try { using var temporary = Icon.FromHandle(handle); return (Icon)temporary.Clone(); }
        finally { DestroyIcon(handle); }
    }
}
