using System.ComponentModel;
using WinAutoTask.Setup;
using Xunit;

namespace WinAutoTask.Tests;

public sealed class SetupTimingTests
{
    [Fact]
    public void FiveSecondStopAlreadyInProgressNeedsNoControlRequest()
    {
        Assert.False(ServiceRegistration.IsActiveState(3));
        var elapsed = TimeSpan.Zero;
        ServiceRegistration.WaitForStop(TimeSpan.FromSeconds(90),
            () => elapsed.TotalSeconds < 5 ? 3 : 1,
            () => throw new InvalidOperationException("Unexpected stop request"),
            left => left == TimeSpan.FromSeconds(85), () => elapsed, delay => elapsed += delay);
        Assert.Equal(TimeSpan.FromSeconds(5), elapsed);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1061)]
    [InlineData(1062)]
    public void ConcurrentStopRechecksStatusInsteadOfRepeatingControl(int result)
    {
        var states = new Queue<int>([2, 4, 3, 3, 1]);
        var elapsed = TimeSpan.Zero;
        int stops = 0;
        ServiceRegistration.WaitForStop(TimeSpan.FromSeconds(10), states.Dequeue,
            () => { stops++; return result; }, _ => true, () => elapsed, delay => elapsed += delay);
        Assert.Equal(1, stops);
        Assert.Empty(states);
    }

    [Fact]
    public void StopTimeoutIncludesProcessExitAndNeverRoundsUpToAnotherPoll()
    {
        var elapsed = TimeSpan.Zero;
        var timeout = TimeSpan.FromMilliseconds(750);
        Assert.Throws<TimeoutException>(() => ServiceRegistration.WaitForStop(timeout, () => 3, () => 0,
            _ => true, () => elapsed, delay => elapsed += delay));
        Assert.Equal(timeout, elapsed);
        elapsed = TimeSpan.Zero;
        Assert.Throws<TimeoutException>(() => ServiceRegistration.WaitForStop(timeout,
            () => elapsed == TimeSpan.Zero ? 3 : 1, () => 0,
            left => { Assert.Equal(TimeSpan.FromMilliseconds(250), left); return false; },
            () => elapsed, delay => elapsed += delay));
        Assert.Equal(5, Assert.Throws<Win32Exception>(() => ServiceRegistration.WaitForStop(timeout,
            () => 4, () => 5, _ => true, () => TimeSpan.Zero, _ => { })).NativeErrorCode);
    }

    [Fact]
    public void BatchInstallerWithoutProcessAccessStillRequiresExitWithinOriginalStopBudget()
    {
        Assert.True(ServiceRegistration.IsPresent((uint)Environment.ProcessId));
        Assert.False(ServiceRegistration.IsPresent(uint.MaxValue));
        var elapsed = TimeSpan.FromSeconds(4);
        var timeout = TimeSpan.FromMilliseconds(4650);
        Assert.True(ServiceRegistration.WaitForPidExit(timeout, () => elapsed.TotalMilliseconds < 4500,
            () => elapsed, delay => elapsed += delay));
        Assert.Equal(4500, elapsed.TotalMilliseconds);
        Assert.False(ServiceRegistration.WaitForPidExit(timeout, () => true,
            () => elapsed, delay => elapsed += delay));
        Assert.Equal(timeout, elapsed);
        Assert.Throws<InvalidOperationException>(() => ServiceRegistration.WaitForPidExit(timeout,
            () => throw new InvalidOperationException(), () => elapsed, delay => elapsed += delay));
    }

    static readonly DateTime Now = new(2028, 6, 1, 12, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(-1, false)]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(120, true)]
    [InlineData(121, false)]
    public void HealthMustBeScheduledInTheNextTwoMinutes(int seconds, bool expected)
    {
        Assert.Equal(expected, TaskRegistration.HealthDueSoon(Now.AddSeconds(seconds), Now));
        var wallTime = DateTime.SpecifyKind(Now.AddSeconds(seconds).ToLocalTime(), DateTimeKind.Unspecified);
        Assert.Equal(expected, TaskRegistration.HealthDueSoon(wallTime, Now));
    }

    [Fact]
    public void HealthRepairsAFutureRunAfterClockCorrection()
    {
        var boundaries = new List<DateTime>();
        var beforeCorrection = Now.AddYears(2);
        TaskRegistration.EnsureHealth(boundaries.Add,
            () => boundaries.Count == 1 ? beforeCorrection : Now.AddMinutes(1), () => Now, _ => { });
        Assert.Equal(2, boundaries.Count);
        Assert.All(boundaries, boundary => Assert.True(boundary.Kind == DateTimeKind.Utc && boundary < Now));
        Assert.NotEqual(boundaries[0], boundaries[1]);
    }

    [Fact]
    public void HealthWaitsForPropagationAndFailsClosedWhenThereIsNoNextRun()
    {
        int writes = 0, reads = 0;
        TaskRegistration.EnsureHealth(_ => writes++, () => ++reads == 1 ? DateTime.MinValue : Now.AddSeconds(30), () => Now, _ => { });
        Assert.Equal(1, writes);
        writes = 0;
        Assert.Throws<SetupReviewException>(() => TaskRegistration.EnsureHealth(_ => writes++,
            () => DateTime.MinValue, () => Now, _ => { }));
        Assert.Equal(2, writes);
    }
}
