using System.Diagnostics;
using WinAutoTask.Core;
using WinAutoTask.Service;
using Xunit;

namespace WinAutoTask.Tests;

public sealed partial class EngineTests
{
    // Reconciliation runs on a real worker thread. Do not advance minutes of virtual
    // time while that thread is waiting for its first timeslice on a busy runner.
    void WaitForPauseRegistration()
    {
        Assert.True(SpinWait.SpinUntil(() =>
        {
            engine.Tick();
            return Read().ExternalCount >= 0;
        }, TimeSpan.FromSeconds(5)), "Timed out waiting for the sandbox registrar.");
    }

    // From artifacts/beta8-review/evidence/pause.cs.txt, extended with the status fields
    // used by the home screen and by --check --strict.
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public void ProbeTimedPause(bool before, bool after)
    {
        Open(false);
        Assert.Null(Send(Operation.Resume).Error);
        DateTimeOffset? seen = null;
        if (before) { Assert.Null(Pulse().Error); seen = clock.Now; }
        Step(5000);
        var until = clock.Now.AddSeconds(60);
        Assert.Null(Send(Operation.Pause, until: until).Error);
        if (after) { Assert.Null(Pulse().Error); seen = clock.Now; }
        WaitForPauseRegistration();
        for (int i = 0; i < 180; i++) Step(1000);
        var view = Read();
        bool held = before && !after;
        Assert.Equal(held, view.Data.Paused);
        Assert.Equal(held ? until : null, view.ResumeWaitingSince);
        Assert.Equal(seen, view.LastAgentResponse);
        Assert.Equal(held ? 5 : 0, StatusRules.Strict(view).Code);
        Assert.Equal(held ? OperatingState.ResumeHeld : OperatingState.Normal, engine.Status().State);
        if (held)
        {
            Assert.Contains(view.Issues, x => x.Contains("중지 응답 미확인"));
            Assert.Equal("tray-confirmation", engine.Status().Reason);
            Assert.Null(Pulse().Error);
            Step(1000);
            view = Read();
            Assert.False(view.Data.Paused);
            Assert.Null(view.ResumeWaitingSince);
            Assert.Equal(OperatingState.Normal, engine.Status().State);
        }
        Assert.Equal(0, calls);
    }
    [Fact]
    public void HeldResumeRunsOnceAndDoesNotReplayMissedWork()
    {
        Open(false);
        Assert.Null(Send(Operation.Save, [r]).Error);
        Assert.Null(Send(Operation.Resume).Error);
        var stale = db.Current.Generation;
        Assert.Null(Pulse().Error);
        var until = clock.Now.AddSeconds(30);
        Assert.Null(Send(Operation.Pause, until: until).Error);
        for (int i = 0; i < 120; i++)
        {
            Step(1000);
            // A restarted or stuck tray keeps reporting the generation from before the pause.
            Assert.Null(engine.Handle(new(Operation.Pulse) { Session = new(1, false, 0, "epoch", ""), Version = stale }, console).Error);
        }
        var view = Read();
        Assert.True(view.Data.Paused);
        Assert.True(view.AgentOnline);
        Assert.Equal(until, view.ResumeWaitingSince);
        Assert.Equal(clock.Now, view.LastAgentResponse);
        Assert.Contains(view.Issues, x => x.Contains("트레이 중지 응답 대기 중"));
        var paused = db.Current.Generation;
        var reply = Pulse();
        Assert.True(reply.Paused);
        Assert.Empty(reply.Jobs!);
        WaitForPauseRegistration();
        Step(1000);
        Assert.False(db.Current.Paused);
        Assert.Equal(paused + 1, db.Current.Generation);
        for (int i = 0; i < 10; i++) { Assert.Empty(Pulse().Jobs!); Step(1000); }
        Assert.Equal(paused + 1, db.Current.Generation);
        Assert.Equal(Outcome.Skipped, Assert.Single(Read().History).Status);
        Assert.Equal(0, calls);
    }
    [Fact]
    public void OperatorPauseWithoutEndNeverResumesByTime()
    {
        Open(false);
        Assert.Null(Send(Operation.Resume).Error);
        Assert.Null(Pulse().Error);
        Assert.Null(Send(Operation.Pause).Error);
        Assert.Null(Pulse().Error);
        for (int i = 0; i < 600; i++) Step(1000);
        var view = Read();
        Assert.True(view.Data.Paused);
        Assert.Null(view.ResumeWaitingSince);
        Assert.Equal(new StatusReport(OperatingState.Paused, "Normal", "indefinite"), engine.Status());
        Assert.Equal(4, StatusRules.Strict(view).Code);
    }
    [Theory]
    [InlineData("Normal", false, null, false, "normal")]
    [InlineData("Normal", true, null, false, "paused")]
    [InlineData("Normal", true, 60, false, "paused")]
    [InlineData("Normal", true, -5, false, "paused")]
    [InlineData("Normal", true, -30, false, "resume-held")]
    [InlineData("Normal", true, -1, true, "resume-held")]
    [InlineData("MonitorOnly", false, null, false, "protected")]
    [InlineData("Protected", true, null, false, "protected")]
    [InlineData("Recovering", false, null, false, "protected")]
    [InlineData("NeedsOperator", true, -30, true, "protected")]
    [InlineData(null, false, null, false, "protected")]
    public void StrictStateSeparatesPauseHoldAndProtection(string? mode, bool paused, int? untilSeconds, bool waiting, string expected)
    {
        var now = new DateTimeOffset(2027, 1, 1, 9, 0, 0, TimeSpan.Zero);
        DateTimeOffset? until = untilSeconds is int seconds ? now.AddSeconds(seconds) : null;
        Assert.Equal(expected, StatusRules.Token(StatusRules.Classify(mode, paused, until, now, waiting ? until : null)));
    }
    [Fact]
    public void StrictCheckPrintsOnlyFixedFields()
    {
        Open(false);
        Assert.Null(Send(Operation.Save, [r]).Error);
        Assert.Null(Send(Operation.Resume).Error);
        Assert.Equal((0, "state=normal mode=Normal paused=False agent=False"), StatusRules.Strict(Read()));
        Assert.Null(Send(Operation.Pause, until: new DateTimeOffset(2027, 1, 1, 9, 30, 0, TimeSpan.Zero)).Error);
        var (code, line) = StatusRules.Strict(Read());
        Assert.Equal(4, code);
        Assert.Equal("state=paused mode=Normal paused=True agent=False until=2027-01-01T09:30:00Z", line);
        Assert.DoesNotContain(r.Name, line);
    }
    [Fact]
    public void SnapshotStatusFieldsRoundTripAndStayOptional()
    {
        var view = Read();
        var text = Json.Write(view);
        Assert.DoesNotContain(nameof(Snapshot.ResumeWaitingSince), text);
        Assert.DoesNotContain(nameof(Snapshot.LastAgentResponse), text);
        var marked = view with { ResumeWaitingSince = clock.Now, LastAgentResponse = clock.Now.AddSeconds(-5) };
        var back = Json.Read<Snapshot>(Json.Write(marked));
        Assert.Equal(marked.ResumeWaitingSince, back.ResumeWaitingSince);
        Assert.Equal(marked.LastAgentResponse, back.LastAgentResponse);
    }
    [Fact]
    public void SpentBootTriggerDoesNotKeepHighFrequencyChecksActive()
    {
        var bootRule = r with { Trigger = Trigger.AfterBoot, Minutes = 540, Action = ActionKind.MonitorOn };
        Assert.Null(Send(Operation.Save, [bootRule]).Error);
        Assert.Null(Send(Operation.Resume).Error);
        Assert.Equal(1000, engine.DelayMilliseconds);
        Step(825);
        Assert.Equal(175, engine.DelayMilliseconds);
        Step(175);
        Assert.Equal(1000, engine.DelayMilliseconds);
        Assert.Single(Read().History);
        Assert.Null(Send(Operation.Save, [bootRule with { Minutes = 541 }]).Error);
        Assert.Equal(1000, engine.DelayMilliseconds);
        for (int i = 0; i < 60; i++) Step(1000);
        Assert.Equal(2, Read().History.Length);
        Assert.Equal(1000, engine.DelayMilliseconds);
        Assert.Equal(0, calls);
    }

    [Fact]
    public void ExtendPauseWithoutResumingOrOverridingAnotherOperatorsStop()
    {
        Ready();
        var until = clock.Now.AddMinutes(1);
        Assert.Null(Send(Operation.Pause, until: until).Error);
        var extend = new Request(Operation.Pause) { Version = db.Current.Version, Until = until.AddHours(1) };
        Assert.Null(engine.Handle(extend, op).Error);
        Step(60000);
        Assert.True(db.Current.Paused);
        Assert.Equal(extend.Until, db.Current.Until);
        Assert.Equal(Outcome.Skipped, Assert.Single(Read().History).Status);
        var stale = new Request(Operation.Pause) { Version = db.Current.Version, Until = until.AddHours(2) };
        Assert.Null(Send(Operation.Pause).Error);
        Assert.NotNull(engine.Handle(stale, op).Error);
        Assert.True(db.Current.Paused);
        Assert.Null(db.Current.Until);
        Assert.Equal(0, calls);
    }
    [Fact]
    public void OnlyIndefinitePausesBatchIdleCheckpoints()
    {
        var start = db.Checkpoint;
        Step(299000);
        Assert.Equal(start, db.Checkpoint);
        Step(1000);
        Assert.Equal(clock.Now, db.Checkpoint);
        Step(10000);
        engine.FlushPausedCursor();
        Assert.Equal(clock.Now, db.Checkpoint);
        Assert.Null(Send(Operation.Pause, until: clock.Now.AddMinutes(2)).Error);
        Step(30000);
        Assert.Equal(clock.Now, db.Checkpoint);
    }
    [Fact]
    public void PausingStopsFastInputPollingButKeepsTheResumeDeadline()
    {
        var idle = r with { Action = ActionKind.MonitorOff, Trigger = Trigger.Idle, Minutes = 10 };
        foreach (var rule in new[] { idle, HotkeyRule })
        {
            Assert.Null(Send(Operation.Save, [rule]).Error);
            Assert.Equal(1000, engine.DelayMilliseconds);
            Assert.Null(Send(Operation.Resume).Error);
            Assert.Equal(rule.Trigger == Trigger.Idle ? 250 : 1000, engine.DelayMilliseconds);
            Assert.Null(Send(Operation.Pause, until: clock.Now.AddMinutes(1)).Error);
            Assert.Equal(1000, engine.DelayMilliseconds);
            Step(59800);
            Assert.Equal(200, engine.DelayMilliseconds);
            Step(200);
            Assert.Equal(rule.Trigger == Trigger.Idle ? 250 : 1000, engine.DelayMilliseconds);
            Assert.Null(Send(Operation.Pause).Error);
        }
    }
    [Fact]
    public void PausedStartupIsQuietButInitialFaultsAreReported()
    {
        var ids = new List<int>();
        var events = new StatusEvents((_, id, _) => ids.Add(id), settleMs: 0);
        events.Observe(new(OperatingState.Paused, "Normal", "indefinite"), 0);
        events.Observe(new(OperatingState.Paused, "Normal", "indefinite"), 60000);
        Assert.Empty(ids);
        events.Observe(new(OperatingState.Normal, "Normal", "none"), 61000);
        new StatusEvents((_, id, _) => ids.Add(id), settleMs: 0)
            .Observe(new(OperatingState.Protected, "Protected", "low-disk"), 0);
        Assert.Equal([200, 203], ids);
    }
    [Fact]
    public void LowDiskIsLoggedOnceAndItsRecoveryOnce()
    {
        Ready();
        var log = new List<(EventLogEntryType Type, int Id, string Text)>();
        var events = new StatusEvents((type, id, text) => log.Add((type, id, text)));
        long tick = 0;
        void Observe(int seconds)
        {
            for (int i = 0; i < seconds; i++) { Step(1000); events.Sample(engine.Status, tick += 1000); }
        }
        Observe(30);
        Assert.Empty(log);
        for (int i = 0; i < 10; i++) { engine.DiskStatus(0); Observe(30); }
        var warning = Assert.Single(log);
        Assert.Equal((EventLogEntryType.Warning, 203), (warning.Type, warning.Id));
        Assert.Contains("state=protected mode=Protected reason=low-disk previous=normal/Normal/none", warning.Text);
        for (int i = 0; i < 10; i++) { engine.DiskStatus(long.MaxValue); Observe(30); }
        Assert.Equal(2, log.Count);
        Assert.Contains("mode=MonitorOnly reason=monitor-only previous=protected/Protected/low-disk", log[1].Text);
        Assert.Null(Send(Operation.Resume).Error);
        Observe(30);
        Assert.Equal(3, log.Count);
        Assert.Equal((EventLogEntryType.Information, 200), (log[2].Type, log[2].Id));
        Assert.All(log, entry => Assert.DoesNotContain(r.Name, entry.Text));
    }
    [Fact]
    public void StatusEventsIgnoreBriefChangesAndRespectHourlyLimit()
    {
        var log = new List<string>();
        var events = new StatusEvents((_, _, text) => log.Add(text), perHour: 3);
        var normal = new StatusReport(OperatingState.Normal, "Normal", "none");
        var low = new StatusReport(OperatingState.Protected, "Protected", "low-disk");
        long tick = 0;
        void Hold(StatusReport report, int seconds)
        {
            for (int i = 0; i <= seconds; i++) events.Observe(report, tick += 1000);
        }
        Hold(low, 5); Hold(normal, 5);
        Assert.Empty(log);
        for (int i = 0; i < 10; i++) { Hold(low, 20); Hold(normal, 20); }
        Assert.Equal(3, log.Count);
        Assert.Contains("state=protected", log[0]);
        Assert.Contains("state=normal", log[1]);
        Assert.Contains("state=protected", log[2]);
        tick += 3600000;
        events.Observe(normal, tick);
        Assert.Equal(4, log.Count);
        Assert.EndsWith("state=normal mode=Normal reason=none previous=protected/Protected/low-disk suppressed=16", log[3]);
        events.Observe(normal, tick += 60000);
        Assert.Equal(4, log.Count);
    }
}
