using System.Runtime.InteropServices;
namespace WinAutoTask.Agent;

static class Audio
{
    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")] class Enumerator { }
    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IDevices
    {
        void EnumAudioEndpoints(int flow, int mask, out nint devices);
        void GetDefaultAudioEndpoint(int flow, int role, out IDevice device);
    }
    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IDevice { void Activate(ref Guid id, int context, nint parameters, [MarshalAs(UnmanagedType.IUnknown)] out object result); }
    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IVolume
    {
        void RegisterControlChangeNotify(nint cb);
        void UnregisterControlChangeNotify(nint cb);
        void GetChannelCount(out uint count);
        void SetMasterVolumeLevel(float level, nint ctx);
        void SetMasterVolumeLevelScalar(float value, nint ctx);
    }
    public static void Set(float level)
    {
        var api = (IDevices)new Enumerator();
        IDevice? speaker = null;
        object? endpoint = null;
        try
        {
            api.GetDefaultAudioEndpoint(0, 1, out speaker);
            var id = typeof(IVolume).GUID;
            speaker.Activate(ref id, 23, 0, out endpoint);
            ((IVolume)endpoint).SetMasterVolumeLevelScalar(level, 0);
        }
        finally
        {
            if (endpoint != null) Marshal.ReleaseComObject(endpoint);
            if (speaker != null) Marshal.ReleaseComObject(speaker);
            Marshal.ReleaseComObject(api);
        }
    }
}
