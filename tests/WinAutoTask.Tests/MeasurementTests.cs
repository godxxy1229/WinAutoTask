using System.Diagnostics;
using WinAutoTask.Service;
using Xunit;

namespace WinAutoTask.Tests;

public sealed class MeasurementTests : IDisposable
{
    readonly string folder = Directory.CreateTempSubdirectory("wat-measure-").FullName;
    public void Dispose() => Directory.Delete(folder, true);

    [Fact]
    public void RowsAreInvariantAndCommaSafe()
    {
        var culture = Thread.CurrentThread.CurrentCulture;
        try
        {
            Thread.CurrentThread.CurrentCulture = new System.Globalization.CultureInfo("de-DE");
            var row = MeasurePolicy.Row(new DateTimeOffset(2026, 12, 21, 9, 0, 0, TimeSpan.FromHours(9)), 42, "a,b", 1.5, null, MeasurePolicy.Mib(3 * 1048576 / 2));
            Assert.Equal("2026-12-21T00:00:00.0000000Z,42,a;b,1.5,,1.50", row);
        }
        finally { Thread.CurrentThread.CurrentCulture = culture; }
    }

    [Fact]
    public void HeadersMatchRowWidth()
    {
        Assert.Equal(10, MeasurePolicy.HealthHeader.Split(',').Length);
        Assert.Equal(20, MeasurePolicy.ServiceHeader.Split(',').Length);
    }

    [Theory]
    [InlineData(long.MinValue, 0, true)]
    [InlineData(1000, 1000 + MeasurePolicy.FlushIntervalMs - 1, false)]
    [InlineData(1000, 1000 + MeasurePolicy.FlushIntervalMs, true)]
    public void SnapshotsAreRateLimited(long last, long now, bool due) => Assert.Equal(due, MeasurePolicy.Due(last, now));

    [Fact]
    public void FinishedRunWritesOneNumericRowToItsOwnFile()
    {
        Measurement.Report(folder, "display.csv", 4, 10000);
        var lines = File.ReadAllLines(Path.Combine(folder, "display.csv"));
        Assert.Equal(2, lines.Length);
        Assert.Equal(MeasurePolicy.RunHeader, lines[0]);
        var fields = lines[1].Split(',');
        Assert.Equal(10, fields.Length);
        Assert.Equal(Environment.ProcessId.ToString(), fields[1]);
        Assert.Equal("4", fields[2]);
        Assert.All(fields.Skip(1), f => Assert.True(double.TryParse(f, System.Globalization.CultureInfo.InvariantCulture, out _), f));
        Assert.Single(Directory.GetFiles(folder));
    }

    [Fact]
    public void RemovedFolderStaysRemoved()
    {
        var missing = Path.Combine(folder, "off");
        Measurement.Report(missing, "reconcile.csv", 0, 10000);
        Assert.Equal(AppendResult.Refused, MeasureLog.Append(Path.Combine(missing, "health.csv"), "h", "1", 5));
        Assert.False(Directory.Exists(missing));
    }

    [Fact]
    public async Task ConcurrentRunsKeepEveryRowAndOneHeader()
    {
        var file = Path.Combine(folder, "display.csv");
        var results = await Task.WhenAll(Enumerable.Range(0, 24).Select(i => Task.Run(() => MeasureLog.Append(file, "header", "row" + i, 500))));
        Assert.All(results, r => Assert.Equal(AppendResult.Written, r));
        var lines = File.ReadAllLines(file);
        Assert.Equal("header", lines[0]);
        Assert.Equal(Enumerable.Range(0, 24).Select(i => "row" + i).Order(), lines.Skip(1).Order());
    }

    [Fact]
    public void LockedFileSkipsTheRowAndRecovers()
    {
        var file = Path.Combine(folder, "service.csv");
        Assert.Equal(AppendResult.Written, MeasureLog.Append(file, "h", "1"));
        using (new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.Equal(AppendResult.Busy, MeasureLog.Append(file, "h", "2"));
            Measurement.Report(folder, "service.csv", 0, 10000);
        }
        Assert.Equal(AppendResult.Written, MeasureLog.Append(file, "h", "3"));
        Assert.Equal(["h", "1", "3"], File.ReadAllLines(file));
    }

    [Fact]
    public void FileStopsGrowingAtTheLimit()
    {
        var file = Path.Combine(folder, "health.csv");
        using (var stream = File.Create(file)) stream.SetLength(MeasurePolicy.MaxFileBytes - 2);
        Assert.Equal(AppendResult.Written, MeasureLog.Append(file, "h", "1"));
        Assert.Equal(AppendResult.Refused, MeasureLog.Append(file, "h", "2"));
        Assert.Equal(MeasurePolicy.MaxFileBytes, new FileInfo(file).Length);
    }

    // Runs the synthetic checks for the run matching and the long-run report. Touches no installed service.
    [Fact]
    public async Task MeasurementScriptsPassSyntheticChecks()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "WinAutoTask.slnx"))) root = root.Parent;
        Assert.NotNull(root);
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        // Windows PowerShell must not inherit the module path of PowerShell 7.
        start.Environment.Remove("PSModulePath");
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", Path.Combine(root.FullName, "scripts", "Test-Measurement.ps1") })
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        // Cold Windows PowerShell startup on shared ARM runners can exceed two
        // minutes. Bound this synthetic test separately from live smoke limits.
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        try { await process.WaitForExitAsync(limit.Token); }
        catch (OperationCanceledException) { process.Kill(true); throw; }
        Assert.True(process.ExitCode == 0, await output + await error);
        Assert.Contains("PASS measurement scripts", await output);
    }
}
