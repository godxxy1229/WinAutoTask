using WinAutoTask.Core;
using WinAutoTask.Service;
using Xunit;

namespace WinAutoTask.Tests;

// Real sharing modes and file transitions. No service controller, registry, event log or sleeping.
public sealed class HealthRestartReliabilityTests : IDisposable
{
    const long Now = 1_800_000_000, Up = 5000, Image = Now - 86400;
    static readonly Guid Boot = Guid.NewGuid();
    static readonly PendingRestart Request = new(Now, 2, 0, Up, Boot);
    static readonly SlowRetry Evidence = new(Now, Now - Up, Image, 0);
    readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("wat-handoff-");
    readonly List<string> alerts = [];
    HealthRestartFiles Files => new(folder.FullName);
    public void Dispose() => folder.Delete(true);

    static PendingRestart Read(HealthRestartFiles files) =>
        Assert.IsType<PendingRestart>(PendingRestart.Parse(File.ReadAllText(files.Pending)));

    static void AssertBlocked(Action action)
    {
        var error = Record.Exception(action);
        Assert.True(error is IOException or UnauthorizedAccessException, error?.ToString() ?? "Unexpectedly succeeded.");
    }

    [Theory]
    [InlineData(FileShare.Read)] // Reading works but the rename fails.
    [InlineData(FileShare.None)]
    public void TransientMarkerLockRetriesOnlyConfirmation(FileShare sharing)
    {
        var files = Files;
        Assert.True(files.PrepareStop(Request, Evidence, [], () => true));
        using var held = File.Open(files.Marker + ".tmp", FileMode.Open, FileAccess.Read, sharing);
        int checks = 0;
        List<int> waits = [];
        var checker = new HealthRestartFiles(folder.FullName, ms => { waits.Add(ms); held.Dispose(); });
        Assert.Null(Health.ConfirmStop(checker, Request, () => ++checks <= 2, alerts.Add));
        Assert.Equal(2, checks);
        Assert.Equal([40], waits);
        Assert.Empty(alerts);
        Assert.Equal([Now], files.Recent(Now));
        Assert.Equal(RestartStep.Start, files.Next(Read(files), 2, Up, Boot));
        Assert.True(files.RecordStart(Request, null, Up, () => true));
        Assert.Equal(RestartStep.Wait, files.Next(Read(files), 2, Up, Boot));
    }

    [Theory]
    [InlineData("started")]
    [InlineData("replaced")]
    [InlineData("policy")]
    public void ConfirmationCannotOutliveItsRequest(string change)
    {
        var files = Files;
        files.Prepare(Request);
        using var held = File.OpenRead(files.Marker + ".tmp");
        bool eligible = true;
        var checker = new HealthRestartFiles(folder.FullName, _ =>
        {
            held.Dispose();
            if (change == "started") files.Started();
            else if (change == "replaced") files.Prepare(Request with { LastUptime = Up + 1 });
            else eligible = false;
        });
        Assert.Equal(1, Health.ConfirmStop(checker, Request, () => eligible, alerts.Add));
        Assert.False(File.Exists(files.Marker));
        Assert.Empty(alerts);
    }

    [Fact]
    public void PersistentLockLeavesOneWarningAndNoRestartAuthority()
    {
        List<int> waits = [];
        var files = new HealthRestartFiles(folder.FullName, waits.Add);
        files.Prepare(Request);
        using (File.OpenRead(files.Marker + ".tmp"))
            Assert.Equal(HealthNoticeFile.Unconfirmed, Health.ConfirmStop(files, Request, () => true, alerts.Add));
        Assert.Equal([40, 80, 160], waits);
        Assert.Contains(HealthNotice.ConfirmationWarning, Assert.Single(alerts));
        Assert.False(File.Exists(files.Marker));
        Assert.True(File.Exists(files.Marker + ".tmp"));
        // Future checks may repeat the finding, never the rename or the event.
        for (int minute = 1; minute <= 60; minute++)
            Assert.Equal(RestartStep.Unconfirmed, Files.Next(Read(files), 2, Up + 60 * minute, Boot));
        var (code, pending) = HealthNoticeFile.Recovery(0, Files); // SCM still reports StopPending.
        Assert.Equal(HealthNoticeFile.Unconfirmed, code);
        Assert.Null(pending);
        Assert.NotEqual(RestartStep.Unconfirmed, Files.Next(Request, 4, Up, Boot));
        Assert.NotEqual(RestartStep.Unconfirmed, Files.Next(Request, 2, Up, Guid.NewGuid()));
        var notice = HealthNoticeFile.Describe(code, pending, null, RetryStep.Unavailable,
            [Now], 7, Now, Up);
        Assert.Equal(new HealthNotice(Now, RecoveryState.Unconfirmed, ElevatedSession: 7), HealthNotice.Parse(notice.ToString()));
        var now = DateTimeOffset.FromUnixTimeSeconds(Now);
        Assert.Equal(HealthNotice.ConfirmationWarning, notice.Summary(false, now));
        Assert.Contains("필요한 경우에만", notice.Recovery(false, now)[1]);
        Assert.Empty(notice.Recovery(true, now));
        Assert.Null(notice.Summary(true, now));
        Assert.Single(alerts);
        files.Started();
        Assert.False(File.Exists(files.Pending));
        Assert.Equal(0, HealthNoticeFile.Recovery(0, files).Code);
    }

    [Fact]
    public void APreparedFileAfterACrashIsNeverConfirmation()
    {
        var files = Files;
        Assert.True(files.PrepareStop(Request, Evidence, [], () => true));
        Assert.Equal(RestartStep.StartedSince, Files.Next(Read(files), 2, Up + 60, Boot));
        Assert.Equal(0, HealthNoticeFile.Recovery(0, files).Code);
        Assert.False(Files.RecordStart(Request, null, Up + 60, () => true));
        Assert.Equal(Request, Read(files));
        Assert.False(File.Exists(files.Marker));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LostEvidenceAfterStopIsReportedWithoutAssumingAStart(bool lostIdentity)
    {
        var files = Files;
        files.Prepare(Request);
        if (!lostIdentity) File.Delete(files.Marker + ".tmp");
        bool Owned() => lostIdentity ? throw new InvalidOperationException() : true;
        Assert.Equal(HealthNoticeFile.Unconfirmed, Health.ConfirmStop(files, Request, Owned, alerts.Add));
        Assert.Single(alerts);
        Assert.Equal(RestartStep.Unconfirmed, Files.Next(Read(files), 2, Up + 60, Boot));
        Assert.False(File.Exists(files.Marker));
    }

    [Fact]
    public void ReplacementDuringTheLastCheckIsLeftAlone()
    {
        var files = Files;
        files.Prepare(Request);
        files.Accept();
        var replacement = Request with { Requested = Now + 1, LastUptime = Up + 1 };
        Assert.False(files.RecordStart(Request, null, Up, () =>
        {
            files.Prepare(replacement);
            return true;
        }));
        Assert.Equal(replacement, files.Current());
        Assert.Equal(RestartStep.StartedSince, Files.Next(replacement, 2, Up + 1, Boot));
    }

    [Fact]
    public void LockedFinalMarkerDefersButAnInterveningStartCancelsEvenLockedRecords()
    {
        var files = Files;
        files.Prepare(Request);
        files.Accept();
        using (File.Open(files.Marker, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            AssertBlocked(() => files.Next(Request, 2, Up, Boot));
            AssertBlocked(() => files.RecordStart(Request, null, Up, () => true));
        }
        Assert.Equal(RestartStep.Start, Files.Next(Read(files), 2, Up, Boot));
        using (File.OpenRead(files.Pending))
        using (File.OpenRead(files.Marker))
            files.Started();
        Assert.Equal(RestartStep.Invalid, Files.Next(Read(files), 2, Up, Boot));
        Assert.False(Files.RecordStart(Request, null, Up, () => true));
    }

    [Fact]
    public void BlockedPreparationAndChangedStateNeverSpendTheThreeStops()
    {
        var files = Files;
        bool Issue(long now, bool ready = true) => files.PrepareStop(Request with { Requested = now },
            null, files.Recent(now), () => ready);
        using (File.Open(files.Marker + ".tmp", FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            for (int i = 0; i < 3; ++i)
                AssertBlocked(() => Issue(Now + i * 60));
        Assert.False(Issue(Now + 180, false));
        Assert.Empty(files.Recent(Now + 180));
        long first = Now + 240;
        Assert.True(Issue(first));
        using (File.OpenRead(files.History))
            AssertBlocked(() => Issue(first + 30));
        using (File.Open(files.History, FileMode.Open, FileAccess.Read, FileShare.None))
            AssertBlocked(() => Issue(first + 45));
        Assert.Equal([first], files.Recent(first + 60));
        Assert.True(Issue(first + 60));
        Assert.True(Issue(first + 120));
        Assert.False(Issue(first + HealthPolicy.RecoveryWindowSeconds));
        Assert.True(Issue(first + HealthPolicy.RecoveryWindowSeconds + 1));
    }

    [Fact]
    public void BlockedQuickStartAndFailedFinalCheckLeaveAttemptUnused()
    {
        var files = Files;
        files.Prepare(Request);
        files.Accept();
        Assert.False(files.RecordStart(Request, null, Up, () => false));
        using (File.OpenRead(files.Pending))
            AssertBlocked(() => files.RecordStart(Request, null, Up, () => true));
        Assert.Equal(Request, Read(files));
        Assert.True(files.RecordStart(Request, null, Up + 60, () => true));
        Assert.Equal(Request with { Attempts = 1, LastUptime = Up + 60 }, Read(files));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(7)] // A prior version counted some starts in health-retry.
    public void HourlyCountAndTimeAdvanceOnlyTogether(int legacy)
    {
        var files = Files;
        var evidence = Evidence with { Attempts = legacy };
        Assert.True(files.PrepareStop(Request, evidence, [], () => true));
        files.Accept();
        var reported = Request with { Attempts = PendingRestart.MaxStarts + 1, LastUptime = Up + 900 };
        files.Update(reported);
        long uptime = reported.LastUptime + SlowRetry.Interval;
        using (File.OpenRead(files.Pending))
        {
            for (int i = 0; i < SlowRetry.MaxStarts; ++i, uptime += 60)
            {
                AssertBlocked(() => files.RecordStart(reported, evidence, uptime, () => true));
                Assert.Equal(reported, Read(files));
                Assert.Equal(evidence, files.RetryFor(reported));
            }
        }
        Assert.False(files.RecordStart(reported, evidence, uptime, () => false));
        Assert.Equal(reported, Read(files));
        for (int i = legacy; i < SlowRetry.MaxStarts; i++, uptime += SlowRetry.Interval)
        {
            var pending = Read(files);
            var retry = Assert.IsType<SlowRetry>(files.RetryFor(pending));
            Assert.Equal(i, retry.Attempts);
            Assert.Equal(RestartStep.Exhausted, files.Next(pending, 2, uptime, Boot));
            Assert.Equal(RetryStep.Start, SlowRetry.Next(pending, retry, Now - Up, Image, uptime));
            Assert.True(files.RecordStart(pending, retry, uptime, () => true));
            var saved = Read(files);
            Assert.Equal(uptime, saved.LastUptime);
            Assert.Equal(i + 1, saved.HourlyAttempts);
            var next = SlowRetry.Next(saved, files.RetryFor(saved), Now - Up, Image, uptime + SlowRetry.Interval - 1);
            Assert.Equal(i + 1 == SlowRetry.MaxStarts ? RetryStep.Ended : RetryStep.Wait, next);
        }
        var final = Read(files);
        Assert.Equal(RetryStep.Ended, SlowRetry.Next(final, evidence, Now - Up, Image, uptime));
        var notice = HealthNoticeFile.Describe(3, final, files.RetryFor(final), RetryStep.Ended, [], 0, Now - Up + uptime, uptime);
        Assert.Equal(29, notice.Attempts);
        Assert.Equal(Now - Up + final.LastUptime, notice.Last);
        Assert.Equal(RecoveryState.Stopped, notice.State);
        Assert.Equal(0, notice.Next);
    }

    [Fact]
    public void OnlyExhaustedAutomaticRequestsCanCarryAnHourlyCount()
    {
        var exhausted = Request with { Attempts = PendingRestart.MaxStarts };
        Assert.Null(PendingRestart.Parse(Request + "|1"));
        Assert.Null(PendingRestart.Parse((exhausted with { StartMode = 3 }) + "|1"));
        foreach (string suffix in new[] { "|0", "|-1", "|x", "|26", "|1|1" })
            Assert.Null(PendingRestart.Parse(exhausted + suffix));
        Assert.Equal(SlowRetry.MaxStarts + 1, PendingRestart.Parse(exhausted + "|25")!.HourlyAttempts);
    }
}
