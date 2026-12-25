using WinAutoTask.Core;

namespace WinAutoTask.Service;

// Shows where a slow monitor command spent its time. Normal commands write nothing.
public sealed partial class Coordinator
{
    internal const int SlowDisplayMs = 2000;
    internal Action<string> SlowDisplay { get; set; } = Audit.Log;
    // Commands handed to the tray or the helper. Wait is the time from the due time to that moment.
    readonly Dictionary<Guid, (long Wait, long At)> handed = [];

    // wait   due time until the command was handed over
    // reply  handed over until the answer arrived, mostly the Windows or DDC/CI call
    // lock   answer arrived until the scheduler could take it
    // save   storing the result
    internal static string? DescribeSlowDisplay(long wait, long reply, long queued, long save) =>
        wait + reply + queued + save < SlowDisplayMs ? null : $"Display command slow wait={wait}ms reply={reply}ms lock={queued}ms save={save}ms";

    // arrived is taken before the scheduler lock.
    Response TimedSession(Request req, Peer peer, long arrived)
    {
        long entered = awake();
        try
        {
            if (req.Op == Operation.Pulse && pending.Count != 0) GuardPowerDispatch(Now, entered);
            bool powerReport = req.Op != Operation.Pulse && req.Result != null && req.Token is { } token &&
                pending.TryGetValue(token, out var job) && job.Sent && !job.Prompt && job.O.Rule.Power;
            var response = SessionRequest(req, peer);
            if (powerReport && response.Error == null) reportedPowerThrough = Now;
            return response;
        }
        finally { TimeDisplays(arrived, entered); }
    }
    void TimedJobs(DateTimeOffset now)
    {
        long entered = awake();
        try
        {
            // Claims and result writes can take most of a delivery window.
            if (pending.Count != 0)
            {
                now = Now;
                GuardPowerDispatch(now, entered);
            }
            ProcessJobs(now);
        }
        finally { TimeDisplays(entered, entered); }
    }
    // Uses the clock that stops while the PC is suspended.
    void TimeDisplays(long arrived, long entered)
    {
        if (handed.Count == 0 && pending.Count == 0) return;
        long run = awake();
        if (handed.Count > 0)
            foreach (var (id, command) in handed.ToArray())
            {
                if (pending.ContainsKey(id)) continue;
                handed.Remove(id);
                if (DescribeSlowDisplay(command.Wait, Math.Max(0, arrived - command.At), Math.Max(0, entered - arrived), Math.Max(0, run - entered)) is { } line)
                    SlowDisplay(line);
            }
        foreach (var (id, j) in pending)
            if (j.O.Rule.Monitor && (j.Sent || j.Work != null) && !handed.ContainsKey(id))
                handed.Add(id, (Math.Max(0, (long)(Now - j.O.Due).TotalMilliseconds), run));
    }
}
