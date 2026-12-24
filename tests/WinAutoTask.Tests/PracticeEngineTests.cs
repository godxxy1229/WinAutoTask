using WinAutoTask.Core;
using Xunit;

namespace WinAutoTask.Tests;

public sealed partial class EngineTests
{
    /// <summary>The practice teaches what the service does. This fails when a rule or a recorded reason changes on one side only.</summary>
    [Theory]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    [InlineData(true, false, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(false, false, true)]
    [InlineData(false, false, false)]
    public void PracticeShowsWhatTheEngineRecords(bool enabled, bool paused, bool locked)
    {
        Open(false);
        var practice = new Practice(enabled, paused, locked, true);
        Assert.Null(Send(Operation.Save, [r with { Action = practice.Rule.Action, Time = practice.Rule.Time, Enabled = enabled }]).Error);
        if (!paused) Assert.Null(Send(Operation.Resume).Error);
        Pulse(locked);
        Step(1100);
        var jobs = Pulse(locked).Jobs ?? [];
        var history = Read().History;
        if (practice.Record is { Sent: true })
        {
            Assert.Equal(ActionKind.MonitorOn, Assert.Single(jobs).Rule.Action);
            Assert.Empty(history);
        }
        else
        {
            Assert.Empty(jobs);
            if (practice.Record is not { } record) Assert.Empty(history);
            else
            {
                var entry = Assert.Single(history);
                Assert.Equal(record.Status, entry.Status);
                Assert.Equal(record.Reason, Reasons.Decode(entry.Reason));
            }
        }
        Assert.Equal(0, calls);
    }
}
