using System.Security.AccessControl;
using System.Security.Principal;
using WinAutoTask.Core;
using WinAutoTask.Service;
using Xunit;

namespace WinAutoTask.Tests;

public class SlowRetryTests
{
    const long Now = 1_800_000_000, Up = 5000, Boot = Now - Up, Image = 1_790_000_000;
    const int Automatic = 2, Manual = 3, Disabled = 4;
    static readonly string Marker = HealthPolicy.Seconds(Now);
    static readonly Guid BootId = Guid.NewGuid();
    static PendingRestart Exhausted(long uptime = Up) => new(Now, Automatic, PendingRestart.MaxStarts + 1, uptime, BootId);
    static SlowRetry Evidence(int attempts = 0) => new(Now, Boot, Image, attempts);

    // Follows the health task once per minute. Returns the minutes with a start.
    static List<long> Simulate(int minutes, SlowRetry? retry, Func<long, (string? Marker, int Mode, long Boot, long Image)>? world = null)
    {
        var pending = new PendingRestart(Now, Automatic, 0, Up, BootId);
        var started = new List<long>();
        for (long minute = 0; minute < minutes; minute++)
        {
            // Every other run is two seconds early.
            long uptime = Up + minute * 60 - minute % 2 * 2;
            var (marker, mode, boot, image) = world?.Invoke(minute) ?? (Marker, Automatic, Boot, Image);
            var step = PendingRestart.Next(pending, marker, mode, uptime, BootId);
            if (step == RestartStep.Wait) continue;
            if (step == RestartStep.Start) pending = pending with { Attempts = pending.Attempts + 1, LastUptime = uptime };
            else if (step != RestartStep.Exhausted) break; // The record is dropped.
            else if (SlowRetry.Next(pending, retry, boot, image, uptime) != RetryStep.Start) continue;
            else
            {
                retry = SlowRetry.Parse((retry! with { Attempts = retry.Attempts + 1 }).ToString());
                pending = PendingRestart.Parse((pending with { LastUptime = uptime }).ToString())!;
            }
            started.Add(minute);
        }
        return started;
    }

    [Fact]
    public void HourlyStartsFollowTheQuickOnesAndEnd()
    {
        var minutes = Simulate(3 * 1440, Evidence());
        Assert.Equal([0, 1, 3, 7, 15, 75, 135], minutes.Take(7));
        Assert.Equal(PendingRestart.MaxStarts + SlowRetry.MaxStarts, minutes.Count);
        Assert.All(minutes.Skip(4).Zip(minutes.Skip(5)), pair => Assert.True(pair.Second - pair.First >= 60));
        Assert.Equal(RetryStep.Ended, SlowRetry.Next(Exhausted(), Evidence(SlowRetry.MaxStarts), Boot, Image, Up + 100_000));
        Assert.Equal(RetryStep.Ended, SlowRetry.Next(Exhausted(), Evidence(SlowRetry.MaxStarts + 1), Boot, Image, Up + 100_000));
    }

    [Fact]
    public void RecordWithoutEvidenceIsOnlyReported()
    {
        Assert.Equal([0, 1, 3, 7, 15], Simulate(1440, null));
        // Evidence of an earlier stop does not cover this one.
        Assert.Equal([0, 1, 3, 7, 15], Simulate(1440, Evidence() with { Requested = Now - 7200 }));
    }

    [Fact]
    public void OperatorDecisionsEndTheHourlyStarts()
    {
        (string?, int, long, long) After(long minute, string? marker, int mode) => minute < 80 ? (Marker, Automatic, Boot, Image) : (marker, mode, Boot, Image);
        long[] expected = [0, 1, 3, 7, 15, 75];
        // The service ran in between and was stopped by someone else, because every start deletes the marker.
        Assert.Equal(expected, Simulate(1440, Evidence(), m => After(m, null, Automatic)));
        Assert.Equal(expected, Simulate(1440, Evidence(), m => After(m, Marker, Disabled)));
        Assert.Equal(expected, Simulate(1440, Evidence(), m => After(m, Marker, Manual)));
    }

    [Fact]
    public void AnotherBootClockOrFileEndsTheHourlyStarts()
    {
        RetryStep Next(PendingRestart pending, long boot = Boot, long image = Image, long uptime = Up + 3600) => SlowRetry.Next(pending, Evidence(), boot, image, uptime);
        Assert.Equal(RetryStep.Start, Next(Exhausted()));
        Assert.Equal(RetryStep.Wait, Next(Exhausted(), uptime: Up + 3599));
        Assert.Equal(RetryStep.Start, Next(Exhausted(), boot: Boot - HealthPolicy.ClockSkewSeconds));
        Assert.Equal(RetryStep.Unavailable, Next(Exhausted(), boot: Boot + HealthPolicy.ClockSkewSeconds + 1));
        Assert.Equal(RetryStep.Unavailable, Next(Exhausted(), image: Image + 1));
        Assert.Equal(RetryStep.Unavailable, Next(Exhausted(), uptime: Up - 1));
        // A service that Windows does not start by itself is not started hourly either.
        Assert.Equal(RetryStep.Unavailable, Next(Exhausted() with { StartMode = Manual }));
    }

    [Fact]
    public void EvidenceIsValidated()
    {
        Assert.Equal(Evidence(3), SlowRetry.Parse(Evidence(3) + "\r\n"));
        foreach (var text in new[] { null, "", "1800000000|1799995000|1790000000", "0|1|1|0", "1800000000|1|-5|0", "1800000000|1|1|-1", "1800000000|1|1|26", "1800000000|1|1|0|0" })
            Assert.Null(SlowRetry.Parse(text));
    }
}

public class HealthNoticeFileTests
{
    const long Now = 1_800_000_000, Up = 50_000;

    static DirectoryInfo NoticeFolder()
    {
        var folder = Directory.CreateTempSubdirectory("wat-notice-");
        // A custom TEMP may grant Modify without DeleteChild. Allow replacement
        // and cleanup in this directory only, leaving the protected file ACL intact.
        using var user = WindowsIdentity.GetCurrent();
        var access = folder.GetAccessControl(AccessControlSections.Access);
        access.AddAccessRule(new(user.User!, FileSystemRights.DeleteSubdirectoriesAndFiles, AccessControlType.Allow));
        folder.SetAccessControl(access);
        return folder;
    }

    static PendingRestart Pending(int attempts) => new(Now - 9000, 2, attempts, Up - 600, Guid.NewGuid());
    static HealthNotice Describe(int code, PendingRestart? pending = null, SlowRetry? retry = null, RetryStep slow = RetryStep.Unavailable, long[]? recent = null, int session = 0) =>
        HealthNoticeFile.Describe(code, pending, retry, slow, recent ?? [], session, Now, Up);

    [Fact]
    public void FindingFollowsTheRecords()
    {
        Assert.True(Describe(0).Empty);
        Assert.True(Describe(1).Empty);
        Assert.Equal(new(Now, ElevatedSession: 2), Describe(0, session: 2));
        Assert.Equal(new(Now, RecoveryState.Starting), Describe(1, Pending(0)));
        Assert.Equal(new(Now, RecoveryState.Starting, 2, Now - 600, Now - 600 + 90), Describe(1, Pending(2)));
        var retry = new SlowRetry(Now - 9000, Now - Up, 1, 2);
        Assert.Equal(new(Now, RecoveryState.Retrying, 7, Now - 600, Now + 3000), Describe(3, Pending(6), retry, RetryStep.Wait));
        Assert.Equal(new(Now, RecoveryState.Stopped, 5, Now - 600), Describe(3, Pending(6)));
        Assert.Equal(new(Now, RecoveryState.Stopped, 29, Now - 600),
            Describe(3, Pending(6), retry with { Attempts = SlowRetry.MaxStarts + 1 }, RetryStep.Ended));
        Assert.Equal(new(Now, RecoveryState.Limited, 3, Now - 100, Now - 1000 + 3600), Describe(3, recent: [Now - 1000, Now - 500, Now - 100]));
    }

    [Fact]
    public void UsersMayReadButNotChangeTheFile()
    {
        var folder = NoticeFolder().FullName;
        try
        {
            var path = Path.Combine(folder, "health-notice");
            var first = new HealthNotice(Now, RecoveryState.Stopped, 5, Now - 600);
            HealthNoticeFile.Write(path, first);
            Assert.Equal(first, HealthNotice.Load(path));
            var second = first with { State = RecoveryState.Retrying, Next = Now + 3000, ElevatedSession = 3 };
            HealthNoticeFile.Write(path, second);
            Assert.Equal(second, HealthNotice.Load(path));
            Assert.Equal([path], Directory.GetFiles(folder));
            var access = new FileInfo(path).GetAccessControl(AccessControlSections.Access);
            Assert.True(access.AreAccessRulesProtected);
            var users = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
            var rules = access.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToArray();
            Assert.Equal(3, rules.Length);
            Assert.Equal(FileSystemRights.Read | FileSystemRights.Synchronize, Assert.Single(rules, r => r.IdentityReference == users).FileSystemRights);
        }
        finally { Directory.Delete(folder, true); }
    }

    [Fact]
    public void FileIsReadableInsideTheClosedDataFolder()
    {
        var folder = NoticeFolder();
        var original = folder.GetAccessControl(AccessControlSections.Access).GetSecurityDescriptorBinaryForm();
        try
        {
            var path = Path.Combine(folder.FullName, "health-notice");
            var notice = new HealthNotice(Now, RecoveryState.Stopped, 5, Now - 600);
            HealthNoticeFile.Write(path, notice);
            File.WriteAllText(Path.Combine(folder.FullName, "private"), "x");
            // The same access as the installed data folder. Only a test host without administrator rights is kept out.
            var closed = new DirectorySecurity();
            closed.SetAccessRuleProtection(true, false);
            foreach (var who in new[] { WellKnownSidType.LocalSystemSid, WellKnownSidType.BuiltinAdministratorsSid })
                closed.AddAccessRule(new(new SecurityIdentifier(who, null), FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            folder.SetAccessControl(closed);
            Assert.Equal(notice, HealthNotice.Load(path));
            using var id = WindowsIdentity.GetCurrent();
            if (id.IsSystem || new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator)) return;
            Assert.Throws<UnauthorizedAccessException>(() => folder.GetFiles());
            Assert.Throws<UnauthorizedAccessException>(() => File.ReadAllText(Path.Combine(folder.FullName, "private")));
            Assert.Throws<UnauthorizedAccessException>(() => File.AppendAllText(path, "x"));
        }
        finally
        {
            var restored = new DirectorySecurity();
            restored.SetSecurityDescriptorBinaryForm(original, AccessControlSections.Access);
            folder.SetAccessControl(restored);
            folder.Delete(true);
        }
    }
}
