using WinAutoTask.Core;
using Xunit;

namespace WinAutoTask.Tests;

public sealed class ScheduleChangesTests
{
    static readonly DateTimeOffset Now = new(2027, 1, 10, 1, 0, 0, TimeSpan.Zero);
    static readonly DateOnly Today = DateOnly.FromDateTime(Now.DateTime);
    static Schedule Rule(int hour, bool enabled = false) => new()
    {
        Name = "Example", Enabled = enabled, Start = Today, Time = new(hour, 0),
        Action = ActionKind.MonitorOff
    };
    static ImportPlan JsonPlan(params Schedule[] rules) =>
        ScheduleChanges.FromJson(Json.Write(new Configuration(1, new(), rules)));
    static ImportPreview Preview(ImportPlan plan, ImportMode mode = ImportMode.Preserve, State? state = null,
        bool json = true, bool settings = false) =>
        ScheduleChanges.Preview(state ?? new(), plan, json, mode, settings, Now, TimeZoneInfo.Utc);
    static State Paused(params Schedule[] rules) => new() { Paused = true, Rules = rules };
    static ImportPreview Match(State state, ImportPlan plan, ImportMode mode = ImportMode.Preserve, bool settings = false) =>
        ScheduleChanges.Preview(state, plan, true, mode, settings, Now, TimeZoneInfo.Utc, replace: true);
    // What the service stores after a save. An unchanged record keeps its revision.
    static State Saved(State before, Schedule[] rules)
    {
        var old = before.Rules.ToDictionary(r => r.Id);
        return before with
        {
            Version = before.Version + 1,
            Rules = rules.Select(r => r with { Revision = old.TryGetValue(r.Id, out var o) ? o == r ? o.Revision : o.Revision + 1 : 1 }).ToArray()
        };
    }
    // The service accepts an enabled action that needs review only as the unchanged local record.
    static void ServiceAccepts(State before, Schedule[] rules)
    {
        Assert.Null(Validation.All(rules, before.Settings));
        var local = before.Rules.ToDictionary(r => r.Id);
        Assert.All(rules.Where(r => r.Enabled && !ScheduleChanges.CanQuickEnable(r)), r => Assert.Equal(local.GetValueOrDefault(r.Id), r));
    }

    [Fact]
    public void LegacyNineMonitorTimesAreReadyButDoNotResumeTheService()
    {
        var text = string.Join("\n", Enumerable.Range(8,9).Select(i =>
            $"{i:00}:00:00:000//Monitor//{(i == 8 ? "On" : "Off")}//Monday.Tuesday.Friday"));
        var state = new State();
        var plan = Migration.Parse(text, state.Settings, Today);
        var result = Preview(plan, json: false, state: state);
        Assert.Null(result.Error);
        Assert.Equal(9, result.Added.Length);
        Assert.Equal(8, result.Added.Count(r => r.Action == ActionKind.MonitorOff));
        Assert.All(result.Added, r => Assert.True(r.Enabled));
        Assert.All(Preview(plan, ImportMode.Disabled, json: false).Added, r => Assert.False(r.Enabled));
        Assert.True(state.Paused);
        Assert.Empty(state.Rules);
    }

    [Theory]
    [InlineData(ImportMode.Preserve, true, false)]
    [InlineData(ImportMode.EnableEligible, true, true)]
    [InlineData(ImportMode.Disabled, false, false)]
    public void JsonPreservesEnabledAndRegeneratesIdentity(ImportMode mode, bool first, bool second)
    {
        var r = Rule(8,true) with { Revision = 5 };
        var plan = JsonPlan(r, Rule(9));
        var result = Preview(plan, mode);
        Assert.Null(result.Error);
        Assert.Equal(first, result.Added[0].Enabled);
        Assert.Equal(second, result.Added[1].Enabled);
        Assert.NotEqual(r.Id, result.Added[0].Id);
        Assert.Equal(0, result.Added[0].Revision);
    }

    [Fact]
    public void QuickEnableRequiresAnExplicitAllowListEvenIfSourceSaysEnabled()
    {
        foreach (var kind in Enum.GetValues<ActionKind>())
        {
            var expected = kind is ActionKind.MonitorOn or ActionKind.MonitorOff or ActionKind.Volume or ActionKind.Sound or ActionKind.Notice;
            var rule = Rule(9,true) with { Action = kind };
            Assert.Equal(expected, ScheduleChanges.CanQuickEnable(rule));
        }
        var risky = new[] { Rule(8,true) with { Action = ActionKind.Shutdown },
            Rule(9,true) with { Action = ActionKind.Launch, Value = @"C:\Example\test.exe" },
            Rule(10,true) with { Action = ActionKind.Keys, Value = "Ctrl.A" },
            Rule(11,true) with { Action = ActionKind.Wake }, Rule(12,true) with { Action = ActionKind.SyncTime } };
        foreach (var mode in Enum.GetValues<ImportMode>())
        {
            var result = Preview(JsonPlan(risky), mode);
            Assert.Equal(5, result.Added.Length);
            Assert.All(result.Rows, r => { Assert.Equal(ImportDisposition.Review, r.Status); Assert.False(r.Added!.Enabled); });
        }
    }

    [Fact]
    public void ExistingAndEarlierRowsWinAndConflictsStayOff()
    {
        var existing = Rule(9,true);
        var state = new State { Rules = [existing] };
        var result = Preview(JsonPlan(Rule(9), Rule(9,true) with { Action = ActionKind.MonitorOn },
            Rule(10,true), Rule(10,true) with { Action = ActionKind.MonitorOn },
            Rule(8,true) with { Trigger = Trigger.Once, Start = Today.AddDays(-1) }), state: state);
        Assert.Null(result.Error);
        Assert.Equal(ImportDisposition.Duplicate, result.Rows[0].Status);
        Assert.Equal(4, result.Added.Length);
        Assert.Single(result.Added, r => r.Enabled);
        Assert.All(result.Rows.Where(r => r.Status == ImportDisposition.Conflict), r =>
        { Assert.False(r.Added!.Enabled); Assert.NotNull(r.Reason); });
        Assert.True(existing.Enabled);
    }

    [Fact]
    public void ExpiredScheduleExplainsWhyItCannotBeSwitchedOn()
    {
        var rule = Rule(8) with { Trigger = Trigger.Once, Start = Today.AddDays(-1) };
        var plan = ScheduleChanges.Enable(new State { Rules = [rule] }, [rule.Id], Now, TimeZoneInfo.Utc);
        Assert.Equal(0, plan.Changed);
        Assert.Equal(I18n.T("미래의 시각을 선택하세요."), plan.FirstConflict);
    }

    [Fact]
    public void FilteredEnableLeavesOtherRowsAndReviewItemsAlone()
    {
        var a = Rule(9); var b = Rule(10);
        var c = Rule(11) with { Action = ActionKind.Restart };
        var d = Rule(9) with { Action = ActionKind.MonitorOn };
        var state = new State { Rules = [a, b, c, d] };
        var plan = ScheduleChanges.Enable(state, [a.Id,a.Id,c.Id,d.Id], Now, TimeZoneInfo.Utc);
        Assert.Equal((1,1,1), (plan.Changed, plan.Review, plan.Conflicts));
        Assert.True(plan.Rules[0].Enabled);
        Assert.All(plan.Rules.Skip(1), r => Assert.False(r.Enabled));
        Assert.All(state.Rules, r => Assert.False(r.Enabled));
    }

    [Fact]
    public void ProgramOptionsAreOptInAndPreviewUsesTheSelectedValues()
    {
        var plan = Migration.Parse("KanaModeDisable:False\nMonitorOffKeys:Ctrl+KanaMode",new(),Today);
        Assert.Single(Preview(plan, json:false).Rows);
        Assert.False(Assert.Single(Preview(plan, json:false).Added).Enabled);
        Assert.True(Assert.Single(Preview(plan, json:false, settings:true).Added).Enabled);
        var active = new State { Rules = [plan.Rules.Single() with { Enabled = true }], Settings = plan.Settings };
        Assert.NotNull(Preview(JsonPlan(),state:active,settings:true).Error);
        Assert.Null(Preview(JsonPlan(),state:active).Error);
    }

    [Fact]
    public void InvalidJsonCannotSilentlyCreateAnEnabledDisplaySchedule()
    {
        Assert.Throws<InvalidDataException>(() => ScheduleChanges.FromJson("""{"Format":1,"Settings":{},"Rules":[{"Name":"Unknown","Enabled":true}]}"""));
        Assert.Throws<InvalidDataException>(() => ScheduleChanges.FromJson("""{"Format":1,"Settings":{},"Rules":[null]}"""));
    }

    [Fact]
    public void RepeatedMembersAndOtherFormatsAreRejectedWithAReason()
    {
        foreach (var text in new[]
        {
            """{"Format":1,"Settings":{},"Rules":[{"Name":"A","Action":"Notice","Value":"Hi","Action":"Shutdown"}]}""",
            """{"Format":2,"Settings":{},"Rules":[]}""",
            """{"Format":1,"Settings":{},"Rules":[{"Name":"A","Action":"Unknown"}]}"""
        })
        {
            var error = Assert.Throws<InvalidDataException>(() => ScheduleChanges.FromJson(text));
            Assert.NotEqual(new InvalidDataException().Message, error.Message);
        }
    }

    [Fact]
    public void MatchingAFileCountsEachChangeAndKeepsLocalIds()
    {
        var keep = Rule(8, true) with { Name = "Keep", Revision = 4 };
        var rename = Rule(9) with { Name = "Old name", Action = ActionKind.MonitorOn, Revision = 2 };
        var moved = Rule(10, true) with { Name = "Moved", Action = ActionKind.Notice, Value = "Hello", Revision = 7 };
        var gone = Rule(11, true) with { Name = "Gone", Action = ActionKind.Volume, Value = "30" };
        var fresh = Rule(12, true) with { Name = "Fresh", Action = ActionKind.Sound, Value = @"C:\Media\chime.wav" };
        var state = Paused(keep, rename, moved, gone);
        var result = Match(state, JsonPlan(keep with { Id = Guid.NewGuid(), Revision = 0 }, rename with { Name = "New name" },
            moved with { Time = new(10, 30) }, fresh));
        Assert.Null(result.Error);
        var diff = result.Diff!;
        Assert.Equal((1, 2, 1, 1, 4), (diff.Added, diff.Updated, diff.Unchanged, diff.Removed, diff.Changes));
        var list = result.Replacement!;
        Assert.Equal(["Keep", "New name", "Moved", "Fresh"], list.Select(r => r.Name));
        Assert.Equal(keep, list[0]);
        Assert.Equal((rename.Id, 2, false), (list[1].Id, list[1].Revision, list[1].Enabled));
        Assert.Equal((moved.Id, new TimeOnly(10, 30), true), (list[2].Id, list[2].Time, list[2].Enabled));
        Assert.Equal(ImportFields.Name, diff.Entries.Single(e => e.Before == rename).Fields);
        Assert.Equal(ImportFields.Timing, diff.Entries.Single(e => e.Before == moved).Fields);
        var removal = Assert.Single(diff.Entries, e => e.Change == ImportChange.Remove);
        Assert.Equal((gone, 0), (removal.Before, removal.Line));
        Assert.DoesNotContain(list, r => r.Id == gone.Id);
        var added = Assert.Single(result.Added);
        Assert.Equal(list[3], added);
        Assert.Equal(0, added.Revision);
        Assert.DoesNotContain(state.Rules, r => r.Id == added.Id);
        Assert.Equal(4, result.Rows.Length);
        ServiceAccepts(state, list);
    }

    [Theory]
    [InlineData(ImportMode.Preserve)]
    [InlineData(ImportMode.EnableEligible)]
    [InlineData(ImportMode.Disabled)]
    public void MatchingTheSameFileAgainChangesNothing(ImportMode mode)
    {
        var shutdown = Rule(22, true) with { Name = "Shutdown", Action = ActionKind.Shutdown };
        var display = Rule(7, true) with { Name = "Display", SkipUntil = Now.AddDays(1) };
        var notice = Rule(9) with { Name = "Notice", Action = ActionKind.Notice, Value = "Stand up" };
        var state = Paused(shutdown, display, notice);
        var file = JsonPlan(
            shutdown with { Time = new(23, 0) },
            display with { SkipUntil = Now.AddDays(3) },
            notice with { Time = new(9, 30), Enabled = true },
            Rule(10, true) with { Name = "Display later" },
            Rule(7, true) with { Name = "Clash", Action = ActionKind.MonitorOn },
            Rule(8, true) with { Name = "Past", Trigger = Trigger.Once, Start = Today.AddDays(-1) },
            Rule(6, true) with { Name = "App", Action = ActionKind.Launch, Value = @"C:\Tools\app.exe" });
        var first = Match(state, file, mode);
        Assert.Null(first.Error);
        Assert.True(first.Diff!.Changes > 0);
        ServiceAccepts(state, first.Replacement!);
        var saved = Saved(state, first.Replacement!);
        var second = Match(saved, file, mode);
        Assert.Null(second.Error);
        Assert.Equal(0, second.Diff!.Changes);
        Assert.Equal(saved.Rules, second.Replacement!);
        Assert.Empty(second.Added);
        Assert.Equal(mode != ImportMode.Disabled, saved.Rules[1] is { Enabled: true, SkipUntil: not null });
    }

    [Fact]
    public void MatchingNeverNewlyTurnsOnAnActionThatNeedsReview()
    {
        var running = Rule(20, true) with { Name = "Backup", Action = ActionKind.Launch, Value = @"C:\Tools\backup.exe" };
        var idle = Rule(21) with { Name = "Restart", Action = ActionKind.Restart };
        var night = Rule(22, true) with { Name = "Night", Action = ActionKind.Shutdown };
        var state = Paused(running, idle, night);
        // The last item reuses the local ID with another program. IDs in a file never select a local schedule.
        var result = Match(state, JsonPlan(running, idle with { Enabled = true }, night with { Name = "Night shutdown" },
            running with { Name = "Other", Value = @"C:\Tools\other.exe" }), ImportMode.EnableEligible);
        Assert.Null(result.Error);
        var list = result.Replacement!;
        Assert.Equal(running, list[0]);
        Assert.Equal((idle.Id, false), (list[1].Id, list[1].Enabled));
        Assert.Equal((night.Id, false), (list[2].Id, list[2].Enabled));
        Assert.NotEqual(running.Id, list[3].Id);
        Assert.False(list[3].Enabled);
        Assert.Equal([ImportChange.Unchanged, ImportChange.Unchanged, ImportChange.Update, ImportChange.Add], result.Diff!.Entries.Select(e => e.Change));
        Assert.Equal([false, true, true, true], result.Diff.Entries.Select(e => e.Held));
        Assert.All(result.Diff.Entries.Skip(1), e => Assert.Equal(I18n.T("개별 편집에서 동작을 확인한 후 켜세요."), e.Reason));
        ServiceAccepts(state, list);
        Assert.All(Match(state, JsonPlan(running), ImportMode.Disabled).Replacement!, r => Assert.False(r.Enabled));
    }

    [Fact]
    public void MatchingRejectsUnclearInputAndNeedsAnIndefinitePause()
    {
        var rule = Rule(9);
        var paused = Paused(rule);
        static void Rejected(ImportPreview preview)
        {
            Assert.NotNull(preview.Error);
            Assert.Null(preview.Replacement);
        }
        Rejected(Match(paused, JsonPlan()));
        var twice = Match(paused, JsonPlan(rule, rule with { Name = "Same thing", Enabled = true }));
        Rejected(twice);
        Assert.Equal(ImportDisposition.Duplicate, twice.Rows[1].Status);
        var invalid = Match(paused, JsonPlan(rule, Rule(10) with { Action = ActionKind.Volume, Value = "loud" }));
        Rejected(invalid);
        Assert.Equal(ImportDisposition.Excluded, invalid.Rows[1].Status);
        Assert.Equal(ImportChange.Unchanged, Assert.Single(invalid.Diff!.Entries).Change);
        Rejected(Match(paused with { Paused = false }, JsonPlan(rule)));
        Rejected(Match(paused with { Until = Now.AddHours(1) }, JsonPlan(rule)));
        Rejected(ScheduleChanges.Preview(paused, Migration.Parse("09:00:00:000//Monitor//Off//Monday", new(), Today), false,
            ImportMode.Preserve, false, Now, TimeZoneInfo.Utc, replace: true));
        var same = Match(paused, JsonPlan(rule));
        Assert.Null(same.Error);
        Assert.Equal(0, same.Diff!.Changes);
        // Adding is unchanged. A repeated item is still only skipped there.
        var append = Preview(JsonPlan(rule, rule with { Name = "Same thing" }), state: paused with { Paused = false });
        Assert.Null(append.Error);
        Assert.Null(append.Replacement);
        Assert.Null(append.Diff);
        Assert.Empty(append.Added);
    }

    [Fact]
    public void TemporarySkipsStayOnThisPcAndDateExceptionsAreKept()
    {
        var skipped = Rule(9, true) with { Name = "Skipped", SkipUntil = Now.AddDays(2) };
        var holiday = Rule(10) with { Name = "Holidays", Action = ActionKind.MonitorOn, Dates = "2027-02-01" };
        var listed = Rule(11) with { Name = "Listed", Action = ActionKind.Notice, Value = "Hi", Dates = "2027-03-01,2027-03-02", OnlyDates = true };
        var state = Paused(skipped, holiday, listed);
        var file = JsonPlan(skipped with { SkipUntil = Now.AddDays(9) }, holiday, listed with { Dates = "2027-03-02" },
            Rule(12) with { Name = "New", SkipUntil = Now.AddDays(9) });
        Assert.All(file.Rules, r => Assert.Null(r.SkipUntil));
        var result = Match(state, file);
        Assert.Null(result.Error);
        var list = result.Replacement!;
        Assert.Equal(skipped, list[0]);
        Assert.Equal(holiday, list[1]);
        Assert.Equal((listed.Id, "2027-03-02", true), (list[2].Id, list[2].Dates, list[2].OnlyDates));
        Assert.Equal(ImportFields.Timing, result.Diff!.Entries.Single(e => e.Before == listed).Fields);
        Assert.Null(list[3].SkipUntil);
        Assert.All(Preview(file).Added, r => Assert.Null(r.SkipUntil));
        // A new time is a new occurrence, so the skip set for the old time is cleared and reported.
        var moved = Assert.Single(Match(state, JsonPlan(skipped with { Time = new(9, 30) })).Diff!.Entries, e => e.Before == skipped);
        Assert.Equal(ImportFields.Timing | ImportFields.Skip, moved.Fields);
        Assert.Null(moved.After!.SkipUntil);
    }

    [Fact]
    public void LocalCopiesOfOneScheduleKeepTheClosestMatch()
    {
        var first = Rule(9) with { Name = "First" };
        var second = Rule(9) with { Name = "Second" };
        var result = Match(Paused(first, second), JsonPlan(second));
        Assert.Equal(second, Assert.Single(result.Replacement!));
        Assert.Equal(first, Assert.Single(result.Diff!.Entries, e => e.Change == ImportChange.Remove).Before);
    }

    [Fact]
    public void FileSettingsApplyToTheMatchedList()
    {
        var hotkey = new Schedule { Name = "Kana", Trigger = Trigger.Hotkey, Hotkey = "Ctrl.KanaMode", Enabled = true, Start = Today };
        var state = Paused(hotkey) with { Settings = new(IgnoreKana: false) };
        var plan = ScheduleChanges.FromJson(Json.Write(new Configuration(1, new(IgnoreKana: true), [hotkey])));
        Assert.Equal(0, Match(state, plan).Diff!.Changes);
        var strict = Match(state, plan, settings: true);
        Assert.Null(strict.Error);
        Assert.False(Assert.Single(strict.Replacement!).Enabled);
        Assert.True(Assert.Single(strict.Diff!.Entries).Held);
    }
}
