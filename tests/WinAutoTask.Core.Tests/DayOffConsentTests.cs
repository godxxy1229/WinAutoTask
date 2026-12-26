using WinAutoTask.Core;
using Xunit;

namespace WinAutoTask.Tests;

public sealed class DayOffConsentTests
{
    static readonly DateTimeOffset Now = new(2027, 1, 1, 9, 0, 0, TimeSpan.Zero);
    static readonly DateOnly Day = new(2027, 1, 2);
    static readonly Schedule Once = new() { Name = "Lobby", Enabled = true, Trigger = Trigger.Once, Start = Day };

    static DayOffPlan Review(Schedule rule, params DateOnly[] days) =>
        DayOffPlan.Create(new() { Rules = [rule] }, [rule.Id], days, Now, TimeZoneInfo.Utc);

    [Fact]
    public void ConsentCoversIdentityAndWholeSelectionEvenWhenTheSameRunDisappears()
    {
        var plan = Review(Once, Day);
        Assert.Equal(DayOffStatus.Review, Assert.Single(plan.Items).Status);
        var confirmed = DayOffPlan.Create(new() { Rules = [Once] }, [Once.Id], [Day], Now, TimeZoneInfo.Utc, includeReview: true);
        Assert.True(confirmed.SameReview(plan));
        Assert.Equal(1, confirmed.Applied);
        Assert.False(confirmed.SameReview(null));
        Assert.False(confirmed.SameReview(Review(Once with { Id = Guid.NewGuid() }, Day)));
        Assert.False(confirmed.SameReview(Review(Once with { Time = new(10, 0) }, Day)));
        Assert.False(confirmed.SameReview(Review(Once, Day, Day.AddDays(1))));
        Assert.False(confirmed.SameReview(Review(Once, Day.AddDays(1))));
        Assert.False(Review(Once, Day.AddDays(1)).SameReview(confirmed));
    }

    [Fact]
    public void ChangingOnlyDatesDoesNotTransferConsentBetweenRunsOfOneSchedule()
    {
        var listed = Once with { Trigger = Trigger.Weekly, OnlyDates = true, Dates = "2027-01-02,2027-01-03,2027-01-04" };
        var first = Review(listed, Day);
        var second = Review(listed, Day.AddDays(1));
        Assert.Equal(Day, Assert.Single(Assert.Single(first.Items).Removed));
        Assert.Equal(Day.AddDays(1), Assert.Single(Assert.Single(second.Items).Removed));
        Assert.False(first.SameReview(second));
        Assert.Equal(0, second.Applied);
        Assert.Equal(listed, Assert.Single(second.Rules));
    }
}
