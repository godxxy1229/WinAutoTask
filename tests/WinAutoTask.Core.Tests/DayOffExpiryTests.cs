using WinAutoTask.Core;
using Xunit;

namespace WinAutoTask.Tests;

public sealed class DayOffExpiryTests
{
    static readonly DateOnly Today = new(2027, 1, 1);
    static readonly DateTimeOffset First = new(2027, 1, 1, 9, 0, 0, TimeSpan.Zero);
    static readonly Schedule Off = new() { Name = "Close", Enabled = true, Start = Today, Action = ActionKind.MonitorOff };
    static readonly Schedule On = Off with { Id = Guid.NewGuid(), Name = "Open", Action = ActionKind.MonitorOn, Time = new(9, 1) };

    static DayOffPlan Plan(Schedule[] rules, DateTimeOffset now, bool consent = false) =>
        DayOffPlan.Create(new() { Rules = rules, Paused = false }, rules.Select(r => r.Id), [Today], now, TimeZoneInfo.Utc, consent);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EitherDisplayOrderExpiresAtTheFirstRunAndProtectsTheRemainingOne(bool reversed)
    {
        var early = reversed ? Off with { Action = ActionKind.MonitorOn } : Off;
        var late = reversed ? On with { Action = ActionKind.MonitorOff } : On;
        Schedule[] both = [late, early];
        var original = Plan(both, First.AddSeconds(-1));
        Assert.Equal(2, original.Applied);
        Assert.Equal(First, original.Deadline);
        foreach (var now in new[] { First, First.AddSeconds(1) })
        {
            var changed = Plan(both, now);
            Assert.Equal(0, changed.Applied);
            Assert.Equal(both, changed.Rules);
            Assert.Equal(DayOffStatus.Review, changed.Items[0].Status);
            Assert.Equal(Today, Assert.Single(changed.Items[1].Outside));
            Assert.Null(changed.Deadline);
            var approved = Plan(both, now, true);
            Assert.True(approved.SameReview(changed));
            Assert.Equal(1, approved.Applied);
            Assert.Equal(First.AddMinutes(1), approved.Deadline);
            Assert.Equal("2027-01-01", approved.Rules[0].Dates);
            Assert.Same(early, approved.Rules[1]);
        }
        Assert.Equal(0, Plan(both, First.AddMinutes(1), true).Applied);
    }

    [Fact]
    public void UnrelatedOrAlreadySkippedDisplayDoesNotRequireExtraConsent()
    {
        foreach (var early in new[] { Off with { Enabled = false }, Off with { SkipUntil = First },
            Off with { Dates = "2027-01-01" }, Off with { Display = "AAAAAAAAAAAAAAAA" } })
        {
            var current = Plan([early, On with { Display = "BBBBBBBBBBBBBBBB" }], First);
            Assert.Equal(1, current.Applied);
            Assert.Equal(First.AddMinutes(1), current.Deadline);
            Assert.Equal(0, current.Count(DayOffStatus.Review));
        }
    }

    [Fact]
    public void DeadlineOnlyIncludesChangedDatesAndConsentedRemovals()
    {
        var listed = Off with { OnlyDates = true, Dates = "2027-01-02,2027-01-03" };
        var normal = On with { Dates = "2027-01-02" };
        var skipped = Off with { Id = Guid.NewGuid(), Time = new(8, 0), SkipUntil = First.AddDays(1) };
        var state = new State { Rules = [normal, listed, skipped] };
        DayOffPlan Preview(bool consent) => DayOffPlan.Create(state, state.Rules.Select(r => r.Id),
            [Today.AddDays(1), Today.AddDays(3)], First.AddHours(-2), TimeZoneInfo.Utc, consent);
        Assert.Equal(First.AddDays(3).AddHours(-1), Preview(false).Deadline);
        var plan = Preview(true);
        Assert.Equal(First.AddDays(1), plan.Deadline);
        Assert.Equal("2027-01-03", plan.Rules[1].Dates);
    }

    [Fact]
    public void EntireProfileMustFitWithSavedRevisionsBeforeApplyingAnyHoliday()
    {
        var rules = Enumerable.Range(0, 256).Select(i => Off with { Id = Guid.NewGuid(), Name = "n" + i,
            Time = new TimeOnly(10, 0).AddMinutes(i), Revision = 9 }).ToArray();
        var state = new State { Rules = rules };
        var days = Enumerable.Range(1, DateRules.Limit).Select(Today.AddDays).ToArray();
        var dates = string.Join(",", days.Select(d => FormattableString.Invariant($"{d:yyyy-MM-dd}")));
        var expected = Validation.PreviewError([.. rules.Select(r => r with { Dates = dates })], state.Settings, state);
        Assert.NotNull(expected);
        var plan = DayOffPlan.Create(state, rules.Select(r => r.Id), days, First, TimeZoneInfo.Utc);
        Assert.Equal(expected, plan.Error);
        Assert.Equal(0, plan.Applied);
        Assert.Same(rules, plan.Rules);
        Assert.Null(plan.Deadline);
        var smaller = DayOffPlan.Create(state, rules.Select(r => r.Id), days[..64], First, TimeZoneInfo.Utc);
        Assert.Null(smaller.Error);
        Assert.Equal(256, smaller.Applied);
    }
}
