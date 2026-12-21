using WinAutoTask.Service;
using Xunit;

namespace WinAutoTask.Tests;

public class MeasurementTests
{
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
}
