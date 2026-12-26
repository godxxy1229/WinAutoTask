using System.ComponentModel;
using WinAutoTask.Setup;
using Xunit;

namespace WinAutoTask.Tests;

public sealed partial class SetupServiceTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("service=")]
    [InlineData("service=2")]
    [InlineData("service=0")] // Contradicts the saved policy in this backup.
    public void AmbiguousServiceStateLeavesPendingAndRegistrationUntouched(string? state)
    {
        machine.Running = false;
        machine.Policy = ServicePolicy.Default(false) with { Start = ServiceStart.Disabled };
        Step().Prepare();
        var pending = SetupBackup.Pending(layout)!;
        var file = Path.Combine(pending.Directory, "state");
        if (state == null) File.Delete(file);
        else File.WriteAllText(file, state);
        File.WriteAllText(layout.ServiceExe, "partial");
        machine.Calls.Clear();

        Assert.Throws<SetupReviewException>(Step().Prepare);
        Assert.Throws<SetupReviewException>(Step().Rollback);
        Assert.Empty(machine.Calls);
        Assert.True(machine.Registered);
        Assert.Equal(Path.GetFileName(pending.Directory), File.ReadAllText(layout.PendingFile));
        Assert.Equal("partial", File.ReadAllText(layout.ServiceExe));
        Assert.Equal(ServiceStart.Disabled, ServicePolicy.Read(pending.Directory)!.Start);
    }

    void FailPolicyRestoration()
    {
        Directory.CreateDirectory(layout.DataDirectory);
        machine.Policy = ServicePolicy.Default();
        Step().Prepare();
        machine.FailRestore = true;
        Assert.Throws<Win32Exception>(Step().Rollback);
        Assert.Null(SetupBackup.Pending(layout));
        Assert.Equal(RegistrationStep.RestorePolicy, ServicePolicy.Read(layout.DataRoot)!.Step);
        machine.FailRestore = false;
        machine.Calls.Clear();
    }

    [Fact]
    public void LockedServiceStateCanBeReviewedAndRetried()
    {
        Step().Prepare();
        var pending = SetupBackup.Pending(layout)!;
        using (File.Open(Path.Combine(pending.Directory, "state"), FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.Throws<SetupReviewException>(Step().Rollback);
        Assert.Equal(pending, SetupBackup.Pending(layout));
        Step().Rollback();
        Restored(true);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RepairRetainsTheOriginalPolicyWhenInterruptedWhileBlockingStarts(bool flagCleared)
    {
        machine.Policy = ServicePolicy.Default();
        machine.Policy.Save(layout.DataRoot);
        machine.Policy = machine.Policy with { Start = ServiceStart.Disabled, Actions = [], OnNonCrash = !flagCleared };
        Assert.True(machine.Running);
        Step().Prepare();
        Install();
        Assert.True(machine.Running && machine.Policy.OnNonCrash);
        Assert.Equal(ServiceStart.Automatic, machine.Policy.Start);
        Assert.Equal(ServicePolicy.Default().Actions, machine.Policy.Actions);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void LaterManualStopWinsEvenBeforePolicyRestorationFinished(bool repair, bool started)
    {
        FailPolicyRestoration();
        machine.Policy = new(ServiceStart.Manual, false, 1200, false, [new(true, 35000)]);
        if (started)
        {
            File.AppendAllText(Path.Combine(layout.DataDirectory, "service.log"), "start\n");
            machine.StartService();
            machine.Running = false;
            machine.Calls.Clear();
        }
        if (repair)
        {
            Step().Prepare();
            Install();
            Assert.Equal(1, machine.Calls.Count(c => c == "start"));
            Assert.Contains("check", machine.Calls);
        }
        else
        {
            Step().Rollback();
            Assert.Equal(["tasks"], machine.Calls);
        }
        Assert.False(machine.Running);
        Assert.True(machine.Registered && machine.Tasks);
        Assert.Equal(ServiceStart.Manual, machine.Policy.Start);
        Assert.Equal(1200u, machine.Policy.ResetSeconds);
        Assert.Equal([new RecoveryAction(true, 35000)], machine.Policy.Actions);
        Assert.Null(ServicePolicy.Read(layout.DataRoot));
        Assert.Equal(SetupLayout.PauseReason, File.ReadAllText(layout.PauseMarker));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PartlyRestoredPolicyRetriesOnlyWithoutInterveningActivity(bool laterStart)
    {
        FailPolicyRestoration();
        // Recovery actions were restored before the failed change of startup type.
        machine.Policy = ServicePolicy.Default(false) with { Start = ServiceStart.Disabled };
        if (laterStart) File.AppendAllText(Path.Combine(layout.DataDirectory, "service.log"), "start\n");
        Step().Rollback();
        Assert.Equal(!laterStart, machine.Running);
        Assert.Equal(laterStart ? ServiceStart.Disabled : ServiceStart.Automatic, machine.Policy.Start);
        Assert.Null(ServicePolicy.Read(layout.DataRoot));
    }
}

public sealed partial class SetupRecoveryTests
{
    [Fact]
    public void RollbackReportsReviewForMissingServiceState()
    {
        Step("prepare");
        var pending = SetupBackup.Pending(layout)!;
        File.Delete(Path.Combine(pending.Directory, "state"));
        Assert.Throws<SetupReviewException>(() => Step("rollback"));
        Assert.EndsWith(" cause=review", Assert.Single(Results()));
        Assert.True(machine.Registered);
        Assert.True(File.Exists(layout.PendingFile));
    }

    [Theory]
    [InlineData("0.2.0-beta.11", "0.2.0-beta.12")]
    [InlineData("0.2.0-beta.12", "0.2.0-beta.11")]
    public void LockedVersionIsRetriedBeforePruningEvenAfterAnotherRepair(string program, string data)
    {
        File.WriteAllText(layout.ServiceExe, program);
        File.WriteAllText(Path.Combine(layout.DataDirectory, SetupLayout.DataVersionName), data);
        File.WriteAllText(State + "-wal", "old WAL");
        Step("prepare");
        var backup = SetupBackup.Pending(layout)!;
        File.WriteAllText(layout.ServiceExe, machine.Package);
        var workflow = new SetupWorkflow(layout, new SetupLog(layout), machine);
        workflow.RecordDataVersion();
        File.WriteAllText(State, "new profile");
        File.WriteAllText(State + "-wal", "new WAL");
        using (File.Open(Path.Combine(backup.DataCopy, SetupLayout.DataVersionName), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            workflow.Commit();
            Assert.Null(SetupBackup.Pending(layout));
            Upgrade(machine.Package);
            Assert.Equal("schedules", Kept(backup.Directory));
            Assert.Equal(program, File.ReadAllText(Path.Combine(backup.AppCopy, "WinAutoTask.Service.exe")));
        }
        Upgrade(machine.Package);
        AssertPrevious("0.2.0-beta.12", "schedules");
        Assert.Equal("old WAL", File.ReadAllText(Path.Combine(layout.BackupRoot, Assert.Single(Backups(true)), "Data", "state.db-wal")));
        Assert.Equal("new profile", File.ReadAllText(State));
        Assert.Equal("new WAL", File.ReadAllText(State + "-wal"));
    }

    SetupBackup CancelReplacement()
    {
        Step("prepare");
        var backup = SetupBackup.Pending(layout)!;
        File.WriteAllText(layout.ServiceExe, "incomplete");
        Step("rollback");
        Assert.Null(SetupBackup.Pending(layout));
        Assert.True(machine.Active && machine.TasksReady);
        return backup;
    }

    [Fact]
    public void RepeatedRollbacksKeepTheLastProgramTreeAndEveryDataCopy()
    {
        var copies = new List<SetupBackup>();
        for (int i = 0; i < 4; i++)
        {
            File.WriteAllText(State, "profile " + i);
            copies.Add(CancelReplacement());
            Assert.Equal("old", File.ReadAllText(layout.ServiceExe));
            Assert.Equal(copies[^1], Assert.Single(copies, b => Directory.Exists(b.AppCopy)));
        }
        for (int i = 0; i < copies.Count; i++) Assert.Equal("profile " + i, Kept(copies[i].Directory));
    }

    [Fact]
    public void RollbackLeavesDifferentUnreadableAndUnclassifiedCopiesAlone()
    {
        var payload = Path.Combine(layout.AppDirectory, "runtime.bin");
        var content = new byte[128 * 1024 + 1];
        File.WriteAllBytes(payload, content);
        var original = CancelReplacement();
        content[^1] = 1;
        File.WriteAllBytes(payload, content);
        File.WriteAllText(Path.Combine(layout.AppDirectory, "extra.bin"), "extra");
        var extra = CancelReplacement();
        File.Delete(Path.Combine(layout.AppDirectory, "extra.bin"));
        var locked = CancelReplacement();
        using (File.Open(Path.Combine(locked.AppCopy, "WinAutoTask.Agent.exe"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var uncertain = CancelReplacement();
            File.WriteAllText(Path.Combine(uncertain.Directory, "state"), "service=");
            CancelReplacement();
            Assert.True(Directory.Exists(locked.AppCopy));
            Assert.True(Directory.Exists(uncertain.AppCopy));
        }
        Assert.Equal(0, File.ReadAllBytes(Path.Combine(original.AppCopy, "runtime.bin"))[^1]);
        Assert.Equal("extra", File.ReadAllText(Path.Combine(extra.AppCopy, "extra.bin")));
        CancelReplacement();
        Assert.False(Directory.Exists(locked.AppCopy));
    }
}
