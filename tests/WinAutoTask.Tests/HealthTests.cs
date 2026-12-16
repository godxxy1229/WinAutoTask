using System.Globalization;
using Microsoft.Data.Sqlite;
using WinAutoTask.Core;
using WinAutoTask.Service;
using Xunit;

namespace WinAutoTask.Tests;

public class HealthTests
{
    const long Now = 1_800_000_000;

    [Fact]
    public void FailuresCountOnlyForSameInstanceInsideWindow()
    {
        Assert.Equal(1, HealthPolicy.NextFailures(null, 40, Now));
        Assert.Equal(3, HealthPolicy.NextFailures(HealthPolicy.Checkpoint(40, 2, Now - 30), 40, Now));
        Assert.Equal(1, HealthPolicy.NextFailures(HealthPolicy.Checkpoint(41, 2, Now - 30), 40, Now));
        Assert.Equal(1, HealthPolicy.NextFailures(HealthPolicy.Checkpoint(40, 2, Now - HealthPolicy.FailureWindowSeconds), 40, Now));
        Assert.Equal(1, HealthPolicy.NextFailures(HealthPolicy.Checkpoint(40, 2, Now + 5), 40, Now));
        Assert.Equal(1, HealthPolicy.NextFailures("40|2", 40, Now));
        Assert.Equal(1, HealthPolicy.NextFailures("40|-2|" + Now, 40, Now));
        Assert.Equal(1, HealthPolicy.NextFailures("garbage", 40, Now));
    }

    [Fact]
    public void TimestampsAreInvariantDigits()
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("ar-SA");
            Assert.Equal("1800000000", HealthPolicy.Seconds(Now));
            Assert.Equal("40|2|1800000000", HealthPolicy.Checkpoint(40, 2, Now));
        }
        finally { CultureInfo.CurrentCulture = previous; }
        Assert.True(HealthPolicy.TryParseSeconds("1800000000\r\n", out long t) && t == Now);
        Assert.False(HealthPolicy.TryParseSeconds("-5", out _));
        Assert.False(HealthPolicy.TryParseSeconds("1,800", out _));
        Assert.False(HealthPolicy.TryParseSeconds(null, out _));
    }

    [Fact]
    public void RecoveryAttemptsAreBoundedByWindowAndClock()
    {
        string S(long v) => HealthPolicy.Seconds(v);
        var recent = HealthPolicy.Recent([S(Now - 4000), S(Now - 100), "x", S(Now + 10000), S(Now - 50)], Now);
        Assert.Equal([Now - 100, Now - 50], recent);
        Assert.True(HealthPolicy.CanRecover(recent));
        var full = HealthPolicy.Recent([S(Now - 300), S(Now - 200), S(Now - 100), S(Now - 10)], Now);
        Assert.Equal(HealthPolicy.MaxRecoveries, full.Length);
        Assert.False(HealthPolicy.CanRecover(full));
        // Old attempts age out, so supervision resumes after the window.
        Assert.True(HealthPolicy.CanRecover(HealthPolicy.Recent(full.Select(S), Now + HealthPolicy.RecoveryWindowSeconds + 1)));
    }

    [Fact]
    public void MaintenanceFlagIsHonoredOnlyWhileFresh()
    {
        var now = new DateTime(2027, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        Assert.False(HealthPolicy.MaintenanceActive(null, now));
        Assert.True(HealthPolicy.MaintenanceActive(now.AddMinutes(-10), now));
        Assert.False(HealthPolicy.MaintenanceActive(now - HealthPolicy.MaintenanceLimit - TimeSpan.FromSeconds(1), now));
        Assert.False(HealthPolicy.MaintenanceActive(now.AddDays(1), now));
    }

    [Theory]
    [InlineData("\"C:\\Program Files\\WinAutoTask\\WinAutoTask.Service.exe\"", "C:\\Program Files\\WinAutoTask\\WinAutoTask.Service.exe")]
    [InlineData("\"C:\\Program Files\\WinAutoTask\\WinAutoTask.Service.exe\" --run", "C:\\Program Files\\WinAutoTask\\WinAutoTask.Service.exe")]
    [InlineData("C:\\Apps\\WinAutoTask.Service.exe", "C:\\Apps\\WinAutoTask.Service.exe")]
    [InlineData("C:\\Apps\\WinAutoTask.Service.exe --x", "C:\\Apps\\WinAutoTask.Service.exe")]
    [InlineData("C:\\Apps\\WinAutoTask.Service.exeX", null)]
    [InlineData("\"C:\\Apps\\open", null)]
    [InlineData("", null)]
    public void ServiceImagePathIsParsed(string image, string? expected) =>
        Assert.Equal(expected, HealthPolicy.ImageExecutable(image));

    [Fact]
    public void PathComparisonNormalizes()
    {
        Assert.True(HealthPolicy.SamePath("C:\\Apps\\.\\WinAutoTask.Service.exe", "c:\\apps\\WinAutoTask.Service.exe"));
        Assert.False(HealthPolicy.SamePath("C:\\Apps\\WinAutoTask.Service.exe", "C:\\Other\\WinAutoTask.Service.exe"));
        Assert.False(HealthPolicy.SamePath(null, "C:\\Apps\\WinAutoTask.Service.exe"));
    }
}

public class HealthPipeFaultTests
{
    [Theory]
    [InlineData(5, PipeFault.Busy)]
    [InlineData(6, PipeFault.Busy)]
    [InlineData(517, PipeFault.Busy)] // SQLITE_BUSY_SNAPSHOT
    [InlineData(262, PipeFault.Busy)] // SQLITE_LOCKED_SHAREDCACHE
    [InlineData(11, PipeFault.Storage)]
    [InlineData(13, PipeFault.Storage)]
    public void SqliteErrorsAreClassified(int code, PipeFault expected) =>
        Assert.Equal(expected, PipeFaults.Classify(new SqliteException("test", code)));

    [Fact]
    public void ConnectionErrorsStayPerConnection()
    {
        Assert.Equal(PipeFault.Client, PipeFaults.Classify(new IOException("broken", unchecked((int)0x8007006D))));
        Assert.Equal(PipeFault.Client, PipeFaults.Classify(new EndOfStreamException()));
        Assert.Equal(PipeFault.Client, PipeFaults.Classify(new OperationCanceledException()));
        Assert.Equal(PipeFault.Client, PipeFaults.Classify(new InvalidDataException()));
        Assert.Equal(PipeFault.Client, PipeFaults.Classify(new System.Text.Json.JsonException()));
        Assert.Equal(PipeFault.DiskFull, PipeFaults.Classify(new IOException("full", unchecked((int)0x80070070))));
        Assert.Equal(PipeFault.Unauthorized, PipeFaults.Classify(new UnauthorizedAccessException()));
        Assert.Equal(PipeFault.Dead, PipeFaults.Classify(new ObjectDisposedException("pipe")));
        Assert.Equal(PipeFault.Dead, PipeFaults.Classify(new NullReferenceException()));
    }

    [Fact]
    public void AcceptBackoffIsBounded()
    {
        Assert.Equal(TimeSpan.FromMilliseconds(100), PipeFaults.Backoff(1));
        Assert.Equal(TimeSpan.FromMilliseconds(200), PipeFaults.Backoff(2));
        Assert.Equal(TimeSpan.FromSeconds(5), PipeFaults.Backoff(30));
        Assert.Equal(TimeSpan.FromMilliseconds(100), PipeFaults.Backoff(0));
        var total = Enumerable.Range(1, PipeFaults.MaxConsecutiveFailures - 1).Sum(i => PipeFaults.Backoff(i).TotalSeconds);
        Assert.InRange(total, 10, 60);
        Assert.True(PipeFaults.Drain < TimeSpan.FromSeconds(4)); // Program waits four seconds for the listener.
    }
}

public class HealthRegistrarHelperTests
{
    [Fact]
    public void HelperOutputIsValidated()
    {
        var ok = Registrar.ParseResult(Json.Write(new Registration(["Windows 예약 수 불일치"], 2)));
        Assert.NotNull(ok);
        Assert.Equal(2, ok!.Count);
        Assert.Null(Registrar.ParseResult(""));
        Assert.Null(Registrar.ParseResult("not json"));
        Assert.Null(Registrar.ParseResult("{\"Errors\":null,\"Count\":0}"));
        Assert.Null(Registrar.ParseResult(Json.Write(new Registration(["bad\u0007"], 0))));
        Assert.Null(Registrar.ParseResult(Json.Write(new Registration([], -5))));
        Assert.Null(Registrar.ParseResult("{\"Errors\":[],\"Count\":0,\"Extra\":1}"));
    }

    [Fact]
    public void HelperRefusesNonSystemCaller()
    {
        // Test hosts never run as SYSTEM, so the helper must exit before reading input or touching Task Scheduler.
        using var id = System.Security.Principal.WindowsIdentity.GetCurrent();
        Assert.False(id.IsSystem);
        Assert.Equal(3, Registrar.RunHelper());
    }
}
