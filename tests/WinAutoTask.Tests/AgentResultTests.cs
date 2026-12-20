using System.Globalization;
using System.Resources;
using WinAutoTask.Core;
using Xunit;

namespace WinAutoTask.Tests;

// Pure result rules shared by the tray agent and the service. The agent itself is not referenced by this project.
public class AgentResultTests
{
    static void Expect(Result result, Outcome status, string reason)
    {
        Assert.Equal(status, result.Status);
        Assert.Equal(reason, result.Reason);
        // FrozenSet matches both set overloads of Assert.Contains, so the membership check is explicit.
        Assert.True(AgentMessages.All.Contains(result.Reason), result.Reason);
        Assert.Equal(status is Outcome.Success or Outcome.Unconfirmed, result.Sent);
    }

    [Fact]
    public void ReasonsHaveUniqueStableCodes()
    {
        Assert.Equal(AgentMessages.Codes.Count, AgentMessages.All.Count);
        Assert.True(AgentMessages.All.SetEquals(AgentMessages.Codes.Values));
        foreach (var (code, text) in AgentMessages.Codes)
        {
            Assert.Matches("^[a-z_]{1,24}$", code);
            Assert.InRange(text.Length, 1, 64);
            Assert.DoesNotContain(':', text);
            Assert.DoesNotContain(';', text);
        }
    }

    // Reasons in I18n.cs must store each agent reason under its own code. An unmapped text is saved as a generic "received".
    [Fact]
    public void EveryReasonRoundTripsThroughStorage()
    {
        foreach (var (code, text) in AgentMessages.Codes)
        {
            Assert.Equal(code, Reasons.Encode(text));
            Assert.Equal(text, Reasons.Decode(code));
        }
    }

    // Reads the English table directly so the process language used by other tests is never changed.
    [Fact]
    public void EveryReasonHasEnglishText()
    {
        var english = new ResourceManager("WinAutoTask.Core.English", typeof(I18n).Assembly);
        foreach (var text in AgentMessages.All.Append("상태 확인"))
        {
            var value = english.GetString(text, CultureInfo.InvariantCulture);
            Assert.False(string.IsNullOrWhiteSpace(value), text);
            Assert.DoesNotContain(value!, c => c is >= '\uAC00' and <= '\uD7A3' or ':' or ';');
        }
    }

    [Theory]
    [InlineData(false, false, Outcome.Failed, AgentMessages.NoticeFailed)]
    [InlineData(false, true, Outcome.Failed, AgentMessages.NoticeFailed)]
    [InlineData(true, false, Outcome.Unconfirmed, AgentMessages.NoticeQueued)]
    [InlineData(true, true, Outcome.Success, AgentMessages.NoticeShown)]
    public void NoticeSeparatesAcceptedFromShown(bool accepted, bool shown, Outcome status, string reason) =>
        Expect(AgentMessages.Notice(accepted, shown), status, reason);

    public static TheoryData<int, float?, bool, Outcome, string> VolumeCases => new()
    {
        { 50, null, false, Outcome.Failed, AgentMessages.NoAudio },
        { 50, 0.5f, false, Outcome.Success, AgentMessages.Done },
        { 50, 0.53f, false, Outcome.Success, AgentMessages.Done },
        { 100, 1f, false, Outcome.Success, AgentMessages.Done },
        { 50, 0.5f, true, Outcome.Success, AgentMessages.VolumeMuted },
        { 0, 0f, true, Outcome.Success, AgentMessages.Done },
        { 50, 0.2f, false, Outcome.Unconfirmed, AgentMessages.VolumeUnconfirmed },
        { 50, 0.2f, true, Outcome.Unconfirmed, AgentMessages.VolumeUnconfirmed },
        { 50, float.NaN, false, Outcome.Unconfirmed, AgentMessages.VolumeUnconfirmed },
    };

    [Theory]
    [MemberData(nameof(VolumeCases))]
    public void VolumeReportsMuteWithoutTreatingItAsFailure(int percent, float? read, bool muted, Outcome status, string reason) =>
        Expect(AgentMessages.Volume(percent, read is { } v ? new AudioLevel(v, muted) : null), status, reason);

    public static TheoryData<float?, bool, Outcome, string> SoundCases => new()
    {
        { null, false, Outcome.Failed, AgentMessages.NoAudio },
        { 0.4f, false, Outcome.Success, AgentMessages.Done },
        { 0.4f, true, Outcome.Unconfirmed, AgentMessages.SoundOff },
        { 0f, false, Outcome.Unconfirmed, AgentMessages.SoundOff },
        { 0.004f, false, Outcome.Unconfirmed, AgentMessages.SoundOff },
        { float.NaN, false, Outcome.Unconfirmed, AgentMessages.SoundOff },
    };

    [Theory]
    [MemberData(nameof(SoundCases))]
    public void SilentOutputIsNotReportedAsHeard(float? read, bool muted, Outcome status, string reason) =>
        Expect(AgentMessages.Sound(read is { } v ? new AudioLevel(v, muted) : null), status, reason);

    public static TheoryData<bool?, int?, Outcome, string> LaunchCases => new()
    {
        { false, null, Outcome.Success, AgentMessages.Running },
        { true, 0, Outcome.Unconfirmed, AgentMessages.Exited },
        { true, null, Outcome.Unconfirmed, AgentMessages.Exited },
        { true, 1, Outcome.Failed, AgentMessages.ExitError },
        { true, unchecked((int)0xC0000005), Outcome.Failed, AgentMessages.ExitError },
        { null, null, Outcome.Unconfirmed, AgentMessages.LaunchUnverified },
    };

    // Only a process seen running after the watch is a success. A quick clean exit or an unwatchable launch stays unconfirmed.
    [Theory]
    [MemberData(nameof(LaunchCases))]
    public void ShortLivedLaunchIsReportedByExitCode(bool? exited, int? code, Outcome status, string reason) =>
        Expect(AgentMessages.Launch(exited, code), status, reason);
}
