using WinAutoTask.Setup;
using Xunit;

namespace WinAutoTask.Tests;

public sealed class SetupTests : IDisposable
{
    readonly DirectoryInfo root = Directory.CreateTempSubdirectory("wat-setup-test-");
    SetupLayout Layout => new(Path.Combine(root.FullName, "Program Files", "WinAutoTask"), Path.Combine(root.FullName, "ProgramData"));
    public void Dispose() => root.Delete(true);

    [Fact]
    public void FixedCommandsAndServicePath()
    {
        Assert.Equal(Layout.ServiceExe, SetupLayout.ImageExecutable(Layout.ServiceCommandLine));
        Assert.Null(SetupCommand.Parse(["prepare", "--force"]));
        Assert.Null(SetupCommand.Parse(["prepare", "--operator", "invalid/name"]));
        Assert.Equal("test account", SetupCommand.Parse(["prepare", "--operator", "test account"])!.Operator);
        Assert.Null(SetupCommand.Parse(["install", "--no-operator", "--operator-current"]));
        Assert.True(SetupCommand.Parse(["install", "--operator-current"])!.CurrentOperator);
        Assert.True(SetupCommand.Parse(["check", "--uninstall"])!.ForUninstall);
    }

    [Fact]
    public void InvalidBackupMarkerDoesNotSelectAnArbitraryFolder()
    {
        Directory.CreateDirectory(Layout.BackupRoot);
        File.WriteAllText(Layout.PendingFile, @"..\Data");
        Assert.Throws<SetupReviewException>(() => SetupBackup.Pending(Layout));
    }

    [Fact]
    public void RollbackRestoresBothTreesAndIsRetryable()
    {
        Directory.CreateDirectory(Layout.AppDirectory);
        Directory.CreateDirectory(Layout.DataDirectory);
        string state = Path.Combine(Layout.DataDirectory, "state.db");
        string uninstaller = Path.Combine(Layout.AppDirectory, "unins000.dat");
        File.WriteAllText(uninstaller, "keep");
        File.WriteAllText(Layout.ServiceExe, "old");
        File.WriteAllText(state, "data");
        var backup = SetupBackup.Create(Layout, true, DateTime.UtcNow);
        Assert.Equal(backup, SetupBackup.Pending(Layout));
        Assert.False(File.Exists(Layout.ServiceExe));
        Assert.True(File.Exists(uninstaller));
        for(int retry=0;retry<2;retry++)
        {
            File.WriteAllText(Layout.ServiceExe, "new");
            File.WriteAllText(state, "changed");
            backup.Restore(Layout);
            Assert.Equal("old", File.ReadAllText(Layout.ServiceExe));
            Assert.Equal("data", File.ReadAllText(state));
            Assert.Equal("keep", File.ReadAllText(uninstaller));
        }
    }

    [Fact]
    public void LockedSourceLeavesOriginalProgramsIntact()
    {
        Directory.CreateDirectory(Layout.AppDirectory);
        File.WriteAllText(Layout.ServiceExe, "old");
        File.WriteAllText(Layout.AgentExe, "busy");
        using(var held = File.Open(Layout.AgentExe, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.ThrowsAny<IOException>(() => SetupBackup.Create(Layout, true, DateTime.UtcNow));
        Assert.Null(SetupBackup.Pending(Layout));
        Assert.Equal("old", File.ReadAllText(Layout.ServiceExe));
        Assert.Equal("busy", File.ReadAllText(Layout.AgentExe));
    }
}
