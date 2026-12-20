using Microsoft.Data.Sqlite;
using WinAutoTask.Core;
using WinAutoTask.Service;
using Xunit;

namespace WinAutoTask.Tests;

public sealed partial class EngineTests
{
    Schedule Display => r with { Action = ActionKind.MonitorOn };
    void ConfigureDisplay(params Schedule[] rules)
    {
        Assert.Null(engine.Handle(new(Operation.Settings)
        {
            Version = db.Current.Version, Rules = rules, RecoverMonitor = true
        }, op).Error);
        Assert.Null(Send(Operation.Resume).Error);
    }

    [Fact]
    public async Task PreviousSchemaAndBackupMigrateWithoutLosingSchedulesOrHistory()
    {
        Assert.Null(Send(Operation.Save, [Display]).Error);
        Assert.Null(Send(Operation.Resume).Error);
        Step(1000);
        Assert.Null(Send(Operation.Pause).Error);
        var prior = db.Current;
        Assert.Null(Send(Operation.Backup).Error);
        string backup = Assert.Single(db.Snapshots());
        await engine.DisposeAsync();
        db.Dispose();
        // beta.5 and earlier use the same schema without edits and optional profile fields.
        foreach (var name in new[] { "state.db", backup })
        {
            var connection = new SqliteConnectionStringBuilder { DataSource = Path.Combine(folder, name), Pooling = false };
            using var sql = new SqliteConnection(connection.ToString());
            sql.Open();
            using var cmd = sql.CreateCommand();
            cmd.CommandText = "DROP TABLE edits; SELECT v FROM meta WHERE k='state'";
            var raw = Assert.IsType<string>(cmd.ExecuteScalar());
            Assert.DoesNotContain("Dates", raw);
            Assert.DoesNotContain("SkipUntil", raw);
            Assert.DoesNotContain("RecoverMonitor", raw);
        }
        Open();
        Assert.True(db.Probe());
        Assert.Equal(prior.Rules, Read().Data.Rules);
        Assert.True(db.Current.Paused);
        Assert.Empty(Read().Edits!);
        Assert.Null(Send(Operation.Save, [Display with { Dates = "2027-01-02" }]).Error);
        Assert.Single(Read().Edits!);
        Assert.Null(engine.Handle(new(Operation.Restore) { Version = db.Current.Version, BackupName = backup }, op).Error);
        Assert.True(db.Current.Paused);
        Assert.False(db.Current.RecoverMonitor);
        Assert.Equal(prior.Rules, Read().Data.Rules);
        Assert.Empty(Read().Edits!);
        Assert.Equal(Outcome.Success, Assert.Single(Read().History).Status);
    }
    [Fact]
    public void HolidaySkipsAreIntentionalAndDoNotBlockTheSpecialSchedule()
    {
        var holiday = Display with { Dates = "2027-01-01" };
        var special = holiday with { OnlyDates = true, Id = Guid.NewGuid(), Action = ActionKind.MonitorOff };
        Assert.Null(Send(Operation.Save, [holiday, special]).Error);
        Assert.Null(Send(Operation.Resume).Error);
        Step(1000);
        var snapshot = Read();
        var skipped = Assert.Single(snapshot.History, e => e.Intentional);
        Assert.Equal(DateRules.Holiday, skipped.Reason);
        Assert.Equal(Outcome.Success, Assert.Single(snapshot.History, e => e.Id == special.Id).Status);
        Assert.Equal(new Incidents(0, 0, 0), snapshot.Attention);
        Assert.Empty(db.History(0, null, clock.Now, true));
        Open(); Step(100);
        Assert.Equal(2, Read().History.Length);
    }
    [Fact]
    public void PlannedSkipSurvivesRestartAndDoesNotSuppressTomorrow()
    {
        var rule = Display with { SkipUntil = clock.Now.AddSeconds(1) };
        Assert.Null(Send(Operation.Save, [rule]).Error);
        Assert.Null(Send(Operation.Resume).Error);
        Open();
        Step(1000);
        var skip = Assert.Single(Read().History);
        Assert.True(skip.Intentional);
        Assert.Equal(DateRules.Temporary, skip.Reason);
        Step(86400000);
        Assert.Equal(Outcome.Success, Read().History.First().Status);
    }
    [Fact]
    public void AttentionIncludesOldFailuresBeyondFirstPageButNotExpectedReceipts()
    {
        foreach (var outcome in new[]
            { Result.Fail(AgentMessages.Fail), Result.Skip("응답 가능한 콘솔 세션 없음"), Result.Unknown("중단 후 결과 미확인"),
              Result.Unknown(AgentMessages.Panel), Result.Skip("전체 일시 중지"), Result.Skip(DateRules.Temporary) }
            .Concat(Enumerable.Repeat(Result.Ok(AgentMessages.Done), 70)))
        {
            var o = new Occurrence(Display, clock.Now, Guid.NewGuid().ToString());
            Assert.True(db.Claim(o, clock.Now));
            db.Finish(o, outcome, clock.Now);
        }
        Assert.Equal(new Incidents(1, 1, 1), Read().Attention);
        var alerts = engine.Handle(new(Operation.Read) { AttentionOnly = true }, op).View!;
        Assert.Equal(3, alerts.History.Length);
        Assert.All(alerts.History, entry => Assert.False(entry.Intentional));
        Assert.Equal(new Incidents(0, 0, 0), db.Attention(clock.Now.AddDays(1).AddSeconds(1)));
        Assert.Empty(db.History(0, null, clock.Now.AddDays(1).AddSeconds(1), true));
    }
    [Fact]
    public void WritesPreserveOnlyTheLastLocalEditAndKeepItPrivate()
    {
        Assert.Null(Send(Operation.Save, [Display]).Error);
        Step(500);
        var off = db.Current.Rules[0] with { Enabled = false };
        Assert.Null(Send(Operation.Save, [off]).Error);
        Assert.Equal(new LastEdit(off.Id, clock.Now, EditKind.Disabled), Assert.Single(Read().Edits!));
        Assert.Null(engine.Handle(new(Operation.Read), new(false)).View!.Edits);
        Open();
        Assert.Equal(EditKind.Disabled, Assert.Single(Read().Edits!).Kind);
        Assert.Null(Send(Operation.Save, []).Error);
        Assert.Equal(EditKind.Removed, Assert.Single(Read().Edits!).Kind);
        Assert.Empty(db.Edits(clock.Now.AddDays(8)));
    }
    [Fact]
    public void MatchingFileRequiresIndefinitePauseAndBackupAndRejectsRisk()
    {
        Assert.Null(Send(Operation.Save, [Display]).Error);
        Assert.Null(Send(Operation.Resume).Error);
        var later = Display with { Time = new(22, 0) };
        Assert.NotNull(Send(Operation.Replace, [later]).Error);
        Assert.Null(Send(Operation.Pause, until: clock.Now.AddHours(1)).Error);
        Assert.NotNull(Send(Operation.Replace, [later]).Error);
        Assert.Null(Send(Operation.Pause).Error);
        Assert.NotNull(Send(Operation.Replace, [r]).Error);
        Assert.NotNull(Send(Operation.Replace, []).Error);
        Assert.Empty(db.Snapshots());
        var request = new Request(Operation.Replace) { Version = db.Current.Version, Rules = [later] };
        Assert.NotNull(engine.Handle(request, new(false)).Error);
        Assert.Null(engine.Handle(request, op).Error);
        Assert.Null(engine.Handle(request, op).Error);
        Assert.NotNull(engine.Handle(request with { RequestId = Guid.NewGuid() }, op).Error);
        Assert.True(db.Current.Paused);
        Assert.Equal(later.Time, db.Current.Rules[0].Time);
        var backup = Assert.Single(db.Snapshots());
        Step(500);
        Assert.NotNull(Send(Operation.Replace, [later]).Error);
        Assert.Equal(backup, Assert.Single(Read().Diagnostics!.Backups));
        Assert.Null(engine.Handle(new(Operation.Restore) { Version = db.Current.Version, BackupName = backup }, op).Error);
        Assert.Equal(Display.Time, db.Current.Rules[0].Time);
    }
    [Fact]
    public void FailedReplacementBackupKeepsExistingSchedules()
    {
        Assert.Null(Send(Operation.Save, [Display]).Error);
        var stage = Path.Combine(folder, $"snapshot-{clock.Now:yyyyMMdd-HHmmss-fff}.bak.tmp");
        using var locked = File.Open(stage, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        var version = db.Current.Version;
        Assert.NotNull(Send(Operation.Replace, [Display with { Time = new(22, 0) }]).Error);
        Assert.Equal(version, db.Current.Version);
        Assert.Equal(Display.Time, db.Current.Rules[0].Time);
    }
    [Fact]
    public void AlertsDistinguishManualPauseFromClockAndStorageFailure()
    {
        Open(false);
        Assert.True(Pulse().Paused);
        Assert.Null(Pulse().Alert);
        Step(-10000, true);
        Assert.Contains("시계", Pulse().Alert);
        engine.StopOnFault();
        Assert.Contains("저장소", Pulse().Alert);
    }
    [Fact]
    public void OnlyOptedInMonitorsCanRecoverAfterSuspend()
    {
        Open(false);
        ConfigureDisplay(Display, r with { Id = Guid.NewGuid(), Warn = false });
        Step(90000, true);
        Assert.Empty(Pulse().Jobs!);
        Step(3100);
        var job = Assert.Single(Pulse().Jobs!);
        Assert.Equal(ActionKind.MonitorOn, job.Rule.Action);
        Assert.Null(engine.Handle(new(Operation.Report) { Token = job.Token, Result = Result.Unknown(AgentMessages.Panel) }, console).Error);
        Assert.Single(Read().History, e => e.DisplayRecovery);
        Assert.Equal(clock.Now, Read().Diagnostics!.LastDisplayRecovery);
        Step(3000);
        Assert.Empty(Pulse().Jobs!);
        Assert.Equal(0, calls);
    }
    [Fact]
    public void StartupRecoveryIsClaimedOnlyOncePerSlotAndBoot()
    {
        ConfigureDisplay(Display);
        clock.Now = clock.Now.AddMinutes(2);
        boot = clock.Now.AddSeconds(-20);
        Open(false);
        Pulse();
        Step(3200);
        var job = Assert.Single(Pulse().Jobs!);
        Assert.Null(engine.Handle(new(Operation.Report) { Token = job.Token, Result = Result.Ok(AgentMessages.Done) }, console).Error);
        Open(false); Pulse(); Step(3200);
        Assert.Empty(Pulse().Jobs!);
        Assert.Single(Read().History, e => e.DisplayRecovery);
        Assert.Equal(0, calls);
    }
    [Theory]
    [InlineData("off")]
    [InlineData("once")]
    [InlineData("excluded")]
    [InlineData("skip")]
    [InlineData("pause")]
    [InlineData("no-session")]
    [InlineData("expired")]
    public void RecoveryDoesNotBypassSafetyGates(string mode)
    {
        Open(false);
        var rule = mode switch
        {
            "once" => Display with { Trigger = Trigger.Once },
            "excluded" => Display with { Dates = "2027-01-01" },
            "skip" => Display with { SkipUntil = clock.Now.AddMinutes(1) },
            _ => Display
        };
        if (mode == "off") { Send(Operation.Save, [rule]); Send(Operation.Resume); }
        else ConfigureDisplay(rule);
        if (mode == "pause") Send(Operation.Pause);
        Step(15000, true);
        if (mode == "no-session") Step(92500);
        if (mode == "expired") Step(100000);
        Pulse(); Step(3100);
        Assert.Empty(Pulse().Jobs!);
        Assert.Equal(0, calls);
        Assert.DoesNotContain(Read().History, e => e.DisplayRecovery && e.Sent);
    }
    [Fact]
    public void WaitingForAUserSessionCannotExtendTheDisplayRecoveryWindow()
    {
        Open(false);
        ConfigureDisplay(Display with { Days = 16 }); // Friday only
        Step(86_391_000, true);
        Step(11_000);
        Pulse();
        Step(1000);
        Assert.Empty(Pulse().Jobs!);
        Assert.DoesNotContain(Read().History, e => e.DisplayRecovery);
    }
    [Fact]
    public async Task ManualClockJumpIsNotAResume()
    {
        await engine.DisposeAsync();
        engine = new(db, false, new SandboxRegistrar(), clock, () => active, (_, _) => throw new InvalidOperationException(), null, () => active);
        ConfigureDisplay(Display);
        Step(120000, true);
        Pulse(); Step(3100);
        Assert.Empty(Pulse().Jobs!);
    }

    [Fact]
    public void RestartingTheServiceAloneDoesNotReplayADisplaySlot()
    {
        ConfigureDisplay(Display);
        Step(1000);
        Open(false);
        Pulse(); Step(3200);
        Assert.Empty(Pulse().Jobs!);
        Assert.DoesNotContain(Read().History, e => e.DisplayRecovery);
    }

    [Fact]
    public void HolidayOverrideRecoversEvenWhenTheSkippedRuleSortsLast()
    {
        Open(false);
        var usual = Display with { Action = ActionKind.MonitorOff, Dates = "2027-01-01",
            Id = Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff") };
        var holiday = Display with { Id = Guid.NewGuid(), Dates = usual.Dates, OnlyDates = true };
        ConfigureDisplay(usual, holiday);
        Step(15000, true);
        Pulse(); Step(3200);
        Assert.Equal(holiday.Id, Assert.Single(Pulse().Jobs!).ScheduleId);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void InputAtWakeOrDuringDeliveryVetoesDisplayOff(bool before, bool during)
    {
        Open(false);
        ConfigureDisplay(Display with { Action = ActionKind.MonitorOff });
        Step(90000, true);
        long woke = Uptime();
        Response At(long tick) => engine.Handle(new(Operation.Pulse)
        {
            Session = new(1, false, (Uptime() - tick) / 1000, tick.ToString(), ""), Version = db.Current.Generation
        }, console);
        long last = woke - (before ? 1000 : 30000);
        At(last); Step(3100);
        var jobs = At(during ? Uptime() - 1 : last).Jobs!;
        if (before || during)
        {
            Assert.Empty(jobs);
            Assert.Equal(AgentMessages.KeepDisplay, Assert.Single(Read().History, e => e.DisplayRecovery).Reason);
            Assert.DoesNotContain(db.History(0, null, clock.Now, true), e => e.DisplayRecovery);
        }
        else Assert.Equal(woke - 2000, Assert.Single(jobs).NoInputSince);
        Assert.Equal(0, calls);
    }

    [Fact]
    public void LastInputCheckSurvivesTickWrapAndRejectsUnknownTimes()
    {
        const long wrap = 1L << 32;
        Assert.True(AgentMessages.IdleSince(wrap + 200, wrap - 3000, uint.MaxValue - 6000));
        Assert.False(AgentMessages.IdleSince(wrap + 200, wrap - 3000, 0));
        Assert.False(AgentMessages.IdleSince(5000, 1500, 5001));
        Assert.False(AgentMessages.IdleSince(5000, 6000, 2000));
    }

    [Theory]
    [InlineData(10000, false)]
    [InlineData(120000, true)]
    public void WakeNearResumeIsAnExpectedReceiptOnlyWithinTolerance(int elapsed, bool incident)
    {
        Open(false);
        Assert.Null(Send(Operation.Save, [r with { Action = ActionKind.Wake }]).Error);
        Assert.Null(Send(Operation.Resume).Error);
        Step(elapsed, true);
        Assert.Equal(incident ? Outcome.Skipped : Outcome.Unconfirmed, Assert.Single(Read().History).Status);
        Assert.Equal(incident ? 1 : 0, db.History(0, null, clock.Now, true).Length);
    }

    [Fact]
    public void SkippingTheNextSlotDoesNotCancelAnExistingPowerPromptOrUnrelatedNotice()
    {
        Open(false);
        var note = r with { Action = ActionKind.Notice, Id = Guid.NewGuid(), Value = "test" };
        Assert.Null(Send(Operation.Save, [r, note]).Error);
        Assert.Null(Send(Operation.Resume).Error);
        Pulse(); Step(1000);
        var dispatched = Pulse().Jobs!;
        Assert.Equal(2, dispatched.Length);
        Assert.Single(dispatched, d => d.Prompt);
        var generation = db.Current.Generation;
        var skip = SkipPlan.Create(db.Current, r.Id, clock.Now, clock.LocalTimeZone);
        Assert.Null(Send(Operation.Save, skip.Rules).Error);
        Assert.Equal(generation, db.Current.Generation);
        Step(200);
        foreach (var job in dispatched)
            Assert.Null(engine.Handle(new(Operation.Report) { Token = job.Token, Result = Result.Skip(AgentMessages.Cancel) }, console).Error);
        Assert.Equal(2, Read().History.Length);
        Assert.All(Read().History, e => Assert.Equal(AgentMessages.Cancel, e.Reason));
    }

    [Fact]
    public void ExpiredSkipPreviewIsRejectedUnderTheServiceLock()
    {
        Ready();
        var plan = SkipPlan.Create(db.Current, r.Id, clock.Now, clock.LocalTimeZone);
        Step(1000);
        Assert.NotNull(Send(Operation.Save, plan.Rules, plan.Skipped.Single().Due).Error);
        Assert.Null(db.Current.Rules.Single().SkipUntil);
        Assert.Equal(Outcome.Success, Assert.Single(Read().History).Status);
    }

    [Fact]
    public void StartupSweepCannotOverwriteThePreReplacementBackup()
    {
        Assert.Null(Send(Operation.Save, [Display]).Error);
        Assert.Null(Send(Operation.Replace, [Display with { Time = new(22, 0) }]).Error);
        string old = Assert.Single(db.Snapshots());
        Open(); Step(305000);
        Assert.Null(engine.Handle(new(Operation.Restore) { Version = db.Current.Version, BackupName = old }, op).Error);
        Assert.Equal(Display.Time, Assert.Single(db.Current.Rules).Time);
        Assert.Null(db.ReplacedAt);
        Assert.True(Read().Data.Paused);
    }

    [Fact]
    public void EditsAreBoundedAcrossProfiles()
    {
        var batch = Enumerable.Range(0, 256).Select(i => Display with { Id = Guid.NewGuid(), Enabled = false }).ToArray();
        Assert.Null(Send(Operation.Save, batch).Error);
        Step(1000);
        var added = Display with { Id = Guid.NewGuid() };
        Assert.Null(Send(Operation.Save, [.. batch.Skip(1), added]).Error);
        var edits = db.Edits(clock.Now);
        Assert.Equal(256, edits.Length);
        Assert.Contains(edits, e => e.Id == added.Id && e.Kind == EditKind.Added);
        Assert.Contains(edits, e => e.Id == batch[0].Id && e.Kind == EditKind.Removed);
        Assert.Empty(db.Edits(clock.Now.AddDays(7).AddMilliseconds(1)));
    }

    [Fact]
    public void UnconfirmedSoundLaunchAndNotificationRemainActionable()
    {
        foreach (string reason in new[] { AgentMessages.SoundOff, AgentMessages.NoticeQueued, AgentMessages.Exited })
        {
            var o = new Occurrence(Display, clock.Now, Guid.NewGuid().ToString());
            Assert.True(db.Claim(o, clock.Now));
            db.Finish(o, Result.Unknown(reason), clock.Now);
        }
        Assert.Equal(new Incidents(0, 0, 3), db.Attention(clock.Now));
        Assert.Equal(3, db.History(0, null, clock.Now, true).Length);
    }
}
