using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using WinAutoTask.Core;
using WinAutoTask.Service;
using WinAutoTask.Windows;
using Xunit;
using static WinAutoTask.Core.I18n;
using static WinAutoTask.Windows.RecoveryStage;

namespace WinAutoTask.Tests;

// Synthetic calls and private files only. No service controller, live pipes or delays.
public sealed class HealthObservationTests : IDisposable
{
    const long Now = 1_900_000_000;
    const int Pid = 2451;
    const string Secret = "private-name-and-command";
    readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("wat-health-evidence-");
    string PathOf(string file) => Path.Combine(folder.FullName, file);
    string Body => PathOf("health-evidence");
    string Counter => PathOf("health.txt");

    public HealthObservationTests()
    {
        // Allow replacement of the protected file in this test folder only.
        using var user = WindowsIdentity.GetCurrent();
        var access = folder.GetAccessControl(AccessControlSections.Access);
        access.AddAccessRule(new(user.User!, FileSystemRights.DeleteSubdirectoriesAndFiles, AccessControlType.Allow));
        folder.SetAccessControl(access);
    }

    public void Dispose() => folder.Delete(true);

    static HealthObservation Miss(int count = 1, long at = Now) => new()
    {
        Failures = count, Stage = CallStage.Read, Result = ProbeResult.Timeout, At = at,
        Stages = count >= 3 ? Entered : 0
    };

    static HealthObservation Reply(long at, bool error = false) => new()
    {
        Stage = CallStage.Read, Result = error ? ProbeResult.ErrorReply : ProbeResult.Reply, At = at
    };

    [Fact]
    public void SameTotalCanMeanDifferentPhaseTimes()
    {
        static long Tick(int ms) => ms * Stopwatch.Frequency / 1000;
        static HealthRecord Measure(int connection, int total)
        {
            var probe = Miss();
            var timing = probe.Timing;
            timing.Begin = 0;
            timing.Connect = 0;
            timing.Verify = Tick(connection);
            timing.Write = Tick(connection + 2);
            timing.Read = Tick(connection + 5);
            timing.End = Tick(total);
            return HealthRecord.Decode(probe.Update(default).Encode(), Now);
        }
        var fast = Measure(5, 4500);
        var slow = Measure(1500, 4500);
        Assert.Equal((ushort)4500, fast.First.Total);
        Assert.Equal(fast.First.Total, slow.First.Total);
        Assert.Equal((ushort)4490, fast.First.Read);
        Assert.Equal((ushort)2995, slow.First.Read);
        Assert.NotEqual(fast.Encode(), slow.Encode());
        var saturated = Measure(0, 90000);
        Assert.Equal((ushort)0, saturated.First.Connect);
        Assert.Equal(ProbeSample.Limit, saturated.First.Read);
        Assert.Equal(ProbeSample.Limit, saturated.First.Total);
        Assert.Null(Miss().Sample().Connect);
    }

    [Fact]
    public async Task ExchangeKeepsItsStageAndDeadlineSemantics()
    {
        using var stream = new MemoryStream();
        var probe = Miss();
        var error = await Assert.ThrowsAsync<EndOfStreamException>(() =>
            Transport.Exchange(stream, new(Operation.Health), default, default, probe.Timing));
        probe.Fault(error);
        Assert.NotNull(probe.Timing.Write);
        Assert.NotNull(probe.Timing.Read);
        Assert.Equal(CallStage.Read, probe.Stage);
        Assert.Equal(ProbeResult.Closed, probe.Result);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        foreach (bool callerCancelled in new[] { false, true })
        {
            var timing = new CallTiming();
            var cancelledCall = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                Transport.Exchange(stream, new(Operation.Health), cancelled.Token, callerCancelled ? cancelled.Token : default, timing));
            probe.Fault(cancelledCall);
            Assert.NotNull(timing.Write);
            Assert.Null(timing.Read);
            Assert.Equal(CallStage.Write, probe.Stage);
            Assert.Equal(callerCancelled ? ProbeResult.Other : ProbeResult.Timeout, probe.Result);
        }
    }

    [Fact]
    public void KeepOnlyTheObservedPhaseAndAClosedSetOfFailureReasons()
    {
        foreach (CallStage stage in Enum.GetValues<CallStage>())
        {
            var probe = Miss();
            var error = new UnauthorizedAccessException(Secret);
            CallFault.Mark(error, stage, default);
            probe.Fault(error);
            var t = probe.Timing;
            t.Connect = 0;
            if (stage >= CallStage.Verify) t.Verify = 0;
            if (stage >= CallStage.Write) t.Write = 0;
            if (stage == CallStage.Read) t.Read = 0;
            var record = HealthRecord.Decode(probe.Update(default).Encode(), Now);
            Assert.Equal(stage, record.First.Stage);
            Assert.Equal(ProbeResult.Denied, record.First.Result);
            Assert.Equal(stage >= CallStage.Verify, record.First.Verify.HasValue);
            Assert.Equal(stage >= CallStage.Write, record.First.Write.HasValue);
            Assert.Equal(stage == CallStage.Read, record.First.Read.HasValue);
        }
    }

    sealed class NoMetadata : Exception
    {
        public override System.Collections.IDictionary Data => throw new InvalidOperationException(Secret);
    }

    [Fact]
    public async Task UnreadableFaultDetailsCannotPreventRecovery()
    {
        File.WriteAllText(Counter, HealthPolicy.Checkpoint(Pid, 2, DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
        var observation = new HealthObservation();
        int attempts = 0;
        int result = await Health.Probe(Pid, Counter, observation, timing =>
        {
            timing.Connect = timing.Begin;
            return Task.FromException<Response>(new NoMetadata());
        }, () => Assert.Fail(), (_, _) => { attempts++; return 3; });
        Assert.Equal(3, result);
        Assert.Equal(1, attempts);
        Assert.True(observation.Publish(Body));
        var sample = HealthRecord.Load(Body, observation.At).Third;
        Assert.Equal(ProbeResult.Other, sample.Result);
        Assert.Null(sample.Stage);
        Assert.Null(sample.Connect);
    }

    [Fact]
    public void RoutineChecksAndRepeatedGateDenialsDoNotRewriteTheFile()
    {
        Assert.False(Reply(Now, true).Publish(Body, Now));
        for (int i = 0; i < 1440; i++) Assert.False(Reply(Now + i * 60).Publish(Body, Now + i * 60));
        Assert.Empty(folder.GetFiles());
        int writes = 0;
        string? previous = null;
        for (int i = 0; i < 1440; i++)
        {
            long at = Now + i * 60;
            int count = HealthPolicy.NextFailures(previous, Pid, at);
            previous = HealthPolicy.Checkpoint(Pid, count, at);
            if (Miss(count, at).Publish(Body, at)) writes++;
        }
        Assert.Equal(4, writes);
        var last = HealthRecord.Load(Body, Now + 86400);
        Assert.Equal(Now + 1000 * 60, last.First.At);
        Assert.Equal(Now + 1002 * 60, last.Third.At);
        Assert.Equal(Entered, last.Control.Stages);
    }

    [Fact]
    public void RepliesAreFirstCapturedSamplesEvenIfTheCounterCouldNotBeDeleted()
    {
        Assert.True(Miss().Publish(Body, Now));
        var error = Reply(Now + 60, true);
        error.CheckpointError = true;
        Assert.True(error.Publish(Body, error.At));
        Assert.False(Reply(Now + 70, true).Publish(Body, Now + 70));
        var clean = Reply(Now + 120);
        Assert.True(clean.Publish(Body, clean.At));
        var saved = File.ReadAllBytes(Body);
        Assert.False(Reply(Now + 130).Publish(Body, Now + 130));
        Assert.False(Miss(2, Now + 140).Publish(Body, Now + 140));
        Assert.False(Reply(Now + 150, true).Publish(Body, Now + 150));
        var lines = HealthEvidence.Summary(DateTimeOffset.FromUnixTimeSeconds(Now + 150), Body);
        Assert.Equal(4, lines.Length);
        Assert.Contains(T("처음 저장된 응답 · 오류 있음"), lines[2]);
        Assert.Contains(T("횟수 삭제 오류"), lines[2]);
        Assert.Contains(T("처음 저장된 오류 없는 응답"), lines[3]);
        Assert.False(Reply(Now + 604801).Publish(Body, Now + 604801));
        Assert.Empty(HealthEvidence.Summary(DateTimeOffset.FromUnixTimeSeconds(Now + 604801), Body));
        Assert.Equal(saved, File.ReadAllBytes(Body));
        Assert.Equal(error.Sample(), HealthRecord.Decode(saved, Now + 150).Reply);
        Assert.Equal(clean.Sample(), HealthRecord.Decode(saved, Now + 150).Clean);
    }

    [Fact]
    public void RepeatedThirdAndNewFirstDoNotImplyOneContinuousIncident()
    {
        var first = Miss();
        var history = first.Update(default);
        var failedSave = Miss(3, Now + 120);
        failedSave.Stages = 0;
        failedSave.CheckpointError = true;
        history = failedSave.Update(history);
        Assert.True(history.Third.CheckpointError);
        history = Reply(Now + 130).Update(history);
        history = Miss(3, Now + 140).Update(history);
        Assert.Equal(first.Sample(), history.First);
        Assert.False(history.Third.CheckpointError);
        Assert.Equal(default, history.Reply);
        Assert.Equal(default, history.Clean);
        history = Miss(1, Now + 300).Update(history);
        Assert.True(history.First.At > history.Third.At);
        Assert.Equal(history, HealthRecord.Decode(history.Encode(), Now + 300));
        File.WriteAllBytes(Body, history.Encode());
        var lines = HealthEvidence.Summary(DateTimeOffset.FromUnixTimeSeconds(Now + 300), Body);
        Assert.Equal(T("과거 점검 기록 · 서로 다른 장애의 기록이 섞이거나 일부가 빠질 수 있습니다. 현재 상태는 별도로 확인하세요."), lines[0]);
        Assert.Equal(4, lines.Length);
    }

    [Fact]
    public void LaterActionsClearRepliesAndNeverBorrowStopApproval()
    {
        var history = Miss(3).Update(default);
        history = Reply(Now + 10).Update(history);
        Assert.Equal(history.Reply, history.Clean);
        var fourth = Miss(4, Now + 60);
        fourth.Stages |= Stop | StopReturned | Confirmed | Stopped | Charged | Start | StartReturned | Running;
        fourth.StartedAt = Now + 65;
        fourth.RunningAt = Now + 75;
        history = fourth.Update(history);
        Assert.Equal(4, history.Control.Count);
        Assert.Equal(fourth.Stages, history.Control.Stages);
        Assert.Equal(default, history.Reply);
        Assert.Equal(default, history.Clean);
        File.WriteAllBytes(Body, history.Encode());
        var lines = HealthEvidence.Summary(DateTimeOffset.FromUnixTimeSeconds(Now + 90), Body);
        Assert.Contains(T("복구 판단 진입 · 실패 계산값 {0}", 4), lines[^1]);
        Assert.Contains(T("STOP 정상 반환"), lines[^1]);
        Assert.Contains(T("중지 확인 기록 저장"), lines[^1]);
        Assert.Contains(T("서비스 실행 확인 {0}", ""), lines[^1]);
        var retry = new HealthObservation { Stages = Charged | Start, StartedAt = Now + 100 };
        Assert.True(retry.Publish(Body, Now + 100));
        Assert.Equal(new(Now + 100, 0, retry.Stages, Now + 100, 0), HealthRecord.Load(Body, Now + 100).Control);
        lines = HealthEvidence.Summary(DateTimeOffset.FromUnixTimeSeconds(Now + 100), Body);
        Assert.DoesNotContain("STOP", lines[^1]);
        Assert.Contains(T("서비스 실행 미확인"), lines[^1]);
    }

    [Fact]
    public void ReplacementIsBoundedReadOnlyAndNeverPromotesStaging()
    {
        string temp = Body + ".tmp";
        var when = DateTimeOffset.FromUnixTimeSeconds(Now);
        File.WriteAllBytes(temp, Miss().Update(default).Encode());
        Assert.Empty(HealthEvidence.Summary(when, Body));
        Assert.True(Miss().Publish(Body, Now));
        var previous = File.ReadAllBytes(Body);
        using (var locked = File.OpenRead(Body))
            Assert.False(Reply(Now).Publish(Body, Now));
        Assert.Equal(previous, File.ReadAllBytes(Body));
        Assert.Equal(2, HealthEvidence.Summary(when, Body).Length);
        Assert.Empty(HealthEvidence.Summary(when, folder.FullName));
        using (var locked = File.Open(Body, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.False(Miss(3).Publish(Body, Now));
        Assert.Equal(previous, File.ReadAllBytes(Body));
        bool replaced;
        using (var reader = File.Open(Body, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
        {
            replaced = Reply(Now).Publish(Body, Now);
            var original = new byte[HealthRecord.Size];
            reader.ReadExactly(original);
            Assert.Equal(previous, original);
        }
        // Windows may deny replacement even when the reader shares delete access.
        if (!replaced)
        {
            Assert.Equal(previous, File.ReadAllBytes(Body));
            Assert.True(Reply(Now + 60).Publish(Body, Now + 60));
        }
        Assert.Equal(replaced ? Now : Now + 60, HealthRecord.Load(Body, Now + 60).Clean.At);
        Assert.Single(folder.GetFiles());
        var acl = new FileInfo(Body).GetAccessControl(AccessControlSections.Access);
        Assert.True(acl.AreAccessRulesProtected);
        var users = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
        var rules = acl.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToArray();
        Assert.Equal(3, rules.Length);
        Assert.Equal(FileSystemRights.Read | FileSystemRights.Synchronize, Assert.Single(rules, r => r.IdentityReference == users).FileSystemRights);
    }

    [Fact]
    public void InvalidAndFutureImagesAreHiddenAndNewOnesAreCheckedBeforeWriting()
    {
        var now = DateTimeOffset.FromUnixTimeSeconds(Now);
        File.WriteAllBytes(Body, new byte[4096]);
        Assert.Empty(HealthEvidence.Summary(now, Body));
        Assert.False(Reply(Now).Publish(Body, Now));
        Assert.False(Miss(1, Now - 604801).Publish(Body, Now));
        Assert.True(Miss().Publish(Body, Now));
        var previous = File.ReadAllBytes(Body);
        Assert.Empty(HealthEvidence.Summary(now.AddSeconds(-1), Body));
        Assert.False(Reply(Now + 1).Publish(Body, Now));
        Assert.False(Miss(3, Now + 1).Publish(Body, Now));
        Assert.Equal(previous, File.ReadAllBytes(Body));
        previous[5] ^= 4;
        File.WriteAllBytes(PathOf("bad"), previous);
        Assert.Empty(HealthEvidence.Summary(now, PathOf("bad")));
        Assert.Empty(HealthEvidence.Summary(now, "\0"));
    }

    [Theory]
    [InlineData(true, false, false, 0, 0)]
    [InlineData(true, true, false, 2, 0)]
    [InlineData(true, false, true, 2, 0)]
    [InlineData(false, false, false, 5, 1)]
    [InlineData(false, false, true, 2, 0)]
    public async Task DiagnosticFailureCannotChangeAProbeDecision(bool received, bool error, bool blocked, int expected, int recoveries)
    {
        long at = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var probe = new HealthObservation();
        int attempts = 0, agents = 0;
        string old = HealthPolicy.Checkpoint(Pid, 2, at);
        File.WriteAllText(Counter, old);
        Assert.True(Miss(1, at - 60).Publish(Body, at));
        var previous = File.ReadAllBytes(Body);
        var exception = new OperationCanceledException(Secret);
        CallFault.Mark(exception, CallStage.Connect, default);
        using var locked = blocked ? File.OpenRead(Counter) : null;
        using var held = File.OpenRead(Body);
        int code = await Health.Probe(Pid, Counter, probe,
            _ => received ? Task.FromResult(new Response(error ? Secret : null)) : Task.FromException<Response>(exception),
            () => agents++, (_, first) => { Assert.True(first); attempts++; return 5; });
        Assert.False(probe.Publish(Body));
        Assert.Equal(expected, code);
        Assert.Equal(recoveries, attempts);
        Assert.Equal(expected == 0 ? 1 : 0, agents);
        Assert.Equal(previous, File.ReadAllBytes(Body));
        if (blocked) Assert.Equal(old, File.ReadAllText(Counter));
        else if (received) Assert.False(File.Exists(Counter));
        else Assert.Equal(HealthPolicy.Checkpoint(Pid, 3, probe.At), File.ReadAllText(Counter));
        var evidence = probe.Update(HealthRecord.Decode(previous, probe.At));
        Assert.True(evidence.Valid(probe.At));
        Assert.Equal(blocked, received ? evidence.Reply.CheckpointError : evidence.Third.CheckpointError);
        Assert.Equal(received ? error ? ProbeResult.ErrorReply : ProbeResult.Reply : ProbeResult.Timeout, probe.Result);
        Assert.Equal(received ? CallStage.Read : CallStage.Connect, probe.Stage);
        Assert.DoesNotContain(Secret, System.Text.Encoding.ASCII.GetString(evidence.Encode()));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ConfirmationIsRecordedOnlyAtPublication(bool failed)
    {
        var files = new HealthRestartFiles(folder.FullName);
        var pending = new PendingRestart(Now, 2, 0, 10000, Guid.NewGuid());
        files.Prepare(pending);
        var probe = Miss(3);
        probe.Stages |= Stop | StopReturned;
        List<string> alerts = [];
        int? result = Health.ConfirmStop(files, pending,
            () => failed ? throw new InvalidOperationException(Secret) : true, alerts.Add, probe);
        Assert.Equal(failed ? HealthNoticeFile.Unconfirmed : null, result);
        Assert.Equal(!failed, files.Confirmed(pending));
        Assert.True(probe.Publish(Body, Now));
        Assert.Equal(Entered | Stop | StopReturned | (failed ? ConfirmationError : Confirmed), HealthRecord.Load(Body, Now).Control.Stages);
        Assert.Equal(failed ? 1 : 0, alerts.Count);
        Assert.Equal(!failed, files.Confirmed(pending));
        Assert.DoesNotContain(Secret, string.Join(" ", HealthEvidence.Summary(DateTimeOffset.FromUnixTimeSeconds(Now), Body)));
    }
}
