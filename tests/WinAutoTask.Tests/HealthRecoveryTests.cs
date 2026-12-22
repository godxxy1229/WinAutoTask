using System.Globalization;
using System.Runtime.InteropServices;
using WinAutoTask.Core;
using WinAutoTask.Service;
using Xunit;

namespace WinAutoTask.Tests;

public class PendingRestartTests
{
    const long Now = 1_800_000_000;
    const int Automatic = 2, Manual = 3, Disabled = 4;
    static readonly string Marker = HealthPolicy.Seconds(Now);
    static PendingRestart Pending(int attempts = 0, long uptime = 5000) => new(Now, Automatic, attempts, uptime);

    [Fact]
    public void StoppedServiceWithoutRecordIsLeftAlone()
    {
        Assert.Equal(RestartStep.Invalid, PendingRestart.Next(null, null, Automatic, 5000));
        Assert.Equal(RestartStep.Invalid, PendingRestart.Next(PendingRestart.Parse("garbage"), Marker, Automatic, 5000));
    }

    [Fact]
    public void InterruptedRestartIsFinishedAtOnce() =>
        Assert.Equal(RestartStep.Start, PendingRestart.Next(Pending(), Marker + "\r\n", Automatic, 5000));

    [Fact]
    public void OperatorChangesEndThePendingRestart()
    {
        // The service deletes the marker on every start. A stop after that start came from someone else.
        Assert.Equal(RestartStep.StartedSince, PendingRestart.Next(Pending(), null, Automatic, 5000));
        Assert.Equal(RestartStep.StartedSince, PendingRestart.Next(Pending(), HealthPolicy.Seconds(Now + 1), Automatic, 5000));
        Assert.Equal(RestartStep.Disabled, PendingRestart.Next(Pending(), Marker, Disabled, 5000));
        Assert.Equal(RestartStep.Disabled, PendingRestart.Next(Pending() with { StartMode = Disabled }, Marker, Disabled, 5000));
        Assert.Equal(RestartStep.StartModeChanged, PendingRestart.Next(Pending(), Marker, Manual, 5000));
        Assert.Equal(RestartStep.Start, PendingRestart.Next(Pending() with { StartMode = Manual }, Marker, Manual, 5000));
        Assert.Equal(RestartStep.Rebooted, PendingRestart.Next(Pending(), Marker, Automatic, 60));
    }

    [Fact]
    public void ServiceStartInvalidatesTheRecord()
    {
        var folder = Directory.CreateTempSubdirectory("wat-health-").FullName;
        try
        {
            var marker = Path.Combine(folder, "watchdog-restart");
            File.WriteAllText(marker, Marker);
            Assert.Equal(RestartStep.Start, PendingRestart.Next(Pending(), File.ReadAllText(marker), Automatic, 5000));
            Assert.Equal(1, new RestartHistory(folder).Begin(DateTimeOffset.FromUnixTimeSeconds(Now + 5), 5_000_000));
            var left = File.Exists(marker) ? File.ReadAllText(marker) : null;
            Assert.Equal(RestartStep.StartedSince, PendingRestart.Next(Pending(), left, Automatic, 5010));
        }
        finally { Directory.Delete(folder, true); }
    }

    [Fact]
    public void FailingStartIsRetriedWithGrowingDelaysAndThenStops()
    {
        var pending = Pending();
        var minutes = new List<long>();
        // One check per minute for a day, two seconds early every other time.
        for (long minute = 0; minute < 1440; minute++)
        {
            long uptime = 5000 + minute * 60 - minute % 2 * 2;
            var step = PendingRestart.Next(pending, Marker, Automatic, uptime);
            if (step != RestartStep.Start) continue;
            minutes.Add(minute);
            pending = PendingRestart.Parse((pending with { Attempts = pending.Attempts + 1, LastUptime = uptime }).ToString())!;
        }
        Assert.Equal([0, 1, 3, 7, 15], minutes);
        Assert.Equal(PendingRestart.MaxStarts, minutes.Count);
        Assert.Equal(RestartStep.Exhausted, PendingRestart.Next(pending, Marker, Automatic, 100_000));
        // The reported state is still readable and never starts again. An operator start still clears it.
        var reported = PendingRestart.Parse((pending with { Attempts = PendingRestart.MaxStarts + 1 }).ToString());
        Assert.Equal(RestartStep.Exhausted, PendingRestart.Next(reported, Marker, Automatic, 200_000));
        Assert.Equal(RestartStep.StartedSince, PendingRestart.Next(reported, null, Automatic, 200_000));
    }

    [Fact]
    public void RecordIsInvariantAndValidated()
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("ar-SA");
            Assert.Equal("1800000000|2|3|5000", Pending(3).ToString());
        }
        finally { CultureInfo.CurrentCulture = previous; }
        Assert.Equal(Pending(3), PendingRestart.Parse("1800000000|2|3|5000\r\n"));
        foreach (var text in new[] { null, "", "1800000000", "0|2|3|5000", "1800000000|2|-1|5000", "1800000000|2|99|5000", "1800000000|2|3|x", "1800000000|2|3|5000|1" })
            Assert.Null(PendingRestart.Parse(text));
    }

    [Theory]
    [InlineData(1061, false, true)] // Already stopping.
    [InlineData(1062, false, true)] // Already stopped.
    [InlineData(1061, true, false)] // Still running, the request was only refused.
    [InlineData(1053, false, false)] // Accepted late by an unresponsive service.
    [InlineData(1115, true, true)] // Windows is shutting down.
    [InlineData(-1, false, false)]
    public void StopByAnotherPartyIsRecognized(int error, bool running, bool expected) =>
        Assert.Equal(expected, PendingRestart.StoppedElsewhere(error, running));
}

public class AgentLaunchTests
{
    const long SignIn = 134_000_000_000_000_000;

    static List<long> Simulate(int minutes, int? exit, long signIn = SignIn)
    {
        AgentLaunch[] all = [];
        var started = new List<long>();
        for (long minute = 0; minute < minutes; minute++)
        {
            var last = AgentLaunch.Find(all, 2, signIn);
            if (last?.Due(5000 + minute * 60) == false) continue;
            started.Add(minute);
            all = AgentLaunch.Replace(all, 2, new(2, signIn, (last?.Count ?? 0) + 1, 5000 + minute * 60, exit));
            all = AgentLaunch.Read(all.Select(l => l.ToString()));
        }
        return started;
    }

    [Fact]
    public void ExitingAgentIsNotStartedEveryMinute()
    {
        Assert.Equal([0, 1, 3, 7, 15, 31, 63, 123, 183], Simulate(200, 0));
        Assert.Equal([0, 1, 3, 7], Simulate(10, null));
    }

    [Fact]
    public void ElevatedSignInIsRetriedHourly() => Assert.Equal([0, 60, 120], Simulate(150, AgentExit.Elevated));

    [Fact]
    public void HistoryBelongsToOneSignIn()
    {
        var all = AgentLaunch.Replace([], 2, new(2, SignIn, 6, 5000, AgentExit.Elevated));
        Assert.False(AgentLaunch.Find(all, 2, SignIn)!.Due(5060));
        // Another console session and a new sign-in that reuses the session number start fresh.
        Assert.Null(AgentLaunch.Find(all, 3, SignIn));
        Assert.Null(AgentLaunch.Find(all, 2, SignIn + 1));
        // Switching to another user and back keeps the first user's delay.
        all = AgentLaunch.Replace(all, 3, new(3, SignIn + 1, 1, 5060));
        Assert.False(AgentLaunch.Find(all, 2, SignIn)!.Due(5120));
        Assert.True(AgentLaunch.Find(all, 3, SignIn + 1)!.Due(5120));
        all = AgentLaunch.Replace(all, 2, new(2, SignIn + 2, 1, 5180));
        Assert.Equal([3, 2], all.Select(l => l.Session));
        // A settled agent clears only its own session.
        Assert.Equal([3], AgentLaunch.Replace(all, 2, null).Select(l => l.Session));
    }

    [Fact]
    public void HistoryIsBoundedAndValidated()
    {
        AgentLaunch[] all = [];
        for (int session = 1; session <= 40; session++) all = AgentLaunch.Replace(all, session, new(session, SignIn, 1, 5000));
        Assert.Equal(8, all.Length);
        Assert.Equal(40, all[^1].Session);
        var launch = new AgentLaunch(2, SignIn, 3, 5000, unchecked((int)0xC0000142));
        Assert.Equal([launch, launch with { Exit = null }], AgentLaunch.Read([launch.ToString() + "\r", "x", "2|1|0|5|", "2|1|1|5", (launch with { Exit = null }).ToString()]));
        // Uptime restarts at boot. An old value never blocks a launch.
        Assert.True(launch.Due(10));
        // The count grows without overflow.
        Assert.Equal(HealthBackoff.Cap - 30, new AgentLaunch(2, SignIn, int.MaxValue, 5000).Delay);
    }

    [Fact]
    public void SessionStructureMatchesWindows()
    {
        Assert.Equal(216, Marshal.SizeOf<SessionInfo.WtsInfo>());
        Assert.Equal(200, Marshal.OffsetOf<SessionInfo.WtsInfo>(nameof(SessionInfo.WtsInfo.LogonTime)).ToInt32());
        Assert.Null(SessionInfo.SignIn(int.MaxValue));
    }
}
