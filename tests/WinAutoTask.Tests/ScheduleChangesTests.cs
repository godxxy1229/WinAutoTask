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
}
