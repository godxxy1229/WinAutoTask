using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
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
}
