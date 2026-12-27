using WinAutoTask.Core;
using Xunit;

namespace WinAutoTask.Tests;

public sealed class DisplayBoundaryTests
{
    static readonly TimeZoneInfo Zone = TimeZoneInfo.Utc;
    static readonly DateOnly Friday = new(2027, 1, 8);
    static readonly DateOnly Monday = Friday.AddDays(3);
    static DateTimeOffset At(DateOnly day, int hour, int minute = 0) => new(day.ToDateTime(new(hour, minute)), TimeSpan.Zero);
    static readonly DateTimeOffset Now = At(Friday, 17);
    const string A = "AAAAAAAAAAAAAAAA", B = "BBBBBBBBBBBBBBBB";

    static Schedule Off(string? target = A) => new() { Name = "Close", Enabled = true, Start = Friday.AddDays(-1),
        Action = ActionKind.MonitorOff, Display = target, Time = new(18, 0), Days = 31 };
    static Schedule On(string? target = A) => Off(target) with { Name = "Open", Action = ActionKind.MonitorOn, Time = new(8, 0) };
    static Snapshot View(params Schedule[] rules) => new(new() { Rules = rules, Paused = false },
        Now.AddDays(-2), Now, true, true, true, [], [], "", 0, null);
    static Schedule Dated(DateOnly day, TimeOnly time, string? display = A) =>
        On(display) with { Trigger = Trigger.Once, Start = day, Time = time };

    [Fact]
    public void FourIntervalsAndFiveAlternativesMatchAnIndependentCalendar()
    {
        DateOnly[] evenings = [Friday.AddDays(-1), Friday, Monday, Monday.AddDays(1)];
        DateOnly[] mornings = [Friday, Monday, Monday.AddDays(1), Monday.AddDays(2)];
        var now = At(evenings[0], 17);
        var off = Off();
        var on = On();
        int kept = 0, late = 0;
        for (int mask = 0; mask < 625; mask++)
        {
            List<Schedule> extras = [];
            List<DateOnly> skip = [];
            int first = -1;
            int choices = mask;
            for (int i = 0; i < mornings.Length; i++, choices /= 5)
            {
                int choice = choices % 5;
                if (choice == 0) continue;
                skip.Add(mornings[i]);
                if (choice == 1) extras.Add(Dated(mornings[i], new(7, 55)));
                if (choice == 2) extras.Add(Dated(mornings[i], new(8, 5)));
                if (choice == 3) extras.Add(Dated(mornings[i], new(7, 55), null));
                if (choice >= 2 && first < 0) first = i;
            }
            var view = View([off, on, .. extras]) with { Now = now };
            var draft = on with { Dates = string.Join(",", skip.Select(d => d.ToString("yyyy-MM-dd"))) };
            var edit = DisplayRecovery.ForEdit(view.Data, draft, now, Zone, view);
            Assert.DoesNotContain(edit, c => c.Unverified);
            if (first < 0)
            {
                Assert.DoesNotContain(edit, c => c.Loss);
                kept++;
            }
            else
            {
                var gap = Assert.Single(edit, c => c.Loss);
                Assert.Equal(A, gap.Display);
                Assert.Equal(At(evenings[first], 18), gap.Off);
                Assert.Equal(At(mornings[first], 8), gap.Before);
                Assert.True(gap.After > gap.Before);
                var plan = DayOffPlan.Create(view, [on.Id], skip, Zone);
                Assert.Equal(0, plan.Applied);
                Assert.Equal(gap, plan.Recovery[0]);
                late++;
            }
        }
        Assert.Equal(16, kept);
        Assert.Equal(609, late);
    }

    [Theory]
    [InlineData(1, 86)]
    [InlineData(2, 110)]
    [InlineData(5, 230)]
    [InlineData(10, 398)]
    public void APlannedClosureExtendsTheNormalWeekendOnlyWithSeparateConsent(int count, int hours)
    {
        var off = Off();
        var on = On();
        var view = View(off, on);
        var ordinary = Assert.Single(DisplayRecovery.ForEdit(view.Data, off with { Name = "Evening" }, Now, Zone, view));
        Assert.Equal(DisplayImpactKind.Scheduled, ordinary.Kind);
        Assert.Equal(TimeSpan.FromHours(62), ordinary.Gap);
        var dates = Enumerable.Range(0, count).Select(i => Monday.AddDays(i + 2 * (i / 5))).ToArray();
        var preview = DayOffPlan.Create(view, [off.Id, on.Id], dates, Zone, includeReview: true);
        var change = Assert.Single(preview.Recovery);
        Assert.True(preview.NeedsDelayReview);
        Assert.Equal(0, preview.Applied);
        Assert.Null(preview.Deadline);
        Assert.Equal(At(Monday, 8), change.Before);
        Assert.Equal(TimeSpan.FromHours(62), change.PreviousGap);
        Assert.Equal(TimeSpan.FromHours(hours), change.Gap);
        Assert.Equal(DisplayImpactKind.Delayed, change.Kind);
        var confirmed = DayOffPlan.Create(view, [off.Id, on.Id], dates, Zone, acceptDelay: true);
        Assert.Equal(2, confirmed.Applied);
        Assert.Equal(preview.Recovery, confirmed.Recovery);
        Assert.Equal(At(Monday, 8), confirmed.Deadline);
    }

    [Fact]
    public void EarliestAffectedDisplayIsFirstEvenWhenStoredLastAndAnElapsedOffIsNotAssumed()
    {
        var early = Off();
        var late = Off(B) with { Time = new(20, 0) };
        var first = On(A);
        var second = On(B);
        var view = View(late, second, early, first);
        var plan = DayOffPlan.Create(view, [first.Id, second.Id], [Monday], Zone);
        Assert.Equal([A, B], plan.Recovery.Select(c => c.Display));
        Assert.Equal(At(Friday, 18), plan.Recovery[0].Off);
        var past = DayOffPlan.Create(view with { Now = At(Friday, 18, 1) }, [first.Id], [Monday], Zone);
        var shifted = Assert.Single(past.Recovery);
        Assert.Equal(DisplayImpactKind.FirstMoved, shifted.Kind);
        Assert.Null(shifted.Off);
        Assert.Equal(At(Monday, 8), shifted.Before);
        Assert.Equal(At(Monday.AddDays(1), 8), shifted.After);
    }

    [Fact]
    public void OnlyExactTargetsAndStrictlyLaterCalendarSlotsCount()
    {
        foreach (var offTarget in new string?[] { A, B, null })
        foreach (var onTarget in new string?[] { A, B, null })
        foreach (int seconds in new[] { -1, 0, 1 })
        {
            var off = Off(offTarget);
            var due = At(Friday, 18);
            var on = Dated(Friday, off.Time.Add(TimeSpan.FromSeconds(seconds)), onTarget);
            var actual = DisplayOnPlan.After(off, due, [off, on], Zone);
            Assert.Equal(offTarget == onTarget && seconds > 0 ? due.AddSeconds(1) : null, actual.Automatic);
            Assert.Equal(seconds == 0 && (offTarget == onTarget || offTarget == null || onTarget == null),
                Validation.All([off, on], new()) != null);
        }
    }

    [Fact]
    public void ResumeExcludesTheExactInstantButLaterStartupIsInclusiveInEveryPreview()
    {
        var off = Off();
        var on = On();
        var due = At(Monday, 8);
        int eligible = 0;
        foreach (int end in new[] { -1, 0, 1 })
        foreach (int ready in new[] { -1, 0, 1 })
        {
            var view = View(off, on) with { Now = due.AddMinutes(-2), Started = due.AddSeconds(ready - 300) };
            view = view with { Data = view.Data with { Paused = true, Until = due.AddSeconds(end), Settings = new(300) } };
            bool available = end < 0 && ready <= 0;
            if (available) eligible++;
            var after = ResumePreview.CalendarAfter(view);
            Assert.Equal(available, after < due);
            var first = Planner.Available(view, on, after, Zone).Single().Due;
            Assert.Equal(available ? due : due.AddDays(1), first);
            var input = ScheduleChanges.FromJson(Json.Write(new Configuration(1, view.Data.Settings, [on, off])));
            var empty = view with { Data = view.Data with { Rules = [] } };
            var imported = ScheduleChanges.Preview(empty.Data, input, true, ImportMode.Preserve, false, view.Now, Zone, basis: empty);
            Assert.Equal(first, imported.Rows[0].FirstDisplay);
            Assert.Equal(due.AddDays(1), imported.Rows[1].FollowingOn);
            var changed = DayOffPlan.Create(view, [on.Id], [Monday], Zone);
            Assert.Equal(available, changed.Recovery.Any(r => r.Kind == DisplayImpactKind.FirstMoved));
            var preview = ResumePreview.Of(view with { Now = view.Data.Until!.Value }, Zone);
            Assert.Equal(available ? on.Id : off.Id, preview.First?.Rule.Id);
        }
        Assert.Equal(2, eligible);
    }

    [Fact]
    public void DuringPauseTodaysOneTimeOpeningIsNeverPromisedForTomorrowsOff()
    {
        var off = Off() with { Time = new(9, 0), Days = 127 };
        var on = Dated(Friday, new(9, 1));
        var view = View(off, on) with { Now = At(Friday, 8, 59) };
        view = view with { Data = view.Data with { Paused = true, Until = At(Friday, 9, 10) } };
        var check = DisplayReadiness.Check(off, view.Data.Rules, [DisplayTargets.Approval(A)], [A], null, view.Now, Zone, view);
        Assert.True(check.NoWayOn);
        Assert.Null(check.OnPlan?.Automatic);
        var changed = DisplayRecovery.ForEdit(view.Data, off with { Name = "Friday" }, view.Now, Zone, view);
        Assert.Equal(DisplayImpactKind.NoOn, Assert.Single(changed).Kind);
        Assert.Equal(At(Friday.AddDays(1), 9), changed[0].Off);
        Assert.False(ResumePreview.Uncertain(view.Data, view.Now, view));
        Assert.True(ResumePreview.Uncertain(view.Data with { Until = null }, view.Now, view));
        Assert.True(ResumePreview.Uncertain(view.Data, view.Data.Until.Value, view));
        Assert.True(ResumePreview.Uncertain(view.Data, view.Now, view with { ClockHold = true }));
    }

    [Fact]
    public void DraftOffCannotBorrowTheMorningOffsOneTimeOpening()
    {
        var morning = Off() with { Time = new(9, 0) };
        var once = Dated(Friday, new(10, 0));
        var evening = Off();
        var now = At(Friday, 8);
        var view = View(morning, once) with { Now = now };
        Schedule[] proposed = [morning, once, evening];
        foreach (var result in new[]
        {
            DisplayRecovery.Compare(view.Data, proposed, now, Zone, view),
            DisplayRecovery.ForEdit(view.Data, evening, now, Zone, view),
            DisplayRecovery.ForEdit(view.Data with { Rules = proposed }, evening with { Name = "Evening" }, now, Zone, view)
        })
        {
            var actual = Assert.Single(result);
            Assert.Equal(At(Friday, 18), actual.Off);
            Assert.Equal(DisplayImpactKind.NoOn, actual.Kind);
            Assert.Null(actual.After);
        }
        Assert.True(DisplayReadiness.Check(evening, proposed, [], [A], null, now, Zone, view).NoWayOn);
        Assert.False(DisplayReadiness.Check(morning, proposed, [], [A], null, now, Zone, view).NoWayOn);
    }

    [Fact]
    public void ChangingTheTargetShowsTheOldOpeningAndTheNewTargetsMissingOpening()
    {
        var original = Off();
        var morning = Off(B) with { Time = new(9, 0) };
        var a = Dated(Friday, new(19, 0), A);
        var b = Dated(Friday, new(10, 0), B);
        var draft = original with { Display = B };
        var view = View(morning, b, original, a) with { Now = At(Friday, 8) };
        var change = Assert.Single(DisplayRecovery.ForEdit(view.Data, draft, view.Now, Zone, view));
        Assert.Equal(DisplayImpactKind.Missing, change.Kind);
        Assert.Equal(B, change.Display);
        Assert.Equal(At(Friday, 18), change.Off);
        Assert.Equal(At(Friday, 19), change.Before);
        Assert.Null(change.After);
        Assert.True(DisplayReadiness.Check(draft, [draft, morning, a, b], [], [A, B], null, view.Now, Zone, view).NoWayOn);
    }

    [Fact]
    public void AppendShowsTheExactPauseEndForANonDisplayFileAndNeverInfersResume()
    {
        var end = At(Monday, 8).AddSeconds(17);
        var state = new State { Paused = true, Until = end };
        var notice = On(null) with { Action = ActionKind.Notice, Value = "Hello" };
        var plan = ScheduleChanges.FromJson(Json.Write(new Configuration(1, new(), [notice])));
        var local = TimeZoneInfo.CreateCustomTimeZone("UTC+09", TimeSpan.FromHours(9), "UTC+09", "UTC+09");
        ImportPreview Preview(DateTimeOffset now) => ScheduleChanges.Preview(state, plan, true, ImportMode.Preserve, false, now, local);
        var pending = Preview(end.AddTicks(-1));
        Assert.Equal(I18n.T("중지 중 · {0}까지", "2027-01-11 17:00:17"), pending.PauseNote);
        foreach (var now in new[] { end, end.AddSeconds(1) })
        {
            var overdue = Preview(now);
            Assert.Equal(I18n.T("자동 재개 시각 {0} 경과 · 재개 여부 확인 대기 중", "2027-01-11 17:00:17"), overdue.PauseNote);
            Assert.NotEqual(pending.PauseNote, overdue.PauseNote);
            Assert.Equal(Operation.Save, overdue.Request?.Op);
        }
    }

    [Fact]
    public void MovingTheEveningOffChecksTheSecondDayEvenIfTheFirstOpeningIsUnchanged()
    {
        var original = Off() with { Days = 127 };
        var nextMorning = On() with { Days = 127 };
        var saturday = Dated(Friday.AddDays(1), new(18, 30));
        var view = View(original, nextMorning, saturday);
        var later = original with { Time = new(19, 0) };
        var risk = Assert.Single(DisplayRecovery.ForEdit(view.Data, later, Now, Zone, view));
        Assert.Equal(At(Friday.AddDays(1), 18), risk.PreviousOff);
        Assert.Equal(At(Friday.AddDays(1), 19), risk.Off);
        Assert.Equal(At(Friday.AddDays(1), 18, 30), risk.Before);
        Assert.Equal(At(Friday.AddDays(2), 8), risk.After);
        var claimed = view with { ClaimedSlots = [new(saturday.Id, [Friday.DayNumber + 1])] };
        Assert.DoesNotContain(DisplayRecovery.ForEdit(view.Data, later, Now, Zone, claimed), r => r.Loss || r.Unverified);
    }

    [Fact]
    public void RetimingOffAcrossAnOpeningAndRetimingOnByFiveMinutesAreBothVisible()
    {
        var off = Off() with { Time = new(7, 55) };
        var on = On();
        var view = View(off, on);
        var crossed = Assert.Single(DisplayRecovery.ForEdit(view.Data, off with { Time = new(8, 5) }, Now, Zone, view));
        Assert.True(crossed.Loss);
        Assert.Equal(At(Monday, 7, 55), crossed.PreviousOff);
        Assert.Equal(At(Monday, 8), crossed.Before);
        Assert.Equal(At(Monday.AddDays(1), 8), crossed.After);
        var delayed = Assert.Single(DisplayRecovery.ForEdit(view.Data, on with { Time = new(8, 5) }, Now, Zone, view));
        Assert.Equal(TimeSpan.FromMinutes(5), delayed.After - delayed.Before);
        Assert.True(delayed.Loss);
        var earlier = DisplayRecovery.ForEdit(view.Data, on with { Time = new(7, 50) }, Now, Zone, view);
        Assert.Contains(earlier, c => c.Loss && c.After > c.Before);
    }
}
