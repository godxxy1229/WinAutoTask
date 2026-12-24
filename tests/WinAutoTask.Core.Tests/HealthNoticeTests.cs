using WinAutoTask.Core;
using Xunit;

namespace WinAutoTask.Core.Tests;

public class HealthNoticeTests
{
    static readonly DateTimeOffset Now = new(new DateTime(2026, 12, 24, 12, 0, 0, DateTimeKind.Local));
    static readonly long Unix = Now.ToUnixTimeSeconds();
    static HealthNotice Notice(RecoveryState state, int attempts = 5, long next = 0) => new(Unix - 60, state, attempts, Unix - 1800, next);

    [Fact]
    public void TextIsValidated()
    {
        var notice = new HealthNotice(Unix, RecoveryState.Retrying, 7, Unix - 600, Unix + 3000, 2);
        Assert.Equal(notice, HealthNotice.Parse(notice + "\r\n"));
        foreach (var text in new[] { null, "", "x", "0|1|0|0|0|0", "5|9|0|0|0|0", "5|1|-1|0|0|0", "5|1|0|0|0", "5|1|0|0|0|0|0", "5|1|0|99999999999999|0|0", "5|1|5000|0|0|0" })
            Assert.Null(HealthNotice.Parse(text));
        Assert.Null(HealthNotice.Load(Path.Combine(Path.GetTempPath(), "wat-none-" + Guid.NewGuid().ToString("N"))));
    }

    [Fact]
    public void UnchangedFindingIsRewrittenOnlyForItsAge()
    {
        var old = Notice(RecoveryState.Stopped);
        Assert.True(old.Covers(old with { Checked = old.Checked + 60, Last = old.Last + 1 }));
        Assert.False(old.Covers(old with { Checked = old.Checked + HealthNotice.RefreshSeconds }));
        Assert.False(old.Covers(old with { Checked = old.Checked - 60 }));
        Assert.False(old.Covers(old with { Attempts = 6 }));
        Assert.False(old.Covers(old with { ElevatedSession = 1 }));
    }

    [Fact]
    public void ExhaustedRecoveryNamesTheLastAttemptAndTheNextStep()
    {
        var lines = Notice(RecoveryState.Stopped).Recovery(false, Now);
        Assert.Equal(["자동 복구 5회 실패 · 서비스 시작 필요", "마지막 시도 11:30 · 자동 시도 종료"], lines.Take(2));
        Assert.Equal(3, lines.Length);
        Assert.Equal("자동 복구 5회 실패 · 서비스 시작 필요 · 마지막 시도 11:30", Notice(RecoveryState.Stopped).Summary(false, Now));

        lines = Notice(RecoveryState.Retrying, 6, Unix + 1800).Recovery(false, Now);
        Assert.Equal("마지막 시도 11:30 · 다음 자동 시도 12:30 이후", lines[1]);
        Assert.Equal(4, lines.Length);
    }

    [Fact]
    public void OutdatedCheckPromisesNoFurtherAttempt()
    {
        var lines = (Notice(RecoveryState.Retrying, 6, Unix + 1800) with { Checked = Unix - 1200 }).Recovery(false, Now);
        Assert.Equal("마지막 시도 11:30 · 자동 점검이 11:40 이후 확인되지 않음", lines[1]);
        Assert.Equal(3, lines.Length);
    }

    [Fact]
    public void ServiceProcessDecidesWhichStateApplies()
    {
        // An operator started the service and the next check has not removed the file yet.
        Assert.Empty(Notice(RecoveryState.Stopped).Recovery(true, Now));
        Assert.Null(Notice(RecoveryState.Retrying).Summary(true, Now));
        Assert.Empty(Notice(RecoveryState.Limited).Recovery(false, Now));
        Assert.Equal(2, Notice(RecoveryState.Limited, 3, Unix + 600).Recovery(true, Now).Length);
        Assert.Empty(new HealthNotice(Unix, ElevatedSession: 1).Recovery(false, Now));
    }

    [Fact]
    public void ElevatedSignInIsNamedOnlyInItsOwnSession()
    {
        var notice = new HealthNotice(Unix, ElevatedSession: 2);
        Assert.Equal("트레이가 시작되지 않음 · 종료 코드 13", notice.Tray(2, Now)[0]);
        Assert.Empty(notice.Tray(3, Now));
        Assert.Empty(notice.Tray(2, Now.AddSeconds(HealthNotice.StaleSeconds + 1)));
        Assert.Empty(Notice(RecoveryState.Stopped).Tray(0, Now));
    }
}
