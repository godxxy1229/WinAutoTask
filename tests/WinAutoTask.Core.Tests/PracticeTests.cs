using WinAutoTask.Core;
using Xunit;

namespace WinAutoTask.Tests;

public sealed class PracticeTests
{
    [Fact]
    public void TheExampleIsTenMinutesBeforeAWeekdayRun()
    {
        var practice = new Practice();
        Assert.Equal(DayOfWeek.Monday, Practice.Now.DayOfWeek);
        var next = Assert.Single(Planner.Next(practice.Rule, Practice.Now, TimeZoneInfo.Utc));
        Assert.Equal(Practice.Now.AddMinutes(10), next.Due);
        Assert.Equal(PracticeOutcome.Paused, practice.Outcome);
        Assert.False(practice.Ran);
    }

    [Theory]
    [InlineData(true, true, false, PracticeOutcome.Paused)]
    [InlineData(true, true, true, PracticeOutcome.Paused)]
    [InlineData(true, false, true, PracticeOutcome.Locked)]
    [InlineData(true, false, false, PracticeOutcome.Requested)]
    [InlineData(false, true, false, PracticeOutcome.Off)]
    [InlineData(false, true, true, PracticeOutcome.Off)]
    [InlineData(false, false, true, PracticeOutcome.Off)]
    [InlineData(false, false, false, PracticeOutcome.Off)]
    public void TheFirstReasonThatStopsTheRunIsShown(bool enabled, bool paused, bool locked, PracticeOutcome expected)
    {
        var practice = new Practice(enabled, paused, locked);
        Assert.Equal(expected, practice.Outcome);
        Assert.Equal(expected, (practice with { Ran = true }).Outcome);
        Assert.Equal(expected == PracticeOutcome.Off, practice.Record == null);
        // Only a run that nothing stops reaches Windows, and even then the screen itself stays unconfirmed.
        Assert.Equal(expected == PracticeOutcome.Requested, practice.Record?.Sent == true);
        if (practice.Record is { } record)
            Assert.Equal(record.Sent ? Outcome.Unconfirmed : Outcome.Skipped, record.Status);
    }
}
