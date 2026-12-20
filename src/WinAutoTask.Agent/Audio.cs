using System.Runtime.InteropServices;
using WinAutoTask.Core;
namespace WinAutoTask.Agent;

// Default output endpoint through Core Audio. Mute is read for reporting and never written.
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
    // IAudioEndpointVolume in vtable order up to GetMute. SetMute only keeps the slot order and is never called.
    // BOOL values use int so the 4-byte native value is never marshalled as a 2-byte VARIANT_BOOL.
    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IVolume
    {
        void RegisterControlChangeNotify(nint cb);
        void UnregisterControlChangeNotify(nint cb);
        void GetChannelCount(out uint count);
        void SetMasterVolumeLevel(float level, nint ctx);
        void SetMasterVolumeLevelScalar(float value, nint ctx);
        void GetMasterVolumeLevel(out float level);
        void GetMasterVolumeLevelScalar(out float value);
        void SetChannelVolumeLevel(uint channel, float level, nint ctx);
        void SetChannelVolumeLevelScalar(uint channel, float value, nint ctx);
        void GetChannelVolumeLevel(uint channel, out float level);
        void GetChannelVolumeLevelScalar(uint channel, out float value);
        void SetMute(int mute, nint ctx);
        void GetMute(out int mute);
    }
    // Null means Windows has no usable default output, for example no device, a removed device or a stopped audio service.
    public static AudioLevel? Read() => Use(null);
    // Applies the master level and returns what the endpoint reports afterwards.
    public static AudioLevel? Set(float level) => Use(Math.Clamp(level, 0f, 1f));
    static AudioLevel? Use(float? level)
    {
        IDevices? api = null;
        IDevice? speaker = null;
        object? endpoint = null;
        try
        {
            api = (IDevices)new Enumerator();
            api.GetDefaultAudioEndpoint(0, 1, out speaker);
            var id = typeof(IVolume).GUID;
            speaker.Activate(ref id, 23, 0, out endpoint);
            var volume = (IVolume)endpoint;
            if (level is { } value) volume.SetMasterVolumeLevelScalar(value, 0);
            volume.GetMasterVolumeLevelScalar(out float scalar);
            volume.GetMute(out int muted);
            return new(scalar, muted != 0);
        }
        catch (COMException ex)
        {
            AgentLog.Note("audio-unavailable:" + ex.HResult.ToString("X8"));
            return null;
        }
        finally
        {
            if (endpoint != null) Marshal.ReleaseComObject(endpoint);
            if (speaker != null) Marshal.ReleaseComObject(speaker);
            if (api != null) Marshal.ReleaseComObject(api);
        }
    }
}
