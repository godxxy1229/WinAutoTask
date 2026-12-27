using WinAutoTask.Core;
using Xunit;

namespace WinAutoTask.Core.Tests;

public sealed class TargetComparisonTests
{
    [Fact]
    public void PairComparisonMatchesExistingGroupsAcrossAllActionKinds()
    {
        string[] paths = [@"C:\병원\desk.exe", @"c:\병원\DESK.exe", @"C:\desk.exe", @"c:\DESK.EXE",
            @"C:\desk.exe ", @"C:\deſk.exe", @"C:\i.exe", @"C:\ı.exe", @"C:\İ.exe", @"C:\𐐀.exe",
            @"C:\𐐨.exe", "a" + new string('병', 511), new string('병', 513), "", "A"];
        var rules = Enum.GetValues<ActionKind>().SelectMany(action => paths.Select(path =>
            new Schedule { Action = action, Value = path })).ToArray();
        var groups = rules.Select(Planner.ConflictGroup).ToArray();
        for (int i = 0; i < rules.Length; i++)
            for (int j = 0; j < rules.Length; j++)
                Assert.Equal(groups[i] != null && groups[i] == groups[j], Planner.SameTarget(rules[i], rules[j]));
    }

    [Theory]
    [InlineData("C:\\apps")]
    [InlineData("C:\\안내")]
    public void PairwiseComparisonDoesNotAllocatePerProgram(string prefix)
    {
        var rules = Enumerable.Range(0, 256).Select(i => new Schedule
            { Action = ActionKind.Launch, Value = $"{prefix}\\report-{i}.exe" }).ToArray();
        int Compare()
        {
            int matches = 0;
            foreach (var a in rules)
                foreach (var b in rules)
                    if (a.Id != b.Id && Planner.SameTarget(a, b)) matches++;
            return matches;
        }
        Assert.Equal(0, Compare());
        // Amortize one-time runtime initialization over multiple batches.
        // Allocating even a single small string per comparison fails this gate.
        const int batches = 8;
        int found = 0;
        long start = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < batches; i++) found += Compare();
        long allocated = GC.GetAllocatedBytesForCurrentThread() - start;
        Assert.Equal(0, found);
        Assert.InRange(allocated / batches, 0, 4096);
    }
}
