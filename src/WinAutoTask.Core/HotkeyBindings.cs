namespace WinAutoTask.Core;

// Links each Windows hotkey registration to the exact schedule revision it was made for.
// A registration ID is not reused while an old key message could still be queued, so a late message
// for a changed schedule finds no entry and is dropped. Not thread-safe. Use it from one UI thread.
public sealed class HotkeyBindings(Func<int, uint, uint, bool> register, Action<int> unregister)
{
    // Applications may use IDs up to 0xBFFF. Failed registrations are tried again after 5 seconds,
    // then at doubled intervals of up to 5 minutes, for as long as the schedule stays unchanged.
    public const int LastId = 0xBFFF, FirstRetryMs = 5000, MaxRetryMs = 300000;
    const uint NoRepeat = 0x4000;
    readonly Dictionary<int, Schedule> active = [];
    readonly List<Schedule> failed = [];
    readonly HashSet<HotkeyPress> pressed = [];
    Schedule[] wanted = [];
    int lastId;
    long retryAt, retryDelay;
    bool invalid;
    public bool Incomplete => invalid || failed.Count > 0;
    public HotkeyPress[] Pressed => pressed.ToArray();
    public void Update(Schedule[] rules, long now)
    {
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
            pressed.Remove(new(rule.Id, rule.Revision));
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
    public void Press(int id)
    {
        if (active.TryGetValue(id, out var rule)) pressed.Add(new(rule.Id, rule.Revision));
    }
    public void Sent(HotkeyPress[] presses) => pressed.ExceptWith(presses);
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
