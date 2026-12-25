using WinAutoTask.Core;
using Xunit;

namespace WinAutoTask.Core.Tests;

public class ImportCapacityTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PreviewChecksCombinedRulesAgainstTheServiceLimit(bool replace)
    {
        Assert.True(DateRules.TryParse("2028-01-01~2028-05-07", out string dates));
        var rules = Enumerable.Range(0, 256).Select(i => new Schedule {
            Action = ActionKind.MonitorOn, Name = $"안내 화면 {i}", Enabled = false,
            Start = new(2027,1,1), Time = TimeOnly.MinValue.AddMinutes(i), Dates = dates
        }).ToArray();
        var state = new State { Rules = replace ? [] : rules[..128] };
        var incoming = replace ? rules : rules[128..];
        Assert.True(Validation.Fits(state.Rules));
        Assert.False(Validation.Fits(rules));
        var file = Json.Write(new Configuration(1, new(), incoming));
        Assert.True(file.Length < 1024 * 1024);
        var preview = ScheduleChanges.Preview(state, ScheduleChanges.FromJson(file), true,
            ImportMode.Preserve, false, DateTimeOffset.UnixEpoch, TimeZoneInfo.Utc, replace);
        Assert.Equal(Validation.PreviewError(rules, new()), preview.Error);
        Assert.NotNull(preview.Error);
        Assert.Null(preview.Replacement);
        Assert.Null(Validation.PreviewError(rules[..128], new()));
    }
}
