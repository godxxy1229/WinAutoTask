namespace WinAutoTask.Core;

/// <summary>Tray-side state for the current service's registerable bindings. UI thread only.</summary>
public sealed class HotkeyCache
{
    public Guid Version { get; private set; }
    public bool SupportsTicks { get; private set; }
    Schedule[] rules = [];

    public void Clear() => (Version, rules, SupportsTicks) = (Guid.Empty, Array.Empty<Schedule>(), false);

    // Old services reject unknown members, including on the first pulse.
    public Session ForPulse(Session session) => SupportsTicks || session.IdleSinceTick == null
        ? session : session with { IdleSinceTick = null };

    public Schedule[] Resolve(Response reply, bool locked)
    {
        if (locked || reply.Paused || reply.MonitorOnly || reply.Error != null) Clear();
        else if (reply.Hotkeys is { } full)
        {
            rules = full;
            Version = full.Length == 0 ? Guid.Empty : reply.HotkeyVersion ?? Guid.Empty;
            SupportsTicks = reply.HotkeyVersion != null;
        }
        else if (Version == Guid.Empty || reply.HotkeyVersion != Version) Clear();
        return rules;
    }
}
