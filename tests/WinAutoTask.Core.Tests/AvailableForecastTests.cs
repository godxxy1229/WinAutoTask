using WinAutoTask.Core;
using Xunit;

namespace WinAutoTask.Tests;

public sealed class AvailableForecastTests
{
    static readonly DateTimeOffset Now = new(2027, 1, 1, 8, 0, 0, TimeSpan.Zero);
    static readonly DateOnly Day = new(2027, 1, 1);

    static Snapshot View(params Schedule[] rules) =>
        new(new State { Rules = rules, Paused = true }, Now.AddMinutes(-5), Now, true, true, true, [], [], "", 0, null);

    [Fact]
    public void NextWarningCanExpireBeforeTheFirstOccurrence()
    {
        var display = new Schedule { Enabled = true, Start = Day, Time = new(8, 6), Action = ActionKind.MonitorOn };
        var power = display with { Id = Guid.NewGuid(), Time = new(8, 11), Action = ActionKind.Shutdown };
        var view = View(display, power);
        var preview = ResumePreview.Of(view, TimeZoneInfo.Utc);
        Assert.Empty(preview.Power);
        Assert.Equal(display.Id, preview.First!.Value.Rule.Id);
        Assert.Equal(Now.AddMinutes(1), preview.ValidUntil);
        Assert.Equal(preview.ValidUntil, ResumePreview.Create(view.Data.Rules, Now, TimeZoneInfo.Utc).ValidUntil);
        var updated = ResumePreview.Of(view with { Now = Now.AddMinutes(1) }, TimeZoneInfo.Utc);
        Assert.False(preview.Same(updated));
        Assert.Equal(power.Id, Assert.Single(updated.Power).Rule.Id);
        Assert.Equal(Now.AddMinutes(6), updated.ValidUntil);
        var seen = view with { ClaimedSlots = [new(power.Id, [Day.DayNumber])] };
        Assert.Equal(Now.AddMinutes(6), ResumePreview.Of(seen, TimeZoneInfo.Utc).ValidUntil);
    }

    [Fact]
    public void AnEditedTimeChecksBothPastAndCurrentClockLabels()
    {
        var current = new Schedule { Enabled = true, Start = Day, Time = new(9, 2), Action = ActionKind.MonitorOn };
        var former = current with { Time = new(9, 1) };
        var unseen = current with { Time = new(9, 3) };
        var view = View(current) with
        {
            ClaimedSlots = [new(current.Id, [Day.DayNumber], Time: current.Time)
                { Other = [CalendarClaims.Slot(Day.DayNumber, former.Time)] }]
        };
        DateTimeOffset Next(Schedule s) => Planner.Available(view, s, Now, TimeZoneInfo.Utc).Single().Due;
        Assert.Equal(Now.AddDays(1).AddMinutes(62), Next(current));
        Assert.Equal(Now.AddDays(1).AddMinutes(61), Next(former));
        Assert.Equal(Now.AddMinutes(63), Next(unseen));
        var incomplete = view with { ClaimedSlots = [new(current.Id, [], true)] };
        Assert.True(Planner.Incomplete(incomplete, unseen));
        Assert.Empty(Planner.Available(incomplete, former, Now, TimeZoneInfo.Utc));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(128)]
    public void OrderedDisplaySweepMatchesIndependentLookups(int listed)
    {
        // Intentionally interleave targets and visit OFF rows in non-chronological order.
        var list = string.Join(",", Enumerable.Range(1 - listed, listed)
            .Select(i => Day.AddDays(i).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)));
        string?[] panels = [null, "0123456789ABCDEF", "80123456789ABCDE", "A0123456789ABCDE"];
        var rules = Enumerable.Range(0, 256).Select(i => new Schedule
        {
            Name = i.ToString(), Start = Day.AddDays(-127), Time = new TimeOnly(8, 1).AddMinutes(i * 137 % 710),
            Display = panels[i / 2 % panels.Length], Action = i % 2 == 0 ? ActionKind.MonitorOff : ActionKind.MonitorOn,
            Trigger = i % 17 == 1 ? Trigger.Hotkey : i % 23 == 2 ? Trigger.Idle : i % 19 == 1 ? Trigger.AfterBoot : Trigger.Weekly,
            Enabled = i % 5 != 1 && i % 8 != 7, Days = i % 11 == 2 ? 16 : 127,
            OnlyDates = listed > 0 && i % 2 != 0, Dates = i % 2 != 0 ? list : "",
            SkipUntil = i % 13 == 1 ? Now.AddDays(1) : null
        }).ToArray();
        var claims = rules.Where((r, i) => i % 9 == 0 && r.Calendar)
            .Select(r => new CalendarClaims(r.Id, [Day.DayNumber], Time: r.Time)).ToArray();
        var view = View(rules) with { ClaimedSlots = claims };
        var expected = rules.Where(r => r.Enabled && r.Action == ActionKind.MonitorOff)
            .Select(r => (r, After: r.Calendar ? Planner.Available(view, r, Now, TimeZoneInfo.Utc).First().Due : Now))
            .Select(item => (item.r, DisplayOnPlan.After(item.r, item.After, rules, TimeZoneInfo.Utc, view))).ToArray();
        var preview = ResumePreview.Of(view, TimeZoneInfo.Utc);
        Assert.Equal(expected, preview.DisplayOns);
        var first = ResumePreview.Create(rules, Now, TimeZoneInfo.Utc, view: view);
        Assert.Equal(first.First, preview.First);
        Assert.Equal(first.Conditional, preview.Conditional);
    }

    [Fact]
    public void ConsumedRunDoesNotCountAsAPowerWarningOrAsAQuickEnableOpportunity()
    {
        var power = new Schedule { Start = Day, Trigger = Trigger.Once, Time = new(8, 5), Enabled = true, Action = ActionKind.Shutdown };
        var screen = power with { Id = Guid.NewGuid(), Action = ActionKind.MonitorOn, Enabled = false, Name = "Opening" };
        var view = View(power, screen) with { ClaimedSlots = [new(power.Id, [Day.DayNumber]), new(screen.Id, [Day.DayNumber])] };
        var preview = ResumePreview.Of(view, TimeZoneInfo.Utc);
        Assert.Null(preview.First);
        Assert.Empty(preview.Power);
        Assert.Empty(PausePreview.Create(view, Now, Now.AddMinutes(10), TimeZoneInfo.Utc).Runs);
        Assert.Equal(0, ScheduleChanges.Enable(view.Data, [screen.Id], Now, TimeZoneInfo.Utc, view).Changed);
        var shifted = screen with { Time = new(8, 6) };
        Assert.Single(Planner.Available(view, shifted, Now, TimeZoneInfo.Utc));
        var incomplete = view with { ClaimedSlots = [new(power.Id, [], true)] };
        Assert.True(ResumePreview.Of(incomplete, TimeZoneInfo.Utc).Incomplete);
        Assert.False(preview.Same(ResumePreview.Of(incomplete, TimeZoneInfo.Utc)));
    }

    [Fact]
    public void ForecastKeepsTheSameRestrictionsBeforeAndAfterAutomaticResume()
    {
        var power = new Schedule { Start = Day, Enabled = true, Action = ActionKind.Shutdown };
        var on = power with { Id = Guid.NewGuid(), Action = ActionKind.MonitorOn };
        var halted = View(power, on) with { MonitorOnlyAfterResume = true };
        Assert.False(Readiness.Eligible(power, halted));
        Assert.True(Readiness.Eligible(on, halted));
        Assert.False(Readiness.Eligible(on with { Trigger = Trigger.Hotkey }, halted));
        Assert.Equal(on.Id, Assert.Single(PausePreview.Create(halted, Now, Now.AddHours(2), TimeZoneInfo.Utc).Runs).Rule.Id);
    }
}
