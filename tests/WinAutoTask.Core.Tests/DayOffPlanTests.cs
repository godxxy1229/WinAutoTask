using WinAutoTask.Core;
using Xunit;

namespace WinAutoTask.Tests;

public sealed class DayOffPlanTests
{
    static readonly TimeZoneInfo Zone = TimeZoneInfo.Utc;
    // Monday 2027-01-11. The day off is Wednesday 2027-01-13.
    static readonly DateTimeOffset Now = new(2027, 1, 11, 9, 0, 0, TimeSpan.Zero);
    static readonly DateOnly Today = DateOnly.FromDateTime(Now.DateTime);
    static readonly DateOnly Holiday = new(2027, 1, 13);
    static string Day(DateOnly d) => d.ToString("yyyy-MM-dd");

    // Enabled display schedules must not overlap, so every sample has its own time.
    static Schedule Weekly(string name, int hour, int days = 127, bool enabled = true, ActionKind action = ActionKind.MonitorOff) => new()
    {
        Name = name, Enabled = enabled, Start = Today, Time = new(hour, 0), Days = days, Action = action
    };

    static (State State, Schedule[] Picked, Schedule Outside) Sample()
    {
        var daily = Weekly("Daily", 8);
        var weekend = Weekly("Weekend", 9, 96);
        var already = Weekly("Already off", 10) with { Dates = Day(Holiday) };
        var only = Weekly("Only listed", 11) with { OnlyDates = true, Dates = Day(Holiday) + "," + Day(Holiday.AddDays(7)) };
        var onlyOther = Weekly("Only other", 12) with { OnlyDates = true, Dates = Day(Holiday.AddDays(7)) };
        var once = Weekly("Once", 13) with { Trigger = Trigger.Once, Start = Holiday };
        var hotkey = new Schedule { Name = "Hotkey", Enabled = true, Trigger = Trigger.Hotkey, Hotkey = "Ctrl.Alt.M", Action = ActionKind.MonitorOff };
        var disabled = Weekly("Disabled shutdown", 14, 31, false, ActionKind.Shutdown);
        var weekdays = Weekly("Weekdays on", 7, 31, true, ActionKind.MonitorOn);
        var outside = Weekly("Not selected", 15, 31, true, ActionKind.Notice) with { Value = "Hello" };
        Schedule[] picked = [daily, weekend, already, only, onlyOther, once, hotkey, disabled, weekdays];
        return (new State { Paused = false, Rules = [.. picked, outside] }, picked, outside);
    }

    [Fact]
    public void NineSelectedSchedulesSeparateChangesFromExistingExclusionsAndReviews()
    {
        var (state, picked, outside) = Sample();
        var plan = DayOffPlan.Create(state, picked.Select(r => r.Id), [Holiday], Now, Zone);

        Assert.Null(plan.Error);
        Assert.Equal(9, plan.Items.Length);
        string Status(string name) => plan.Items.Single(i => i.Before.Name == name).Status.ToString();
        Assert.Equal("Change", Status("Daily"));
        Assert.Equal("Unchanged", Status("Weekend"));
        Assert.Equal("Unchanged", Status("Already off"));
        Assert.Equal("Review", Status("Only listed"));
        Assert.Equal("Unchanged", Status("Only other"));
        Assert.Equal("Review", Status("Once"));
        Assert.Equal("Blocked", Status("Hotkey"));
        Assert.Equal("Change", Status("Disabled shutdown"));
        Assert.Equal("Change", Status("Weekdays on"));
        Assert.Equal(3, plan.Applied);
        Assert.Single(plan.Items.Single(i => i.Before.Name == "Already off").Already);
        Assert.Single(plan.Items.Single(i => i.Before.Name == "Weekend").Outside);

        var saved = plan.Rules.ToDictionary(r => r.Id);
        // Reviews, unselected schedules and on states stay as they are until the operator ticks the review.
        Assert.Same(outside, saved[outside.Id]);
        Assert.Equal(picked[3], saved[picked[3].Id]);
        Assert.Equal(picked[5], saved[picked[5].Id]);
        Assert.False(saved[picked[7].Id].Enabled);
        Assert.Equal(Day(Holiday), saved[picked[0].Id].Dates);
        foreach (var before in state.Rules) Assert.Equal(before, saved[before.Id] with { Dates = before.Dates });
        Assert.Null(Validation.All(plan.Rules, state.Settings));

        var reviewed = DayOffPlan.Create(state, picked.Select(r => r.Id), [Holiday], Now, Zone, includeReview: true);
        Assert.Equal(5, reviewed.Applied);
        var after = reviewed.Rules.ToDictionary(r => r.Id);
        Assert.Equal(Day(Holiday.AddDays(7)), after[picked[3].Id].Dates);
        Assert.True(after[picked[3].Id].OnlyDates);
        Assert.Equal(Day(Holiday), after[picked[5].Id].Dates);
        Assert.Null(Validation.All(reviewed.Rules, state.Settings));
    }

    [Fact]
    public void ApplyingTheSameDaysAgainChangesNothing()
    {
        var (state, picked, _) = Sample();
        var ids = picked.Select(r => r.Id).ToArray();
        var first = DayOffPlan.Create(state, ids, [Holiday, Holiday.AddDays(1)], Now, Zone, includeReview: true);
        var again = DayOffPlan.Create(state with { Rules = first.Rules }, ids, [Holiday, Holiday.AddDays(1)], Now, Zone, includeReview: true);
        Assert.Equal(0, again.Applied);
        Assert.True(first.Rules.SequenceEqual(again.Rules));
    }

    [Fact]
    public void PastDaysAndTheDateLimitAreNotApplied()
    {
        var full = Weekly("Full", 8) with
        {
            Dates = string.Join(",", Enumerable.Range(0, DateRules.Limit).Select(i => Day(new DateOnly(2027, 2, 1).AddDays(i))))
        };
        var lastRun = Weekly("Last run date", 9) with { OnlyDates = true, Dates = Day(Holiday) };
        var daily = Weekly("Daily", 10);
        var state = new State { Paused = false, Rules = [full, lastRun, daily] };

        var plan = DayOffPlan.Create(state, state.Rules.Select(r => r.Id), [Holiday, Today.AddDays(-1)], Now, Zone, includeReview: true);

        Assert.Equal(DayOffStatus.Blocked, plan.Items[0].Status);
        Assert.Equal(DayOffStatus.Blocked, plan.Items[1].Status);
        Assert.Equal(DayOffStatus.Change, plan.Items[2].Status);
        Assert.Equal(new[] { Today.AddDays(-1) }, plan.Items[2].Outside);
        Assert.Equal(1, plan.Applied);
        Assert.Same(full, plan.Rules[0]);
        Assert.Same(lastRun, plan.Rules[1]);
        Assert.Empty(DayOffPlan.Create(state, [], [Holiday], Now, Zone).Items);
        Assert.NotNull(DayOffPlan.Create(state, [daily.Id], [], Now, Zone).Error);
    }

    [Fact]
    public void SavedDaysSurviveJsonAndUndoRestoresTheList()
    {
        var (state, picked, _) = Sample();
        var plan = DayOffPlan.Create(state, picked.Select(r => r.Id), [Holiday, Holiday.AddDays(2)], Now, Zone);

        var read = Json.Read<State>(Json.Write(state with { Rules = plan.Rules }));
        Assert.True(plan.Rules.SequenceEqual(read.Rules));
        var file = ScheduleChanges.FromJson(Json.Write(new Configuration(1, state.Settings, plan.Rules)));
        Assert.Equal(plan.Rules.Select(r => r.Dates), file.Lines.Select(l => l.Rule!.Dates));
        // Undo saves the earlier list again. Order and IDs are kept, so every record maps back one to one.
        Assert.Equal(state.Rules.Select(r => r.Id), plan.Rules.Select(r => r.Id));
        // A schedule that already skips one of the days still takes the other one.
        Assert.Equal(4, plan.Applied);
        var partly = plan.Items.Single(i => i.Before.Name == "Already off");
        Assert.Equal((DayOffStatus.Change, 1, 1), (partly.Status, partly.Added.Length, partly.Already.Length));
    }
}
