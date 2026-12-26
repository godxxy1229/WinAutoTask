using System.ComponentModel;
using WinAutoTask.Service;
using WinAutoTask.Setup;
using Xunit;

namespace WinAutoTask.Tests;

public sealed partial class SetupServiceTests : IDisposable
{
    sealed class Machine(SetupLayout layout) : SetupMachine(layout)
    {
        internal ServicePolicy Policy = new(ServiceStart.Manual, true, 7200, false, [new(true, 17000), new(false, 0)]);
        internal bool Registered = true, Running = true, Tasks = true, Healthy = true;
        internal bool FailRestore, FailClose, FailTasks, FailStart;
        internal int Starts, Captures;
        internal readonly List<string> Calls = [];
        public override SetupVersion? PackageVersion => null;
        public override SetupVersion? ProgramVersion(string directory) => null;
        public override void RequireTrustedData() { }
        public override void SecureData() { }
        public override void RequireOwnTasks() { }
        public override bool ServiceIsOurs() => Registered;
        public override bool ServiceIsActive() => Running;
        internal override ServicePolicy CapturePolicy()
        {
            Captures++;
            return Policy with { WasRunning = Running };
        }
        internal override void BlockStarts()
        {
            Calls.Add("block");
            Policy = Policy with { Start = ServiceStart.Disabled, Actions = [], OnNonCrash = false };
        }
        internal override void AllowProbe()
        {
            Calls.Add("allow");
            Policy = Policy with { Start = ServiceStart.Manual };
        }
        internal override void RestorePolicy(ServicePolicy policy)
        {
            Calls.Add("policy");
            if (FailRestore) throw new Win32Exception(5);
            Policy = policy;
        }
        public override void RegisterService() { Registered = true; BlockStarts(); }
        public override void DeleteService() => Registered = false;
        public override void StopService()
        {
            Calls.Add("stop");
            Assert.Equal(ServiceStart.Disabled, Policy.Start);
            Assert.Empty(Policy.Actions);
            Running = false;
        }
        public override bool StartService()
        {
            Calls.Add("start");
            Assert.NotEqual(ServiceStart.Disabled, Policy.Start);
            Starts++;
            if (FailStart) throw new Win32Exception(1053);
            return Running = true;
        }
        public override bool ConfirmPausedEngine()
        {
            Calls.Add("check");
            Assert.False(Tasks || Policy.OnNonCrash);
            Assert.Empty(Policy.Actions);
            Assert.Equal(ServiceStart.Manual, Policy.Start);
            return Healthy;
        }
        public override void QuiesceTasks() => Tasks = false;
        public override void RegisterTasks()
        {
            Calls.Add("tasks");
            if (FailTasks) throw new SetupReviewException("invalid next run");
            Tasks = true;
        }
        public override void UnregisterTasks() => Tasks = false;
        public override void ClosePrograms()
        {
            if (FailClose) throw new IOException("busy");
        }
    }

    readonly DirectoryInfo root = Directory.CreateTempSubdirectory("wat-setup-service-");
    readonly SetupLayout layout;
    readonly Machine machine;
    SetupWorkflow Step() => new(layout, new SetupLog(layout), machine);

    public SetupServiceTests()
    {
        layout = new(root.CreateSubdirectory("app").FullName, root.CreateSubdirectory("data").FullName);
        machine = new(layout);
        File.WriteAllText(layout.ServiceExe, "previous");
    }

    public void Dispose() => root.Delete(true);

    void Install()
    {
        File.WriteAllText(layout.ServiceExe, "new");
        machine.RegisterService();
        Step().FinishInstall(SetupBackup.Pending(layout)!);
    }

    void Restored(bool running)
    {
        Assert.Equal(running, machine.Running);
        Assert.True(machine.Registered && machine.Tasks);
        Assert.Equal(ServiceStart.Manual, machine.Policy.Start);
        Assert.Equal(7200u, machine.Policy.ResetSeconds);
        Assert.False(machine.Policy.OnNonCrash);
        Assert.Equal([new RecoveryAction(true, 17000), new RecoveryAction(false, 0)], machine.Policy.Actions);
        Assert.Null(SetupBackup.Pending(layout));
        Assert.Null(ServicePolicy.Read(layout.DataRoot));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void InterruptedPrepareNeverReopensTheStartWindow(bool running)
    {
        machine.Running = running;
        Step().Prepare();
        Assert.Equal(ServiceStart.Disabled, machine.Policy.Start);
        Assert.Empty(machine.Policy.Actions);
        Assert.False(machine.Running || machine.Tasks);
        File.WriteAllText(layout.ServiceExe, "partial");
        Step().Prepare();
        Assert.Equal(1, machine.Captures);
        Assert.DoesNotContain("policy", machine.Calls);
        Assert.Equal(0, machine.Starts);
        Assert.Equal(ServiceStart.Disabled, machine.Policy.Start);
        Step().Rollback();
        Restored(running);
        Assert.Equal(running ? 1 : 0, machine.Starts);
        Assert.Equal("previous", File.ReadAllText(layout.ServiceExe));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ProbePrecedesBothRecoveryPathsAndPreservesManualStop(bool running)
    {
        machine.Running = running;
        Step().Prepare();
        machine.Calls.Clear();
        Install();
        Restored(running);
        Assert.Equal(running
            ? new[] { "block", "allow", "start", "check", "tasks", "policy" }
            : new[] { "block", "allow", "start", "check", "block", "stop", "tasks", "policy" }, machine.Calls);
    }

    [Theory]
    [InlineData("engine")]
    [InlineData("tasks")]
    [InlineData("policy")]
    public void FailedInstallBlocksStartsBeforeTheRollbackHelperRuns(string failure)
    {
        Step().Prepare();
        machine.Healthy = failure != "engine";
        machine.FailTasks = failure == "tasks";
        machine.FailRestore = failure == "policy";
        if (failure == "engine") Assert.Throws<EngineStartException>(Install);
        else if (failure == "tasks") Assert.Throws<SetupReviewException>(Install);
        else Assert.Throws<Win32Exception>(Install);
        Assert.Equal(ServiceStart.Disabled, machine.Policy.Start);
        Assert.Empty(machine.Policy.Actions);
        Assert.NotNull(SetupBackup.Pending(layout));
        machine.FailTasks = machine.FailRestore = false;
        Step().Rollback();
        Restored(true);
    }

    [Fact]
    public void FailedPolicyRestoreRetriesOnlyRegistration()
    {
        Step().Prepare();
        machine.FailRestore = true;
        Assert.Throws<Win32Exception>(Step().Rollback);
        Assert.Equal(ServiceStart.Disabled, machine.Policy.Start);
        Assert.Null(SetupBackup.Pending(layout));
        Assert.NotNull(ServicePolicy.Read(layout.DataRoot));
        File.WriteAllText(layout.ServiceExe, "later edit");
        machine.FailRestore = false;
        Step().Rollback();
        Restored(true);
        Assert.Equal("later edit", File.ReadAllText(layout.ServiceExe));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StartFailureLeavesOnlyRegistrationPendingAndRetriesWithoutReplayingData(bool prepare)
    {
        Step().Prepare();
        machine.FailStart = true;
        Assert.Throws<Win32Exception>(Step().Rollback);
        Assert.Equal(RegistrationStep.Start, ServicePolicy.Read(layout.DataRoot)!.Step);
        Assert.Null(SetupBackup.Pending(layout));
        File.WriteAllText(layout.ServiceExe, "later edit");
        machine.FailStart = false;
        machine.Calls.Clear();
        if (prepare) Step().Prepare();
        Step().Rollback();
        Restored(true);
        if (!prepare) Assert.DoesNotContain("policy", machine.Calls);
        Assert.Equal(2, machine.Starts);
        Assert.Equal("later edit", File.ReadAllText(layout.ServiceExe));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void SuccessfulStartThenManualStopCancelsRetryWithoutChangingStartType(bool prepare, bool historyUnavailable)
    {
        Directory.CreateDirectory(layout.DataDirectory);
        Step().Prepare();
        machine.FailStart = true;
        Assert.Throws<Win32Exception>(Step().Rollback);
        Assert.NotNull(ServicePolicy.Read(layout.DataRoot)!.BeforeStart);
        machine.FailStart = false;
        Assert.True(machine.StartService());
        if (historyUnavailable)
            File.AppendAllText(Path.Combine(layout.DataDirectory, "service.log"), "2026-01-01T00:00:00Z start\n");
        else
        {
            var history = new RestartHistory(layout.DataDirectory);
            history.Begin(DateTimeOffset.UtcNow, 500_000);
            history.CleanStop();
        }
        machine.Running = false;
        machine.Calls.Clear();
        if (prepare) Step().Prepare();
        Step().Rollback();
        Restored(false);
        Assert.DoesNotContain("start", machine.Calls);
    }

    [Fact]
    public void LegacyStartOnlyRecordCannotOverrideAnUnverifiableStop()
    {
        machine.Running = false;
        (machine.Policy with { Step = RegistrationStep.Start }).Save(layout.DataRoot);
        Step().Rollback();
        Restored(false);
        Assert.Equal(0, machine.Starts);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public void TaskOnlyRetryHonorsSubsequentOperatorStop(bool disable, bool prepare)
    {
        Step().Prepare();
        machine.FailTasks = true;
        Assert.Throws<SetupReviewException>(Step().Rollback);
        Assert.Equal(RegistrationStep.TasksOnly, ServicePolicy.Read(layout.DataRoot)!.Step);
        machine.Running = false;
        var selected = disable ? ServiceStart.Disabled : ServiceStart.Manual;
        machine.Policy = machine.Policy with { Start = selected };
        machine.FailTasks = false;
        machine.Calls.Clear();
        if (prepare) Step().Prepare();
        Step().Rollback();
        Assert.DoesNotContain("start", machine.Calls);
        if (!prepare) Assert.DoesNotContain("policy", machine.Calls);
        Assert.Equal(selected, machine.Policy.Start);
        Assert.False(machine.Running);
        Assert.True(machine.Tasks);
        Assert.Null(ServicePolicy.Read(layout.DataRoot));
    }

    [Fact]
    public void ManualDisableDuringStartRetryRemainsInEffect()
    {
        Step().Prepare();
        machine.FailStart = true;
        Assert.Throws<Win32Exception>(Step().Rollback);
        machine.Policy = machine.Policy with { Start = ServiceStart.Disabled };
        machine.Calls.Clear();
        Step().Rollback();
        Assert.Equal(ServiceStart.Disabled, machine.Policy.Start);
        Assert.Equal(["tasks"], machine.Calls);
        Assert.Null(ServicePolicy.Read(layout.DataRoot));
    }

    [Fact]
    public void BadHealthTaskDuringRollbackDoesNotStrandTheRestoredService()
    {
        Step().Prepare();
        machine.FailTasks = true;
        Assert.Throws<SetupReviewException>(Step().Rollback);
        Assert.True(machine.Running);
        Assert.Equal(ServiceStart.Manual, machine.Policy.Start);
        Assert.Null(SetupBackup.Pending(layout));
        Assert.NotNull(ServicePolicy.Read(layout.DataRoot));
        machine.FailTasks = false;
        Step().Rollback();
        Restored(true);
    }

    [Fact]
    public void PreparationFailurePreservesThePreviousStop()
    {
        machine.Running = false;
        machine.FailClose = true;
        Assert.Throws<IOException>(Step().Prepare);
        Restored(false);
        Assert.Equal(0, machine.Starts);
    }

    [Fact]
    public void EarlierBetaBackupRestoresAutomaticRecovery()
    {
        SetupBackup.Create(layout, true, DateTime.UtcNow);
        machine.Running = false;
        Step().Rollback();
        Assert.True(machine.Running && machine.Policy.OnNonCrash);
        Assert.Equal(ServiceStart.Automatic, machine.Policy.Start);
        Assert.Equal(86400u, machine.Policy.ResetSeconds);
        Assert.Equal([5000u, 30000u, 120000u], machine.Policy.Actions.Where(a => a.Restart).Select(a => a.Delay));
    }

    [Fact]
    public void IncompletePolicyDoesNotOverrideAStop()
    {
        File.WriteAllText(ServicePolicy.PathIn(layout.DataRoot), "{\"Start\":2}");
        Assert.Throws<SetupReviewException>(Step().Prepare);
        Assert.Empty(machine.Calls);
    }
}
