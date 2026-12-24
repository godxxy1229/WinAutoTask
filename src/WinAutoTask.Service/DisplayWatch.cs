using WinAutoTask.Core;

namespace WinAutoTask.Service;

// Reads the connected screens again while the service runs. Windows can take a while to report them after a boot or a wake,
// and they can be replaced at any time. The read runs on its own task, so a slow display driver holds neither the scheduler
// nor its lock. Poll is called by the service loop only.
internal sealed class DisplayWatch(Func<Task<string?>> read, string? found, Action<string?> apply, Func<long> awake, Func<long> uptime)
{
    // Close together while a boot, a wake or a change settles, which covers the 90 seconds a display recovery may wait.
    internal const int SettleMs = 90000, SettlingMs = 2000, SteadyMs = 60000, SlowMs = 30000;
    string? last = found;
    Task<string?>? reading;
    bool stale, slow;
    long seenAwake = awake(), seenUptime = uptime(), began, settled = uptime() + SettleMs, next = uptime() + SettlingMs;

    internal void Poll()
    {
        long run = awake(), up = uptime();
        if (up - seenUptime - (run - seenAwake) > 1200)
        {
            // The PC was suspended. A read that began before it may describe the old screens.
            stale = reading != null;
            settled = up + SettleMs;
            next = up;
        }
        (seenAwake, seenUptime) = (run, up);
        if (reading is { } task)
        {
            if (!task.IsCompleted)
            {
                // Never start a second read. The helper compares the screens again before any command, so the last value is safe to keep.
                if (!slow && run - began > SlowMs) { slow = true; Audit.Log("Display layout read is slow"); }
                return;
            }
            reading = null;
            slow = false;
            // Unreadable screens count as no screens, which holds unattended control.
            string? now = task.IsCompletedSuccessfully ? task.Result : null;
            if (task.IsFaulted) Audit.Log("Display layout read failed " + task.Exception.GetBaseException().GetType().Name);
            if (!stale && now != last)
            {
                last = now;
                settled = up + SettleMs;
                next = Math.Min(next, up + SettlingMs);
                apply(now);
            }
            stale = false;
        }
        if (up < next) return;
        next = up + (up < settled ? SettlingMs : SteadyMs);
        began = run;
        reading = read();
    }
}

public sealed partial class Coordinator
{
    // An approval names one exact set of screens and is never moved to another. A new set has to be approved by an operator.
    // The old approval stays stored and counts again only when the same screens return.
    internal void DisplaysFound(string? found)
    {
        lock (gate)
        {
            if (demo || found == hardware) return;
            hardware = found;
            Audit.Log("Display layout changed found=" + (found != null) + " approved=" + (ApprovedDisplays() != null));
        }
    }
    // Read right before the helper starts, with the approval and the screens taken together. Screens that changed after the
    // scheduler's own check get no command.
    internal string? ApprovedDisplays()
    {
        lock (gate) return !string.IsNullOrEmpty(hardware) && State.VerifiedDisplays.Contains(hardware) ? hardware : null;
    }
}
