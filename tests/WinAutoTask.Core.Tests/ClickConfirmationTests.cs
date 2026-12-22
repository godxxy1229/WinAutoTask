using System.Text.Json;
using WinAutoTask.Core;
using Xunit;

namespace WinAutoTask.Tests;

// The mark of a confirmed click position. It stays on the PC where an operator set it and with the coordinate it was set for.
public sealed class ClickConfirmationTests
{
    static readonly DateTimeOffset Now = new(2027, 1, 10, 1, 0, 0, TimeSpan.Zero);
    static readonly Schedule Plain = new()
    {
        Name = "Click", Enabled = true, Start = new(2027, 1, 10), Time = new(9, 0), Action = ActionKind.Click, Value = "2500.500", Revision = 3
    };
    static readonly Schedule Confirmed = Plain with { PhysicalClick = true };
    static ImportPlan File(params Schedule[] rules) => ScheduleChanges.FromJson(Json.Write(new Configuration(1, new(), rules)));
    static ImportPreview Import(State state, ImportPlan plan, ImportMode mode = ImportMode.Preserve, bool replace = false) =>
        ScheduleChanges.Preview(state, plan, true, mode, false, Now, TimeZoneInfo.Utc, replace);

    [Fact]
    public void TheMarkIsWrittenOnlyWhenSetAndOnlyForAClick()
    {
        Assert.DoesNotContain(nameof(Schedule.PhysicalClick), Json.Write(Plain));
        Assert.Equal(Confirmed, Json.Read<Schedule>(Json.Write(Confirmed)));
        Assert.Null(Validation.Rule(Plain));
        Assert.Null(Validation.Rule(Confirmed));
        Assert.NotNull(Validation.Rule(Confirmed with { Action = ActionKind.Keys, Value = "Ctrl.C" }));
        Assert.NotNull(Validation.Rule(Confirmed with { Action = ActionKind.MonitorOff, Value = "" }));
    }

    // Every released agent reads messages with the same strict options and does not know the mark. An unknown name stands in for it.
    [Fact]
    public void AnOlderAgentCannotReadAConfirmedClick()
    {
        static string Message(Schedule rule) => Json.Write(new Response(Jobs: [new(Guid.NewGuid(), rule.Id, 1, Now, rule)]))
            .Replace(nameof(Schedule.PhysicalClick), "UnknownToThisVersion");
        Assert.Throws<JsonException>(() => Json.Read<Response>(Message(Confirmed)));
        Assert.Equal(Plain, Assert.Single(Json.Read<Response>(Message(Plain)).Jobs!).Rule);
    }

    [Fact]
    public void ExportAndImportDropTheMark()
    {
        Assert.Equal(Plain, ScheduleChanges.Portable(Confirmed));
        // A file can still carry the mark, for example after a manual edit.
        var plan = File(Confirmed);
        Assert.False(Assert.Single(plan.Rules).PhysicalClick);
        // The preview does not rely on the reader having removed it.
        var raw = plan with { Lines = [.. plan.Lines.Select(l => l with { Rule = Confirmed })] };
        foreach (var mode in Enum.GetValues<ImportMode>())
            foreach (var result in new[] { Import(new(), plan, mode), Import(new(), raw, mode), Import(new(), raw, mode, replace: true) })
            {
                Assert.Null(result.Error);
                var added = Assert.Single(result.Added);
                Assert.False(added.PhysicalClick || added.Enabled);
                Assert.Equal(ImportDisposition.Review, Assert.Single(result.Rows).Status);
            }
    }

    [Fact]
    public void MatchingAFileKeepsALocalMarkOnlyForTheSameCoordinate()
    {
        var state = new State { Paused = true, Rules = [Confirmed] };
        Assert.Equal(ImportDisposition.Duplicate, Assert.Single(Import(state, File(Confirmed)).Rows).Status);
        var same = Import(state, File(ScheduleChanges.Portable(Confirmed)), replace: true);
        Assert.Equal(0, same.Diff!.Changes);
        Assert.Equal(Confirmed, Assert.Single(same.Replacement!));

        var moved = Import(state, File(Confirmed with { Value = "2600.500" }), replace: true);
        var saved = Assert.Single(moved.Replacement!);
        Assert.Equal((Confirmed.Id, "2600.500", false, false), (saved.Id, saved.Value, saved.PhysicalClick, saved.Enabled));
        Assert.Equal(1, moved.Diff!.Updated);
    }

    // A request that is already on its way was made for the old meaning, so confirming the position replaces it.
    [Fact]
    public void ConfirmingIsAChangeOfTheWork()
    {
        Assert.NotEqual(Plain, Confirmed);
        Assert.False(DisplayDelay.SameWork(Plain, Confirmed));
    }
}
