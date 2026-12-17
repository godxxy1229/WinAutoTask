using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace WinAutoTask.Desktop;

// WPF's SystemParameters.WorkArea describes only the primary screen. Keep the
// footer on the actual display as the editor grows, including negative origins.
internal static class DialogPlacement
{
    [StructLayout(LayoutKind.Sequential)]
    struct Bounds { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    struct MonitorInfo { public int Size; public Bounds Monitor, Work; public int Flags; }

    [DllImport("user32.dll")] static extern nint MonitorFromWindow(nint window, uint flags);
    [DllImport("user32.dll")] static extern bool GetMonitorInfoW(nint monitor, ref MonitorInfo info);
    [DllImport("user32.dll")] static extern bool GetWindowRect(nint window, out Bounds rect);
    [DllImport("user32.dll")] static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);

    internal static void Fit(Window window)
    {
        if (Application.Current is App { OffscreenCheck: true } || !window.IsVisible) return;
        var handle = new WindowInteropHelper(window).Handle;
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        const uint nearest = 2, noResizeOrActivate = 0x1 | 0x4 | 0x10;
        if (handle == 0 || !GetMonitorInfoW(MonitorFromWindow(handle, nearest), ref info) ||
            !GetWindowRect(handle, out var frame)) return;
        var work = info.Work;
        var dpi = VisualTreeHelper.GetDpi(window);
        window.MaxHeight = (work.Bottom - work.Top) / dpi.DpiScaleY - 12;
        window.MaxWidth = (work.Right - work.Left) / dpi.DpiScaleX;
        int x = Math.Clamp(frame.Left, work.Left, Math.Max(work.Left, work.Right - (frame.Right - frame.Left)));
        int y = Math.Clamp(frame.Top, work.Top, Math.Max(work.Top, work.Bottom - (frame.Bottom - frame.Top)));
        if (x != frame.Left || y != frame.Top)
            SetWindowPos(handle, 0, x, y, 0, 0, noResizeOrActivate);
    }
}
