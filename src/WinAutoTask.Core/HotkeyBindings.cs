namespace WinAutoTask.Core;

// Boot milliseconds include sleep. Awake milliseconds do not. Allow for
// sampling jitter while detecting a missed power notification between pulses.
public readonly record struct HotkeyClock(long Uptime, long Awake)
{
    public bool CrossedWake(HotkeyClock before) => Uptime < before.Uptime || Awake < before.Awake ||
        Uptime - before.Uptime - (Awake - before.Awake) > 250;
    public bool Fresh(long at) => at >= 0 && at <= Uptime && Uptime - at < HotkeyBindings.MaxPressAgeMs;
}

// Links each Windows hotkey registration to the exact schedule revision it was made for.
// A registration ID is not reused while an old key message could still be queued, so a late message
// for a changed schedule finds no entry and is dropped. Not thread-safe. Use it from one UI thread.
public sealed class HotkeyBindings(Func<int, uint, uint, bool> register, Action<int> unregister)
{
    // Applications may use IDs up to 0xBFFF. Failed registrations are tried again after 5 seconds,
    // then at doubled intervals of up to 5 minutes, for as long as the schedule stays unchanged.
    public const int LastId = 0xBFFF, FirstRetryMs = 5000, MaxRetryMs = 300000;
    // Allow a busy pulse and its early connection retry. Times are boot milliseconds, including sleep.
    public const int MaxPressAgeMs = 4000;
    const uint NoRepeat = 0x4000;
    readonly Dictionary<int, Schedule> active = [];
    readonly List<Schedule> failed = [];
    Dictionary<HotkeyPress, long> pressed = [], inFlight = [];
    Schedule[] wanted = [];
    int lastId;
    long retryAt, retryDelay, sampled, discardThrough = -1;
    HotkeyClock? lastClock;
    int generation;
    bool invalid;
    public bool Incomplete => invalid || failed.Count > 0;
    public HotkeyPress[] Pressed => [.. pressed.Keys];
    public void Update(Schedule[] rules, long now)
    {
        Expire(now);
        if (wanted.SequenceEqual(rules))
        {
            if (failed.Count == 0 || now < retryAt) return;
            failed.RemoveAll(Register);
            retryDelay = Math.Min(retryDelay * 2, MaxRetryMs);
            retryAt = now + retryDelay;
            return;
        }
        // Release every changed key first so that two schedules can swap their keys.
        var next = rules.ToHashSet();
        foreach (var (id, rule) in active.ToArray())
        {
            if (next.Contains(rule)) continue;
            unregister(id);
            active.Remove(id);
            var key = new HotkeyPress(rule.Id, rule.Revision);
            pressed.Remove(key);
            inFlight.Remove(key);
        }
        var kept = active.Values.ToHashSet();
        failed.Clear();
        invalid = false;
        wanted = [.. rules];
        foreach (var rule in rules)
        {
            if (kept.Contains(rule)) continue;
            if (!InputKeys.Valid(InputKeys.Chord(rule.Hotkey))) invalid = true;
            else if (!Register(rule)) failed.Add(rule);
        }
        retryDelay = FirstRetryMs;
        retryAt = now + retryDelay;
    }
    // Callers using a sampled clock can press at the most recent update.
    public void Press(int id) => Press(id, sampled, unchecked((uint)sampled));
    public Schedule? Press(int id, long now, uint messageTime)
    {
        // WM_HOTKEY itself can wait in the message queue. Its timestamp wraps every 49.7 days.
        long age = Planner.IdleDelta(unchecked((uint)now), messageTime);
        long at = now - age;
        if (age >= MaxPressAgeMs || at <= discardThrough || !active.TryGetValue(id, out var rule)) return null;
        var key = new HotkeyPress(rule.Id, rule.Revision);
        // A later WM_HOTKEY may have reached the head of the Windows queue first.
        pressed[key] = Math.Max(at, pressed.GetValueOrDefault(key));
        return rule;
    }
    public void Sent(HotkeyPress[] presses)
    {
        foreach (var key in presses) pressed.Remove(key);
    }
    public void Discard(long now)
    {
        Interlocked.Increment(ref generation);
        discardThrough = now;
        pressed.Clear();
        inFlight.Clear();
    }
    public void Observe(HotkeyClock now)
    {
        if (lastClock is { } before && now.CrossedWake(before)) Discard(now.Uptime);
        lastClock = now;
    }
    void Expire(long now)
    {
        sampled = now;
        foreach (var (key, at) in pressed)
            if (now < at || now - at >= MaxPressAgeMs) pressed.Remove(key);
    }
    // One pulse at a time. A second press of the same key during the call belongs to the next pulse.
    public HotkeyPress[] Take(long now, bool locked, bool includeTime = true)
    {
        if (locked) Discard(now);
        Expire(now);
        inFlight.Clear();
        if (pressed.Count == 0) return [];
        (pressed, inFlight) = (inFlight, pressed);
        var batch = new HotkeyPress[inFlight.Count];
        int i = 0;
        foreach (var (key, at) in inFlight)
            batch[i++] = includeTime ? key with { PressedAtTick = at } : key;
        return batch;
    }
    // Take leaves the original timestamps here even for a legacy service.
    // A reply must correspond to this batch, never a newer queued press.
    public Delivery? Collect(Schedule rule, HotkeyClock now)
    {
        Observe(now);
        if (!inFlight.Remove(new(rule.Id, rule.Revision), out long at) || !now.Fresh(at)) return null;
        return new(this, generation, at, now);
    }
    // Only this immutable check crosses to the worker. An invalidation can
    // arrive while the command is still waiting for a thread pool slot.
    public sealed class Delivery
    {
        readonly HotkeyBindings owner;
        readonly int generation;
        readonly long at;
        readonly HotkeyClock collected;
        internal Delivery(HotkeyBindings owner, int generation, long at, HotkeyClock collected) =>
            (this.owner, this.generation, this.at, this.collected) = (owner, generation, at, collected);
        public bool Current(HotkeyClock now) => now.Fresh(at) && !now.CrossedWake(collected) &&
            Volatile.Read(ref owner.generation) == generation;
    }
    // Only a confirmed failure before writing may retry. Keep original times and prefer a newer duplicate.
    public void RetryUndelivered()
    {
        foreach (var (key, at) in pressed) inFlight[key] = Math.Max(at, inFlight.GetValueOrDefault(key));
        pressed.Clear();
        (pressed, inFlight) = (inFlight, pressed);
    }
    bool Register(Schedule rule)
    {
        var keys = InputKeys.Chord(rule.Hotkey);
        uint modifiers = NoRepeat;
        foreach (int key in keys) modifiers |= key switch { 18 => 1u, 17 => 2u, 16 => 4u, 91 => 8u, _ => 0u };
        do lastId = lastId % LastId + 1; while (active.ContainsKey(lastId));
        if (!register(lastId, modifiers, (uint)keys[^1])) return false;
        active.Add(lastId, rule);
        return true;
    }
}
