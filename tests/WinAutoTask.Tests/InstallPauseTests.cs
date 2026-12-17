using WinAutoTask.Core;
using WinAutoTask.Setup;
using Xunit;

namespace WinAutoTask.Tests;

public sealed partial class EngineTests
{
    string Marker => Path.Combine(folder, "paused");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InstallIsAnIntentionalIndefinitePause(bool timedPause)
    {
        Ready();
        if (timedPause) Assert.Null(Send(Operation.Pause,until:clock.Now.AddSeconds(1)).Error);
        File.WriteAllText(Marker,SetupLayout.PauseReason);
        Open();
        Step(2000);
        Assert.True(Read().Data.Paused);
        Assert.Null(Read().Data.Until);
        Assert.Equal("Normal",Read().Diagnostics!.Mode);
        Assert.Single(Read().Data.Rules);
        Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(Marker));
        Assert.Equal(Outcome.Skipped,Assert.Single(Read().History).Status);
        Open();
        Assert.False(db.Uncertain);
        Assert.True(db.Current.Paused);
    }

    [Fact]
    public void InstallationNormalizesAnAlreadyPausedEmptyBetaProfile()
    {
        File.WriteAllText(Marker,"invalid");
        Open();
        Assert.True(db.Uncertain);
        File.WriteAllText(Marker,SetupLayout.PauseReason);
        Open(); Open();
        Assert.True(Read().Data.Paused);
        Assert.Empty(Read().Data.Rules);
        Assert.Equal("Normal",Read().Diagnostics!.Mode);
    }

    [Fact]
    public void PriorRecoveryAlertWithSchedulesSurvivesUpgrade()
    {
        Ready();
        File.WriteAllText(Marker,"invalid");
        Open();
        Assert.True(db.Uncertain);
        File.WriteAllText(Marker,SetupLayout.PauseReason);
        Open();
        Assert.True(db.Uncertain);
        Assert.True(Read().Data.Paused);
        Assert.Equal("NeedsOperator",Read().Diagnostics!.Mode);
    }

    [Theory]
    [InlineData("Install")]
    [InlineData("install ")]
    [InlineData("x")]
    [InlineData("")]
    public void InvalidPauseMarkerDoesNotGetTreatedAsAnInstall(string value)
    {
        Ready();
        File.WriteAllText(Marker,value);
        Open();
        Assert.True(db.Uncertain);
        Assert.True(db.Current.Paused);
    }
}
