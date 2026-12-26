using WinAutoTask.Core;
using Xunit;

namespace WinAutoTask.Tests;

// Pure previews and the requests they would send. No service, display, or clock changes.
public sealed class ImportReliabilityTests
{
    static readonly DateOnly Friday = new(2027, 1, 1);
    static readonly DateTimeOffset Now = new(2027, 1, 1, 8, 59, 30, TimeSpan.Zero);
    const string Pair = "09:00:00:000//Monitor//Off//Friday\n09:01:00:000//Monitor//On//Friday";
    static Schedule Opening(int day = 0) => new()
    {
        Name = "Open", Enabled = true, Action = ActionKind.MonitorOn, Time = new(9, 1),
        Days = Planner.Bit(DayOfWeek.Friday), Start = Friday.AddDays(day), Revision = 4
    };
    static Schedule Closing() => Opening() with { Action = ActionKind.MonitorOff, Time = new(9, 0), Name = "Close" };
    static ImportPlan File(params Schedule[] rules) => ScheduleChanges.FromJson(Json.Write(new Configuration(1, new(), rules)));
    static ImportPreview Read(State state, ImportPlan file, bool json = true, bool match = false, bool settings = false,
        ImportMode mode = ImportMode.Preserve, Guid? adjust = null)
    {
        var result = ScheduleChanges.Preview(state, file, json, mode, settings, Now, TimeZoneInfo.Utc, match,
            adjust is { } id ? new HashSet<Guid> { id } : null);
        Assert.Null(result.Error);
        if (result.Request is { Rules: { } list } change)
            Assert.Null(Validation.All(list, change.Settings ?? state.Settings));
        return result;
    }

    [Fact]
    public void LaterLocalStartHoldsOnlyTheAffectedOffUntilExplicitlyAdjusted()
    {
        var later = Opening(7);
        var other = Opening() with { Name = "Other", Display = "0123456789ABCDEF", Time = new(9, 0, 30) };
        var state = new State { Version = 27, Rules = [other, later], Paused = false };
        var file = Migration.Parse(Pair, state.Settings, Friday);
        var held = Read(state, file, json: false);
        var off = Assert.Single(held.Added);
        Assert.True(held.Rows[0].HeldOff && off.RequiresReview);
        Assert.False(off.Enabled || ScheduleChanges.CanQuickEnable(off));
        Assert.Contains("2027-01-01 09:00", held.Rows[0].Reason);
        Assert.Contains("2027-01-01 09:01", held.Rows[0].Reason);
        Assert.Contains("2027-01-08 09:01", held.Rows[0].Reason);
        Assert.Equal(ImportDisposition.Conflict, held.Rows[1].Status);
        var option = Assert.Single(held.Starts);
        Assert.False(option.Selected);
        Assert.Equal(Now.AddSeconds(90), option.First);
        Assert.Equal(option.First.AddDays(7), option.Overlap);
        Assert.Equal(later, held.Request!.Rules![1]);
        Assert.Null(held.Request.Until);

        var resolved = Read(state, file, json: false, adjust: later.Id);
        Assert.True(Assert.Single(resolved.Starts).Selected);
        Assert.True(Assert.Single(resolved.Added).Enabled);
        var request = resolved.Request!;
        Assert.Equal(Operation.Save, request.Op);
        Assert.Equal(state.Version, request.Version);
        Assert.Equal(Now.AddSeconds(30), request.Until);
        Assert.Equal([other, later with { Start = Friday }, resolved.Added[0]], request.Rules!);
        var stored = Validation.WithRevisions(state, request.Rules!);
        Assert.Equal(later.Revision + 1, stored[1].Revision);
        Assert.Equal(Friday.AddDays(7), state.Rules[1].Start);
        var runs = Planner.Range(stored.Where(r => r.Display == null), Now, Now.AddDays(8), TimeZoneInfo.Utc);
        Assert.Equal([ActionKind.MonitorOff, ActionKind.MonitorOn, ActionKind.MonitorOff, ActionKind.MonitorOn],
            runs.Select(o => o.Rule.Action));
        Assert.Empty(Read(state, file, json: false, mode: ImportMode.Disabled, adjust: later.Id).Starts);
    }

    [Fact]
    public void StartOnlyEditHasItsOwnDeadlineAndCannotOverrideSkipsOrAnotherReservation()
    {
        var local = Opening(7);
        var state = new State { Rules = [local] };
        var change = Read(state, File(Opening()), adjust: local.Id);
        Assert.Empty(change.Added);
        Assert.Equal(Now.AddSeconds(90), change.Request!.Until);
        Assert.Equal(local with { Start = Friday }, Assert.Single(change.Request.Rules!));
        var clashing = Opening() with { Trigger = Trigger.Once, Action = ActionKind.MonitorOff };
        foreach (var rules in new Schedule[][]
        {
            [local with { SkipUntil = Now.AddMinutes(2) }], [local, clashing],
            [local with { Enabled = false }], [local with { Enabled = false, RequiresReview = true, Start = Friday }]
        })
        {
            var blocked = Read(state with { Rules = rules }, File(Closing(), Opening()), adjust: local.Id);
            Assert.Empty(blocked.Starts);
            Assert.True(blocked.Rows[0].HeldOff);
            Assert.Equal(rules, blocked.Request!.Rules![..rules.Length]);
        }
    }

    [Fact]
    public void CompareTheFirstEligibleDateAndRespectAnAlternativeOnForTheExactTarget()
    {
        var local = Opening(7) with { Dates = "2027-01-01" };
        var state = new State { Rules = [local] };
        var wanted = local with { Start = Friday.AddDays(-30) };
        var same = Read(state, File(wanted));
        Assert.Empty(same.Starts);
        Assert.Equal(ImportDisposition.Duplicate, Assert.Single(same.Rows).Status);
        Assert.Equal(0, Read(state, File(wanted), match: true).Diff!.Changes);
        var alternate = Opening() with { Trigger = Trigger.Once, Time = new(9, 0, 45) };
        var available = Read(state with { Rules = [Opening(7), alternate] }, File(Closing(), Opening()));
        Assert.True(Assert.Single(available.Added).Enabled);
        var otherOff = Closing() with { Time = new(9, 2) };
        var afterMissingOn = Read(state with { Rules = [Opening(7)] }, File(otherOff, Opening()));
        Assert.True(Assert.Single(afterMissingOn.Added).Enabled);
    }

    [Fact]
    public void UnsortedOffRowsAdvancePastEachOnAndStayInSourceOrder()
    {
        var local = Opening(7);
        var state = new State { Rules = [local] };
        var late = Closing() with { Time = new(9, 2) };
        var early = Closing() with { Time = new(8, 59, 45) };
        var file = File(late, Closing(), Opening(), early);
        var preview = Read(state, file);
        Assert.Equal([1, 2, 3, 4], preview.Rows.Select(r => r.Source.Line));
        Assert.Equal([false, true, false, true], preview.Rows.Select(r => r.HeldOff));
        Assert.Equal(late.Time, Assert.Single(preview.Added, r => r.Enabled).Time);
        Assert.Equal(Now.AddSeconds(150), preview.Request!.Until);
        var resolved = Read(state, file, adjust: local.Id);
        Assert.All(resolved.Added, rule => Assert.True(rule.Enabled));
        Assert.Equal(Now.AddSeconds(15), resolved.Request!.Until);
    }

    [Fact]
    public void AdjustmentUsesLocalDayEvenWhenTheUtcDayIsDifferent()
    {
        var zone = TimeZoneInfo.CreateCustomTimeZone("Test", TimeSpan.FromHours(10), "Test", "Test");
        var now = Now.AddHours(-10);
        var later = Opening(7);
        var result = ScheduleChanges.Preview(new State { Rules = [later] }, File(Opening()), true, ImportMode.Preserve,
            false, now, zone, adjustStarts: new HashSet<Guid> { later.Id });
        Assert.Equal(Friday, Assert.Single(result.Starts).After.Start);
        Assert.Equal(now.AddSeconds(90), result.Request!.Until);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(7)]
    public void AlreadyClaimedLocalOnCannotStandInForTheFirstOpening(int start)
    {
        var on = Opening(start);
        var state = new State { Rules = [on] };
        var view = new Snapshot(state, Now.AddDays(-1), Now, true, true, true, [], [], "", 0, null)
            { ClaimedSlots = [new(on.Id, [Friday.DayNumber])] };
        var preview = ScheduleChanges.Preview(state, File(Closing(), Opening()), true, ImportMode.Preserve, false,
            Now, TimeZoneInfo.Utc, adjustStarts: new HashSet<Guid> { on.Id }, basis: view);
        Assert.Empty(preview.Starts);
        Assert.True(preview.Rows[0].HeldOff);
        Assert.Equal(on, preview.Request!.Rules![0]);
        Assert.False(Assert.Single(preview.Added).Enabled);
    }

    static ImportPreview WithClaims(Schedule[] rules, ImportPlan file, CalendarClaims claim,
        bool match = true, Guid? adjust = null, bool settings = false)
    {
        var state = new State { Rules = rules, Version = 32 };
        var view = new Snapshot(state, Now.AddDays(-1), Now, true, true, true, [], [], "", 0, null)
            { ClaimedSlots = [claim] };
        var result = ScheduleChanges.Preview(state, file, true, ImportMode.Preserve, settings, Now, TimeZoneInfo.Utc, match,
            adjust is { } id ? new HashSet<Guid> { id } : null, view);
        Assert.Null(result.Error);
        return result;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MatchRemovingOnHoldsOffWhenEitherHistoryIsIncomplete(bool offUnknown)
    {
        var off = Closing();
        var on = Opening();
        var other = Closing() with { Display = "0123456789ABCDEF", Time = new(10, 0) };
        var result = WithClaims([off, on, other], File(off, other), new(offUnknown ? off.Id : on.Id, [], true));
        var held = result.Rows[0];
        Assert.True(held.HeldOff && held.HistoryIncomplete);
        Assert.False(string.IsNullOrEmpty(held.Reason));
        Assert.Null(held.FollowingOn);
        Assert.Equal(off with { Enabled = false, RequiresReview = true }, result.Request!.Rules![0]);
        Assert.Equal(other, result.Request.Rules[1]);
        var entry = Assert.Single(result.Diff!.Entries, e => e.Change == ImportChange.Update);
        Assert.True(entry.Held);
        Assert.Equal(held.Reason, entry.Reason);
        Assert.Equal(1, result.Diff.Removed);
    }

    [Fact]
    public void AnIncompleteUnchangedPairDoesNotTurnSettingsOnlyIntoReplacement()
    {
        var off = Closing();
        var on = Opening();
        var file = ScheduleChanges.FromJson(Json.Write(new Configuration(1, new(DoubleClick: true), [on, off])));
        var preview = WithClaims([off, on], file, new(off.Id, [], true), settings: true);
        Assert.Equal(0, preview.Diff!.Changes);
        Assert.Equal(Operation.Settings, preview.Request!.Op);
        Assert.Null(preview.Request.Rules);
        Assert.True(preview.Rows[1].HistoryIncomplete);
        Assert.False(preview.Rows[1].HeldOff);
    }

    [Fact]
    public void IncompleteOnCannotBeAdvancedEvenWithAnOldSelection()
    {
        var on = Opening(7);
        var file = File(Closing(), Opening());
        var preview = WithClaims([on], file, new(on.Id, [], true), match: false, adjust: on.Id);
        Assert.Empty(preview.Starts);
        Assert.True(preview.Rows[0].HeldOff && preview.Rows[0].HistoryIncomplete);
        Assert.Equal(on, preview.Request!.Rules![0]);
        Assert.True(preview.Rows[1].HistoryIncomplete);
    }

    [Fact]
    public void RetimedOffWithUnverifiedHistoryIsHeldEvenWhenActivationReturnedNoFutureDate()
    {
        var oldOff = Closing() with { Time = new(8, 58) };
        var on = Opening();
        var preview = WithClaims([oldOff, on], File(Closing(), on), new(oldOff.Id, [], true, oldOff.Time));
        Assert.True(preview.Rows[0].HeldOff && preview.Rows[0].HistoryIncomplete);
        Assert.Equal(oldOff.Id, preview.Request!.Rules![0].Id);
        Assert.False(preview.Request.Rules[0].Enabled);
        Assert.True(preview.Request.Rules[0].RequiresReview);
        Assert.Equal(on, preview.Request.Rules[1]);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void RetimedOnChecksItsOwnLocalHistoryBeforeBeingPaired(bool incomplete, bool candidateUsed)
    {
        var oldOn = Opening() with { Time = new(9, 2) };
        var proposed = Opening();
        var claim = new CalendarClaims(oldOn.Id, [Friday.DayNumber], incomplete, oldOn.Time)
        {
            Other = candidateUsed ? [CalendarClaims.Slot(Friday.DayNumber, proposed.Time)] : []
        };
        var preview = WithClaims([oldOn], File(Closing(), proposed), claim);
        Assert.Equal(oldOn.Id, preview.Request!.Rules![1].Id);
        Assert.Equal(!incomplete, preview.Request.Rules[1].Enabled);
        Assert.Equal(incomplete || candidateUsed, preview.Rows[0].HeldOff);
        Assert.Equal(incomplete, preview.Rows[0].HistoryIncomplete);
        Assert.Equal(incomplete || candidateUsed ? null : Now.AddSeconds(90), preview.Rows[0].FollowingOn);
    }

    [Fact]
    public void DisplayDatesIncludeTheSelectedStartWaitAndTheNextAutomaticOn()
    {
        var state = new State { Paused = false, Settings = new(StartWait: 120) };
        var view = new Snapshot(state, Now, Now, true, true, true, [], [], "", 0, null);
        var file = File(Closing(), Opening());
        foreach (bool apply in new[] { false, true })
        {
            var preview = ScheduleChanges.Preview(state, file, true, ImportMode.Preserve, apply, Now, TimeZoneInfo.Utc, basis: view);
            var off = Now.AddSeconds(30).AddDays(apply ? 0 : 7);
            Assert.Equal(off, preview.Rows[0].FirstDisplay);
            Assert.Equal(off.AddMinutes(1), preview.Rows[0].FollowingOn);
            Assert.Equal(preview.Rows[0].FollowingOn, preview.Rows[1].FirstDisplay);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DraftAndPermittedOnAreIndependentOfFileOrder(bool match)
    {
        var draft = Opening(7) with { Enabled = false, RequiresReview = true, Name = "Draft" };
        var live = Opening();
        foreach (var file in new[] { File(draft, live), File(live, draft) })
        {
            var review = Read(new(), file, match: match, mode: ImportMode.EnableEligible);
            Assert.Equal(file.Rules.Select(r => r.Name), review.Added.Select(r => r.Name));
            var enabled = Assert.Single(review.Added, r => r.Enabled);
            Assert.Equal(live.Name, enabled.Name);
            Assert.True(Assert.Single(review.Added, r => !r.Enabled).RequiresReview);
            Assert.Equal(Now.AddSeconds(90), review.Request!.Until);
        }
        var localDraft = Read(new State { Rules = [draft] }, File(live));
        Assert.True(Assert.Single(localDraft.Added).Enabled);
        Assert.Equal(draft, localDraft.Request!.Rules![0]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EarlierPermittedStartWinsInEitherOrderAndLaterRunsNeverDouble(bool match)
    {
        var early = Opening();
        var late = Opening(7);
        foreach (var file in new[] { File(early, late), File(late, early) })
        {
            var preview = Read(new(), file, match: match);
            var active = Assert.Single(preview.Added, r => r.Enabled);
            Assert.Equal(Friday, active.Start);
            Assert.Equal(2, Planner.Range(preview.Added, Now, Now.AddDays(8), TimeZoneInfo.Utc).Count());
        }
    }

    [Fact]
    public void MatchingAChangedStartKeepsLocalIdentityAndProtectsLostOnDuringRemoval()
    {
        var late = Opening(7);
        var match = Read(new State { Rules = [late] }, File(Opening() with { Name = "Earlier" }), match: true);
        Assert.Equal(late with { Start = Friday, Name = "Earlier" }, Assert.Single(match.Replacement!));
        Assert.Equal(ImportFields.Timing | ImportFields.Name, Assert.Single(match.Diff!.Entries).Fields);
        var off = Closing();
        var removed = Read(new State { Rules = [off, Opening()] }, File(off), match: true);
        Assert.True(Assert.Single(removed.Rows).HeldOff);
        Assert.False(Assert.Single(removed.Request!.Rules!).Enabled);
        Assert.Equal(1, removed.Diff!.Removed);
        Assert.Equal(1, removed.Diff.Updated);
    }

    [Theory]
    [InlineData(Trigger.AfterBoot)]
    [InlineData(Trigger.Idle)]
    public void HiddenCalendarFieldsDoNotRepeatAConditionalNotice(Trigger trigger)
    {
        var notice = Opening() with { Trigger = trigger, Action = ActionKind.Notice, Value = "Notice", Minutes = 5 };
        var remote = notice with { Id = Guid.NewGuid(), Start = Friday.AddDays(-2), Time = new(14, 5), Days = 127,
            Interval = 3, Hotkey = "Ctrl+Alt+M", Warn = !notice.Warn };
        var state = new State { Rules = [notice] };
        Assert.Empty(Read(state, File(remote)).Added);
        Assert.Equal(0, Read(state, File(remote), match: true).Diff!.Changes);
        Assert.True(Assert.Single(Read(state, File(remote with { Minutes = 6 })).Added).Enabled);
    }

    [Fact]
    public void DisabledHotkeyCannotBeBypassedByDateAliasOrChangedTarget()
    {
        var file = Migration.Parse("MonitorOffKeys:Ctrl+Alt+M", new(), Friday.AddDays(-1));
        var disabled = Assert.Single(Read(new(), file, json: false, mode: ImportMode.Disabled).Added);
        var state = new State { Rules = [disabled] };
        var tomorrow = Migration.Parse("MonitorOffKeys:Alt.Control.M", new(), Friday);
        var repeat = Read(state, tomorrow, json: false);
        Assert.Equal(ImportDisposition.Duplicate, Assert.Single(repeat.Rows).Status);
        Assert.Contains(disabled.Name, repeat.Rows[0].Reason);
        Assert.Null(repeat.Request);
        var another = disabled with { Enabled = true, Action = ActionKind.MonitorOn, Display = "0123456789ABCDEF" };
        Assert.Null(Read(state, File(another)).Request);
        var match = Read(state, File(another, disabled), match: true);
        Assert.True(match.Diff!.Entries[0].Held);
        Assert.All(match.Request!.Rules!, rule => Assert.False(rule.Enabled));
        var explicitUpdate = Read(state, File(disabled with { Enabled = true }), match: true);
        Assert.Equal(ImportFields.Enabled, Assert.Single(explicitUpdate.Diff!.Entries).Fields);
        Assert.Equal(disabled.Id, Assert.Single(explicitUpdate.Request!.Rules!).Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PartialSettingsOnlyUseSettingsOperationWithoutReorderingSchedules(bool match)
    {
        var current = new Preferences(StartWait: 120, EarlyNotice: true, IgnoreKana: false);
        var state = new State { Rules = [Closing(), Opening()], Version = 41, Settings = current };
        var plan = ScheduleChanges.FromJson("""{"Format":1,"Settings":{"DoubleClick":true},"Rules":""" +
            Json.Write(state.Rules.Reverse().ToArray()) + "}");
        Assert.Null(Read(state, plan, match: match).Request);
        var preview = Read(state, plan, match: match, settings: true);
        if (match) Assert.Equal(0, preview.Diff!.Changes);
        Assert.Null(preview.Replacement);
        Assert.Empty(preview.Added);
        var request = preview.Request!;
        Assert.Equal(Operation.Settings, request.Op);
        Assert.Equal(current with { DoubleClick = true }, request.Settings);
        Assert.Equal(41, request.Version);
        Assert.Null(request.Rules);
        Assert.Null(request.Until);
        var defaults = ScheduleChanges.FromJson("""
            {"Format":1,"Settings":{"StartWait":0,"EarlyNotice":false,"IgnoreKana":true},"Rules":[]}
            """);
        Assert.Equal(new Preferences(), Read(state, defaults, settings: true).Request!.Settings);
        Assert.Equal(Operation.Settings, Read(state with { Rules = [] }, defaults, match: true, settings: true).Request!.Op);
        Assert.Equal(current, ScheduleChanges.FromJson("""{"Format":1,"Settings":{},"Rules":[]}""").SettingsFor(current));
    }
}
