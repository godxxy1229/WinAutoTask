using WinAutoTask.Core;
using Xunit;

namespace WinAutoTask.Tests;

// The Home delay against the real store and coordinator, with a virtual clock and no physical command.
public sealed partial class EngineTests
{
    // 21:00 is skipped on its own until 01:00. 21:25 is postponed from Home until 22:00.
    (Schedule Separate, Schedule Off) DelayFromHome()
    {
        clock.Now = new(2027, 1, 1, 20, 0, 0, TimeSpan.Zero);
        var separate = r with { Action = ActionKind.MonitorOff, Time = new(21, 0), SkipUntil = new DateTimeOffset(2027, 1, 2, 1, 0, 0, TimeSpan.Zero) };
        var off = separate with { Id = Guid.NewGuid(), Time = new(21, 25), SkipUntil = null };
        Assert.Null(Send(Operation.Save, [separate, off]).Error);
        Assert.Null(Send(Operation.Resume).Error);
        var plan = DisplayDelay.Create(db.Current, clock.Now, clock.Now.AddHours(2), TimeZoneInfo.Utc).AsSkip();
        Assert.Equal(1, plan.Changed);
        Assert.Null(Send(Operation.Save, plan.Rules, plan.Skipped[0].Due).Error);
        return (separate, off);
    }

    [Fact]
    public void HomeDelaySurvivesARestartAndItsCancelKeepsASeparateSkip()
    {
        var (separate, off) = DelayFromHome();
        Open();
        var state = Read().Data;
        Assert.Equal(off.Id, Assert.Single(DisplayDelay.Active(state, clock.Now)).Id);
        var cancel = DisplayDelay.Cancel(state, clock.Now);
        Assert.Equal(1, cancel.Changed);
        Assert.Null(Send(Operation.Save, cancel.Rules).Error);
        Assert.Equal(separate.SkipUntil, db.Current.Rules.Single(x => x.Id == separate.Id).SkipUntil);
        var restored = db.Current.Rules.Single(x => x.Id == off.Id);
        Assert.Null(restored.SkipUntil);
        Assert.Null(restored.Delay);
        Assert.Equal(0, calls);
    }

    [Fact]
    public void HomeDelayCancelNeverOverwritesALaterEditByAnotherOperator()
    {
        var (_, off) = DelayFromHome();
        var seen = Read().Data;
        var cancel = DisplayDelay.Cancel(seen, clock.Now);
        Assert.Null(Send(Operation.Save, seen.Rules.Select(x => x.Id == off.Id ? x with { Name = "Edited" } : x).ToArray()).Error);
        // The dialog was opened before the edit, so its save is refused as a whole.
        Assert.NotNull(engine.Handle(new(Operation.Save) { Version = seen.Version, Rules = cancel.Rules }, op).Error);
        // After a refresh the edited schedule is no longer part of the delay.
        Assert.Equal(0, DisplayDelay.Cancel(db.Current, clock.Now).Changed);
        Assert.Equal(clock.Now.AddHours(2), db.Current.Rules.Single(x => x.Id == off.Id).SkipUntil);
    }

    [Fact]
    public void DelayingTheNextRunDoesNotCancelADisplayJobInProgress()
    {
        Open(false);
        Assert.Null(Send(Operation.Save, [r with { Action = ActionKind.MonitorOff }]).Error);
        Assert.Null(Send(Operation.Resume).Error);
        Pulse(); Step(1000);
        var job = Assert.Single(Pulse().Jobs!);
        var generation = db.Current.Generation;
        var plan = DisplayDelay.Create(db.Current, clock.Now, clock.Now.AddDays(1), TimeZoneInfo.Utc).AsSkip();
        Assert.Equal(1, plan.Changed);
        Assert.Null(Send(Operation.Save, plan.Rules, plan.Skipped[0].Due).Error);
        Assert.Equal(generation, db.Current.Generation);
        Assert.Null(engine.Handle(new(Operation.Report) { Token = job.Token, Result = Result.Skip(AgentMessages.KeepDisplay) }, console).Error);
    }
}
