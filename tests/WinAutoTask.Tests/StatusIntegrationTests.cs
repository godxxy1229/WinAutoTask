using WinAutoTask.Core;
using WinAutoTask.Service;
using Xunit;

namespace WinAutoTask.Tests;

public sealed partial class EngineTests
{
    [Fact]
    public void APreviousRestartCancellationIsReviewableButOtherCancellationsStayIntentional()
    {
        var restart = new Occurrence(r with { Action = ActionKind.RestartApp }, clock.Now, "restart-canceled");
        var power = new Occurrence(r with { Id = Guid.NewGuid() }, clock.Now, "power-canceled");
        db.SkipBatch([restart, power], clock.Now, AgentMessages.Cancel);

        Assert.Equal(new Incidents(0, 1, 0), db.Attention(clock.Now));
        var review = Assert.Single(db.HistoryPage(0, null, clock.Now, true, out bool more));
        Assert.False(more);
        Assert.False(review.Intentional);
        Assert.Equal(Outcome.Skipped, review.Status);
        Assert.Equal(restart.Rule.Id, review.Id);
        Assert.True(Assert.Single(db.History(0, null, clock.Now), e => e.Id == power.Rule.Id).Intentional);
    }

    [Fact]
    public async Task CopyReviewNeedsOperatorGuidanceButDoesNotInvalidateAPause()
    {
        var rules = Enumerable.Range(1, 3).Select(i => r with
            { Id = Guid.NewGuid(), Name = $"Review {i}", Enabled = false }).ToArray();
        Assert.Null(Send(Operation.Save, rules).Error);
        Assert.Null(Send(Operation.Pause, until: clock.Now.AddHours(1)).Error);
        await db.BackupAsync(clock.Now);
        string name = Assert.Single(db.Snapshots());
        for (int i = 0; i < Store.RecoveryFileLimit; i++)
            File.WriteAllText(Path.Combine(folder, $"{name}.{Guid.NewGuid():N}.pending.held"), "unresolved");
        Assert.Equal(Store.RecoveryReviewMessage, Send(Operation.Save, rules[..1]).Error);
        var state = Read();
        Assert.Contains(Store.RecoveryReviewMessage, state.Issues);
        Assert.Equal(3, state.Data.Rules.Length);
        Assert.True(state.Data.Paused);
        Assert.Equal(clock.Now.AddHours(1), state.Data.Until);
        Assert.False(ResumePreview.Uncertain(state.Data, clock.Now, state));
        Assert.Null(Send(Operation.Pause).Error);
        Assert.Null(Read().Data.Until);
    }
}
