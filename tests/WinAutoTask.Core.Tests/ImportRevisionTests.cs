using System.Globalization;
using WinAutoTask.Core;
using Xunit;

namespace WinAutoTask.Tests;

public sealed class ImportRevisionTests
{
    [Fact]
    public void NewHotkeysUseTheNextStateVersionAndUnchangedRulesKeepTheirRevision()
    {
        var rule = new Schedule { Name = "A", Revision = 9 };
        var before = new State { Rules = [rule], Version = 99 };
        var hotkey = new Schedule { Name = "Key", Trigger = Trigger.Hotkey, Hotkey = "Alt+M" };
        var stamped = Validation.WithRevisions(before, [rule, hotkey, new Schedule { Name = "B", Revision = 123 }]);
        Assert.Equal([9, 100, 1], stamped.Select(r => r.Revision));
        Assert.Equal(0, hotkey.Revision);
        Assert.Equal(10, Assert.Single(Validation.WithRevisions(before, [rule with { Name = "B" }])).Revision);
    }

    [Fact]
    public void ReplacementAtTheLimitChecksRevisionDigitsAndOversizedListsCanShrinkInSteps()
    {
        var rules = Enumerable.Range(0, 256).Select(i => new Schedule
        {
            Name = "A", Action = ActionKind.MonitorOn, Time = TimeOnly.MinValue.AddMinutes(i),
            Start = new(2027, 1, 1), Revision = 9
        }).ToArray();
        int spare = Validation.RuleJsonLimit - Json.Write(rules).Length;
        var days = Enumerable.Range(0, DateRules.Limit)
            .Select(i => rules[0].Start.AddDays(i).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).ToArray();
        for (int i = 0; i < rules.Length && spare >= 23; i++)
        {
            var padded = rules[i] with { Dates = string.Join(",", days.Take((spare - 12) / 11)) };
            spare -= Json.Write(padded).Length - Json.Write(rules[i]).Length;
            rules[i] = padded;
        }
        rules[0] = rules[0] with { Name = new string('A', spare + 1) };
        var local = new State { Rules = rules, Version = 9 };
        var edit = rules.Select(r => r with { Name = new string('B', r.Name.Length) }).ToArray();
        Assert.Equal(Validation.RuleJsonLimit, Json.Write(edit).Length);
        Assert.Null(Validation.PreviewError(edit, local.Settings));
        var error = Validation.PreviewError(edit, local.Settings, local);
        Assert.NotNull(error);
        var file = ScheduleChanges.FromJson(Json.Write(new Configuration(1, new(), edit)));
        var preview = ScheduleChanges.Preview(local, file, true, ImportMode.Preserve, false,
            DateTimeOffset.UnixEpoch, TimeZoneInfo.Utc, replace: true);
        Assert.Equal(error, preview.Error);
        Assert.Null(preview.Replacement);
        var oversized = Validation.WithRevisions(local, edit);
        Assert.Equal(Validation.RuleJsonLimit + 256, Json.Write(oversized).Length);
        Assert.False(Validation.Fits(oversized, rules));
        var legacy = local with { Rules = oversized };
        Assert.True(Validation.Fits([.. oversized], oversized));
        Assert.Null(Validation.PreviewError(oversized, new(StartWait: 5), legacy));
        var smaller = oversized.ToArray();
        smaller[0] = smaller[0] with { Dates = smaller[0].Dates[11..] };
        Assert.False(Validation.Fits(smaller));
        Assert.Null(Validation.PreviewError(smaller, local.Settings, legacy));
        var sameSize = oversized.ToArray();
        sameSize[^1] = sameSize[^1] with { Name = "C" };
        Assert.NotNull(Validation.PreviewError(sameSize, local.Settings, legacy));
    }
}
