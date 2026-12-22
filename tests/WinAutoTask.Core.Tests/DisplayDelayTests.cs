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
    // What the service stores. A changed record gets the next revision and an unchanged one keeps its own.
    static State Saved(State before, Schedule[] rules)
    {
        var old = before.Rules.ToDictionary(r => r.Id);
        return before with
        {
            Version = before.Version + 1,
            Rules = rules.Select(r => r with { Revision = old.TryGetValue(r.Id, out var o) ? o == r ? o.Revision : o.Revision + 1 : 1 }).ToArray()
        };
    }
    static State Delayed(State state, DateTimeOffset now, DateTimeOffset through) => Saved(state, DisplayDelay.Create(state, now, through, Zone).Rules);
    static State Edit(State state, Guid id, Func<Schedule, Schedule> change) => Saved(state, state.Rules.Select(r => r.Id == id ? change(r) : r).ToArray());
    static Schedule Find(State state, Schedule rule) => state.Rules.Single(r => r.Id == rule.Id);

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
        var delayed = Delayed(state, Now, At(22, 0));

        Assert.Single(DisplayDelay.Active(delayed, Now));
        var cancel = DisplayDelay.Cancel(delayed, Now);
        Assert.Equal(1, cancel.Changed);
        Assert.Empty(cancel.Skipped);
        Assert.Equal(off with { Revision = 1 }, cancel.Rules[0]);
        Assert.Equal(on, cancel.Rules[1]);
        // A skip that already ended is not active and is left alone.
        Assert.Empty(DisplayDelay.Active(delayed, At(22, 1)));
        Assert.Equal(0, DisplayDelay.Cancel(delayed, At(22, 1)).Changed);
    }

    [Fact]
    public void CancelKeepsASkipThatWasSetSeparatelyBeforeTheDelay()
    {
        // The reported case. 21:00 is skipped on its own until 01:00 and only 21:25 is postponed from Home.
        var separate = Rule("Off 21:00", 21, 0) with { Revision = 4, SkipUntil = At(1, 0, 1) };
        var off = Rule("Off 21:25", 21, 25) with { Revision = 7 };
        var delayed = Delayed(Running(separate, off), Now, At(22, 0));
        Assert.Equal(separate, Find(delayed, separate));
        Assert.Equal(off.Id, Assert.Single(DisplayDelay.Active(delayed, Now)).Id);
        Assert.Equal(separate.Id, Assert.Single(DisplayDelay.Others(delayed, Now)).Id);

        var cancel = DisplayDelay.Cancel(delayed, Now);
        Assert.Equal(1, cancel.Changed);
        Assert.Equal(separate, cancel.Rules[0]);
        Assert.Null(cancel.Rules[1].SkipUntil);
        Assert.Null(cancel.Rules[1].Delay);
    }

    [Fact]
    public void CancelRestoresAShorterSkipThatTheDelayReplacedWhileItStillRuns()
    {
        var now = At(23, 0);
        var night = Rule("Off 01:00", 1, 0) with { SkipUntil = At(0, 30, 1) };
        var delayed = Delayed(Running(night), now, At(2, 0, 1));
        Assert.Equal(At(2, 0, 1), Find(delayed, night).SkipUntil);
        Assert.Equal(At(0, 30, 1), DisplayDelay.Cancel(delayed, At(23, 30)).Rules[0].SkipUntil);
        // The earlier skip ended meanwhile, so there is nothing left to restore.
        Assert.Null(DisplayDelay.Cancel(delayed, At(0, 45, 1)).Rules[0].SkipUntil);
        // Changing the end time keeps the first skip as the one to restore.
        var longer = Delayed(delayed, At(23, 10), At(3, 0, 1));
        Assert.Equal(At(3, 0, 1), Find(longer, night).SkipUntil);
        Assert.Equal(At(0, 30, 1), DisplayDelay.Cancel(longer, At(23, 30)).Rules[0].SkipUntil);
    }

    [Fact]
    public void AnyLaterEditTakesTheScheduleOutOfTheCancel()
    {
        var a = Rule("Off 21:00", 21, 0);
        var b = Rule("Off 21:25", 21, 25);
        var delayed = Delayed(Running(a, b), Now, At(22, 0));
        Assert.Equal(2, DisplayDelay.Active(delayed, Now).Length);
        var changes = new Func<Schedule, Schedule>[]
        {
            r => r with { Name = "Renamed" },
            r => r with { SkipUntil = At(23, 0) },
            r => r with { Time = new(21, 5) },
            r => r with { Dates = "2027-02-01" }
        };
        foreach (var change in changes)
        {
            var edited = Edit(delayed, a.Id, change);
            // Changed back. The values match again, but another operator has touched the schedule.
            if (Find(edited, a).Dates.Length > 0) edited = Edit(edited, a.Id, r => r with { Dates = "" });
            var cancel = DisplayDelay.Cancel(edited, Now);
            Assert.Equal(1, cancel.Changed);
            Assert.Equal(Find(edited, a), cancel.Rules.Single(r => r.Id == a.Id));
            Assert.Null(cancel.Rules.Single(r => r.Id == b.Id).SkipUntil);
        }
        var off = Edit(delayed, a.Id, r => r with { Enabled = false });
        Assert.Equal(b.Id, Assert.Single(DisplayDelay.Active(off, Now)).Id);
        // An edit of another schedule does not matter.
        Assert.Equal(2, DisplayDelay.Active(Saved(delayed, [.. delayed.Rules, Rule("New", 20, 30)]), Now).Length);
    }

    [Fact]
    public void ALaterManualSkipBelongsToTheScheduleAndSurvivesTheCancel()
    {
        var a = Rule("Off 21:00", 21, 0);
        var b = Rule("Off 21:25", 21, 25);
        var delayed = Delayed(Running(a, b), Now, At(22, 0));
        var manual = Saved(delayed, SkipPlan.Create(delayed, a.Id, Now, Zone).Rules);
        Assert.Equal(At(21, 0, 1), Find(manual, a).SkipUntil);
        Assert.Null(Find(manual, a).Delay);
        var cancel = DisplayDelay.Cancel(manual, Now);
        Assert.Equal(1, cancel.Changed);
        Assert.Equal(Find(manual, a), cancel.Rules[0]);
        // Clearing the skip of one schedule clears the mark too, and the rest can still be cancelled.
        var cleared = Saved(delayed, SkipPlan.Create(delayed, a.Id, Now, Zone, clear: true).Rules);
        Assert.Null(Find(cleared, a).SkipUntil);
        Assert.Null(Find(cleared, a).Delay);
        Assert.Equal(b.Id, Assert.Single(DisplayDelay.Active(cleared, Now)).Id);
    }

    [Fact]
    public void TheEndTimeOfARunningDelayCanBeExtendedShortenedOrRepeated()
    {
        var delayed = Delayed(Running(Rule("Off 21:00", 21, 0), Rule("Off 21:45", 21, 45), Rule("Off 22:30", 22, 30)), Now, At(22, 0));
        var longer = DisplayDelay.Create(delayed, Now, At(23, 0), Zone);
        Assert.Equal((3, 3), (longer.Changed, longer.Skipped.Length));
        Assert.All(longer.Rules, r => Assert.Equal(At(23, 0), r.SkipUntil));
        Assert.Equal(3, DisplayDelay.Active(Saved(delayed, longer.Rules), Now).Length);

        var shorter = DisplayDelay.Create(delayed, Now, At(21, 30), Zone);
        Assert.Equal(new[] { At(21, 0) }, shorter.Times);
        Assert.Null(shorter.Rules[1].SkipUntil);
        Assert.Equal(At(21, 45), shorter.Following!.Value.Due);

        var same = DisplayDelay.Create(delayed, Now, At(22, 0), Zone);
        Assert.Equal((0, 2), (same.Changed, same.Skipped.Length));
        Assert.True(delayed.Rules.SequenceEqual(same.Rules));
        // Nothing would be postponed until 20:30. That is a cancel and is not done silently.
        var none = DisplayDelay.Create(delayed, Now, At(20, 30), Zone);
        Assert.Equal((0, 0), (none.Changed, none.Skipped.Length));
        Assert.True(delayed.Rules.SequenceEqual(none.Rules));
    }

    [Fact]
    public void TodayEndsBeforeMidnightAndAChosenLaterEndIncludesIt()
    {
        var midnight = Rule("Off 00:00", 0, 0);
        var late = Rule("Off 23:59", 23, 59);
        Assert.Empty(DisplayDelay.Today(Running(midnight), Now, Zone));
        Assert.Equal(new[] { At(23, 59) }, DisplayDelay.Today(Running(midnight, late), Now, Zone).Select(o => o.Due));
        var plan = DisplayDelay.Create(Running(midnight, late), Now, At(1, 0, 1), Zone);
        Assert.Equal(new[] { At(23, 59), At(0, 0, 1) }, plan.Times);
        Assert.Equal(new[] { At(23, 59) }, DisplayDelay.Create(Running(midnight, late), Now, At(23, 59), Zone).Times);
    }

    [Fact]
    public void SkipsOfUnknownOriginAreCancelledOnlyWhenChosen()
    {
        // Saved by a version without marks, so no schedule says where its skip came from.
        var a = Rule("Off 21:00", 21, 0) with { SkipUntil = At(22, 0) };
        var b = Rule("Off 21:25", 21, 25) with { SkipUntil = At(22, 0) };
        var holiday = Rule("Off 21:30", 21, 30) with { SkipUntil = At(9, 0, 5) };
        var state = Running(a, b, holiday);
        Assert.Empty(DisplayDelay.Active(state, Now));
        Assert.Equal(3, DisplayDelay.Others(state, Now).Length);
        // A delay never lasted longer than 24 hours.
        Assert.Equal(new[] { a.Id, b.Id }, DisplayDelay.Unknown(state, Now).Select(r => r.Id));
        Assert.Equal(0, DisplayDelay.Cancel(state, Now).Changed);
        var plan = DisplayDelay.Cancel(state, Now, new[] { b.Id, Guid.NewGuid() });
        Assert.Equal(1, plan.Changed);
        Assert.Equal(a, plan.Rules[0]);
        Assert.Null(plan.Rules[1].SkipUntil);
        Assert.Equal(holiday, plan.Rules[2]);
    }

    [Fact]
    public void TheMarkSurvivesStorageAndIsAbsentFromOrdinaryAndPortableSchedules()
    {
        var off = Rule("Off 21:00", 21, 0);
        Assert.DoesNotContain("\"Delay\"", Json.Write(off));
        Assert.Null(Json.Read<Schedule>(Json.Write(off)).Delay);
        var delayed = Delayed(Running(off), Now, At(22, 0));
        var restarted = Json.Read<State>(Json.Write(delayed));
        Assert.Equal(delayed.Rules[0], restarted.Rules[0]);
        Assert.Single(DisplayDelay.Active(restarted, Now));
        var portable = ScheduleChanges.Portable(delayed.Rules[0]);
        Assert.Null(portable.SkipUntil);
        Assert.DoesNotContain("\"Delay\"", Json.Write(portable));
        // A file that still carries the state of another PC is read without it.
        var file = ScheduleChanges.FromJson(Json.Write(new Configuration(1, new(), delayed.Rules)));
        Assert.Null(Assert.Single(file.Rules).Delay);
        Assert.Null(Assert.Single(file.Rules).SkipUntil);
        // The same schedule is recognised while it is postponed, and matching the file keeps the delay.
        var preview = ScheduleChanges.Preview(delayed, file, true, ImportMode.Preserve, false, Now, Zone);
        Assert.Equal(ImportDisposition.Duplicate, Assert.Single(preview.Rows).Status);
        var match = ScheduleChanges.Preview(delayed with { Paused = true }, file, true, ImportMode.Preserve, false, Now, Zone, replace: true);
        Assert.Null(match.Error);
        Assert.Equal(0, match.Diff!.Changes);
    }

    [Fact]
    public void OnlyATemporarySkipCountsAsTheSameWork()
    {
        var off = Rule("Off 21:00", 21, 0) with { Revision = 2 };
        var delayed = Delayed(Running(off), Now, At(22, 0)).Rules[0];
        Assert.NotEqual(off, delayed);
        Assert.True(DisplayDelay.SameWork(off, delayed));
        var cancelled = DisplayDelay.Cancel(Running(delayed), Now).Rules[0];
        Assert.True(DisplayDelay.SameWork(delayed, cancelled with { Revision = 4 }));
        Assert.False(DisplayDelay.SameWork(off, delayed with { Time = new(21, 1) }));
        Assert.False(DisplayDelay.SameWork(off, delayed with { Enabled = false }));
        Assert.False(DisplayDelay.SameWork(off, delayed with { Display = "0123456789ABCDEF" }));
    }

    [Fact]
    public void UndoKeepsAValidDelayCancellableAndDropsAnOutdatedMark()
    {
        var off = Rule("Off 21:00", 21, 0);
        var delayed = Delayed(Running(off), Now, At(22, 0));
        var mine = delayed.Rules[0];
        var disabled = Edit(delayed, off.Id, r => r with { Enabled = false });
        var undone = Saved(disabled, [DisplayDelay.Revert(mine, disabled.Rules[0])]);
        Assert.Single(DisplayDelay.Active(undone, Now));
        // Deleted and put back. The service starts again at revision 1.
        var restored = Saved(delayed with { Rules = [] }, [DisplayDelay.Revert(mine, null)]);
        Assert.Equal(1, restored.Rules[0].Revision);
        Assert.Single(DisplayDelay.Active(restored, Now));
        var outdated = mine with { Revision = 6 };
        Assert.Null(DisplayDelay.Revert(outdated, null).Delay);
        Assert.Same(outdated, DisplayDelay.Revert(outdated, outdated));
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
