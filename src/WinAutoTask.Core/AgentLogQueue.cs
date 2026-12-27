using System.Globalization;

namespace WinAutoTask.Core;

// Only short diagnostic codes belong here. The scheduler must enqueue the worker for later.
public sealed class AgentLogQueue(Action<string> append, Func<Action, bool>? schedule = null)
{
    const int Capacity = 8, Interval = 300_000;
    const long OverLimit = (long)int.MaxValue + 1;
    enum Kind { Raw, Notes, PulseFailed, PulseRecovered, WatchFailed, WatchRecovered }
    readonly record struct Entry(DateTimeOffset At, string Code, Kind Kind = Kind.Raw, long Count = 1);

    readonly object gate = new();
    readonly Dictionary<string, long> last = [];
    readonly Queue<Entry> fifo = new(Capacity);
    readonly List<Entry> overflow = new(5);
    bool running;
    long unconfirmed;

    // LinkMonitor already limits transitions. Other notes use the caller's monotonic tick.
    public void Post(string code, DateTimeOffset at, long? noteTick = null)
    {
        code = Clean(code);
        lock (gate)
        {
            if (noteTick == null || Due(code, noteTick.Value))
            {
                if (fifo.Count < Capacity && overflow.Count == 0) fifo.Enqueue(new(at, code));
                else Merge(at, code, noteTick == null ? Transition(code) : Kind.Notes);
            }
            if (running || fifo.Count == 0 && overflow.Count == 0) return;
            running = true;
            try
            {
                bool queued = schedule != null ? schedule(Drain) :
                    ThreadPool.UnsafeQueueUserWorkItem(static queue => queue.Drain(), this, preferLocal: false);
                if (queued) return;
            }
            catch (Exception) { }
            // A rejected dispatch leaves the bounded backlog for the next post.
            running = false;
        }
    }

    static string Clean(string code)
    {
        if (code.Length == 0) return "unknown";
        if (code.Length > 96) code = code[..96];
        foreach (char c in code)
            if (!char.IsAsciiLetterOrDigit(c) && c is not (':' or '-' or '_' or '.')) return "unknown";
        return code;
    }

    bool Due(string code, long now)
    {
        if (last.TryGetValue(code, out long at) && now - at < Interval) return false;
        if (last.Count >= 256) last.Clear();
        last[code] = now;
        return true;
    }

    static Kind Transition(string code)
    {
        if (code.StartsWith("pulse-failed:", StringComparison.Ordinal)) return Kind.PulseFailed;
        if (code.StartsWith("pulse-recovered:", StringComparison.Ordinal)) return Kind.PulseRecovered;
        if (code.StartsWith("watch-failed:", StringComparison.Ordinal)) return Kind.WatchFailed;
        if (code.StartsWith("watch-recovered:", StringComparison.Ordinal)) return Kind.WatchRecovered;
        return Kind.Notes;
    }

    // Move the updated sample to the end even if the clock went back or the count saturated.
    void Merge(DateTimeOffset at, string code, Kind kind)
    {
        long count = 1;
        for (int i = 0; i < overflow.Count; i++)
        {
            if (overflow[i].Kind != kind) continue;
            count = Math.Min(OverLimit, overflow[i].Count + 1);
            overflow.RemoveAt(i);
            break;
        }
        overflow.Add(new(at, kind == Kind.Notes ? "" : code, kind, count));
    }

    bool Take(out Entry entry)
    {
        lock (gate)
        {
            if (fifo.TryDequeue(out entry)) return true;
            if (overflow.Count > 0)
            {
                entry = overflow[0];
                overflow.RemoveAt(0);
                return true;
            }
            // Release ownership in the same lock as the empty check.
            running = false;
            return false;
        }
    }

    static string Count(long value) => value == OverLimit
        ? int.MaxValue.ToString(CultureInfo.InvariantCulture) + "-plus" : value.ToString(CultureInfo.InvariantCulture);

    void Drain()
    {
        while (Take(out var entry))
        {
            try
            {
                var stamp = entry.At.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
                // The total includes the retained sample.
                var text = entry.Kind switch
                {
                    Kind.Raw => entry.Code,
                    Kind.Notes => $"log-overflow:notes:total-{Count(entry.Count)}",
                    _ => $"log-overflow:total-{Count(entry.Count)}:last:{entry.Code}"
                };
                var warning = unconfirmed == 0 ? "" : $"{stamp} log-previous-unconfirmed:total-{Count(unconfirmed)}{Environment.NewLine}";
                append($"{warning}{stamp} {text}{Environment.NewLine}");
                unconfirmed = 0;
            }
            catch (Exception)
            {
                // The append may have reached disk. Never replay it.
                unconfirmed = Math.Min(OverLimit, unconfirmed + entry.Count);
            }
        }
    }
}
