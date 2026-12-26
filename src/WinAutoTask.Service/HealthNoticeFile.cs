using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using WinAutoTask.Core;

namespace WinAutoTask.Service;

// Publishes the one health file that signed-in users may read. The data folder stays closed to them, and Windows lets
// them open this file by its full path. It holds only a state, counters, times and a session number.
internal static class HealthNoticeFile
{
    // Internal result, reported to the scheduler as code 3.
    internal const int Unconfirmed = 6;

    public static FileSecurity Access()
    {
        var security = new FileSecurity();
        security.SetAccessRuleProtection(true, false);
        void Allow(WellKnownSidType who, FileSystemRights rights) =>
            security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(who, null), rights, AccessControlType.Allow));
        Allow(WellKnownSidType.LocalSystemSid, FileSystemRights.FullControl);
        Allow(WellKnownSidType.BuiltinAdministratorsSid, FileSystemRights.FullControl);
        Allow(WellKnownSidType.BuiltinUsersSid, FileSystemRights.Read);
        return security;
    }
    // The new file has its final access rules from the start and replaces the old one in a single step.
    public static void Write(string path, HealthNotice notice)
    {
        var temp = path + ".tmp";
        File.Delete(temp);
        using (var stream = new FileInfo(temp).Create(FileMode.CreateNew, FileSystemRights.Write, FileShare.None, 256, FileOptions.None, Access()))
            stream.Write(Encoding.ASCII.GetBytes(notice.ToString()));
        File.Move(temp, path, true);
    }
    // A later check can still see StopPending. Keep the warning through that
    // transition, without turning a prepared file into permission to start.
    internal static (int Code, PendingRestart? Pending) Recovery(int code, HealthRestartFiles files)
    {
        if (code == Unconfirmed || !File.Exists(files.Pending) || files.Current() is not { } pending) return (code, null);
        if (files.Confirmed(pending)) return (code, pending);
        return (files.WarningFor(pending) ? Unconfirmed : code, null);
    }

    // Combines the records of a finished check. slow is the decision for the hourly starts of the same run.
    public static HealthNotice Describe(int code, PendingRestart? pending, SlowRetry? retry, RetryStep slow, long[] recent, int elevatedSession, long now, long uptime)
    {
        var notice = new HealthNotice(now, ElevatedSession: elevatedSession);
        if (code == Unconfirmed) return notice with { State = RecoveryState.Unconfirmed };
        if (pending != null)
        {
            long last = pending.Attempts == 0 ? 0 : now - Math.Max(0, uptime - pending.LastUptime);
            if (pending.Attempts < PendingRestart.MaxStarts)
                return notice with { State = RecoveryState.Starting, Attempts = pending.Attempts, Last = last,
                    Next = last == 0 ? 0 : last + HealthBackoff.Seconds(pending.Attempts) };
            int hourly = Math.Min(SlowRetry.MaxStarts, pending.HourlyCount(retry));
            bool more = slow is RetryStep.Start or RetryStep.Wait;
            return notice with { State = more ? RecoveryState.Retrying : RecoveryState.Stopped, Attempts = PendingRestart.MaxStarts + hourly,
                Last = last, Next = more ? last + SlowRetry.Interval : 0 };
        }
        // Code 3 without a pending restart means that the service runs, does not respond and used up its restarts.
        return code == 3 && recent.Length > 0 ? notice with { State = RecoveryState.Limited, Attempts = recent.Length, Last = recent[^1],
            Next = recent[0] + HealthPolicy.RecoveryWindowSeconds } : notice;
    }
}
