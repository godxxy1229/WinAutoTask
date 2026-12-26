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

    // Enter directly from HandleCore, before its lock. Record lock/input
    // transitions immediately, even when a console query is already underway.
    Response TimedSession(Request req, Peer peer, long arrived)
    {
        if (!peer.Agent || demo) return new("권한 없음");
        Guid token;
        long sequence;
        lock (gate)
        {
            var now = Now;
            ObserveRollback(now);
            if (req.Op == Operation.Pulse)
            {
                if (req.Version is < -1 or > int.MaxValue || req.Session is not { } s || s.Id != peer.SessionId ||
                    s.InputEpoch is not { Length: <= 64 } || s.IdleSeconds is < 0 or > 315360000 ||
                    s.HotkeyError?.Length > 100) return new("잘못된 세션");
                if (pending.Count != 0) ObserveJobPulse(peer, s, req.Version);
                active = s;
                activeTray = peer;
                lastAgent = now;
                agentGeneration = (int)req.Version;
                pulseSequence++;
            }
            if (ConsoleToken(req, peer, now) is not { } id) return FinishSession(req, peer, arrived, default);
            token = id;
            sequence = pulseSequence;
        }
        var sample = new ConsoleSample(token, ProbeConsole(peer).GetAwaiter().GetResult());
        lock (gate)
        {
            // An older pulse must never overwrite a newer observation or
            // collect that tray's work. Confirm rechecks its original token.
            if (req.Op == Operation.Pulse && pulseSequence != sequence) return new("회차 만료");
            ObserveRollback(Now);
            return FinishSession(req, peer, arrived, sample);
        }
    }

    Response FinishSession(Request req, Peer peer, long arrived, ConsoleSample sample)
    {
        long entered = awake();
        try
        {
            if (req.Op == Operation.Pulse)
            {
                CheckHeld(Now, req.Session);
                if (pending.Count != 0) GuardPowerDispatch(Now, entered);
            }
            bool powerReport = req.Op != Operation.Pulse && req.Result != null && req.Token is { } token &&
                pending.TryGetValue(token, out var job) && job.Sent && !job.Prompt && job.O.Rule.Power;
            var response = SessionRequest(req, peer, sample);
            if (powerReport && response.Error == null) reportedPowerThrough = Now;
            if (req.Op == Operation.Pulse && response.Error == null && State is { Paused: true, Until: not null } &&
                !fault && !transient && !pauseRequested)
                store.ObserveTray(req.Version);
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
