using WinAutoTask.Setup;
using Xunit;

namespace WinAutoTask.Tests;

public sealed partial class SetupRecoveryTests
{
    const string Beta11 = "0.2.0-beta.11", Beta26 = "0.2.0-beta.26", Beta29 = "0.2.0-beta.29";
    string VersionNote => Path.Combine(layout.DataDirectory, SetupLayout.DataVersionName);

    // Exercise the file steps around commit with the fake service program. Fixed clocks also
    // force name collisions on repeated repairs, without relying on how fast the test runs.
    SetupBackup StageVersion(string package, int year = 2026)
    {
        machine.Package = package;
        File.WriteAllText(layout.PauseMarker, SetupLayout.PauseReason);
        var backup = SetupBackup.Create(layout, true, new DateTime(year, 1, 1, 0, 0, 0, DateTimeKind.Utc), "paused");
        File.WriteAllText(layout.ServiceExe, package);
        new SetupWorkflow(layout, new SetupLog(layout), machine).RecordDataVersion();
        return backup;
    }

    void CommitVersion() => new SetupWorkflow(layout, new SetupLog(layout), machine).Commit();

    [Theory]
    [InlineData("0.2.")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("0.2.0-beta.11+")]
    [InlineData("0.2.0-beta.123456789012345678901234567890123456789012345678901234567890")]
    public void DamagedVersionNoteCannotRelabelNewDataAsLegacy(string damaged)
    {
        // The original beta.11 profile has no version note. Its program is the only evidence.
        File.WriteAllText(layout.ServiceExe, Beta11);
        File.WriteAllText(State, "compatible with 11");
        Assert.Null(SetupVersion.OfData(layout.DataDirectory));
        StageVersion(Beta29);
        CommitVersion();
        AssertPrevious(Beta11, "compatible with 11");
        var fallback = Assert.Single(Backups(true));

        // An old setup replaced the program without converting the newer profile. Damage
        // only the backup's note after the live version was recorded, as in the torn write.
        File.WriteAllText(layout.ServiceExe, Beta11);
        File.WriteAllText(State, "requires 29");
        var source = StageVersion(Beta29);
        var note = Path.Combine(source.DataCopy, SetupLayout.DataVersionName);
        Assert.Equal(Beta29, File.ReadAllText(note));
        File.WriteAllText(note, damaged);
        CommitVersion();
        StageVersion(Beta29);
        CommitVersion();
        Assert.Null(SetupBackup.Pending(layout));
        Assert.Equal(fallback, Assert.Single(Backups(true)));
        Assert.Equal("compatible with 11", Kept(Path.Combine(layout.BackupRoot, fallback)));
        Assert.Equal("requires 29", Kept(source.Directory));
        Assert.Equal(Beta11, File.ReadAllText(Path.Combine(source.AppCopy, "WinAutoTask.Service.exe")));
        Assert.Equal(damaged, File.ReadAllText(note));

        // Once the evidence is repaired, this is a reinstall and needs no new fallback.
        File.WriteAllText(note, Beta29);
        StageVersion(Beta29);
        CommitVersion();
        AssertPrevious(Beta11, "compatible with 11");
        Assert.Equal("requires 29", File.ReadAllText(State));
        Assert.Equal(Beta29, File.ReadAllText(VersionNote));
    }

    [Fact]
    public void ValidBuildDetailsKeepTheRecordedRelease()
    {
        File.WriteAllText(VersionNote, Beta26 + "+build.004.win-x64");
        Assert.Equal(Beta26, SetupVersion.OfData(layout.DataDirectory)!.ToString());
        File.WriteAllText(layout.ServiceExe, Beta11);
        StageVersion(Beta29);
        CommitVersion();
        AssertPrevious(Beta26, "schedules");
    }

    [Fact]
    public void MalformedLiveVersionStopsBeforeChangingTheInstallation()
    {
        File.WriteAllText(VersionNote, "0.2.");
        Assert.Throws<SetupReviewException>(() => Step("prepare"));
        Assert.Equal("0.2.", File.ReadAllText(VersionNote));
        Assert.Equal("old", File.ReadAllText(layout.ServiceExe));
        Assert.True(machine.Active && machine.TasksReady);
        Assert.False(File.Exists(layout.PauseMarker) || Directory.Exists(layout.BackupRoot));
    }

    [Fact]
    public void InterruptedLiveWriteDoesNotBlockRecoveryFromAValidPendingCopy()
    {
        File.WriteAllText(VersionNote, Beta26);
        var pending = StageVersion(Beta29);
        File.WriteAllText(VersionNote, "0.2.");
        new SetupWorkflow(layout, new SetupLog(layout), machine).Check(false);
        Assert.Equal(pending, SetupBackup.Pending(layout));
        pending.Restore(layout);
        Assert.Equal(Beta26, File.ReadAllText(VersionNote));
    }

    // beta.26 removed App even when the separate copy failed. The 'previous' marker
    // is then the only remaining record of which release could read the saved profile.
    SetupBackup DeferredLegacyCopy(string version, int year, string? profile = null)
    {
        File.WriteAllText(layout.ServiceExe, version);
        File.WriteAllText(VersionNote, version);
        File.WriteAllText(State, profile ?? version + " profile");
        var source = StageVersion(Beta26, year);
        File.Delete(layout.PendingFile);
        File.WriteAllText(Path.Combine(source.Directory, "previous"), version);
        Directory.Delete(source.AppCopy, true);
        return source;
    }

    [Theory]
    [InlineData("0.2.0-beta.23", 2099, false)]
    [InlineData("0.2.0-beta.23", 2099, true)]
    [InlineData("0.2.0-beta.9", 2099, true)]
    [InlineData("0.2.0-beta.9", 2020, true)]
    public void DeferredCopiesAcrossClockChangesKeepTheLastCompatibleProfile(string version, int year, bool lockLegacy)
    {
        var legacy = DeferredLegacyCopy(version, year);
        File.WriteAllText(State, "26 profile");
        File.WriteAllText(State + "-wal", "26 WAL");
        var source = StageVersion(Beta29);
        File.WriteAllText(State, "29 profile");
        File.WriteAllText(State + "-wal", "29 WAL");
        // The legacy source may be available immediately, or both sources may become
        // readable together on the next same-version repair.
        using (lockLegacy ? File.Open(Path.Combine(legacy.Directory, "previous"), FileMode.Open, FileAccess.Read, FileShare.None) : null)
        using (File.Open(Path.Combine(source.DataCopy, SetupLayout.DataVersionName), FileMode.Open, FileAccess.Read, FileShare.None))
            CommitVersion();
        if (lockLegacy) Assert.Equal(version + " profile", Kept(legacy.Directory));
        Assert.Equal("26 profile", Kept(source.Directory));
        for (int i = 0; i < 2; i++)
        {
            StageVersion(Beta29);
            CommitVersion();
            var name = Assert.Single(Backups(true));
            Assert.StartsWith("previous-" + Beta26 + "-", name);
            var kept = Path.Combine(layout.BackupRoot, name);
            Assert.Equal("26 profile", Kept(kept));
            Assert.Equal("26 WAL", File.ReadAllText(Path.Combine(kept, "Data", "state.db-wal")));
            Assert.Equal("29 profile", File.ReadAllText(State));
            Assert.Equal("29 WAL", File.ReadAllText(State + "-wal"));
        }
    }

    [Fact]
    public void EqualDeferredVersionsKeepBothProfilesForReviewWithoutGuessingByDate()
    {
        var first = DeferredLegacyCopy(Beta11, 2099, "first profile");
        var second = DeferredLegacyCopy(Beta11, 2020, "other profile");
        File.WriteAllText(State, "26 profile");
        StageVersion(Beta26);
        CommitVersion();
        Assert.Empty(Backups(true));
        Assert.Equal("first profile", Kept(first.Directory));
        Assert.Equal("other profile", Kept(second.Directory));
        Assert.Equal("26 profile", File.ReadAllText(State));
    }

    [Fact]
    public void LateLegacyRetryCannotReplaceAnAlreadyPublishedNewerFallback()
    {
        var legacy = DeferredLegacyCopy(Beta11, 2099);
        File.WriteAllText(State, "26 profile");
        StageVersion(Beta29);
        using (File.Open(Path.Combine(legacy.Directory, "previous"), FileMode.Open, FileAccess.Read, FileShare.None))
            CommitVersion();
        Assert.Equal(Beta11 + " profile", Kept(legacy.Directory));
        var published = Assert.Single(Backups(true));
        Assert.StartsWith("previous-" + Beta26 + "-", published);
        StageVersion(Beta29);
        CommitVersion();
        Assert.Equal(published, Assert.Single(Backups(true)));
        Assert.Equal("26 profile", Kept(Path.Combine(layout.BackupRoot, published)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PersistentMetadataLockProtectsOnlyTheUnresolvedSourceAndLatestRepair(bool alreadyClassified)
    {
        File.WriteAllText(layout.ServiceExe, Beta26);
        File.WriteAllText(VersionNote, Beta26);
        File.WriteAllText(State, "26 profile");
        var source = StageVersion(Beta29, 2099);
        File.WriteAllText(State, "29 profile");
        if (alreadyClassified)
        {
            // A failed copy leaves 'previous' instead of a pending version check.
            using (File.Open(Path.Combine(source.DataCopy, "state.db"), FileMode.Open, FileAccess.Read, FileShare.None))
                CommitVersion();
        }
        var locked = alreadyClassified ? Path.Combine(source.Directory, "previous")
            : Path.Combine(source.DataCopy, SetupLayout.DataVersionName);
        using (File.Open(locked, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            if (!alreadyClassified) CommitVersion();
            for (int i = 0; i < 4; i++)
            {
                var repair = StageVersion(Beta29);
                CommitVersion();
                Assert.Null(SetupBackup.Pending(layout));
                Assert.Equal("26 profile", Kept(source.Directory));
                Assert.Equal("29 profile", Kept(repair.Directory));
                Assert.Equal(1 + SetupLayout.KeptBackups, Backups(false).Length);
                Assert.Empty(Backups(true));
            }
        }
        StageVersion(Beta29);
        CommitVersion();
        AssertPrevious(Beta26, "26 profile");
        Assert.Equal("29 profile", File.ReadAllText(State));
    }
}
