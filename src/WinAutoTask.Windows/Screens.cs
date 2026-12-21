using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;
using WinAutoTask.Core;
namespace WinAutoTask.Windows;

public static class Screens
{
    [DllImport("user32.dll", SetLastError = true)] static extern nint SendMessageTimeoutW(nint h, uint msg, nint w, nint l, uint flags, uint timeout, out nint result);
    [DllImport("kernel32.dll")] static extern uint SetThreadExecutionState(uint flags);
    public static Result Request(bool on)
    {
        if (on) SetThreadExecutionState(2);
        SendMessageTimeoutW(0xffff, 0x0112, 0xf170, on ? -1 : 2, 0x02 | 0x20, 500, out _);
        return Result.Unknown(AgentMessages.Panel);
    }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct DisplayDevice
    {
        public int Size;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Name;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Description;
        public int Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceId;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Key;
    }
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool EnumDisplayDevices(string? name, int index, ref DisplayDevice device, uint flags);
    public static string? Fingerprint()
    {
        List<string> devices = [];
        var a = new DisplayDevice { Size = Marshal.SizeOf<DisplayDevice>() };
        for (int i = 0; i < 32 && EnumDisplayDevices(null, i, ref a, 0); i++)
        {
            if ((a.Flags & 1) == 0) continue;
            var d = new DisplayDevice { Size = a.Size };
            for (int j = 0; j < 32 && EnumDisplayDevices(a.Name, j, ref d, 1); j++)
                if ((d.Flags & 1) != 0 && !string.IsNullOrWhiteSpace(d.DeviceId)) devices.Add(a.DeviceId + "/" + a.Name + "/" + d.DeviceId);
        }
        return devices.Count == 0 ? null : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("|", devices))));
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct Physical
    {
        public nint Handle;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Description;
    }
    delegate bool MonitorProc(nint mon, nint dc, nint rect, nint data);
    [DllImport("user32.dll")] static extern bool EnumDisplayMonitors(nint dc, nint rect, MonitorProc callback, nint data);
    [DllImport("dxva2.dll")] static extern bool GetNumberOfPhysicalMonitorsFromHMONITOR(nint mon, out uint count);
    [DllImport("dxva2.dll")] static extern bool GetPhysicalMonitorsFromHMONITOR(nint mon, uint count, [Out] Physical[] devices);
    [DllImport("dxva2.dll")] static extern bool DestroyPhysicalMonitor(nint handle);
    [DllImport("dxva2.dll")] static extern bool SetVCPFeature(nint mon, byte feature, uint value);
    [DllImport("dxva2.dll")] static extern bool GetVCPFeatureAndVCPFeatureReply(nint mon, byte feature, out int type, out uint value, out uint maximum);
    // Called only in a bounded child for an operator-verified topology with reversible D6 power modes.
    public static bool VerifiedPower(string expectedId, bool on)
    {
        if (string.IsNullOrWhiteSpace(expectedId) || Fingerprint() != expectedId) return false;
        var monitors = new List<nint>();
        if (!EnumDisplayMonitors(0, 0, (m, _, _, _) => { monitors.Add(m); return true; }, 0) || monitors.Count == 0) return false;
        List<Physical> all = [];
        try
        {
            foreach (nint m in monitors)
            {
                if (!GetNumberOfPhysicalMonitorsFromHMONITOR(m, out uint count) || count is 0 or > 16) return false;
                var array = new Physical[count];
                if (!GetPhysicalMonitorsFromHMONITOR(m, count, array)) return false;
                all.AddRange(array);
            }
            if (!on && all.Any(p => !GetVCPFeatureAndVCPFeatureReply(p.Handle, 0xd6, out _, out _, out _))) return false;
            if (Fingerprint() != expectedId) return false;
            bool complete = true;
            foreach (var p in all) complete &= SetVCPFeature(p.Handle, 0xd6, on ? 1u : 4u);
            return complete;
        }
        finally { foreach (var p in all) DestroyPhysicalMonitor(p.Handle); }
    }

    // Targeted control of one physical screen. EDID identifies the screen and only its own DDC/CI handle receives a command.
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct MonitorInfo
    {
        public int Size;
        public int Left, Top, Right, Bottom, WorkLeft, WorkTop, WorkRight, WorkBottom;
        public int Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Device;
    }
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool GetMonitorInfoW(nint mon, ref MonitorInfo info);
    sealed record Seen(nint Monitor, string? Id, bool Single, string Model, MonitorInfo Info);
    public sealed record ScreenChoice(string Id, string Model, int Width, int Height, int Left, int Top, bool Primary);
    public enum TargetOutcome { Sent, Missing, NoReply, Canceled }

    // Reads the desktop layout and EDID from the registry. Sends nothing to a screen. Null when the layout cannot be read.
    static List<Seen>? Survey()
    {
        var monitors = new List<nint>();
        if (!EnumDisplayMonitors(0, 0, (m, _, _, _) => { monitors.Add(m); return monitors.Count <= DisplayTargets.MaxScreens; }, 0)) return null;
        if (monitors.Count is 0 or > DisplayTargets.MaxScreens) return null;
        List<Seen> seen = [];
        foreach (nint m in monitors)
        {
            var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            if (!GetMonitorInfoW(m, ref info) || string.IsNullOrEmpty(info.Device)) return null;
            List<DisplayDevice> attached = [];
            var d = new DisplayDevice { Size = Marshal.SizeOf<DisplayDevice>() };
            for (int j = 0; EnumDisplayDevices(info.Device, j, ref d, 1); j++)
            {
                if (j >= DisplayTargets.MaxScreens) return null;
                if ((d.Flags & 1) != 0) attached.Add(d);
            }
            bool single = attached.Count == 1 && GetNumberOfPhysicalMonitorsFromHMONITOR(m, out uint count) && count == 1;
            byte[]? edid = attached.Count == 1 ? Edid(attached[0].DeviceId) : null;
            string model = (edid == null ? null : DisplayTargets.Descriptor(edid, 0xFC)) ?? (attached.Count == 1 ? attached[0].Description ?? "" : "");
            seen.Add(new(m, edid == null ? null : DisplayTargets.Identity(edid), single, model, info));
        }
        return seen;
    }
    // Monitor interface path, for example \\?\DISPLAY#DEL4085#5&2a5b0c&0&UID4353#{e6f07b5f-...}.
    static byte[]? Edid(string? path)
    {
        var part = (path ?? "").Split('#');
        if (part.Length != 4 || !part[0].EndsWith("DISPLAY", StringComparison.OrdinalIgnoreCase) || part[1].Length is 0 or > 64 ||
            part[2].Length is 0 or > 128 || part[1].Contains('\\') || part[2].Contains('\\')) return null;
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Enum\DISPLAY\{part[1]}\{part[2]}\Device Parameters");
            return key?.GetValue("EDID") is byte[] { Length: >= 128 and <= 4096 } edid ? edid : null;
        }
        catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException or IOException) { return null; }
    }
    static nint? Locate(string target)
    {
        if (!DisplayTargets.Valid(target) || Survey() is not { } seen) return null;
        int i = DisplayTargets.Match(seen.Select(s => new DisplayTargets.Candidate(s.Id, s.Single)).ToArray(), target);
        return i < 0 ? null : seen[i].Monitor;
    }
    // Screens that can be chosen now. Duplicated, mirrored and unidentifiable screens are left out.
    public static ScreenChoice[] Choices()
    {
        try
        {
            if (Survey() is not { } seen) return [];
            var all = seen.Select(s => new DisplayTargets.Candidate(s.Id, s.Single)).ToArray();
            return seen.Where(s => DisplayTargets.Match(all, s.Id) >= 0)
                .Select(s => new ScreenChoice(s.Id!, s.Model, s.Info.Right - s.Info.Left, s.Info.Bottom - s.Info.Top, s.Info.Left, s.Info.Top, (s.Info.Flags & 1) != 0))
                .OrderBy(s => s.Left).ThenBy(s => s.Top).ToArray();
        }
        catch (Exception e) when (e is ExternalException or DllNotFoundException or EntryPointNotFoundException) { return []; }
    }
    static TargetOutcome TargetPower(string target, bool on, Func<bool>? canSend = null)
    {
        if (Locate(target) is not { } monitor) return TargetOutcome.Missing;
        var one = new Physical[1];
        if (!GetNumberOfPhysicalMonitorsFromHMONITOR(monitor, out uint count) || count != 1 ||
            !GetPhysicalMonitorsFromHMONITOR(monitor, 1, one)) return TargetOutcome.Missing;
        try
        {
            if (!on && !GetVCPFeatureAndVCPFeatureReply(one[0].Handle, 0xd6, out _, out _, out _)) return TargetOutcome.NoReply;
            // DDC/CI is slow. Match again so a screen plugged into the same output meanwhile never receives the command.
            if (Locate(target) != monitor) return TargetOutcome.Missing;
            if (canSend != null && !canSend()) return TargetOutcome.Canceled;
            return SetVCPFeature(one[0].Handle, 0xd6, on ? 1u : 4u) ? TargetOutcome.Sent : TargetOutcome.NoReply;
        }
        finally { DestroyPhysicalMonitor(one[0].Handle); }
    }
    // Tray agent. A sent command is still unconfirmed because the screen may ignore it.
    public static Result Target(string target, bool on, Func<bool> canSend) => TargetPower(target, on, canSend) switch
    {
        TargetOutcome.Sent => Result.Unknown(AgentMessages.Panel),
        TargetOutcome.Missing => Result.Skip(AgentMessages.ScreenMissing),
        TargetOutcome.Canceled => Result.Skip(AgentMessages.KeepDisplay),
        _ => Result.Fail(AgentMessages.ScreenNoReply)
    };
    // Service child. Same topology check as VerifiedPower, then one screen only. Exit code 4 means the screen was not found.
    public static int VerifiedTarget(string expectedId, string target, bool on)
    {
        if (string.IsNullOrWhiteSpace(expectedId) || Fingerprint() != expectedId) return 2;
        return TargetPower(target, on) switch { TargetOutcome.Sent => 0, TargetOutcome.Missing => 4, _ => 2 };
    }
}
