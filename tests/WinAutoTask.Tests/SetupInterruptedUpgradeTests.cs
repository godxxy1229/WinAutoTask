using WinAutoTask.Setup;
using Xunit;

namespace WinAutoTask.Tests;

public sealed partial class SetupRecoveryTests
{
    [Theory]
    [InlineData(Beta26)]
    [InlineData("0.2.0-beta.029")]
    [InlineData("partial")]
    [InlineData(null)]
    public void APartialOrMixedPayloadCannotClaimANewerDataVersion(string? version)
    {
        machine.Package = Beta29;
        File.WriteAllText(VersionNote, Beta26);
        Step("prepare");
        var backup = SetupBackup.Pending(layout)!;
        var workflow = new SetupWorkflow(layout, new SetupLog(layout), machine);
        if (version != null) File.WriteAllText(layout.ServiceExe, version);
        Assert.Throws<SetupReviewException>(() => workflow.CheckPayload(backup));
        Assert.Equal(Beta26, File.ReadAllText(VersionNote));
        Assert.Equal(backup, SetupBackup.Pending(layout));
        Assert.Equal(0, machine.Starts);
        File.WriteAllText(layout.ServiceExe, Beta29 + "+win.004");
        workflow.CheckPayload(backup);
    }

    [Theory]
    [InlineData(false, false, Beta26)]
    [InlineData(false, true, Beta26)]
    [InlineData(true, false, Beta26)]
    [InlineData(true, true, Beta26)]
    [InlineData(false, false, null)]
    [InlineData(true, false, null)]
    public void InterruptedReinstallAfterRemovalKeepsTheOriginalProfile(bool failedProbe, bool legacy, string? release)
    {
        Directory.Delete(layout.AppDirectory, true);
        machine.Registered = machine.Active = false;
        machine.Package = Beta29;
        if (release != null) File.WriteAllText(VersionNote, release + "+win.004");
        File.WriteAllText(State + "-wal", "previous WAL");
        Paused(true);
        Step("prepare");
        var attempt = SetupBackup.Pending(layout)!;
        Assert.False(Directory.Exists(attempt.AppCopy));
        if (legacy) File.Delete(Path.Combine(attempt.Directory, "origin"));

        Directory.CreateDirectory(layout.AppDirectory);
        File.WriteAllText(layout.ServiceExe, Beta29 + "+build.123");
        File.WriteAllText(Path.Combine(layout.AppDirectory, "unins000.dat"), "installer");
        if (failedProbe)
        {
            var install = new SetupWorkflow(layout, new SetupLog(layout), machine);
            install.RecordDataVersion();
            machine.RegisterService();
            Assert.Throws<EngineStartException>(() => install.FinishInstall(attempt));
            Step("rollback");
            Assert.False(machine.Registered);
            Assert.Null(SetupBackup.Pending(layout));
        }

        // Power loss leaves pending. A failed probe already restored the data in a separate helper.
        Upgrade(Beta29, "new schedules");
        machine.Registered = machine.Active = true;
        File.WriteAllText(State + "-wal", "new WAL");
        var published = Assert.Single(Backups(true));
        for (int i = 0; i < 2; i++) Upgrade(Beta29);

        AssertPrevious(release ?? "unknown", "schedules");
        Assert.Equal(published, Assert.Single(Backups(true)));
        Assert.Equal("previous WAL", File.ReadAllText(Path.Combine(layout.BackupRoot, published, "Data", "state.db-wal")));
        Assert.Equal("new schedules", File.ReadAllText(State));
        Assert.Equal("new WAL", File.ReadAllText(State + "-wal"));
        Assert.Equal(Beta29, File.ReadAllText(VersionNote));
        Assert.Equal("installer", File.ReadAllText(Path.Combine(layout.AppDirectory, "unins000.dat")));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(Beta29)]
    [InlineData("0.2.0-beta.26+")]
    public void ChangedOriginCannotBeUsedToReplayFilesOrDropAnUpgrade(string? replacement)
    {
        machine.Package = Beta29;
        File.WriteAllText(layout.ServiceExe, Beta26);
        File.WriteAllText(VersionNote, Beta26);
        Step("prepare");
        var backup = SetupBackup.Pending(layout)!;
        File.WriteAllText(layout.ServiceExe, Beta29);
        File.WriteAllText(State, "current");
        var install = new SetupWorkflow(layout, new SetupLog(layout), machine);
        install.RecordDataVersion();
        var note = Path.Combine(backup.DataCopy, SetupLayout.DataVersionName);
        if (replacement == null) File.Delete(note);
        else File.WriteAllText(note, replacement);
        Assert.Throws<SetupReviewException>(() => Step("rollback"));
        Assert.Throws<SetupReviewException>(() => Step("prepare"));
        Assert.Equal("current", File.ReadAllText(State));
        Assert.Equal(backup, SetupBackup.Pending(layout));

        // If the check is delayed until after commit the source must stay protected too.
        install.Commit();
        Upgrade(Beta29);
        Assert.Empty(Backups(true));
        Assert.Equal("schedules", Kept(backup.Directory));
        Assert.True(Directory.Exists(backup.AppCopy));
        File.WriteAllText(note, Beta26);
        Upgrade(Beta29);
        AssertPrevious(Beta26, "schedules");
        Assert.Equal("current", File.ReadAllText(State));
    }

    [Fact]
    public void InterruptedVersionReplacementKeepsTheLastCompleteNote()
    {
        machine.Package = Beta29;
        File.WriteAllText(VersionNote, Beta26);
        Step("prepare");
        var install = new SetupWorkflow(layout, new SetupLog(layout), machine);
        using (File.Open(VersionNote, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var failure = Record.Exception(install.RecordDataVersion);
            Assert.True(failure is IOException or UnauthorizedAccessException);
            Assert.Equal(Beta26, File.ReadAllText(VersionNote));
        }
        install.RecordDataVersion();
        Assert.Equal(Beta29, File.ReadAllText(VersionNote));
        Step("rollback");
        Assert.Equal(Beta26, File.ReadAllText(VersionNote));
    }

    [Theory]
    [InlineData("restore")]
    [InlineData("bad")]
    [InlineData("")]
    [InlineData("\u0002")]
    public void RecoveryEvidenceSurvivesTheNewServiceConsumingTheMarker(string value)
    {
        File.WriteAllText(layout.PauseMarker, value);
        Step("prepare");
        File.WriteAllBytes(layout.PauseMarker, [1]);
        Step("rollback");
        Assert.Equal(value, File.ReadAllText(layout.PauseMarker));
        Assert.Contains(" automation=paused ", Assert.Single(Results()));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(Beta26)]
    [InlineData(Beta11)]
    public void AnUnregisteredProfileCannotDisplaceAnEqualOrNewerFallback(string? release)
    {
        File.WriteAllText(layout.ServiceExe, Beta26);
        Upgrade(Beta29, "unclassified profile");
        var published = Assert.Single(Backups(true));
        machine.Registered = machine.Active = false;
        if (release == null) File.Delete(VersionNote);
        else File.WriteAllText(VersionNote, release);
        Upgrade(Beta29, "latest");
        machine.Registered = machine.Active = true;
        Upgrade(Beta29);
        Assert.Equal(published, Assert.Single(Backups(true)));
        Assert.Equal("schedules", Kept(Path.Combine(layout.BackupRoot, published)));
        Assert.Contains(Backups(false), b => Kept(Path.Combine(layout.BackupRoot, b)) == "unclassified profile");
        Assert.Equal("latest", File.ReadAllText(State));
    }

    [Fact]
    public void AnUnreadableSourceCannotStandInForAnotherRecovery()
    {
        Step("prepare");
        File.WriteAllText(State, "later edits");
        Step("rollback");
        var previous = Assert.Single(Changed());
        File.WriteAllText(Path.Combine(previous, "source"), "bad 1");
        Step("prepare");
        var backup = SetupBackup.Pending(layout)!;
        File.WriteAllText(State, "later edits");
        Step("rollback");
        Assert.Equal("later edits", Kept(previous));
        var current = Assert.Single(Changed(), c => c != previous);
        Assert.Equal("later edits", Kept(current));
        Assert.Equal(Path.GetFileName(backup.Directory) + " 1", File.ReadAllText(Path.Combine(current, "source")));
    }

    [Fact]
    public void UnrecognizedPreviousFolderNamesAreNeverPrunedAsReleases()
    {
        var other = Path.Combine(layout.BackupRoot, "previous-0.2.0-beta.01-20261201T120000Z");
        Directory.CreateDirectory(other);
        File.WriteAllText(Path.Combine(other, "evidence"), "keep");
        File.WriteAllText(layout.ServiceExe, Beta26);
        Upgrade(Beta29);
        Assert.Equal("keep", File.ReadAllText(Path.Combine(other, "evidence")));
        Assert.StartsWith("previous-" + Beta26 + "-", Assert.Single(Backups(true)));
    }
}
