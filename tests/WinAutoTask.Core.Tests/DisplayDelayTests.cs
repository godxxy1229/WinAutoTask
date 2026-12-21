using WinAutoTask.Core;
using Xunit;

namespace WinAutoTask.Tests;

public sealed class DisplayDelayTests
{
    static readonly TimeZoneInfo Zone = TimeZoneInfo.Utc;
    // Monday 2027-01-11 20:00 UTC.
    static readonly DateTimeOffset Now = new(2027, 1, 11, 20, 0, 0, TimeSpan.Zero);
    static readonly DateOnly Today = DateOnly.FromDateTime(Now.DateTime);
    static DateTimeOffset At(int hour, int minute, int day = 0) => new DateTimeOffset(Today.AddDays(day).ToDateTime(new TimeOnly(hour, minute)), TimeSpan.Zero);

    static Schedule Rule(string name, int hour, int minute, ActionKind action = ActionKind.MonitorOff, bool enabled = true) => new()
    {
        Name = name, Enabled = enabled, Start = Today, Time = new(hour, minute), Action = action,
        Value = action == ActionKind.Notice ? "Note" : ""
    };
    static State Running(params Schedule[] rules) => new() { Paused = false, Rules = rules };

    [Fact]
    public void WorkingLateSkipsOnlyDisplayOffRunsBeforeTheEndTime()
    {
        var off21 = Rule("Off 21:00", 21, 0);
        var off2125 = Rule("Off 21:25", 21, 25);
        var on = Rule("On 21:10", 21, 10, ActionKind.MonitorOn);
        var notice = Rule("Notice 21:30", 21, 30, ActionKind.Notice);
        var later = Rule("Off 22:30", 22, 30);
        var off = Rule("Off but disabled", 21, 5, enabled: false);
        var hotkey = new Schedule { Name = "Hotkey", Enabled = true, Trigger = Trigger.Hotkey, Hotkey = "Ctrl.Alt.M", Action = ActionKind.MonitorOff };
        var state = Running(off21, on, off2125, notice, later, off, hotkey);

        var plan = DisplayDelay.Create(state, Now, At(22, 0), Zone);

        Assert.Equal(2, plan.Changed);
        Assert.Equal(new[] { At(21, 0), At(21, 25) }, plan.Times);
        Assert.Equal(state.Rules.Length, plan.Rules.Length);
        Assert.Equal(At(22, 0), plan.Rules[0].SkipUntil);
        Assert.Equal(At(22, 0), plan.Rules[2].SkipUntil);
        foreach (int i in new[] { 1, 3, 4, 5, 6 }) Assert.Same(state.Rules[i], plan.Rules[i]);
        Assert.Equal(later.Id, plan.Following!.Value.Rule.Id);
        Assert.Equal(At(22, 30), plan.Following!.Value.Due);
        Assert.Null(Validation.All(plan.Rules, state.Settings));
        // The same save as a list skip. Its deadline is the first skipped run.
        Assert.Equal(At(21, 0), plan.AsSkip().Skipped[0].Due);
    }

    [Fact]
    public void EndTimeAfterMidnightBelongsToTheNextDay()
    {
        var now = At(23, 30);
        var late = Rule("Off 23:45", 23, 45);
        var night = Rule("Off 00:30", 0, 30);
        var state = Running(late, night);

        Assert.Equal(At(1, 0, 1), DisplayDelay.EndAt(new(1, 0), now, Zone));
        Assert.Equal(At(23, 0, 1), DisplayDelay.EndAt(new(23, 0), now, Zone));
        Assert.Equal(At(23, 30, 1), DisplayDelay.EndAt(new(23, 30), now, Zone));
        var plan = DisplayDelay.Create(state, now, At(1, 0, 1), Zone);
        Assert.Equal(new[] { At(23, 45), At(0, 30, 1) }, plan.Times);
        Assert.Equal(At(23, 45, 1), plan.Following!.Value.Due);
    }

    [Fact]
    public void RunsAtTheSameTimeCountOnceAndEachScheduleIsSkipped()
    {
        var state = Running(Rule("A", 21, 0), Rule("B", 21, 0));
        var plan = DisplayDelay.Create(state, Now, At(21, 30), Zone);
        Assert.Equal(2, plan.Changed);
        Assert.Single(plan.Times);
        Assert.Equal(2, plan.Skipped.Length);
    }

    [Fact]
    public void ExistingExceptionsAndLongerSkipsStayAsTheyAre()
    {
        var excluded = Rule("Holiday today", 21, 0) with { Dates = Today.ToString("yyyy-MM-dd") };
        var longer = Rule("Skipped until tomorrow", 21, 15) with { SkipUntil = At(9, 0, 1) };
        var listed = Rule("Only another day", 21, 20) with { OnlyDates = true, Dates = Today.AddDays(2).ToString("yyyy-MM-dd") };
        var state = Running(excluded, longer, listed);

        var plan = DisplayDelay.Create(state, Now, At(22, 0), Zone);

        Assert.Equal(0, plan.Changed);
        Assert.True(state.Rules.SequenceEqual(plan.Rules));
        Assert.Empty(DisplayDelay.Today(state, Now, Zone));
    }

    [Fact]
    public void CancelClearsOnlyRunningDisplayOffSkips()
    {
        var off = Rule("Off", 21, 0);
        var on = Rule("On", 21, 10, ActionKind.MonitorOn) with { SkipUntil = At(21, 10) };
        var state = Running(off, on);
        var delayed = state with { Rules = DisplayDelay.Create(state, Now, At(22, 0), Zone).Rules };

        Assert.Single(DisplayDelay.Active(delayed, Now));
        var cancel = DisplayDelay.Cancel(delayed, Now);
        Assert.Equal(1, cancel.Changed);
        Assert.Empty(cancel.Skipped);
        Assert.True(state.Rules.SequenceEqual(cancel.Rules));
        // A skip that already ended is not active and is left alone.
        Assert.Empty(DisplayDelay.Active(delayed, At(22, 1)));
    }

    [Fact]
    public void ShortcutHasNoTargetsWhenNothingIsLeftOrAutomationIsPaused()
    {
        var off = Rule("Off 21:00", 21, 0);
        var off2125 = Rule("Off 21:25", 21, 25);
        Assert.Empty(DisplayDelay.Today(Running(off), At(21, 1), Zone));
        Assert.Empty(DisplayDelay.Today(new State { Paused = true, Rules = [off] }, Now, Zone));
        var timed = new State { Paused = true, Until = At(21, 10), Rules = [off, off2125] };
        Assert.Equal(new[] { At(21, 25) }, DisplayDelay.Today(timed, Now, Zone).Select(o => o.Due));
        Assert.Equal(0, DisplayDelay.Create(new State { Paused = true, Rules = [off] }, Now, At(22, 0), Zone).Changed);
        Assert.Equal(0, DisplayDelay.Create(Running(off), Now, Now, Zone).Changed);
        Assert.Equal(0, DisplayDelay.Create(Running(off), Now, Now.AddDays(1).AddMinutes(1), Zone).Changed);
    }
}
