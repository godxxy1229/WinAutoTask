using WinAutoTask.Core;
using Xunit;

namespace WinAutoTask.Tests;

public class RulesTests
{
    static readonly DateOnly Start = new(2027, 1, 1);
    static Schedule Day(int h) => new()
    {
        Name = "안내",
        Start = Start,
        Time = new(h, 0),
        Enabled = true,
        Action = h == 7 ? ActionKind.MonitorOn : ActionKind.MonitorOff
    };

    [Theory]
    [InlineData(365)]
    [InlineData(400)]
    [InlineData(1000)]
    public void MonitorCalendarKeepsDistinctOccurrences(int days)
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById("Korea Standard Time");
        var after = new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.FromHours(9));
        Schedule[] rules = [Day(7), .. Enumerable.Range(16, 8).Select(Day)];
        var all = Planner.Range(rules, after, after.AddDays(days), zone, days).ToArray();
        Assert.Equal(9 * days, all.Length);
        Assert.Equal(days, all.Count(o => o.Rule.Action == ActionKind.MonitorOn));
        Assert.Equal(all.Length, all.DistinctBy(o => (o.Rule.Id, o.Key)).Count());
        Assert.Equal(Planner.Next(rules[0], after, zone, 3), all.Where(o => o.Rule == rules[0]).Take(3));
    }

    [Fact]
    public void DstGapAndRepeatedHour()
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById("Pacific Standard Time");
        Assert.Null(Planner.Resolve(new(2027, 3, 14), new(2, 30), zone));
        Assert.Equal(new DateTimeOffset(2027, 11, 7, 8, 30, 0, TimeSpan.Zero), Planner.Resolve(new(2027, 11, 7), new(1, 30), zone));
    }

    [Fact]
    public void NDaysKeepsCalendarAnchorAndSeconds()
    {
        var rule = Day(7) with { Trigger = Trigger.EveryNDays, Interval = 3, Time = new(7, 0, 45) };
        var after = new DateTimeOffset(2027, 1, 2, 0, 0, 0, TimeSpan.Zero);
        Assert.Equal("20270104/070045", Planner.Next(rule, after, TimeZoneInfo.Utc).Single().Key);
        Assert.False(Planner.Overlap(rule, rule with { Start = Start.AddDays(1) }));
        Assert.True(Planner.Overlap(rule, rule with { Start = Start.AddDays(3) }));
    }
    [Fact]
    public void UncheckedDeltaWraps()
    {
        Assert.Equal(16u, Planner.IdleDelta(2147483656u, 2147483640u));
        Assert.Equal(16u, Planner.IdleDelta(8u, uint.MaxValue - 7));
    }
    [Fact]
    public void OriginalSample()
    {
        // See docs/05. Tests never require the original executable or a live user's files.
        var source = System.Text.Encoding.UTF8.GetBytes("\uFEFF\r\nLastInputTime:90\r\nBootupTime:300\r\n" +
            "LastInput:False\r\nBootup:False\r\n\r\nKanaModeDisable:True\r\nKillProcess:False\r\n");
        Assert.Equal(113, source.Length);
        var p = Migration.Parse(Migration.Decode(source), new(), Start);
        Assert.Equal(8, p.Lines.Length);
        Assert.Equal([3, 5], p.Lines.Where(l => l.Category == "변환 필요").Select(l => l.Line));
        Assert.Equal(4, p.Lines.Count(l => l.Category == "적용 가능"));
        Assert.Empty(p.Rules);
    }
    [Theory]
    [InlineData("25:00:00:000//Monitor//On//월요일")]
    [InlineData("12:00:00:000//Monitor//On//-")]
    [InlineData("12:00:00:000//ShowBalloonMsg//https://example.test//월요일")]
    [InlineData("12:00:00:000//WakeUp//-//월요일")]
    [InlineData("12:00:00:000//Hibernate//-//월요일")]
    [InlineData("12:00:00:100//Monitor//On//월요일")]
    [InlineData("12:00:00:000//PressKey//Ctrl.X/0/1//월요일")]
    [InlineData("12:00:00:000//StartApp//cmd /c foo//월요일")]
    [InlineData("12:00:00:000//MouseClick//-25.x//월요일")]
    [InlineData("12:00:00:000//SetVolume//101//월요일")]
    [InlineData("??")]
    public void RejectBadRowsWithoutLosingValidOnes(string line)
    {
        var batch = Migration.Parse(line + "\n12:00:00:000//Monitor//Off//월요일.금요일", new(), Start);
        var rule = Assert.Single(batch.Rules);
        Assert.False(rule.Enabled);
        Assert.Equal(17, rule.Days);
        Assert.Equal(ActionKind.MonitorOff, rule.Action);
        Assert.NotEqual("적용 가능", batch.Lines[0].Category);
    }
    [Fact]
    public void LegacyValues()
    {
        var batch = Migration.Parse("08:00:00:000//StartApp//C:\\Some Folder\\Test.exe:True//Monday\n09:00:00:000//MouseClick//-1024.68//Sunday\nLastInput:True\nLastInputTime:90", new(), Start);
        Assert.Equal(3, batch.Rules.Length);
        Assert.True(batch.Rules[0].Elevated);
        Assert.Equal(@"C:\Some Folder\Test.exe", batch.Rules[0].Value);
        Assert.Equal(64, batch.Rules[1].Days);
        Assert.Equal(Trigger.Idle, batch.Rules[2].Trigger);
        Assert.All(batch.Rules, r => Assert.False(r.Enabled));
    }
    [Fact]
    public void NoUnexpectedCommands()
    {
        Assert.ThrowsAny<Exception>(() => Json.Read<Request>("""{"Op":"notKnown"}"""));
        Assert.NotNull(Validation.Rule(Day(7) with { Value = "arbitrary command" }));
        Assert.NotNull(Validation.Rule(Day(7) with { Days = 0 }));
        Assert.NotNull(Validation.All([Day(7), Day(7) with { Action = ActionKind.MonitorOff }], new()));
    }
}
