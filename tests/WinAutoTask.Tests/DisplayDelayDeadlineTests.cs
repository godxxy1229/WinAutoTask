using WinAutoTask.Core;
using WinAutoTask.Service;
using Xunit;

namespace WinAutoTask.Tests;

public sealed partial class EngineTests
{
    [Fact]
    public void HomeDelayAndSkipUseTheSameFutureClaimFromTheStore()
    {
        var off = r with { Action = ActionKind.MonitorOff, Days = 16 };
        Assert.Null(Send(Operation.Save, [off]).Error);
        Assert.Null(Send(Operation.Resume).Error);
        var zone = clock.LocalTimeZone;
        var first = Assert.Single(Planner.Next(db.Current.Rules.Single(), clock.Now, zone));
        Assert.True(db.Claim(first, first.Due)); // A prior visit to this wall-clock time.
        var view = Read();
        Assert.Equal(off.Id, Assert.Single(view.ClaimedSlots!).Id);
        Assert.Empty(DisplayDelay.Today(view, zone));
        Assert.Null(DisplayDelay.Confirm(view, view, zone, first.Due.AddHours(1)));
        var skip = SkipPlan.Create(view, off.Id, zone);
        Assert.Equal(first.Due.AddDays(7), Assert.Single(skip.Skipped).Due);
        Assert.Null(Send(Operation.Save, skip.Rules, skip.Skipped[0].Due).Error);
        var saved = Read();
        Assert.Equal(first.Due.AddDays(14), SkipPlan.Next(saved, saved.Data.Rules.Single(), zone)?.Due);
        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HomeDelaySaveAndCancelExpireAtTheFirstAffectedRun(bool cancelling)
    {
        var off = r with { Action = ActionKind.MonitorOff };
        var later = off with { Id = Guid.NewGuid(), Time = new(9, 5) };
        Assert.Null(Send(Operation.Save, [off, later]).Error);
        Assert.Null(Send(Operation.Resume).Error);
        var view = Read();
        var request = DisplayDelay.Confirm(view, view, clock.LocalTimeZone, clock.Now.AddHours(1))!;
        if (cancelling)
        {
            Assert.Null(engine.Handle(request, op).Error);
            view = Read();
            request = DisplayDelay.Confirm(view, view, clock.LocalTimeZone, null, [])!;
        }
        var before = db.Current;
        Assert.Equal(clock.Now.AddSeconds(1), request.Until);
        clock.Now = clock.Now.AddSeconds(1);
        Assert.NotNull(engine.Handle(request, op).Error);
        Assert.Equal(before, db.Current);
        Assert.Equal(0, calls);
    }

    [Fact]
    public void HomeDelayCancelRollsBackIfTheRestoredRunComesDueDuringTheWrite()
    {
        var (_, off) = DelayFromHome();
        var view = Read();
        var cancel = DisplayDelay.Confirm(view, view, clock.LocalTimeZone, null, [])!;
        var before = db.Current;
        var due = Assert.Single(Planner.Next(off, clock.Now, clock.LocalTimeZone)).Due;
        Assert.Equal(due, cancel.Until);
        Assert.Throws<Store.ExpiredEdit>(() => db.CommitEdit(before with { Rules = cancel.Rules! },
            clock.Now, false, null, () =>
            {
                clock.Now = due;
                return cancel.Until <= clock.Now;
            }));
        Assert.Equal(before, db.Current);
        Assert.Equal(off.Id, Assert.Single(DisplayDelay.Active(db.Current, clock.Now)).Id);
        Assert.Equal(0, calls);
    }
}
