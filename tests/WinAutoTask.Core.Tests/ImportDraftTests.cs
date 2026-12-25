using WinAutoTask.Core;
using Xunit;

namespace WinAutoTask.Tests;

public sealed class ImportDraftTests
{
    static readonly DateTimeOffset Now = new(2027, 1, 1, 0, 0, 0, TimeSpan.Zero);
    static ImportPlan Incomplete() => ScheduleChanges.FromJson("""
        {"Format":1,"Settings":{},"Rules":[
          {"Name":"Lobby","Action":"MonitorOff","Enabled":true,"Trigger":"Weekly","Start":"2027-01-01","Days":127}
        ]}
        """);
    static string Export(params Schedule[] rules) =>
        Json.Write(new Configuration(1, new(), rules.Select(ScheduleChanges.Portable).ToArray()));
    static ImportPreview Preview(State state, ImportPlan plan, bool replace = false) =>
        ScheduleChanges.Preview(state, plan, true, ImportMode.EnableEligible, false, Now, TimeZoneInfo.Utc, replace);

    [Fact]
    public void StoredDraftBlocksSwitchBulkAndDirectEnableButLeavesOtherMonitorsEligible()
    {
        var draft = Assert.Single(Preview(new(), Incomplete()).Added);
        var normal = new Schedule { Name = "Office", Start = draft.Start, Time = new(10, 0) };
        var stored = Validation.WithRevisions(new(), [draft, normal]);
        var state = Json.Read<State>(Json.Write(new State { Rules = stored }));
        var saved = state.Rules[0];
        Assert.True(saved.RequiresReview);
        Assert.False(ScheduleChanges.CanQuickEnable(saved));
        Assert.Null(Validation.All(state.Rules, state.Settings));
        var forced = saved with { Enabled = true };
        Assert.NotNull(Validation.Rule(forced));
        Assert.NotNull(Validation.All([forced], state.Settings));

        var single = ScheduleChanges.Enable(state, [saved.Id], Now, TimeZoneInfo.Utc);
        Assert.Equal(1, single.Review);
        Assert.Equal(0, single.Changed);
        var bulk = ScheduleChanges.Enable(state, [saved.Id, normal.Id], Now, TimeZoneInfo.Utc);
        Assert.Equal(1, bulk.Review);
        Assert.Equal(1, bulk.Changed);
        Assert.Equal(saved, bulk.Rules[0]);
        Assert.True(bulk.Rules[1].Enabled);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExportedDefaultsDoNotBecomeReviewedEvenIfFileRequestsEnable(bool requested)
    {
        var draft = Assert.Single(Incomplete().Rules);
        var plan = ScheduleChanges.FromJson(Export(draft with { Enabled = requested }));
        Assert.True(Assert.Single(plan.Lines).RequiresReview);
        foreach (bool replace in new[] { false, true })
        {
            var preview = Preview(new(), plan, replace);
            Assert.Null(preview.Error);
            Assert.Equal(ImportDisposition.Review, Assert.Single(preview.Rows).Status);
            var added = Assert.Single(preview.Added);
            Assert.True(added.RequiresReview);
            Assert.False(added.Enabled);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExactAndNameMatchesRetainReviewInBothDirections(bool moved)
    {
        var draft = Assert.Single(Incomplete().Rules);
        var normal = draft with { RequiresReview = false, Enabled = true, Time = moved ? new(10, 0) : draft.Time };
        foreach (var (local, incoming) in new[] { (draft, normal), (normal, draft) })
        {
            var state = new State { Rules = [local with { Revision = 4 }] };
            var plan = ScheduleChanges.FromJson(Export(incoming with { Id = Guid.NewGuid() }));
            var preview = Preview(state, plan, true);
            Assert.Null(preview.Error);
            var match = Assert.Single(preview.Replacement!);
            Assert.Equal(local.Id, match.Id);
            Assert.Equal(4, match.Revision);
            Assert.Equal(incoming.Time, match.Time);
            Assert.True(match.RequiresReview);
            Assert.False(match.Enabled);
            Assert.Equal(ImportDisposition.Review, Assert.Single(preview.Rows).Status);
            Assert.Equal(0, Preview(state with { Rules = [match] }, plan, true).Diff!.Changes);
        }
    }

    [Fact]
    public void LineReviewSurvivesSavingEvenIfThePlanOnlyMarkedTheLine()
    {
        var plan = Incomplete();
        var line = Assert.Single(plan.Lines);
        plan = plan with { Lines = [line with { Rule = line.Rule! with { RequiresReview = false } }] };
        foreach (bool replace in new[] { false, true })
        {
            var added = Assert.Single(Preview(new(), plan, replace).Added);
            Assert.True(added.RequiresReview);
            Assert.False(added.Enabled);
        }
    }

    [Fact]
    public void OrdinaryFormatOneOmitsFlagAndIdentityIgnoresReview()
    {
        var draft = Assert.Single(Incomplete().Rules);
        var ordinary = draft with { RequiresReview = false, Name = "Complete" };
        var json = Export(ordinary);
        Assert.DoesNotContain(nameof(Schedule.RequiresReview), json);
        var plan = ScheduleChanges.FromJson(json);
        Assert.False(Assert.Single(plan.Lines).RequiresReview);
        Assert.True(Assert.Single(Preview(new(), plan).Added).Enabled);
        var duplicate = Preview(new State { Rules = [draft] }, plan);
        Assert.Equal(ImportDisposition.Duplicate, Assert.Single(duplicate.Rows).Status);
        Assert.Empty(duplicate.Added);
        Assert.Null(Preview(new(), ScheduleChanges.FromJson(Export(ordinary, draft)), true).Replacement);
    }
}
