using WinAutoTask.Core;
using Xunit;

namespace WinAutoTask.Tests;

public sealed class DisplayDelaySnapshotTests
{
    static readonly TimeZoneInfo Zone = TimeZoneInfo.Utc;
    static readonly DateOnly Day = new(2027, 1, 1); // Friday
    static readonly DateTimeOffset Due = new(2027, 1, 1, 9, 0, 0, TimeSpan.Zero);
    static Schedule Off() => new() { Enabled = true, Start = Day, Days = 16, Time = new(9, 0), Action = ActionKind.MonitorOff };
    static Snapshot View(params Schedule[] rules) => new(new State { Paused = false, Rules = rules },
        Due.AddHours(-1), Due.AddSeconds(-1), true, true, true, [], [], "", 0, null);

    [Fact]
    public void ClaimedFridayIsAbsentFromHomeAndQuickSkipTargetsTheNextFriday()
    {
        var off = Off();
        var view = View(off) with { ClaimedSlots = [new(off.Id, [Day.DayNumber])] };
        Assert.Empty(DisplayDelay.Today(view, Zone));
        var delay = DisplayDelay.Create(view, Due.AddHours(1), Zone);
        Assert.Equal(0, delay.Changed);
        Assert.Equal(Due.AddDays(7), delay.Following?.Due);
        Assert.Equal(Due.AddDays(7), SkipPlan.Next(view, off, Zone)?.Due);
        var plan = SkipPlan.Create(view, off.Id, Zone);
        Assert.Equal(Due.AddDays(7), Assert.Single(plan.Rules).SkipUntil);
        var preview = plan.Preview(view, Zone);
        Assert.Equal(Due.AddDays(7), Assert.Single(preview.First).Due);
        Assert.Equal(Due.AddDays(14), preview.Next?.Due);
        Assert.Equal(1, preview.Runs);
        Assert.Equal(0, SkipPlan.Create(view, off.Id, Zone, Due).Changed);
    }

    [Fact]
    public void StartupSkipsEarlierRunsButIncludesItsExactBoundaryForHomeAndGroupSkip()
    {
        var early = Off();
        var boundary = Off() with { Time = new(9, 0, 29) };
        var on = Off() with { Time = boundary.Time, Action = ActionKind.MonitorOn };
        var view = View(early, boundary, on);
        view = view with { Started = view.Now, Data = view.Data with { Settings = new(StartWait: 30) } };
        var ready = view.Started.AddSeconds(30);
        Assert.Equal(boundary, Assert.Single(DisplayDelay.Today(view, Zone)).Rule);
        Assert.Empty(DisplayDelay.Today(view with { Data = view.Data with { Rules = [early] } }, Zone));
        Assert.Equal(0, DisplayDelay.Create(view, ready.AddTicks(-1), Zone).Changed);
        var delay = DisplayDelay.Create(view, ready, Zone);
        Assert.Equal(ready, Assert.Single(delay.Skipped).Due);
        Assert.Equal(Due.AddDays(7), delay.Following?.Due);
        var group = SkipPlan.Create(view, early.Id, Zone, ready, allDisplayOff: true);
        Assert.Equal(boundary, Assert.Single(group.Skipped).Rule);
        Assert.Same(early, group.Rules[0]);
        Assert.Same(on, group.Rules[2]);
        var quick = SkipPlan.Create(view, early.Id, Zone);
        Assert.Equal(Due.AddDays(7), Assert.Single(quick.Preview(view, Zone).First).Due);
    }

    [Fact]
    public void ClaimedOnceAndIncompleteCalendarsDoNotHideAnAvailableDisplayOff()
    {
        var once = Off() with { Trigger = Trigger.Once };
        var unknown = Off();
        var later = Off() with { Time = new(9, 5) };
        var view = View(once, unknown, later) with
        {
            ClaimedSlots = [new(once.Id, [Day.DayNumber]), new(unknown.Id, [], Incomplete: true)]
        };
        Assert.Equal(later, Assert.Single(DisplayDelay.Today(view, Zone)).Rule);
        Assert.Equal(later, Assert.Single(DisplayDelay.Create(view, Due.AddHours(1), Zone).Skipped).Rule);
        Assert.Equal(later, Assert.Single(SkipPlan.Create(view, unknown.Id, Zone, Due.AddHours(1), true).Skipped).Rule);
        foreach (var rule in new[] { once, unknown })
        {
            Assert.Null(SkipPlan.Next(view, rule, Zone));
            Assert.Equal(0, SkipPlan.Create(view, rule.Id, Zone).Changed);
        }
    }

    [Fact]
    public void HomeIncludesOnlyTheApprovedScreenForSimultaneousRuns()
    {
        const string approved = "0000000000000002";
        var first = Off() with { Display = "0000000000000001" };
        var second = Off() with { Display = approved };
        var view = View(first, second);
        view = view with { Demo = false, Data = view.Data with { VerifiedDisplays = [DisplayTargets.Approval(approved)] } };
        Assert.Equal(second, Assert.Single(DisplayDelay.Today(view, Zone)).Rule);
        var delay = DisplayDelay.Create(view, Due, Zone);
        Assert.Same(first, delay.Rules[0]);
        Assert.Equal(second, Assert.Single(delay.Skipped).Rule);
        Assert.Equal(second.Id, delay.Following?.Rule.Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RangePreviewCountsOnlyAvailableRunsAndDoesNotDeductExcludedDatesTwice(bool timeChanged)
    {
        var off = Off() with { Days = 127, Dates = "2027-01-04" };
        int d = Day.DayNumber;
        int[] days = [d, d + 2, d + 3, d + 7];
        var claim = timeChanged
            ? new CalendarClaims(off.Id, [d + 4], Time: new(9, 1))
                { Other = [.. days.Select(day => CalendarClaims.Slot(day, off.Time))] }
            : new CalendarClaims(off.Id, days);
        var view = View(off) with { ClaimedSlots = [claim] };
        var end = Due.AddDays(6);
        var plan = SkipPlan.Create(view, off.Id, Zone, end);
        var preview = plan.Preview(view, Zone, end);
        Assert.Equal(4, preview.Runs);
        Assert.Equal([2, 5, 6, 7], preview.First.Select(o => o.Due.Day).ToArray());
        Assert.Equal(Due.AddDays(8), preview.Next?.Due);
    }

    [Fact]
    public void HomeDoesNotRetargetRemainingRunsWhenTheFirstExpiresOrBecomesClaimed()
    {
        var off = Off();
        var shown = View(off, Off() with { Time = new(9, 5) });
        var end = Due.AddHours(1);
        var current = shown with { Now = Due.AddTicks(-1) };
        Assert.Equal(Due, DisplayDelay.Confirm(shown, current, Zone, end)?.Until);
        Assert.Null(DisplayDelay.Confirm(shown, shown with { Now = Due }, Zone, end));
        Assert.Null(DisplayDelay.Confirm(shown, current with { ClaimedSlots = [new(off.Id, [Day.DayNumber])] }, Zone, end));
        Assert.Null(DisplayDelay.Confirm(shown, current with { Started = current.Now }, Zone, end));
        Assert.Null(DisplayDelay.Confirm(shown, current with { Data = current.Data with { Version = 1 } }, Zone, end));
    }

    [Fact]
    public void CancellationDeadlineIsTheFirstRestoredRunOrTheOldExpiry()
    {
        var end = Due.AddHours(1);
        var off = Off() with { Revision = 2, SkipUntil = end, Delay = new(end, 2) };
        var other = Off() with { SkipUntil = end.AddMinutes(30) };
        var view = View(off, other);
        var cancel = DisplayDelay.Confirm(view, view, Zone, null, [])!;
        Assert.Equal(Due, cancel.Until);
        Assert.Null(cancel.Rules![0].SkipUntil);
        Assert.Same(other, cancel.Rules[1]);
        Assert.Null(DisplayDelay.Confirm(view, view with { Now = Due }, Zone, null, []));
        var claimed = view with { ClaimedSlots = [new(off.Id, [Day.DayNumber])] };
        Assert.Null(DisplayDelay.Confirm(view, claimed, Zone, null, []));
        Assert.Equal(end, DisplayDelay.Confirm(claimed, claimed, Zone, null, [])?.Until);
        Assert.Null(DisplayDelay.Confirm(claimed, claimed with { Now = end }, Zone, null, []));
    }
}
