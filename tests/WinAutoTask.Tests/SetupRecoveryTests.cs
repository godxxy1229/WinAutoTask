using System.ComponentModel;
using WinAutoTask.Setup;
using Xunit;

namespace WinAutoTask.Tests;

/// <summary>Failed, canceled and interrupted updates, with the Windows service and tasks replaced by a recorder.</summary>
public sealed class SetupRecoveryTests : IDisposable
{
    sealed class FakeMachine(SetupLayout layout) : SetupMachine(layout)
    {
        public bool Registered = true, Active = true, TasksReady = true;
        public int Starts;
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

    readonly DirectoryInfo root = Directory.CreateTempSubdirectory("wat-recovery-");
    readonly SetupLayout layout;
    readonly FakeMachine machine;
    string State => Path.Combine(layout.DataDirectory, "state.db");

    public SetupRecoveryTests()
    {
        layout = new(Path.Combine(root.FullName, "app"), Path.Combine(root.FullName, "data"));
        machine = new(layout);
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
        try { new SetupWorkflow(layout, log, machine).Run(SetupCommand.Parse([verb])!); }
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
        Assert.Empty(Directory.GetDirectories(layout.BackupRoot));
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
        Assert.Equal("stop-timeout", SetupResult.CauseOf(new TimeoutException()));
        Assert.Equal("file-mismatch", SetupResult.CauseOf(new InvalidDataException()));
        Assert.Equal("access-denied", SetupResult.CauseOf(new UnauthorizedAccessException()));
        Assert.Equal("windows-1053", SetupResult.CauseOf(new Win32Exception(1053)));
        Assert.Equal("file-error", SetupResult.CauseOf(new IOException()));
        Assert.Equal("unexpected", SetupResult.CauseOf(new InvalidOperationException()));
    }
}
