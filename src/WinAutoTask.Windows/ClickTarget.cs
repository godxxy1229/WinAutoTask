using System.Drawing;
using System.Runtime.InteropServices;
using WinAutoTask.Core;
namespace WinAutoTask.Windows;

/// <summary>
/// Meaning of a click coordinate. It is a physical desktop pixel and 0.0 is the top left of the primary screen.
/// Agents up to 0.2.0-beta.14 were system DPI aware, so Windows scaled their coordinates on a screen whose scaling differs
/// from the sign-in scaling. A coordinate that would now reach another pixel is held until an operator confirms it.
/// </summary>
public static class ClickTarget
{
    /// <summary>One screen in physical pixels and as a system DPI aware process sees it.</summary>
    public readonly record struct Area(Rectangle Physical, Rectangle Scaled);

    [StructLayout(LayoutKind.Sequential)]
    struct MonitorInfo
    {
        public int Size, Left, Top, Right, Bottom, WorkLeft, WorkTop, WorkRight, WorkBottom, Flags;
    }
    delegate bool MonitorProc(nint monitor, nint dc, nint rect, nint data);
    [DllImport("user32.dll")] static extern bool EnumDisplayMonitors(nint dc, nint rect, MonitorProc callback, nint data);
    [DllImport("user32.dll")] static extern bool GetMonitorInfoW(nint monitor, ref MonitorInfo info);
    [DllImport("user32.dll")] static extern nint SetThreadDpiAwarenessContext(nint context);
    const nint SystemAware = -2, PerMonitorAware = -3;

    /// <summary>Same format as Validation.</summary>
    public static Point? Parse(string value) =>
        value.Split('.') is [var x, var y] && int.TryParse(x, out int left) && int.TryParse(y, out int top) ? new(left, top) : null;

    /// <summary>Why a click must not run on these screens. Null when it can.</summary>
    /// <param name="confirmed">Schedule.PhysicalClick.</param>
    public static string? Refusal(Point point, bool confirmed, Area[] screens) =>
        !confirmed && screens.Any(s => s.Physical != s.Scaled && (s.Physical.Contains(point) || s.Scaled.Contains(point)))
            ? AgentMessages.ClickScale
            : screens.Any(s => s.Physical.Contains(point)) ? null : AgentMessages.Invalid;

    /// <summary>Approximate physical pixel that earlier versions clicked. Null when that is not a single position.</summary>
    public static Point? Earlier(Point point, Area[] screens)
    {
        if (screens.Where(s => s.Scaled.Contains(point)).ToArray() is not [var (real, seen)]) return null;
        return new(real.Left + (int)((long)(point.X - seen.Left) * real.Width / seen.Width),
            real.Top + (int)((long)(point.Y - seen.Top) * real.Height / seen.Height));
    }

    /// <summary>Reads the screen layout in both coordinate systems. Sends nothing. Null when it cannot be read or is changing.</summary>
    public static Area[]? Survey()
    {
        Dictionary<nint, Rectangle> physical = [], scaled = [];
        if (!InPixels(() => Read(physical)) || !In(SystemAware, () => Read(scaled)) ||
            physical.Count != scaled.Count || physical.Keys.Any(m => !scaled.ContainsKey(m))) return null;
        return [.. physical.Select(p => new Area(p.Value, scaled[p.Key]))];
    }
    static bool Read(Dictionary<nint, Rectangle> bounds)
    {
        List<nint> monitors = [];
        if (!EnumDisplayMonitors(0, 0, (m, _, _, _) => { monitors.Add(m); return true; }, 0)) return false;
        foreach (nint m in monitors)
        {
            var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            if (!GetMonitorInfoW(m, ref info)) return false;
            bounds[m] = Rectangle.FromLTRB(info.Left, info.Top, info.Right, info.Bottom);
        }
        return bounds.Count > 0;
    }

    /// <summary>
    /// Runs work while cursor and screen calls of this thread use physical pixels. False when Windows refuses or work returns false.
    /// The rest of the process keeps its own DPI mode. Work must not await or create a window.
    /// </summary>
    public static bool InPixels(Func<bool> work) => In(PerMonitorAware, work);
    public static Result ClickInPixels(Func<Result> work)
    {
        Result? result = null;
        InPixels(() => { result = work(); return true; });
        return result ?? Result.Skip(AgentMessages.Invalid);
    }
    static bool In(nint context, Func<bool> work)
    {
        nint previous = SetThreadDpiAwarenessContext(context);
        if (previous == 0) return false;
        try { return work(); }
        finally { SetThreadDpiAwarenessContext(previous); }
    }
}
