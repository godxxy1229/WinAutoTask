using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.TaskScheduler;
using WinAutoTask.Setup;
using Xunit;

namespace WinAutoTask.Tests;

// No service, scheduled task or pipe on this PC is changed. Task definitions are built in memory only.
public sealed class EngineProbeTests : IDisposable
{
    const string PausedLine = "state=paused mode=Normal paused=True agent=False\r\n";
    readonly string root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "wat probe " + Guid.NewGuid().ToString("N"))).FullName;

    public void Dispose() => Directory.Delete(root, true);

    static SecurityIdentifier Sid(WellKnownSidType type) => new(type, null);

    [Theory]
    [InlineData(false, true, false, false, false)] // signed-in administrator
    [InlineData(true, false, false, false, false)] // deployment agent that runs as SYSTEM
    [InlineData(false, false, true, false, true)]  // SSH or WinRM administrator
    [InlineData(false, true, true, false, true)]   // the network deny rule wins over interactive
    [InlineData(true, false, true, false, true)]   // the network deny rule wins over SYSTEM
    [InlineData(false, false, false, true, true)]  // S4U or stored-password task
    public void Sessions_the_pipe_refuses_ask_through_local_system(bool system, bool interactive, bool network, bool batch, bool viaSystem)
    {
        var groups = new List<IdentityReference> { Sid(WellKnownSidType.BuiltinAdministratorsSid), Sid(WellKnownSidType.AuthenticatedUserSid) };
        if (interactive) groups.Add(Sid(WellKnownSidType.InteractiveSid));
        if (network) groups.Add(Sid(WellKnownSidType.NetworkSid));
        if (batch) groups.Add(Sid(WellKnownSidType.BatchSid));
        Assert.Equal(viaSystem ? ProbeRoute.LocalSystem : ProbeRoute.Caller, EngineProbe.RouteFor(system, groups));
    }

    sealed class Script(params ProbeRun[] runs)
    {
        TimeSpan now;
        internal readonly List<TimeSpan> Limits = [];
        internal bool Active = true;
        internal TimeSpan Elapsed => now;

        internal EngineCheck Confirm() => EngineProbe.Confirm(limit =>
        {
            var run = runs[Math.Min(Limits.Count, runs.Length - 1)];
            Limits.Add(limit);
            now += run.ExitCode == null ? limit : TimeSpan.FromMilliseconds(200);
            return run;
        }, () => Active, () => now, wait => now += wait);
    }

    [Fact]
    public void A_slow_first_check_is_repeated_with_more_time()
    {
        var script = new Script(new(null, ""), new(2, "state=disconnected\r\n"), new(4, PausedLine));
        Assert.Equal(new EngineCheck(true, "paused", 3), script.Confirm());
        Assert.Equal([TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10)], script.Limits);
    }

    [Theory]
    [InlineData(null, "no-answer")]
    [InlineData(2, "disconnected")]
    public void A_service_that_never_answers_fails_within_the_budget(int? code, string last)
    {
        var script = new Script(new ProbeRun(code, ""));
        var check = script.Confirm();
        Assert.False(check.Confirmed);
        Assert.Equal(last, check.Last);
        // The last short wait between two checks may end just after the budget.
        Assert.InRange(script.Elapsed, TimeSpan.FromSeconds(25), EngineProbe.Budget + TimeSpan.FromSeconds(1));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(2)]
    public void A_stopped_service_fails_without_waiting(int? code)
    {
        var script = new Script(new ProbeRun(code, "")) { Active = false };
        Assert.Equal(new EngineCheck(false, "service-stopped", 1), script.Confirm());
    }

    [Theory]
    [InlineData(4, PausedLine, true, "paused")]
    [InlineData(6, "state=protected mode=NeedsOperator paused=True agent=False", true, "protected")]
    [InlineData(6, "state=protected mode=NeedsOperator paused=False agent=False", false, "protected-not-paused")]
    [InlineData(4, "", false, "unreadable")]
    [InlineData(4, PausedLine + "state=normal mode=Normal paused=False agent=False", false, "unreadable")]
    [InlineData(4, "state=paused mode=Normal paused=False paused=True agent=False", false, "unreadable")]
    [InlineData(4, "state=paused mode=Normal paused=True state=normal agent=False", false, "unreadable")]
    [InlineData(4, "state=normal mode=Normal paused=True agent=False", false, "unreadable")]
    [InlineData(0, "state=normal mode=Normal paused=False agent=False", false, "code-0")]
    [InlineData(3, "", false, "code-3")]
    [InlineData(5, "state=resume-held mode=Normal paused=True agent=False", false, "code-5")]
    [InlineData(unchecked((int)0x80008096), "", false, "code--2147450730")]
    public void Only_a_readable_paused_answer_passes(int code, string output, bool confirmed, string last) =>
        Assert.Equal(new EngineCheck(confirmed, last, 1), new Script(new ProbeRun(code, output)).Confirm());

    [Fact]
    public void A_check_that_hangs_is_ended_at_its_limit()
    {
        var watch = Stopwatch.StartNew();
        var run = EngineProbe.RunProcess(new(Path.Combine(Environment.SystemDirectory, "ping.exe"), "-n 30 127.0.0.1"), TimeSpan.FromMilliseconds(300));
        Assert.Null(run.ExitCode);
        Assert.InRange(watch.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(10));
    }

    [Fact]
    public void A_finished_check_returns_its_code_and_output()
    {
        var run = EngineProbe.RunProcess(new(Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/d /c echo state=paused& exit 4"), TimeSpan.FromSeconds(10));
        Assert.Equal(4, run.ExitCode);
        Assert.StartsWith("state=paused", run.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void A_full_output_pipe_does_not_block_exit_or_lose_the_last_line()
    {
        const string command = "/d /c (for /l %i in (1,1,1024) do @echo waiting-for-check-%i) & echo state=paused& exit 4";
        var run = EngineProbe.RunProcess(new(Path.Combine(Environment.SystemDirectory, "cmd.exe"), command), TimeSpan.FromSeconds(10));
        Assert.Equal(4, run.ExitCode);
        Assert.EndsWith("state=paused", run.Output.TrimEnd(), StringComparison.Ordinal);
    }

    [Fact]
    public void The_system_check_is_read_only_and_has_no_trigger()
    {
        var layout = SetupLayout.Machine();
        using var service = new TaskService();
        using var definition = SystemProbe.Define(service, layout, "id");
        Assert.Empty(definition.Triggers);
        Assert.Equal(TaskLogonType.ServiceAccount, definition.Principal.LogonType);
        Assert.Contains(definition.Principal.UserId, new[] { "SYSTEM", "S-1-5-18", @"NT AUTHORITY\SYSTEM" });
        var action = Assert.IsType<ExecAction>(Assert.Single(definition.Actions));
        Assert.Equal(Path.Combine(Environment.SystemDirectory, "cmd.exe"), action.Path);
        Assert.Equal($"/d /s /c \"\"{layout.ServiceExe}\" --check --strict > \"{layout.DataRoot}\\setup-check-id.txt\"\"", action.Arguments);
    }

    [Fact]
    public void Only_system_and_administrators_reach_the_system_check()
    {
        var security = new RawSecurityDescriptor(SystemProbe.Access);
        Assert.True(security.ControlFlags.HasFlag(ControlFlags.DiscretionaryAclProtected));
        var allowed = security.DiscretionaryAcl!.Cast<CommonAce>().Select(a => (a.AceType, a.SecurityIdentifier)).ToArray();
        Assert.Equal([(AceType.AccessAllowed, Sid(WellKnownSidType.LocalSystemSid)), (AceType.AccessAllowed, Sid(WellKnownSidType.BuiltinAdministratorsSid))], allowed);
    }

    [Fact]
    public void The_command_line_keeps_folders_with_spaces_and_the_exit_code()
    {
        var layout = new SetupLayout(Directory.CreateDirectory(Path.Combine(root, "Program Files & more")).FullName, Directory.CreateDirectory(Path.Combine(root, "Program Data")).FullName);
        // A copy of the command shell ignores these arguments and answers from its input, in place of the service.
        var shell = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        File.Copy(shell, layout.ServiceExe);
        using var run = Process.Start(new ProcessStartInfo(shell, SystemProbe.CommandArguments(layout, "id"))
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true
        })!;
        run.StandardInput.WriteLine("@echo off");
        run.StandardInput.WriteLine("echo " + PausedLine.Trim());
        run.StandardInput.WriteLine("exit 4");
        run.StandardInput.Close();
        Assert.True(run.WaitForExit(10000));
        Assert.Equal(4, run.ExitCode);
        Assert.Contains(PausedLine.Trim(), File.ReadAllText(SystemProbe.OutputFile(layout, "id")), StringComparison.Ordinal);
        Assert.Throws<SetupReviewException>(() => SystemProbe.CommandArguments(layout with { DataRoot = @"C:\%TEMP%" }, "id"));
    }

    [Theory]
    [InlineData(TaskState.Ready, 4, true)]
    [InlineData(TaskState.Ready, 0x41303, false)] // not run yet
    [InlineData(TaskState.Ready, 0x41301, false)] // the state changed before the result
    [InlineData(TaskState.Running, 4, false)]
    [InlineData(TaskState.Queued, 0x41325, false)]
    public void The_task_result_counts_only_after_the_run(TaskState state, int result, bool finished) =>
        Assert.Equal(finished, SystemProbe.Finished(state, result));

    [Fact]
    public void Initial_zero_cannot_hide_the_final_system_probe_result()
    {
        Assert.Null(SystemProbe.Observe(TaskState.Running, 0, () => throw new InvalidOperationException()));
        Assert.Null(SystemProbe.Observe(TaskState.Ready, 0, () => ""));
        Assert.Null(SystemProbe.Observe(TaskState.Ready, 0, () => PausedLine));
        Assert.Null(SystemProbe.Observe(TaskState.Ready, 4, () => throw new IOException("sharing", unchecked((int)0x80070020))));
        var completed = SystemProbe.Observe(TaskState.Ready, 4, () => PausedLine);
        Assert.NotNull(completed);
        Assert.True(new Script(completed.Value).Confirm().Confirmed);
    }

    [Theory]
    [InlineData(4, PausedLine)]
    [InlineData(6, "state=protected mode=NeedsOperator paused=True agent=False")]
    public void Inconsistent_result_must_settle_within_the_same_run(int code, string line)
    {
        Assert.Null(SystemProbe.Observe(TaskState.Ready, 0, () => line));
        Assert.True(new Script(SystemProbe.Observe(TaskState.Ready, code, () => line)!.Value).Confirm().Confirmed);
        var stuck = SystemProbe.Observe(TaskState.Ready, 0, () => line, deadline: true);
        Assert.NotNull(stuck);
        var check = new Script(stuck.Value, new(4, PausedLine)).Confirm();
        Assert.False(check.Confirmed);
        Assert.Equal(1, check.Attempts);
    }

    [Theory]
    [InlineData(0, "state=normal mode=Normal paused=False agent=False")]
    [InlineData(0, "state=resume-held mode=Normal paused=True agent=False")]
    [InlineData(4, "state=normal mode=Normal paused=False agent=False")]
    [InlineData(6, "state=protected mode=Recovering paused=False agent=False")]
    [InlineData(3, "")]
    public void Unpaused_or_rejected_system_answers_still_fail_immediately(int code, string output)
    {
        var completed = SystemProbe.Observe(TaskState.Ready, code, () => output);
        Assert.NotNull(completed);
        var check = new Script(completed.Value).Confirm();
        Assert.False(check.Confirmed);
        Assert.Equal(1, check.Attempts);
    }

    [Theory]
    [InlineData("SetupCheck-0123456789abcdef0123456789abcdef", SystemProbe.Author, true)]
    [InlineData("SetupCheck-0123456789abcdef0123456789abcdef", "Someone", false)]
    [InlineData("SetupCheck-manual", SystemProbe.Author, false)]
    [InlineData("Health", SystemProbe.Author, false)]
    public void Cleanup_removes_only_its_own_checks(string name, string author, bool ours) =>
        Assert.Equal(ours, SystemProbe.IsOurs(name, author));

    [Fact]
    public void A_detailed_failure_keeps_its_cause_word()
    {
        var error = new EngineStartException("route=local-system " + new EngineCheck(false, "no-answer", 3));
        Assert.Equal("engine-start", SetupResult.CauseOf(error));
        Assert.EndsWith("route=local-system attempts=3 last=no-answer", error.Message, StringComparison.Ordinal);
    }
}
