using WinAutoTask.Core;
using WinAutoTask.Service;
using Xunit;

namespace WinAutoTask.Tests;

public sealed class CalendarExceptionTests
{
    readonly Schedule rule = new()
    {
        Start = new(2027, 1, 1), Time = new(21, 0), Enabled = true,
        Action = ActionKind.MonitorOff, Name = "A"
    };
    readonly DateTimeOffset now = new(2027, 1, 1, 20, 0, 0, TimeSpan.Zero);
    readonly TimeZoneInfo utc = TimeZoneInfo.Utc;

    [Fact]
    public void DatesRoundTripAndRemainSorted()
    {
        Assert.True(DateRules.TryParse("2027-01-09,2027-01-01~2027-01-03\n2027-01-02", out var dates));
        Assert.Equal("2027-01-01,2027-01-02,2027-01-03,2027-01-09", dates);
        var filtered = rule with { Dates = dates };
        Assert.Equal(filtered, Json.Read<Schedule>(Json.Write(filtered)));
        Assert.DoesNotContain("Dates", Json.Write(rule));
        Assert.Equal(4, Planner.Next(filtered, now, utc).Single().Due.Day);
        Assert.Equal([1, 2, 3, 9], Planner.Next(filtered with { OnlyDates = true }, now, utc, 5).Select(o => o.Due.Day).ToArray());
        Assert.Empty(Planner.Next(filtered with { OnlyDates = true, Trigger = Trigger.Once, Start = new(2027, 1, 8) }, now, utc));
    }
    [Theory]
    [InlineData("2027-02-29")]
    [InlineData("0001-01-01")]
    [InlineData("2027-01-01~2027-12-31")]
    [InlineData("2027-05-02~2027-05-01")]
    [InlineData("2027-01-02~")]
    [InlineData(",,,,")]
    public void RejectInvalidOrOversizeInput(string text)
    {
        Assert.False(DateRules.TryParse(text, out _));
        Assert.NotNull(Validation.Rule(rule with { Dates = text }));
    }
    [Fact]
    public void HolidaysOverrideOnlyMatchingTriggersWithoutArtificialSearchCutoff()
    {
        Assert.True(DateRules.TryParse("2027-01-01~2027-04-30", out var dates));
        Assert.Equal(new DateOnly(2027, 5, 1), DateOnly.FromDateTime(Planner.Next(rule with { Dates = dates }, now, utc).Single().Due.Date));
        var sparse = rule with { OnlyDates = true, Dates = "2099-08-09" };
        Assert.Equal(2099, Planner.Next(sparse, now, utc).Single().Due.Year);
        Assert.Empty(Planner.Next(sparse with { Trigger = Trigger.EveryNDays, Interval = 3650 }, now, utc));
        Assert.NotNull(Validation.Rule(rule with { OnlyDates = true }));
        Assert.NotNull(Validation.Rule(rule with { Trigger = Trigger.Idle, Dates = dates }));
        Assert.NotNull(Validation.Rule(rule with { Dates = "2027-01-02,2027-01-01" }));
    }
    [Fact]
    public void ComplementaryRulesDoNotConflictButTrueOverlapIsBlocked()
    {
        var regular = rule with { Dates = "2027-01-01" };
        var exception = regular with { OnlyDates = true, Id = Guid.NewGuid(), Action = ActionKind.MonitorOn };
        Assert.Null(Validation.All([regular, exception], new()));
        Assert.NotNull(Validation.All([rule, exception], new()));
        Assert.Null(Validation.All([regular, exception with { Trigger = Trigger.Once, Dates = "", OnlyDates = false }], new()));
    }
    [Fact]
    public void SkipOvernightTargetsOffOnlyAndCanBeUndone()
    {
        var late = rule with { Id = Guid.NewGuid(), Time = new(21, 25) };
        var dawn = rule with { Id = Guid.NewGuid(), Time = new(0, 1) };
        var on = rule with { Id = Guid.NewGuid(), Time = new(21, 15), Action = ActionKind.MonitorOn };
        var state = new State { Rules = [rule, late, dawn, on] };
        var first = SkipPlan.Create(state, rule.Id, now, utc);
        Assert.Equal(1, first.Changed);
        Assert.Equal(2, Planner.Next(first.Rules[0], now, utc).Single().Due.Day);
        Assert.Equal(1, Planner.Slots(first.Rules[0], now, utc).Single().Due.Day);
        var end = now.AddHours(2);
        var group = SkipPlan.Create(state, rule.Id, now, utc, end, true);
        Assert.Equal(2, group.Changed);
        Assert.Equal([rule, late], group.Skipped.Select(o => o.Rule).ToArray());
        Assert.Equal(dawn, group.Rules[2]);
        Assert.Equal(on, group.Rules[3]);
        Assert.Equal(0, SkipPlan.Create(state, on.Id, now, utc, end, true).Changed);
        Assert.Equal(0, SkipPlan.Create(state, rule.Id, now, utc, now).Changed);
        Assert.Equal(rule, SkipPlan.Create(state with { Rules = group.Rules }, rule.Id, now, utc, clear: true).Rules[0]);
    }
    [Fact]
    public void WakeTriggerUsesEligibleLocalDateAndHandlesOneShot()
    {
        var zone = TimeZoneInfo.CreateCustomTimeZone("Test", TimeSpan.FromHours(9), "Test", "Test");
        // now is Jan 2, 05:00 local. Jan 3 is excluded, Jan 4 04:00 is next.
        var wake = rule with { Action = ActionKind.Wake, Time = new(4, 0), Dates = "2027-01-03" };
        var next = Registrar.ForWindows(wake, now, zone)!;
        Assert.Equal(Trigger.Once, next.Trigger);
        Assert.Equal(new DateOnly(2027, 1, 4), next.Start);
        Assert.Equal(wake.Time, next.Time);
        Assert.Null(Registrar.ForWindows(wake with { Start = new(2027, 1, 3), Trigger = Trigger.Once }, now, zone));
        Assert.Equal(Trigger.Weekly, Registrar.ForWindows(wake with { Dates = "" }, now, zone)!.Trigger);
        Assert.Equal(Trigger.Weekly, Registrar.ForWindows(wake with { Dates = "", SkipUntil = now }, now, zone)!.Trigger);
        Assert.Equal(new DateOnly(2027, 1, 5), Registrar.ForWindows(wake with { SkipUntil = now.AddDays(2) }, now, zone)!.Start);
    }
}
