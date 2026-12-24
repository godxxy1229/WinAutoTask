using WinAutoTask.Core;
using Xunit;

namespace WinAutoTask.Tests;

// Outcome of the broadcast power request. No message is sent here.
public class DisplayRequestTests
{
    [Theory]
    [InlineData(true, 0, Outcome.Unconfirmed, AgentMessages.Panel)]
    [InlineData(true, AgentMessages.TimeoutError, Outcome.Unconfirmed, AgentMessages.Panel)] // Left over from an earlier call.
    [InlineData(false, AgentMessages.TimeoutError, Outcome.Unconfirmed, AgentMessages.PanelTimeout)]
    [InlineData(false, 0, Outcome.Failed, AgentMessages.PanelFailed)]
    [InlineData(false, 5, Outcome.Failed, AgentMessages.PanelFailed)]
    public void ApiOutcomeIsSeparateFromTheUnknownPanel(bool returned, int error, Outcome status, string reason)
    {
        var result = AgentMessages.Power(returned, error);
        Assert.Equal((status, reason), (result.Status, result.Reason));
        Assert.NotEqual(Outcome.Success, result.Status);
        // A request that may have reached some windows is never shown as undelivered.
        Assert.Equal(status == Outcome.Unconfirmed, result.Sent);
    }

    [Fact]
    public void StoredCodesOfEarlierReleasesAreUnchanged()
    {
        Assert.Equal("panel", Reasons.Encode(AgentMessages.Panel));
        Assert.Equal("screen_no_reply", Reasons.Encode(AgentMessages.ScreenNoReply));
        Assert.Equal("system_timeout", Reasons.Encode("시스템 응답 없음"));
    }
}
