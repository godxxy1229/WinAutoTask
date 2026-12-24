using System.Diagnostics;
using WinAutoTask.Setup;
using Xunit;

namespace WinAutoTask.Tests;

/// <summary>Closes copies of the Windows command prompt that run from a temporary folder under our program names.</summary>
public sealed class SetupProcessTests : IDisposable
{
    readonly DirectoryInfo root = Directory.CreateTempSubdirectory("wat-process-");
    public void Dispose() => root.Delete(true);

    // It waits for input, so it stays open until it is ended.
    internal static Process Start(string file, string argument) => Process.Start(new ProcessStartInfo(file, argument)
    {
        UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
    })!;

    internal static void End(Process process)
    {
        if (!process.HasExited) process.Kill();
        process.WaitForExit();
    }

    [Fact]
    public void OnlyTheSimulationEngineOfThisInstallationIsEnded()
    {
        var layout = new SetupLayout(Path.Combine(root.FullName, "app"), Path.Combine(root.FullName, "data")) { LockGrace = TimeSpan.FromSeconds(5) };
        var other = Path.Combine(root.FullName, "other", "WinAutoTask.Service.exe");
        foreach (var file in new[] { layout.ServiceExe, other })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.Copy(Path.Combine(Environment.SystemDirectory, "cmd.exe"), file);
        }
        using var simulation = Start(layout.ServiceExe, "--sandbox");
        using var helper = Start(layout.ServiceExe, "--health");
        using var foreign = Start(other, "--sandbox");
        try
        {
            RunningPrograms.Close(layout, TimeSpan.FromMilliseconds(500));
            Assert.True(simulation.WaitForExit(5000));
            Assert.False(helper.HasExited || foreign.HasExited);
            // The helper may be changing a display. It blocks the update instead of being ended.
            Assert.Contains("(" + helper.Id + ")", Assert.Throws<IOException>(() => FileLocks.RequireFree(layout with { LockGrace = TimeSpan.Zero })).Message);
            End(helper);
            FileLocks.RequireFree(layout);
            File.Delete(layout.ServiceExe);
        }
        finally
        {
            foreach (var process in new[] { simulation, helper, foreign }) End(process);
        }
    }

    [Fact]
    public void LockCheckKeepsProgramsCompressed()
    {
        var layout = new SetupLayout(Path.Combine(root.FullName, "app"), Path.Combine(root.FullName, "data")) { LockGrace = TimeSpan.FromSeconds(5) };
        Directory.CreateDirectory(layout.AppDirectory);
        var file = Path.Combine(layout.AppDirectory, "System.Private.CoreLib.dll");
        File.Copy(typeof(object).Assembly.Location, file);
        // Not every test volume supports this compression.
        if (PayloadCompression.Compress(file, PayloadCompression.Mode.Lzx) != 0) return;
        FileLocks.RequireFree(layout);
        Assert.Equal(PayloadCompression.Mode.Lzx, PayloadCompression.InstalledMode(layout.AppDirectory));
    }

    [Theory]
    [InlineData("\"C:\\Program Files\\WinAutoTask\\WinAutoTask.Service.exe\" --sandbox", true)]
    [InlineData("C:\\WinAutoTask\\WinAutoTask.Service.exe --sandbox ", true)]
    [InlineData("\"C:\\Program Files\\WinAutoTask\\WinAutoTask.Service.exe\"", false)]
    [InlineData("\"C:\\WinAutoTask\\WinAutoTask.Service.exe\" --health", false)]
    [InlineData("\"C:\\WinAutoTask\\WinAutoTask.Service.exe\" --sandbox --health", false)]
    [InlineData("\"C:\\--sandbox\\WinAutoTask.Service.exe\"", false)]
    [InlineData("\"--sandbox", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void SimulationNeedsItsExactCommandLine(string? line, bool expected) => Assert.Equal(expected, RunningPrograms.IsSimulation(line));
}
