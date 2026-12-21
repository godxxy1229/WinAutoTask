using WinAutoTask.Core;
using Xunit;

namespace WinAutoTask.Tests;

public sealed class DraftAndResumeTests
{
    static readonly SettingsForm Saved = new(0, false, true, true, false);

    [Fact]
    public void ReturningToSavedValuesLeavesNoDraft()
    {
        var draft = Saved with { RecoverMonitor = true };
        Assert.Equal(["RecoverMonitor"], draft.Changes(Saved));
        Assert.Empty((draft with { RecoverMonitor = false }).Changes(Saved));
        Assert.Equal(["StartWait"], (Saved with { StartWait = null }).Changes(Saved));
    }

    [Fact]
    public void AnotherSaveOfDifferentFieldsMergesIntoTheDraft()
    {
        var draft = Saved with { RecoverMonitor = true, StartWait = 30 };
        var latest = Saved with { EarlyNotice = false };
        var (merged, conflicts) = SettingsForm.Rebase(Saved, draft, latest);
        Assert.Empty(conflicts);
        Assert.Equal(new SettingsForm(30, false, false, true, true), merged);
    }

    [Fact]
    public void OverlappingSaveIsAConflictUnlessBothChoseTheSameValue()
    {
        var draft = Saved with { StartWait = 30, RecoverMonitor = true };
        var (_, conflicts) = SettingsForm.Rebase(Saved, draft, Saved with { StartWait = 45, RecoverMonitor = true });
        Assert.Equal(["StartWait"], conflicts);
        var (same, none) = SettingsForm.Rebase(Saved, draft, Saved with { StartWait = 30 });
        Assert.Empty(none);
        Assert.Equal(draft, same);
        var taken = draft.Take(Saved with { StartWait = 45 }, conflicts);
        Assert.Equal(45, taken.StartWait);
        Assert.True(taken.RecoverMonitor);
    }

    [Fact]
    public void PreferencesKeepValuesThePageDoesNotShow()
    {
        var basis = new Preferences(5, true, false, false);
        Assert.Equal(new Preferences(5, false, true, true), (Saved with { StartWait = null }).ToPreferences(basis));
    }

    static readonly DateTimeOffset Now = new(2026, 12, 21, 20, 55, 0, TimeSpan.Zero);
    static Schedule At(int hour, int minute, ActionKind action, string name) => new()
    {
        Enabled = true, Name = name, Action = action, Trigger = Trigger.Weekly, Days = 127,
        Start = new DateOnly(2026, 12, 1), Time = new(hour, minute)
    };

    [Fact]
    public void PreviewListsFirstRunAndPowerWithinTenMinutes()
    {
        var display = At(21, 0, ActionKind.MonitorOff, "display");
        var shutdown = At(21, 5, ActionKind.Shutdown, "shutdown");
        var late = At(21, 6, ActionKind.Restart, "late");
        var missed = At(20, 50, ActionKind.Shutdown, "missed");
        var idle = new Schedule { Enabled = true, Name = "idle", Action = ActionKind.MonitorOff, Trigger = Trigger.Idle, Minutes = 10 };
        var off = shutdown with { Id = Guid.NewGuid(), Enabled = false };
        var preview = ResumePreview.Create([display, shutdown, late, missed, idle, off], Now, TimeZoneInfo.Utc);
        Assert.Equal(display.Id, preview.First?.Rule.Id);
        Assert.Equal(Now.AddMinutes(5), preview.First!.Value.Due);
        Assert.Equal([shutdown.Id], preview.Power.Select(o => o.Rule.Id));
        Assert.Equal(1, preview.Conditional);
    }

    [Fact]
    public void PreviewExcludesSkipsExceptionDatesAndTheStartDelay()
    {
        var display = At(21, 0, ActionKind.MonitorOff, "display") with { Dates = "2026-12-21" };
        var skipped = At(21, 2, ActionKind.Shutdown, "skipped") with { SkipUntil = Now.AddMinutes(8) };
        var restart = At(21, 4, ActionKind.Restart, "restart");
        var preview = ResumePreview.Create([display, skipped, restart], Now, TimeZoneInfo.Utc);
        Assert.Equal(restart.Id, preview.First?.Rule.Id);
        Assert.Equal([restart.Id], preview.Power.Select(o => o.Rule.Id));
        var delayed = ResumePreview.Create([display, skipped, restart], Now, TimeZoneInfo.Utc, Now.AddMinutes(10));
        Assert.Empty(delayed.Power);
        Assert.True(delayed.First!.Value.Due > Now.AddMinutes(10));
    }

    [Fact]
    public void PreviewChangesWhenTimeOrSchedulesChange()
    {
        var rules = new[] { At(21, 0, ActionKind.MonitorOff, "display"), At(21, 5, ActionKind.Shutdown, "shutdown") };
        var before = ResumePreview.Create(rules, Now, TimeZoneInfo.Utc);
        Assert.True(before.Same(ResumePreview.Create(rules, Now.AddSeconds(30), TimeZoneInfo.Utc)));
        Assert.False(before.Same(ResumePreview.Create(rules, Now.AddMinutes(6), TimeZoneInfo.Utc)));
        Assert.False(before.Same(ResumePreview.Create([rules[0] with { Name = "renamed" }, rules[1]], Now, TimeZoneInfo.Utc)));
    }
}
