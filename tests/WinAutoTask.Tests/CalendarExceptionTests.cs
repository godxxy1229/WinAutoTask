using WinAutoTask.Core;
using WinAutoTask.Service;
using Xunit;

namespace WinAutoTask.Tests;

public sealed class CalendarRegistrationTests
{
    readonly Schedule rule = new()
    {
        Start = new(2027, 1, 1), Time = new(21, 0), Enabled = true,
        Action = ActionKind.MonitorOff, Name = "A"
    };
    readonly DateTimeOffset now = new(2027, 1, 1, 20, 0, 0, TimeSpan.Zero);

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
