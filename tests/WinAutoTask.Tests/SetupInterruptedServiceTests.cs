using WinAutoTask.Setup;
using Xunit;

namespace WinAutoTask.Tests;

public sealed partial class SetupServiceTests
{
    // Simulate a power cut between changing the startup type and publishing Start.
    void InterruptStartRecord()
    {
        FailPolicyRestoration();
        var file = ServicePolicy.PathIn(layout.DataRoot);
        using (File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var failure = Record.Exception(Step().Rollback);
            Assert.True(failure is IOException or UnauthorizedAccessException);
        }
        Assert.True(File.Exists(file + ".tmp"));
        Assert.Equal(RegistrationStep.RestorePolicy, ServicePolicy.Read(layout.DataRoot)!.Step);
        Assert.Equal(ServiceStart.Automatic, machine.Policy.Start);
        Assert.False(machine.Running);
        machine.Calls.Clear();
    }

    string[] CompleteRecovery(bool repair, SetupObserver? observer = null)
    {
        var log = new SetupLog(layout) { FileReady = true };
        var workflow = new SetupWorkflow(layout, log, machine, observer);
        if (repair)
        {
            Step().Prepare();
            File.WriteAllText(layout.ServiceExe, "repaired");
            machine.RegisterService();
            workflow.FinishInstall(SetupBackup.Pending(layout)!);
        }
        else workflow.Run(new SetupCommand("rollback"));
        log.Flush();
        return File.ReadAllLines(layout.LogFile);
    }

    [Theory]
    [InlineData(false, false, false, false)]
    [InlineData(true, false, false, false)]
    [InlineData(false, false, true, false)]
    [InlineData(true, false, true, true)]
    [InlineData(false, true, false, false)]
    [InlineData(true, true, false, true)]
    [InlineData(false, true, false, true)]
    public void UncommittedStartKeepsAStopAndReportsItOnce(bool repair, bool disabled, bool laterActivity, bool removeTemp)
    {
        InterruptStartRecord();
        if (disabled) machine.Policy = machine.Policy with { Start = ServiceStart.Disabled };
        if (laterActivity) File.AppendAllText(Path.Combine(layout.DataDirectory, "service.log"), "start\n");
        if (removeTemp) File.Delete(ServicePolicy.PathIn(layout.DataRoot) + ".tmp");
        var lines = CompleteRecovery(repair);
        Assert.False(machine.Running);
        Assert.Equal(disabled ? ServiceStart.Disabled : ServiceStart.Automatic, machine.Policy.Start);
        Assert.Equal(repair ? 1 : 0, machine.Starts);
        if (repair) Assert.Contains("check", machine.Calls);
        else Assert.Equal(["tasks"], machine.Calls);
        Assert.True(machine.Tasks);
        Assert.Null(ServicePolicy.Read(layout.DataRoot));
        Assert.Null(SetupBackup.Pending(layout));
        Assert.Single(lines, l => l.EndsWith(" recovery=review", StringComparison.Ordinal));
        Assert.Single(lines, l => l.Contains(" Service stop: review.", StringComparison.Ordinal));
        var result = Assert.Single(lines, l => l.Contains(" Result: ", StringComparison.Ordinal));
        Assert.EndsWith(repair
            ? "Result: app=installed service=stopped automation=paused before=paused cause=none"
            : "Result: app=unchanged service=stopped automation=unchanged before=paused cause=none", result);
    }

    [Theory]
    [InlineData("active")]
    [InlineData("manual")]
    [InlineData("changed-recovery")]
    [InlineData("changed-flag")]
    [InlineData("later-disable")]
    public void ChangedPolicyOrAnActiveServiceDoesNotSuggestStartingIt(string state)
    {
        InterruptStartRecord();
        if (state == "active") machine.Running = true;
        if (state == "manual") machine.Policy = machine.Policy with { Start = ServiceStart.Manual };
        if (state == "changed-recovery") machine.Policy = machine.Policy with { ResetSeconds = 1234 };
        if (state == "changed-flag") machine.Policy = machine.Policy with { Start = ServiceStart.Disabled, OnNonCrash = false };
        if (state == "later-disable")
        {
            machine.Policy = machine.Policy with { Start = ServiceStart.Disabled };
            File.AppendAllText(Path.Combine(layout.DataDirectory, "service.log"), "start\n");
        }
        var original = machine.Policy;
        var lines = CompleteRecovery(false);
        Assert.Equal(original, machine.Policy);
        Assert.Equal(["tasks"], machine.Calls);
        Assert.Equal(state == "active", machine.Running);
        Assert.DoesNotContain(lines, l => l.Contains(" Service stop: review.", StringComparison.Ordinal));
    }

    [Fact]
    public void AStoppedInstallationIsPreservedWithoutAnInterruptedStartWarning()
    {
        machine.Running = false;
        machine.Policy = ServicePolicy.Default(false);
        var lines = CompleteRecovery(true);
        Assert.Single(lines, l => l.Contains(" Service stop: preserved.", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, l => l.Contains(" Service stop: review.", StringComparison.Ordinal));
        Assert.False(machine.Running);
        Assert.Equal(1, machine.Starts);
    }

    [Fact]
    public void MissingActivityEvidenceAfterFileRecoveryCannotAuthorizeARestart()
    {
        FailPolicyRestoration();
        var saved = ServicePolicy.Read(layout.DataRoot)!;
        (saved with { BeforeStart = null }).Save(layout.DataRoot);
        var lines = CompleteRecovery(false);
        Assert.Equal(["tasks"], machine.Calls);
        Assert.False(machine.Running);
        Assert.Equal(ServiceStart.Disabled, machine.Policy.Start);
        Assert.Single(lines, l => l.Contains(" Service stop: review.", StringComparison.Ordinal));
    }

    [Fact]
    public void TaskRetryCannotForgetTheReviewOrRestoreAnOlderPolicy()
    {
        InterruptStartRecord();
        machine.FailTasks = true;
        Assert.Throws<SetupReviewException>(Step().Rollback);
        var saved = ServicePolicy.Read(layout.DataRoot)!;
        Assert.True(saved.ReviewStop);
        Assert.Equal(RegistrationStep.TasksOnly, saved.Step);
        machine.FailTasks = false;
        var lines = CompleteRecovery(false);
        Assert.Equal(["tasks", "tasks"], machine.Calls);
        Assert.Single(lines, l => l.Contains(" Service stop: review.", StringComparison.Ordinal));
        Assert.Null(ServicePolicy.Read(layout.DataRoot));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MissingOrMismatchedPolicyCannotTurnAnExistingStopIntoAutomaticStartup(bool missing)
    {
        machine.Running = false;
        Step().Prepare();
        var pending = SetupBackup.Pending(layout)!;
        var saved = ServicePolicy.Read(pending.Directory)!;
        Assert.Equal(Path.GetFileName(pending.Directory), saved.Attempt);
        if (missing) File.Delete(ServicePolicy.PathIn(pending.Directory));
        else (ServicePolicy.Default() with { Attempt = "20200101T000000Z" }).Save(pending.Directory);
        ServicePolicy.Default().Save(layout.DataRoot);
        File.WriteAllText(layout.ServiceExe, "partial");
        machine.Calls.Clear();
        Assert.Throws<SetupReviewException>(Step().Rollback);
        Assert.Throws<SetupReviewException>(Step().Prepare);
        Assert.Empty(machine.Calls);
        Assert.Equal("partial", File.ReadAllText(layout.ServiceExe));
        Assert.Equal(pending, SetupBackup.Pending(layout));
        saved.Save(pending.Directory);
        Step().Rollback();
        Restored(false);
    }

    [Fact]
    public void AChangeToRecoverySettingsCancelsEvenAPublishedStartRetry()
    {
        Step().Prepare();
        machine.FailStart = true;
        Assert.Throws<System.ComponentModel.Win32Exception>(Step().Rollback);
        Assert.Equal(RegistrationStep.Start, ServicePolicy.Read(layout.DataRoot)!.Step);
        machine.FailStart = false;
        machine.Calls.Clear();
        machine.Policy = machine.Policy with { ResetSeconds = 3600 };
        Step().Rollback();
        Assert.Equal(["tasks"], machine.Calls);
        Assert.False(machine.Running);
        Assert.Equal(3600u, machine.Policy.ResetSeconds);
        Assert.Null(ServicePolicy.Read(layout.DataRoot));
    }
}
