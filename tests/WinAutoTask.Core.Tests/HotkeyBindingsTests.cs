using WinAutoTask.Core;
using Xunit;

namespace WinAutoTask.Tests;

public sealed class HotkeyBindingsTests
{
    // Stands in for RegisterHotKey. One key combination has one owner, and other programs can hold some of them.
    sealed class Keyboard
    {
        public readonly Dictionary<int, (uint Modifiers, uint Key)> Held = [];
        public readonly HashSet<uint> Taken = [];
        public readonly List<uint> Attempts = [];
        public readonly HotkeyBindings Bindings;
        public Keyboard() => Bindings = new((id, modifiers, key) =>
        {
            Attempts.Add(key);
            return !Taken.Contains(key) && !Held.ContainsValue((modifiers, key)) && Held.TryAdd(id, (modifiers, key));
        }, id => Held.Remove(id));
        public int Id(uint key) => Held.Single(h => h.Value.Key == key).Key;
    }
    const uint F8 = 119, F9 = 120, F10 = 121;
    static Schedule Rule(string keys, int revision = 1) => new()
    {
        Name = keys, Enabled = true, Trigger = Trigger.Hotkey, Hotkey = keys, Action = ActionKind.MonitorOn,
        Start = new(2027, 1, 1), Revision = revision
    };

    [Fact]
    public void LateMessageForAChangedKeyIsDroppedAndUnrelatedKeysStayRegistered()
    {
        var board = new Keyboard();
        var first = Rule("Ctrl.Alt.F8");
        var other = Rule("Ctrl.Alt.F10");
        board.Bindings.Update([first, other], 0);
        int late = board.Id(F8), unrelated = board.Id(F10);
        Assert.Equal((0x4003u, F8), board.Held[late]);
        board.Bindings.Press(late);
        board.Bindings.Press(unrelated);
        board.Bindings.Update([first with { Hotkey = "Ctrl.Alt.F9", Action = ActionKind.MonitorOff, Revision = 2 }, other], 1000);
        // A press recorded before the edit is discarded. The press for the unchanged schedule is still sent.
        Assert.Equal(new HotkeyPress(other.Id, 1), Assert.Single(board.Bindings.Pressed));
        Assert.Equal(unrelated, board.Id(F10));
        Assert.Equal([F8, F10, F9], board.Attempts);
        // Windows delivers this message after the edit, but it was queued before it.
        board.Bindings.Press(late);
        Assert.Single(board.Bindings.Pressed);
        board.Bindings.Press(board.Id(F9));
        Assert.Contains(new HotkeyPress(first.Id, 2), board.Bindings.Pressed);
    }
    [Fact]
    public void SameKeysWithANewTargetUseTheNewRevisionOnly()
    {
        var board = new Keyboard();
        var rule = Rule("Ctrl.Alt.F8", 3);
        board.Bindings.Update([rule], 0);
        int late = board.Id(F8);
        board.Bindings.Press(late);
        board.Bindings.Update([rule with { Display = "0123456789ABCDEF", Revision = 4 }], 1000);
        board.Bindings.Press(late);
        Assert.Empty(board.Bindings.Pressed);
        Assert.False(board.Bindings.Incomplete);
        board.Bindings.Press(Assert.Single(board.Held).Key);
        Assert.Equal(new HotkeyPress(rule.Id, 4), Assert.Single(board.Bindings.Pressed));
    }
    [Fact]
    public void SchedulesCanSwapKeysInOneUpdate()
    {
        var board = new Keyboard();
        var a = Rule("Ctrl.Alt.F8");
        var b = Rule("Ctrl.Alt.F9");
        board.Bindings.Update([a, b], 0);
        board.Bindings.Update([a with { Hotkey = b.Hotkey, Revision = 2 }, b with { Hotkey = a.Hotkey, Revision = 2 }], 1000);
        Assert.False(board.Bindings.Incomplete);
        Assert.Equal(2, board.Held.Count);
        board.Bindings.Press(board.Id(F8));
        Assert.Equal(new HotkeyPress(b.Id, 2), Assert.Single(board.Bindings.Pressed));
    }
    [Fact]
    public void OnlyTheFailedKeyIsRetriedAtGrowingIntervals()
    {
        var board = new Keyboard();
        board.Taken.Add(F9);
        Schedule[] rules = [Rule("Ctrl.Alt.F8"), Rule("Ctrl.Alt.F9")];
        var retries = new List<long>();
        for (long now = 0; now <= 1300000; now += 500)
        {
            int before = board.Attempts.Count;
            board.Bindings.Update(rules, now);
            if (now > 0 && board.Attempts.Count > before) retries.Add(now / 1000);
        }
        long[] expected = [5, 15, 35, 75, 155, 315, 615, 915, 1215];
        Assert.Equal(expected, retries);
        Assert.Equal(1, board.Attempts.Count(key => key == F8));
        Assert.True(board.Bindings.Incomplete);
        int working = board.Id(F8);
        board.Taken.Clear();
        board.Bindings.Update(rules, 1515000);
        Assert.False(board.Bindings.Incomplete);
        Assert.Equal(working, board.Id(F8));
        int attempts = board.Attempts.Count;
        board.Bindings.Update(rules, 9999000);
        Assert.Equal(attempts, board.Attempts.Count);
        board.Bindings.Press(board.Id(F9));
        Assert.Equal(new HotkeyPress(rules[1].Id, 1), Assert.Single(board.Bindings.Pressed));
    }
    [Fact]
    public void UnreadableKeysAreReportedWithoutRetry()
    {
        var board = new Keyboard();
        Schedule[] rules = [Rule("Ctrl.NoSuchKey")];
        board.Bindings.Update(rules, 0);
        board.Bindings.Update(rules, 600000);
        Assert.True(board.Bindings.Incomplete);
        Assert.Empty(board.Attempts);
        board.Bindings.Update([], 600500);
        Assert.False(board.Bindings.Incomplete);
    }
    [Fact]
    public void ReleasingAllKeysDiscardsPressesAndLateMessages()
    {
        var board = new Keyboard();
        var rule = Rule("Ctrl.Alt.F8");
        board.Bindings.Update([rule], 0);
        int late = board.Id(F8);
        board.Bindings.Press(late);
        // The tray does this while locked, paused or disconnected.
        board.Bindings.Update([], 500);
        Assert.Empty(board.Held);
        Assert.Empty(board.Bindings.Pressed);
        board.Bindings.Update([rule], 1000);
        board.Bindings.Press(late);
        Assert.Empty(board.Bindings.Pressed);
        board.Bindings.Press(board.Id(F8));
        var sent = board.Bindings.Pressed;
        Assert.Single(sent);
        board.Bindings.Sent(sent);
        Assert.Empty(board.Bindings.Pressed);
    }
    [Fact]
    public void RegistrationIdsStayInRangeAndNeverTakeAnActiveId()
    {
        var board = new Keyboard();
        var kept = Rule("Ctrl.Alt.F10");
        var changing = Rule("Ctrl.Alt.F8");
        board.Bindings.Update([kept], 0);
        int id = board.Id(F10);
        for (int revision = 1; revision <= HotkeyBindings.LastId + 5; revision++)
        {
            board.Bindings.Update([kept, changing with { Revision = revision }], revision);
            Assert.InRange(board.Id(F8), 1, HotkeyBindings.LastId);
        }
        Assert.Equal(id, board.Id(F10));
        Assert.False(board.Bindings.Incomplete);
    }
}
