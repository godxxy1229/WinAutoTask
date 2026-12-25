using System.Text.Json.Nodes;
using WinAutoTask.Core;
using Xunit;

namespace WinAutoTask.Tests;

public sealed class ImportJsonReviewTests
{
    static readonly DateTimeOffset Now = new(2027, 1, 1, 0, 0, 0, TimeSpan.Zero);
    static ImportPreview Preview(ImportPlan plan, ImportMode mode, bool replace, State? local = null) =>
        ScheduleChanges.Preview(local ?? new(), plan, true, mode, false, Now, TimeZoneInfo.Utc, replace);

    [Fact]
    public void ActionAloneNeverEnablesTheDefaultDailyDisplayOff()
    {
        const string text = """{"Format":1,"Settings":{},"Rules":[{"Name":"Lobby","Enabled":true,"Action":"MonitorOff"}]}""";
        var plan = ScheduleChanges.FromJson(text);
        var draft = Assert.Single(plan.Rules);
        Assert.False(draft.Enabled);
        var line = Assert.Single(plan.Lines);
        Assert.True(line.RequiresReview);
        Assert.Contains("Trigger", line.Message);
        Assert.Contains("Time", line.Message);
        foreach (var mode in Enum.GetValues<ImportMode>())
        {
            foreach (bool replace in new[] { false, true })
            {
                var preview = Preview(plan, mode, replace);
                Assert.Null(preview.Error);
                Assert.False(Assert.Single(preview.Added).Enabled);
                Assert.Equal(ImportDisposition.Review, Assert.Single(preview.Rows).Status);
                Assert.Equal(line.Message, preview.Rows[0].Reason);
            }
            var match = Preview(plan, mode, true, new State { Rules = [draft with { Enabled = true }] });
            Assert.Null(match.Error);
            Assert.False(Assert.Single(match.Replacement!).Enabled);
            Assert.Equal(ImportDisposition.Review, Assert.Single(match.Rows).Status);
            Assert.Equal(line.Message, Assert.Single(match.Diff!.Entries).Reason);
        }
    }

    [Theory]
    [InlineData(Trigger.Weekly, "Enabled")]
    [InlineData(Trigger.Weekly, "Trigger")]
    [InlineData(Trigger.Weekly, "Start")]
    [InlineData(Trigger.Weekly, "Time")]
    [InlineData(Trigger.Weekly, "Days")]
    [InlineData(Trigger.Once, "Start")]
    [InlineData(Trigger.Once, "Time")]
    [InlineData(Trigger.EveryNDays, "Interval")]
    [InlineData(Trigger.EveryNDays, "Start")]
    [InlineData(Trigger.EveryNDays, "Time")]
    [InlineData(Trigger.Idle, "Minutes")]
    [InlineData(Trigger.AfterBoot, "Minutes")]
    public void MissingInputsStayOffAfterMappingAndEnableEligible(Trigger trigger, string missing)
    {
        const string source = "1111111111111111", here = "2222222222222222";
        var rule = new Schedule { Name = "A", Enabled = true, Trigger = trigger, Display = source, Start = new(2027, 1, 1) };
        var file = JsonNode.Parse(Json.Write(new Configuration(1, new(), [rule])))!;
        Assert.True(file["Rules"]![0]!.AsObject().Remove(missing));
        var plan = ScheduleChanges.MapScreens(ScheduleChanges.FromJson(file.ToJsonString()),
            new Dictionary<string, string> { [source] = here });
        var result = Preview(plan, ImportMode.EnableEligible, false);
        Assert.Null(result.Error);
        var row = Assert.Single(result.Rows);
        Assert.Equal(ImportDisposition.Review, row.Status);
        Assert.Contains(missing, row.Reason!);
        Assert.False(row.Added!.Enabled);
        Assert.Equal(here, row.Added.Display);
    }

    [Fact]
    public void NullOrEmptyDatesAreOptionalExceptForAnInclusionList()
    {
        const string text = """
            {"Format":1,"Settings":{},"Rules":[
              {"Name":"A","Enabled":true,"Action":"MonitorOn","Trigger":"Weekly","Days":31,"Start":"2027-01-01","Time":"08:00:00","Dates":null},
              {"Name":"B","Enabled":true,"Action":"MonitorOn","Trigger":"Weekly","Days":31,"Start":"2027-01-01","Time":"09:00:00","Dates":""},
              {"Name":"C","Enabled":true,"Action":"MonitorOn","Trigger":"Weekly","Days":31,"Start":"2027-01-01","Time":"10:00:00","Dates":null,"OnlyDates":true},
              {"Name":"D","Enabled":true,"Action":"Volume","Trigger":"Idle","Minutes":2,"Dates":null,"Value":null}
            ]}
            """;
        var plan = ScheduleChanges.FromJson(text);
        var result = Preview(plan, ImportMode.Preserve, false);
        Assert.Null(result.Error);
        Assert.Equal(2, result.Added.Length);
        Assert.All(result.Added, r => { Assert.True(r.Enabled); Assert.Null(r.CalendarDates); });
        Assert.All(result.Rows[2..], row => Assert.Equal(ImportDisposition.Excluded, row.Status));
        Assert.Null(Preview(plan, ImportMode.Preserve, true).Replacement);
    }

    [Fact]
    public void NoValidDraftWithoutAKeyOrARequiredValueOrAnInclusionList()
    {
        const string text = """
            {"Format":1,"Settings":{},"Rules":[
              {"Name":"Key","Action":"MonitorOn","Enabled":true,"Trigger":"Hotkey"},
              {"Name":"Volume","Action":"Volume","Enabled":true,"Trigger":"Idle","Minutes":2},
              {"Name":"Days","Action":"MonitorOn","Enabled":true,"Trigger":"Weekly","OnlyDates":true}
            ]}
            """;
        var plan = ScheduleChanges.FromJson(text);
        Assert.Empty(plan.Rules);
        Assert.All(Preview(plan, ImportMode.EnableEligible, false).Rows, row => Assert.Equal(ImportDisposition.Excluded, row.Status));
        Assert.NotNull(Preview(plan, ImportMode.EnableEligible, true).Error);
    }

    [Fact]
    public void EarlierFormatOneAndLegacyTxtKeepTheirTriggerSemantics()
    {
        const string text = """
            {"Format":1,"Settings":{"StartWait":12},"Rules":[
              {"Name":"Week","Action":"MonitorOn","Enabled":true,"Trigger":"Weekly","Start":"2027-01-01","Days":31,"Time":"08:00:00"},
              {"Name":"Once","Action":"MonitorOn","Enabled":true,"Trigger":"Once","Start":"2027-01-02","Time":"10:00:00"},
              {"Name":"Repeat","Action":"MonitorOn","Enabled":true,"Trigger":"EveryNDays","Start":"2027-01-02","Time":"12:00:00","Interval":2},
              {"Name":"Key","Action":"MonitorOff","Enabled":true,"Trigger":"Hotkey","Hotkey":"Ctrl+M"},
              {"Name":"Boot","Action":"MonitorOn","Enabled":true,"Trigger":"AfterBoot","Minutes":5},
              {"Name":"Idle","Action":"MonitorOff","Enabled":false,"Trigger":"Idle","Minutes":5}
            ]}
            """;
        var plan = ScheduleChanges.FromJson(text);
        Assert.Equal(12, plan.Settings.StartWait);
        var result = Preview(plan, ImportMode.Preserve, false);
        Assert.Null(result.Error);
        Assert.Equal(6, result.Added.Length);
        Assert.All(result.Added[..5], r => Assert.True(r.Enabled));
        Assert.Equal(ImportDisposition.Disabled, result.Rows[^1].Status);
        Assert.All(Preview(plan, ImportMode.EnableEligible, true).Replacement!, r => Assert.True(r.Enabled));
        var txt = Migration.Parse("StartWait:12\n08:00:00:000//Monitor//On//Monday.금요일\nMonitorOffKeys:Ctrl+M",
            new(), new(2027, 1, 1));
        var legacy = ScheduleChanges.Preview(new(), txt, false, ImportMode.Preserve, true, Now, TimeZoneInfo.Utc);
        Assert.Null(legacy.Error);
        Assert.Equal(2, legacy.Added.Length);
        Assert.All(legacy.Added, r => Assert.True(r.Enabled));
        Assert.Equal(17, legacy.Added[0].Days);
        Assert.Equal(Trigger.Hotkey, legacy.Added[1].Trigger);
    }
}
