using System.ComponentModel;
using WinAutoTask.Setup;
using Xunit;

namespace WinAutoTask.Tests;

/// <summary>Failed, canceled and interrupted updates, with the Windows service and tasks replaced by a recorder.</summary>
public sealed partial class SetupRecoveryTests : IDisposable
{
    sealed class FakeMachine(SetupLayout layout) : SetupMachine(layout)
    {
        public bool Registered = true, Active = true, TasksReady = true;
        public int Starts;
        public string Package = "0.2.0-beta.14";
        public override SetupVersion? PackageVersion => SetupVersion.Parse(Package);
        // The fake service program holds its version as text.
        public override SetupVersion? ProgramVersion(string directory)
        {
            var file = Path.Combine(directory, "WinAutoTask.Service.exe");
            return File.Exists(file) ? SetupVersion.Parse(File.ReadAllText(file)) : null;
        }
        public override bool ConfirmPausedEngine() => false;
        public Exception? StartError, CloseError;
        public override void RequireTrustedData() { }
        public override void SecureData() { }
        public override bool ServiceIsOurs() => Registered;
        public override bool ServiceIsActive() => Active;
        public override void RegisterService() => Registered = true;
        public override void DeleteService() => Registered = false;
        public override void StopService() => Active = false;
        public override bool StartService()
        {
            Starts++;
            if (StartError != null) throw StartError;
            return Active = true;
        }
        public override void RequireOwnTasks() { }
        public override void QuiesceTasks() => TasksReady = false;
        public override void RegisterTasks() => TasksReady = true;
        public override void UnregisterTasks() => TasksReady = false;
        public override void ClosePrograms() { if (CloseError != null) throw CloseError; }
    }

    sealed class FakeObserver(SetupLayout layout, FakeMachine machine) : SetupObserver(layout)
    {
        public string? ServiceWord;
        public Exception? Error;
        public override string Service() => Error != null ? throw Error : ServiceWord ?? (!machine.Registered ? "absent" : machine.Active ? "running" : "stopped");
        public override string Tasks() => machine.TasksReady ? "ready" : "disabled";
    }

    readonly DirectoryInfo root = Directory.CreateTempSubdirectory("wat-recovery-");
    readonly SetupLayout layout;
    readonly FakeMachine machine;
    readonly FakeObserver observer;
    string State => Path.Combine(layout.DataDirectory, "state.db");

    public SetupRecoveryTests()
    {
        layout = new(Path.Combine(root.FullName, "app"), Path.Combine(root.FullName, "data")) { LockGrace = TimeSpan.FromMilliseconds(50) };
        machine = new(layout);
        observer = new(layout, machine);
        Directory.CreateDirectory(layout.AppDirectory);
        Directory.CreateDirectory(layout.DataDirectory);
        File.WriteAllText(layout.ServiceExe, "old");
        File.WriteAllText(layout.AgentExe, "old agent");
        File.WriteAllText(State, "schedules");
    }
    public void Dispose() => root.Delete(true);

    // A timed pause and an indefinite pause use the same marker. The end time is in the database.
    void Paused(bool value) { if (value) File.WriteAllBytes(layout.PauseMarker, [1]); }

    // Every step is a separate process in a real setup.
    void Step(string verb)
    {
        var log = new SetupLog(layout);
        try { new SetupWorkflow(layout, log, machine, observer).Run(SetupCommand.Parse([verb])!); }
        finally { log.Flush(); }
    }
    string[] Results() => !File.Exists(layout.LogFile) ? [] : File.ReadAllLines(layout.LogFile)
        .Where(l => l.Contains(" Result: ", StringComparison.Ordinal)).Select(l => l[(l.IndexOf(" Result: ", StringComparison.Ordinal) + 1)..]).ToArray();

    [Theory]
    [InlineData(false, "running")]
    [InlineData(true, "paused")]
    public void LockedFileKeepsTheOldVersionPausedAndReportsOnce(bool paused, string before)
    {
        Paused(paused);
        using (File.Open(layout.AgentExe, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.ThrowsAny<IOException>(() => Step("prepare"));
        Assert.Equal($"Result: app=unchanged service=running automation=paused before={before} cause=file-locked", Assert.Single(Results()));
        Assert.Equal("old", File.ReadAllText(layout.ServiceExe));
        Assert.Equal("schedules", File.ReadAllText(State));
        Assert.Equal(SetupLayout.PauseReason, File.ReadAllText(layout.PauseMarker));
        Assert.True(machine.Active && machine.TasksReady);
        Assert.False(Directory.Exists(layout.BackupRoot));
    }

    string LastState() => File.ReadAllLines(layout.LogFile).Last(l => l.Contains(" State: ", StringComparison.Ordinal)).Split(" State: ")[1];
    string[] Changed() => Directory.GetDirectories(layout.BackupRoot).Where(d => SetupLayout.IsChangedDataName(Path.GetFileName(d))).Order(StringComparer.Ordinal).ToArray();
    static string Kept(string folder) => File.ReadAllText(Path.Combine(folder, "Data", "state.db"));

    [Theory]
    [InlineData("WinAutoTask.Service.exe")]
    [InlineData("WinAutoTask.Agent.exe")]
    [InlineData("README.md")]
    public void FileOpenForReadingStopsTheUpdateBeforeAnythingIsReplaced(string name)
    {
        File.WriteAllText(Path.Combine(layout.AppDirectory, "README.md"), "old text");
        // Copying this file works. Only deleting it fails.
        using (File.Open(Path.Combine(layout.AppDirectory, name), FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.ThrowsAny<IOException>(() => Step("prepare"));
        Assert.Equal("Result: app=unchanged service=running automation=paused before=running cause=file-locked", Assert.Single(Results()));
        Assert.Equal("service=running tasks=ready recovery=complete", LastState());
        Assert.Equal("old", File.ReadAllText(layout.ServiceExe));
        Assert.Equal("old agent", File.ReadAllText(layout.AgentExe));
        Assert.Equal("old text", File.ReadAllText(Path.Combine(layout.AppDirectory, "README.md")));
        Assert.Equal("schedules", File.ReadAllText(State));
        Assert.False(Directory.Exists(layout.BackupRoot));
        // The same setup works once the file is free.
        Step("prepare");
        Assert.NotNull(SetupBackup.Pending(layout));
    }

    [Fact]
    public void LoadedProgramStopsTheUpdateBeforeAnythingIsReplaced()
    {
        File.Copy(Path.Combine(Environment.SystemDirectory, "cmd.exe"), layout.DesktopExe);
        using var running = SetupProcessTests.Start(layout.DesktopExe, "");
        try
        {
            var error = Assert.ThrowsAny<IOException>(() => Step("prepare"));
            Assert.Contains("(" + running.Id + ")", error.Message);
        }
        finally { SetupProcessTests.End(running); }
        Assert.Equal("Result: app=unchanged service=running automation=paused before=running cause=file-locked", Assert.Single(Results()));
        Assert.True(File.Exists(layout.AgentExe) && File.Exists(layout.ServiceExe) && File.Exists(layout.DesktopExe));
        Assert.Null(SetupBackup.Pending(layout));
    }

    [Fact]
    public void LockThatAppearsDuringReplacementStillAllowsRecovery()
    {
        using (File.Open(layout.ServiceExe, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            // The lock came after the check: the agent is gone and the service program stays.
            Assert.ThrowsAny<IOException>(() => SetupBackup.Create(layout, true, DateTime.UtcNow, "running"));
            Assert.False(File.Exists(layout.AgentExe));
            Assert.NotNull(SetupBackup.Pending(layout));
            machine.Active = machine.TasksReady = false;
            Step("rollback");
        }
        Assert.Equal("Result: app=restored service=running automation=paused before=running cause=stopped", Assert.Single(Results()));
        Assert.Equal("service=running tasks=ready recovery=complete", LastState());
        Assert.Equal("old", File.ReadAllText(layout.ServiceExe));
        Assert.Equal("old agent", File.ReadAllText(layout.AgentExe));
        Assert.Empty(Changed());
        Assert.Null(SetupBackup.Pending(layout));
    }

    [Fact]
    public void LockedNewProgramReportsTheRealStateAndRecoversOnRetry()
    {
        Step("prepare");
        File.WriteAllText(layout.ServiceExe, "new");
        File.WriteAllText(Path.Combine(layout.AppDirectory, "added.dll"), "new");
        using (File.Open(layout.ServiceExe, FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.ThrowsAny<Exception>(() => Step("rollback"));
        Assert.Equal("Result: app=unverified service=stopped automation=paused before=running cause=stopped", Assert.Single(Results()));
        Assert.Equal("service=stopped tasks=disabled recovery=pending", LastState());
        // Everything that was free is already back.
        Assert.Equal("old agent", File.ReadAllText(layout.AgentExe));
        Assert.False(File.Exists(Path.Combine(layout.AppDirectory, "added.dll")));
        Step("rollback");
        Assert.Equal("Result: app=restored service=running automation=paused before=running cause=stopped", Results()[^1]);
        Assert.Equal("service=running tasks=ready recovery=complete", LastState());
        Assert.Equal("old", File.ReadAllText(layout.ServiceExe));
    }

    [Fact]
    public void DataChangedAfterAnInterruptedUpdateIsKeptBeforeTheRetry()
    {
        Step("prepare");
        // Power loss. The schedules are edited before setup runs again.
        File.WriteAllText(State, "edited later");
        File.WriteAllText(State + "-wal", "newest edit");
        Step("prepare");
        Assert.Equal("schedules", File.ReadAllText(State));
        Assert.False(File.Exists(State + "-wal"));
        var copy = Assert.Single(Changed());
        Assert.Equal("edited later", Kept(copy));
        Assert.Equal("newest edit", File.ReadAllText(Path.Combine(copy, "Data", "state.db-wal")));
        Assert.Equal(SetupLayout.PauseReason, File.ReadAllText(Path.Combine(copy, "Data", "paused")));
        Assert.Contains(File.ReadAllLines(layout.LogFile), l => l.Contains("changed data was kept", StringComparison.Ordinal) && l.EndsWith(Path.GetFileName(copy), StringComparison.Ordinal));
        // It survives the rest of the update, and a later one.
        Upgrade("0.2.0-beta.15");
        Assert.Equal("edited later", Kept(Assert.Single(Changed())));
    }

    [Fact]
    public void RepeatedRecoveryKeepsEachChangeOnce()
    {
        Step("prepare");
        File.WriteAllText(State, "first edit");
        for (int i = 0; i < 2; i++)
        {
            using (File.Open(State, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                Assert.ThrowsAny<IOException>(() => Step("rollback"));
            Assert.Equal("first edit", Kept(Assert.Single(Changed())));
            Assert.Equal("first edit", File.ReadAllText(State));
        }
        File.WriteAllText(State, "second edit");
        Step("rollback");
        Assert.Equal(["first edit", "second edit"], Changed().Select(Kept).Order());
        Assert.Equal("schedules", File.ReadAllText(State));
        Assert.DoesNotContain(Directory.GetDirectories(layout.BackupRoot), d => d.EndsWith(".tmp", StringComparison.Ordinal));
    }

    void FailedRollback()
    {
        using (File.Open(State, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            Assert.ThrowsAny<IOException>(() => Step("rollback"));
        Assert.NotNull(SetupBackup.Pending(layout));
    }

    [Fact]
    public void FinishedRecoveriesKeepOnlyTheNewestChange()
    {
        Assert.Equal(1, SetupLayout.KeptChangedData);
        for (int i = 0; i < 3; i++)
        {
            Step("prepare");
            File.WriteAllText(State, "edit " + i);
            Step("rollback");
            Assert.Equal("edit " + i, Kept(Assert.Single(Changed())));
        }
        // A recovery without any change leaves the copy alone.
        Step("prepare");
        Step("rollback");
        Assert.Equal("edit 2", Kept(Assert.Single(Changed())));
    }

    [Fact]
    public void UnfinishedRecoveryRemovesNoEarlierCopy()
    {
        Step("prepare");
        File.WriteAllText(State, "earlier update");
        Step("rollback");
        // The clock was ahead when that copy was made.
        Directory.Move(Assert.Single(Changed()), Path.Combine(layout.BackupRoot, "changed-29990101T000000Z"));
        Step("prepare");
        File.WriteAllText(State, "this update");
        // Left by an attempt that ended while copying. It must never count as a copy.
        Directory.CreateDirectory(Path.Combine(layout.BackupRoot, "changed.tmp", "Data"));
        File.WriteAllText(Path.Combine(layout.BackupRoot, "changed.tmp", "Data", "state.db"), "half");
        FailedRollback();
        FailedRollback();
        Assert.Equal(["earlier update", "this update"], Changed().Select(Kept).Order());
        Step("rollback");
        Assert.Equal("this update", Kept(Assert.Single(Changed())));
    }

    [Fact]
    public void FirstCopyOfOneRecoveryIsNeverReplaced()
    {
        Step("prepare");
        File.WriteAllText(State, "user edits");
        FailedRollback();
        var first = Assert.Single(Changed());
        // The recovery stopped halfway, and a restart created an empty database each time.
        foreach (var text in new[] { "empty 1", "empty 2" })
        {
            File.Delete(State);
            File.WriteAllText(State, text);
            FailedRollback();
            Assert.Equal("user edits", Kept(first));
        }
        Assert.Equal(3, Changed().Length);
        // The next setup repairs the update first and then continues with its own backup.
        Step("prepare");
        Assert.Equal("schedules", File.ReadAllText(State));
        Assert.Equal(["empty 2", "user edits"], Changed().Select(Kept).Order());
        Assert.Equal("user edits", Kept(first));
        // A canceled update after that has its own backup and no new change.
        Step("rollback");
        Assert.Equal("user edits", Kept(first));
    }

    [Fact]
    public void UnreadableDataIsNeverOverwritten()
    {
        Step("prepare");
        File.WriteAllText(State, "edited later");
        using (File.Open(State, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.ThrowsAny<IOException>(() => Step("rollback"));
        Assert.Equal("edited later", File.ReadAllText(State));
        Assert.NotNull(SetupBackup.Pending(layout));
    }

    [Fact]
    public void ResultFollowsTheObservedServiceState()
    {
        Step("prepare");
        observer.ServiceWord = "stopping";
        Step("rollback");
        Assert.Contains(" service=stopping ", Assert.Single(Results()));
        observer.Error = new Win32Exception(5);
        Step("prepare");
        Step("rollback");
        Assert.Contains(" service=unverified ", Results()[^1]);
    }

    // Reading fails, while the folder still allows the file to be replaced.
    static void DenyReading(string path, bool deny)
    {
        using var user = System.Security.Principal.WindowsIdentity.GetCurrent();
        var rule = new System.Security.AccessControl.FileSystemAccessRule(user.User!, System.Security.AccessControl.FileSystemRights.ReadData,
            System.Security.AccessControl.AccessControlType.Deny);
        var file = new FileInfo(path);
        var acl = file.GetAccessControl();
        if (deny) acl.AddAccessRule(rule); else acl.RemoveAccessRule(rule);
        file.SetAccessControl(acl);
    }

    [Fact]
    public void RecoveryReplacesAProgramFileThatCannotBeRead()
    {
        Step("prepare");
        File.WriteAllText(layout.AgentExe, "new agent");
        DenyReading(layout.AgentExe, true);
        Assert.Throws<UnauthorizedAccessException>(() => File.ReadAllText(layout.AgentExe));
        Step("rollback");
        Assert.Equal("Result: app=restored service=running automation=paused before=running cause=stopped", Assert.Single(Results()));
        Assert.Equal("old agent", File.ReadAllText(layout.AgentExe));
        Assert.Contains(File.ReadAllLines(layout.LogFile), l => l.Contains("could not be checked. Continuing the recovery. UnauthorizedAccessException", StringComparison.Ordinal));
    }

    [Fact]
    public void PreparationStopsWhenAProgramFileCannotBeChecked()
    {
        DenyReading(layout.AgentExe, true);
        Assert.Throws<UnauthorizedAccessException>(() => Step("prepare"));
        Assert.Equal("Result: app=unchanged service=running automation=paused before=running cause=access-denied", Assert.Single(Results()));
        Assert.False(Directory.Exists(layout.BackupRoot));
        DenyReading(layout.AgentExe, false);
        Assert.Equal("old agent", File.ReadAllText(layout.AgentExe));
        Assert.Equal("old", File.ReadAllText(layout.ServiceExe));
    }

    [Fact]
    public void UnreadableBackupFileLeavesTheCurrentProgramInPlace()
    {
        Step("prepare");
        File.WriteAllText(layout.AgentExe, "new agent");
        var copy = Path.Combine(SetupBackup.Pending(layout)!.AppCopy, "WinAutoTask.Agent.exe");
        DenyReading(copy, true);
        Assert.Throws<UnauthorizedAccessException>(() => Step("rollback"));
        Assert.Equal("new agent", File.ReadAllText(layout.AgentExe));
        Assert.Equal("old", File.ReadAllText(layout.ServiceExe));
        Assert.NotNull(SetupBackup.Pending(layout));
        DenyReading(copy, false);
        Step("rollback");
        Assert.Equal("old agent", File.ReadAllText(layout.AgentExe));
    }

    [Theory]
    [InlineData(false, "running")]
    [InlineData(true, "paused")]
    public void FailureBeforeThePauseLeavesAutomationAsItWas(bool paused, string before)
    {
        Paused(paused);
        machine.CloseError = new IOException("full", unchecked((int)0x80070070));
        Assert.Throws<IOException>(() => Step("prepare"));
        Assert.Equal($"Result: app=unchanged service=running automation=unchanged before={before} cause=disk-full", Assert.Single(Results()));
        Assert.Equal(paused, File.Exists(layout.PauseMarker));
        Assert.True(machine.Active && machine.TasksReady);
    }

    [Theory]
    [InlineData(false, "running")]
    [InlineData(true, "paused")]
    public void CanceledCopyRestoresTheOldVersionPaused(bool paused, string before)
    {
        Paused(paused);
        Step("prepare");
        Assert.Empty(Results());
        Assert.False(File.Exists(layout.ServiceExe));
        File.WriteAllText(layout.ServiceExe, "partly copied");
        Step("rollback");
        Assert.Equal($"Result: app=restored service=running automation=paused before={before} cause=stopped", Assert.Single(Results()));
        Assert.Equal("old", File.ReadAllText(layout.ServiceExe));
        Assert.Equal(SetupLayout.PauseReason, File.ReadAllText(layout.PauseMarker));
        Assert.Null(SetupBackup.Pending(layout));
    }

    [Fact]
    public void FailedRollbackKeepsPauseEvenWhenTheLiveDatabaseCannotBeDeleted()
    {
        Step("prepare");
        File.WriteAllText(State, "written by the new version");
        using (File.Open(State, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            Assert.ThrowsAny<IOException>(() => Step("rollback"));
        Assert.Equal(SetupLayout.PauseReason, File.ReadAllText(layout.PauseMarker));
        Assert.NotNull(SetupBackup.Pending(layout));
        Step("rollback");
        Assert.True(machine.Active);
        Assert.Equal(SetupLayout.PauseReason, File.ReadAllText(layout.PauseMarker));
        Assert.Equal("schedules",File.ReadAllText(State));
    }

    [Fact]
    public void ScmRunningAloneCannotDiscardThePreviousInstallation()
    {
        Step("prepare");
        var workflow = new SetupWorkflow(layout, new SetupLog(layout), machine);
        var error = Assert.Throws<EngineStartException>(workflow.StartInstalledService);
        Assert.Equal("engine-start", SetupResult.CauseOf(error));
        Assert.True(File.Exists(Path.Combine(SetupBackup.Pending(layout)!.AppCopy, "WinAutoTask.Service.exe")));
        Step("rollback");
        Assert.Equal("old", File.ReadAllText(layout.ServiceExe));
        Assert.True(File.Exists(layout.PauseMarker));
    }

    [Fact]
    public void InterruptedUpdateRecoversEvenWhenTheOldServiceCannotStart()
    {
        Step("prepare");
        // Power loss, then a repair run. The old service is broken, which may be why setup is running.
        File.WriteAllText(layout.ServiceExe, "partly copied");
        machine.StartError = new Win32Exception(1053);
        Step("prepare");
        Assert.Equal(0, machine.Starts);
        var pending = SetupBackup.Pending(layout)!;
        Assert.True(pending.HadService);
        Assert.Equal("running", pending.Before);
        Assert.Equal("old", File.ReadAllText(Path.Combine(pending.AppCopy, "WinAutoTask.Service.exe")));
        Assert.Equal(SetupLayout.PauseReason, File.ReadAllText(layout.PauseMarker));
        Assert.Empty(Results());
    }

    [Fact]
    public void ServiceThatCannotStartIsReportedAndDoesNotLeaveAStaleBackupPending()
    {
        Step("prepare");
        SetupBackup.Pending(layout)!.RecordCause("windows-1067");
        machine.StartError = new Win32Exception(1053);
        Assert.Throws<Win32Exception>(() => Step("rollback"));
        Assert.Equal("Result: app=restored service=stopped automation=paused before=running cause=windows-1067", Assert.Single(Results()));
        Assert.Null(SetupBackup.Pending(layout));
        // Schedules edited after the service was repaired by hand must survive the next setup.
        File.WriteAllText(State, "newer schedules");
        Step("prepare");
        Assert.Equal("newer schedules", File.ReadAllText(State));
    }

    [Fact]
    public void CanceledFirstInstallRemovesItsRegistration()
    {
        Directory.Delete(layout.AppDirectory, true);
        Directory.Delete(layout.DataDirectory, true);
        machine.Registered = machine.Active = false;
        Step("prepare");
        machine.Registered = true;
        Step("rollback");
        Assert.False(machine.Registered);
        Assert.Equal(0, machine.Starts);
        Assert.Equal("Result: app=not-installed service=unchanged automation=none before=new cause=stopped", Assert.Single(Results()));
    }

    [Fact]
    public void BackupFromAnOlderSetupHasNoRecordedDetails()
    {
        Step("prepare");
        var backup = SetupBackup.Pending(layout)!;
        File.Delete(Path.Combine(backup.Directory, "before"));
        Assert.Equal("unknown", backup.Before);
        File.WriteAllText(Path.Combine(backup.Directory, "cause"), "not one word");
        Assert.Null(backup.Cause);
        Step("rollback");
        Assert.Equal("Result: app=restored service=running automation=paused before=unknown cause=stopped", Assert.Single(Results()));
    }

    [Fact]
    public void CausesAreFixedWords()
    {
        Assert.Equal("review", SetupResult.CauseOf(new SetupReviewException("x")));
        Assert.Equal("downgrade", SetupResult.CauseOf(new SetupDowngradeException(SetupVersion.Parse("2.0.0")!, SetupVersion.Parse("1.0.0")!)));
        Assert.Equal("stop-timeout", SetupResult.CauseOf(new TimeoutException()));
        Assert.Equal("file-mismatch", SetupResult.CauseOf(new InvalidDataException()));
        Assert.Equal("access-denied", SetupResult.CauseOf(new UnauthorizedAccessException()));
        Assert.Equal("windows-1053", SetupResult.CauseOf(new Win32Exception(1053)));
        Assert.Equal("file-error", SetupResult.CauseOf(new IOException()));
        Assert.Equal("unexpected", SetupResult.CauseOf(new InvalidOperationException()));
    }

    // The parts of a successful install that decide which data is kept.
    void Upgrade(string version, string? data = null)
    {
        machine.Package = version;
        Step("prepare");
        Directory.CreateDirectory(layout.AppDirectory);
        File.WriteAllText(layout.ServiceExe, version);
        var log = new SetupLog(layout);
        var workflow = new SetupWorkflow(layout, log, machine);
        workflow.RecordDataVersion();
        workflow.Commit();
        if (data != null) File.WriteAllText(State, data);
    }

    // Setups up to beta.14 check no version, write no version and delete every other folder they recognize.
    void OlderSetup(string version)
    {
        var backup = SetupBackup.Create(layout, true, DateTime.UtcNow);
        File.WriteAllText(layout.ServiceExe, version);
        File.Delete(layout.PendingFile);
        Directory.Delete(backup.AppCopy, true);
        foreach (var other in Directory.GetDirectories(layout.BackupRoot))
        {
            if (other != backup.Directory && System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(other), @"^\d{8}T\d{6}Z(-\d+)?$"))
                Directory.Delete(other, true);
        }
    }

    string[] Backups(bool previous) => Directory.GetDirectories(layout.BackupRoot).Select(d => Path.GetFileName(d)!)
        .Where(previous ? SetupLayout.IsPreviousDataName : SetupLayout.IsBackupName).ToArray();

    void AssertPrevious(string version, string data)
    {
        var name = Assert.Single(Backups(true));
        Assert.StartsWith("previous-" + version + "-", name);
        Assert.False(SetupLayout.IsBackupName(name));
        var copy = Path.Combine(layout.BackupRoot, name, "Data");
        Assert.Equal(data, File.ReadAllText(Path.Combine(copy, "state.db")));
        // Restored by hand, this copy must still open paused.
        Assert.Equal(SetupLayout.PauseReason, File.ReadAllText(Path.Combine(copy, "paused")));
        Assert.Single(Backups(false));
        Assert.Equal(2, Directory.GetDirectories(layout.BackupRoot).Length);
    }

    [Fact]
    public void DataFromBeforeTheVersionChangeSurvivesReinstallsAndAnOlderSetup()
    {
        File.WriteAllText(layout.ServiceExe, "0.2.0-beta.11");
        File.WriteAllText(State, "beta.11 data");
        Directory.CreateDirectory(Path.Combine(layout.DataDirectory, "measure"));
        File.WriteAllText(Path.Combine(layout.DataDirectory, "measure", "health.csv"), "large");
        Upgrade("0.2.0-beta.14", "beta.14 data");
        AssertPrevious("0.2.0-beta.11", "beta.11 data");
        Assert.False(Directory.Exists(Path.Combine(layout.BackupRoot, Backups(true)[0], "Data", "measure")));
        Upgrade("0.2.0-beta.14");
        AssertPrevious("0.2.0-beta.11", "beta.11 data");
        OlderSetup("0.2.0-beta.11");
        AssertPrevious("0.2.0-beta.11", "beta.11 data");
        // beta.11 cannot convert the newer data, so upgrading again must not replace the readable copy with it.
        Upgrade("0.2.0-beta.14");
        AssertPrevious("0.2.0-beta.11", "beta.11 data");
        Upgrade("0.2.0-beta.15");
        AssertPrevious("0.2.0-beta.14", "beta.14 data");
    }

    [Fact]
    public void DataRestoredByHandIsKeptAtTheNextUpgrade()
    {
        File.WriteAllText(layout.ServiceExe, "0.2.0-beta.11");
        Upgrade("0.2.0-beta.14", "beta.14 data");
        OlderSetup("0.2.0-beta.11");
        Directory.Delete(layout.DataDirectory, true);
        SetupBackup.CopyTree(Path.Combine(layout.BackupRoot, Assert.Single(Backups(true)), "Data"), layout.DataDirectory);
        File.WriteAllText(State, "edited on beta.11");
        Upgrade("0.2.0-beta.14");
        AssertPrevious("0.2.0-beta.11", "edited on beta.11");
    }

    [Fact]
    public void UninstallingFirstStillKeepsTheRightData()
    {
        // Data of an earlier version without its programs has no recorded version.
        File.WriteAllText(State, "earlier data");
        Directory.Delete(layout.AppDirectory, true);
        Upgrade("0.2.0-beta.14", "beta.14 data");
        AssertPrevious("unknown", "earlier data");
        Directory.Delete(layout.AppDirectory, true);
        Upgrade("0.2.0-beta.14");
        AssertPrevious("unknown", "earlier data");
        Upgrade("0.2.0-beta.15", "beta.15 data");
        AssertPrevious("0.2.0-beta.14", "beta.14 data");
        // Going back after an uninstall must keep the copy that the older version can read.
        Directory.Delete(layout.AppDirectory, true);
        Upgrade("0.2.0-beta.14");
        Upgrade("0.2.0-beta.14");
        AssertPrevious("0.2.0-beta.14", "beta.14 data");
    }

    [Fact]
    public void RolledBackUpdateKeepsNoSeparateCopyAndRestoresTheVersionNote()
    {
        File.WriteAllText(layout.ServiceExe, "0.2.0-beta.14");
        machine.Package = "0.2.0-beta.15";
        Step("prepare");
        new SetupWorkflow(layout, new SetupLog(layout), machine).RecordDataVersion();
        Assert.Equal("0.2.0-beta.15", SetupVersion.OfData(layout.DataDirectory)!.ToString());
        Step("rollback");
        Assert.Null(SetupVersion.OfData(layout.DataDirectory));
        Assert.Empty(Backups(true));
        Upgrade("0.2.0-beta.14");
        Assert.Empty(Backups(true));
        Assert.Single(Backups(false));
    }

    [Fact]
    public void FailedSeparateCopyIsRetriedBeforeItsBackupIsPruned()
    {
        File.WriteAllText(layout.ServiceExe, "0.2.0-beta.11");
        File.WriteAllText(State, "beta.11 data");
        Step("prepare");
        File.WriteAllText(layout.ServiceExe, "0.2.0-beta.14");
        var backup = SetupBackup.Pending(layout)!;
        var workflow = new SetupWorkflow(layout, new SetupLog(layout), machine);
        workflow.RecordDataVersion();
        using (File.Open(Path.Combine(backup.DataCopy, "state.db"), FileMode.Open, FileAccess.Read, FileShare.None))
            workflow.Commit();
        Assert.Null(SetupBackup.Pending(layout));
        Assert.Empty(Backups(true));
        Assert.False(Directory.Exists(backup.AppCopy));
        File.WriteAllText(State, "beta.14 data");
        Upgrade("0.2.0-beta.14");
        AssertPrevious("0.2.0-beta.11", "beta.11 data");
        Assert.False(Directory.Exists(backup.Directory));
    }

    [Theory]
    [InlineData("0.2.0-beta.10", "0.2.0-beta.9", true)]
    [InlineData("0.2.0-beta.9", "0.2.0-beta.10", false)]
    [InlineData("0.2.0-beta.14+65182c6", "0.2.0-beta.14", false)]
    [InlineData("0.2.0", "0.2.0-beta.14", true)]
    [InlineData("not a version", "0.2.0-beta.1", false)]
    public void DirectDowngradeStopsBeforeAnyChange(string installed, string package, bool blocked)
    {
        File.WriteAllText(layout.ServiceExe, installed);
        machine.Package = package;
        if (!blocked)
        {
            Step("prepare");
            Assert.NotNull(SetupBackup.Pending(layout));
            return;
        }
        Assert.Throws<SetupDowngradeException>(() => Step("prepare"));
        Assert.Equal("Result: app=unchanged service=unchanged automation=unchanged before=running cause=downgrade", Assert.Single(Results()));
        Assert.Equal(installed, File.ReadAllText(layout.ServiceExe));
        Assert.False(File.Exists(layout.PauseMarker) || Directory.Exists(layout.BackupRoot));
        Assert.True(machine.Active && machine.TasksReady);
    }

    [Fact]
    public void InterruptedUpdateIsComparedWithTheVersionInItsBackup()
    {
        File.WriteAllText(layout.ServiceExe, "0.2.0-beta.14");
        machine.Package = "0.2.0-beta.15";
        Step("prepare");
        File.WriteAllText(layout.ServiceExe, "0.2.0-beta.15");
        machine.Package = "0.2.0-beta.11";
        Assert.Throws<SetupDowngradeException>(() => Step("prepare"));
        Assert.Equal("0.2.0-beta.15", File.ReadAllText(layout.ServiceExe));
        machine.Package = "0.2.0-beta.14";
        Step("prepare");
        Assert.Equal("0.2.0-beta.14", File.ReadAllText(Path.Combine(SetupBackup.Pending(layout)!.AppCopy, "WinAutoTask.Service.exe")));
    }

    [Fact]
    public void VersionsFollowSemanticOrder()
    {
        string[] ordered = ["0.2.0-alpha", "0.2.0-beta", "0.2.0-beta.2", "0.2.0-beta.9", "0.2.0-beta.10", "0.2.0-beta.x", "0.2.0", "0.2.1-beta.1", "0.10.0", "1.0.0"];
        for (int i = 0; i < ordered.Length; i++)
            for (int j = 0; j < ordered.Length; j++)
                Assert.Equal(i.CompareTo(j), Math.Sign(SetupVersion.Parse(ordered[i])!.CompareTo(SetupVersion.Parse(ordered[j]))));
        foreach (var text in new[] { null, "", "0.2", "0.2.0.0", "0.2.0-", "0.2.0-beta.", "0.2.0-beta.01", "v0.2.0", @"0.2.0-..\x" })
            Assert.Null(SetupVersion.Parse(text));
        // Read from a real program file, as setup does for the installed version.
        File.Copy(typeof(SetupVersion).Assembly.Location, Path.Combine(layout.AppDirectory, "WinAutoTask.Service.dll"));
        Assert.Equal(SetupVersion.Package!.ToString(), SetupVersion.OfPrograms(layout.AppDirectory)!.ToString());
    }
}
