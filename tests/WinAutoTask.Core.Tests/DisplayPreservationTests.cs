using WinAutoTask.Core;
using Xunit;

namespace WinAutoTask.Tests;

public sealed class DisplayPreservationTests
{
    static readonly TimeZoneInfo Zone = TimeZoneInfo.CreateCustomTimeZone("Test +09", TimeSpan.FromHours(9), "Test", "Test");
    static readonly DateOnly Start = new(2027, 1, 1);
    static readonly DateTimeOffset Now = new(2027, 1, 1, 8, 59, 0, Zone.BaseUtcOffset);
    const string Lobby = "0123456789ABCDEF", Other = "FEDCBA9876543210";
    static Schedule Off() => new() { Name = "Lobby", Action = ActionKind.MonitorOff, Start = Start,
        Display = Lobby, Time = new(9, 0), Enabled = true };
    static Schedule On(int day = 0) => Off() with { Name = "Open", Action = ActionKind.MonitorOn,
        Start = Start.AddDays(day), Time = new(9, 1) };
    static string Dates(IEnumerable<int> offsets) => string.Join(",", offsets.Select(i => Start.AddDays(i).ToString("yyyy-MM-dd")));
    static Schedule Alternate(IEnumerable<int> offsets) => On() with
        { Name = "Early", Time = new(9, 0, 45), OnlyDates = true, Dates = Dates(offsets) };
    static Snapshot View(params Schedule[] rules) => new(new() { Version = 5, Rules = rules, Paused = false },
        Now.AddDays(-1), Now, true, true, true, [], [], "", 0, null);

    static ImportPreview Import(Snapshot view, Schedule[] rules, Guid? adjust = null, bool replace = false)
    {
        var file = ScheduleChanges.FromJson(Json.Write(new Configuration(1, view.Data.Settings, rules)));
        var preview = ScheduleChanges.Preview(view.Data, file, true, ImportMode.Preserve, false, view.Now, Zone,
            replace, adjust is { } id ? new HashSet<Guid> { id } : null, view);
        Assert.Null(preview.Error);
        Assert.NotNull(preview.Request);
        var saved = preview.Request.Rules!;
        Assert.Null(Validation.All(saved, view.Data.Settings));
        if (!replace) Assert.Equal(preview.Added, saved[view.Data.Rules.Length..]);
        return preview;
    }

    [Fact]
    public void AllSevenDayMasksFindTheFirstMissingOnAndNeverEnableAnUnresolvedOff()
    {
        var late = On(7);
        for (int mask = 0; mask < 128; mask++)
        {
            var covered = Enumerable.Range(0, 7).Where(i => (mask & (1 << i)) != 0).ToArray();
            var view = mask == 0 ? View(late) : View(late, Alternate(covered));
            var result = Import(view, [Off(), On()]);
            var row = result.Rows[0];
            var added = Assert.Single(result.Added);
            Assert.Equal(added, row.Added);
            Assert.Equal(late, result.Request!.Rules![0]);
            Assert.False(Assert.Single(result.Starts).Selected);
            if (mask == 127)
            {
                Assert.True(added.Enabled);
                Assert.Equal(Now.AddMinutes(1), result.Request.Until);
                Assert.Equal(Now.AddSeconds(105), row.FollowingOn);
                continue;
            }
            int hole = Enumerable.Range(0, 7).First(i => !covered.Contains(i));
            Assert.True(row.HeldOff && added.RequiresReview);
            Assert.False(added.Enabled || ScheduleChanges.CanQuickEnable(added));
            Assert.Null(row.FirstDisplay);
            Assert.Null(row.FollowingOn);
            Assert.Null(result.Request.Until);
            Assert.Equal(Now.AddDays(hole).AddMinutes(1), row.Recovery?.Off);
            Assert.Equal(Now.AddDays(hole).AddMinutes(2), row.Recovery?.Before);
            Assert.Contains(Dates([hole]) + " 09:01:00", row.Reason);
        }
    }

    [Fact]
    public void ExplicitStartRepairIsRecheckedAgainstLaterClaimsAndTemporarySkips()
    {
        var late = On(7);
        var view = View(late, Alternate([0]));
        var repaired = Import(view, [Off(), On()], late.Id);
        Assert.True(Assert.Single(repaired.Added).Enabled);
        Assert.True(Assert.Single(repaired.Starts).Selected);
        Assert.Equal(Start, repaired.Request!.Rules![0].Start);
        var claimed = view with { ClaimedSlots = [new(late.Id, [Start.DayNumber + 2])] };
        var row = Import(claimed, [Off(), On()], late.Id).Rows[0];
        Assert.True(row.HeldOff);
        Assert.Equal(Now.AddDays(2).AddMinutes(2), row.Recovery?.Before);
        var alternate = Alternate(Enumerable.Range(0, 7));
        var skipped = Import(View(late, alternate with { SkipUntil = Now.AddSeconds(105) }), [Off(), On()]);
        Assert.Equal(Now.AddMinutes(1), skipped.Rows[0].Recovery?.Off);
        var consumed = View(late, alternate) with { ClaimedSlots = [new(alternate.Id, [Start.DayNumber + 1])] };
        Assert.Equal(Now.AddDays(1).AddMinutes(1), Import(consumed, [Off(), On()]).Rows[0].Recovery?.Off);
    }

    [Fact]
    public void ReplacementAndEditDoNotMistakeASingleEarlyOnForALastingReplacement()
    {
        var off = Off();
        var on = On();
        var alt = Alternate([0]);
        var view = View(off, on, alt);
        var paused = view with { Data = view.Data with { Paused = true } };
        var row = Import(paused, [off, alt], replace: true).Rows[0];
        Assert.True(row.HeldOff);
        Assert.Equal(DisplayImpactKind.Missing, row.Recovery?.Kind);
        Assert.Equal(Now.AddDays(1).AddMinutes(1), row.Recovery?.Off);
        foreach (var draft in new[] { on with { Enabled = false }, on with { Display = null },
            on with { Display = Other }, on with { Trigger = Trigger.Idle }, on with { Action = ActionKind.Notice, Value = "text" } })
        {
            var risk = Assert.Single(DisplayRecovery.ForEdit(view.Data, draft, Now, Zone, view), c => c.Loss);
            Assert.Equal(row.Recovery, risk);
        }
        var manual = on with { Enabled = false };
        var missing = Import(View(manual, alt), [Off(), On()]);
        Assert.Equal(DisplayImpactKind.Missing, missing.Rows[0].Recovery?.Kind);
        Assert.True(Assert.Single(Import(View(), [Off()]).Added).Enabled);
    }

    [Fact]
    public void DayOffMasksRejectAllPartialChangesAndRecomputeAfterConsent()
    {
        int[] days = [1, 2, 3, 4];
        var off = Off() with { OnlyDates = true, Dates = Dates([.. days, 5]) };
        var on = On();
        for (int mask = 0; mask < 16; mask++)
        {
            var covered = days.Where(i => (mask & (1 << (i - 1))) != 0).ToArray();
            var view = mask == 0 ? View(off, on) : View(off, on, Alternate(covered));
            DayOffPlan Plan(bool review) => DayOffPlan.Create(view, [off.Id, on.Id], days.Select(Start.AddDays), Zone, review);
            var partial = Plan(false);
            if (mask == 15) Assert.Equal(1, partial.Applied);
            else
            {
                int hole = days.First(i => !covered.Contains(i));
                Assert.Equal(0, partial.Applied);
                Assert.Null(partial.Deadline);
                Assert.Same(view.Data.Rules, partial.Rules);
                Assert.Contains(Dates([hole]) + " 09:01:00", partial.Error);
                Assert.Equal(Now.AddDays(hole).AddMinutes(1), partial.Recovery[0].Off);
            }
            var both = Plan(true);
            Assert.True(both.SameReview(partial));
            Assert.Equal(2, both.Applied);
            Assert.Null(both.Error);
            Assert.Equal(Now.AddDays(1).AddMinutes(1), both.Deadline);
        }
    }

    [Fact]
    public void ReviewConsentCannotOverrideMissingHistoryOrAnOffThatCouldNotBeRemoved()
    {
        var off = Off() with { OnlyDates = true, Dates = Dates([1]) };
        var on = On();
        var view = View(off, on);
        DayOffPlan Plan(Snapshot input) => DayOffPlan.Create(input, [off.Id, on.Id], [Start.AddDays(1)], Zone, true, true);
        var blocked = Plan(view);
        Assert.Equal(DayOffStatus.Blocked, blocked.Items[0].Status);
        Assert.Equal(0, blocked.Applied);
        Assert.True(blocked.Recovery[0].Loss);
        Assert.Equal(1, Plan(view with { ClaimedSlots = [new(off.Id, [Start.DayNumber + 1])] }).Applied);
        foreach (var rule in view.Data.Rules)
        {
            var incomplete = Plan(view with { ClaimedSlots = [new(rule.Id, [], true)] });
            Assert.Equal(DisplayImpactKind.History, incomplete.Recovery[0].Kind);
            Assert.Null(incomplete.Deadline);
            Assert.Equal(0, incomplete.Applied);
        }
    }

    [Fact]
    public void PerRuleLimitAndSharedWorkLimitDoNotReturnACleanBillOfHealth()
    {
        var late = On(140);
        var fallback = Alternate(Enumerable.Range(0, 128));
        var many = Enumerable.Range(1, 40).Select(i => fallback with { Id = Guid.NewGuid(), Time = new(9, 0, i) });
        foreach (var view in new[] { View(late, fallback), View([late, .. many]) })
        {
            var result = Import(view, [Off(), On()]);
            var row = result.Rows[0];
            Assert.Equal(DisplayImpactKind.Limit, row.Recovery?.Kind);
            Assert.True(row.Recovery!.Off > Now);
            Assert.False(row.HeldOff || row.HistoryIncomplete || row.Added!.Enabled);
            Assert.Equal(ImportDisposition.Review, row.Status);
            Assert.True(row.Added!.RequiresReview);
            Assert.Null(result.Request!.Until);
            Assert.Null(row.FollowingOn);
        }
        var off = Off();
        var on = On();
        var input = View(off, on);
        var plan = DayOffPlan.Create(input, [on.Id], [Start.AddDays(200)], Zone);
        Assert.Equal(0, plan.Applied);
        Assert.Equal(DisplayImpactKind.Limit, plan.Recovery[0].Kind);
        Assert.Same(input.Data.Rules, plan.Rules);
        Assert.Null(plan.Deadline);
    }
}
