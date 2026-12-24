namespace WinAutoTask.Core;

public enum PracticeOutcome { Off, Paused, Locked, Requested }

/// <summary>
/// The made-up morning of the 30-second practice. It is Monday 08:50 and one weekday schedule turns the displays on at 09:00.
/// The tray counts as connected and display control while locked as unverified, as on a new installation.
/// Nothing here refers to the service, the saved state or the real clock, so a practice cannot change this PC.
/// </summary>
public sealed record Practice(bool Enabled = true, bool Paused = true, bool Locked = false, bool Ran = false)
{
    public static readonly DateTimeOffset Now = new(2029, 1, 1, 8, 50, 0, TimeSpan.Zero);
    public Schedule Rule => new() { Id = Guid.Empty, Enabled = Enabled, Action = ActionKind.MonitorOn, Days = 31, Time = new(9, 0), Start = DateOnly.FromDateTime(Now.Date) };

    /// <summary>The first reason that stops the run, in the order in which the service checks them.</summary>
    public PracticeOutcome Outcome => !Enabled ? PracticeOutcome.Off : Paused ? PracticeOutcome.Paused :
        Locked && DisplayReadiness.Check(Rule, [Rule], [], [], "", Now, TimeZoneInfo.Utc).Unattended ? PracticeOutcome.Locked :
        PracticeOutcome.Requested;

    /// <summary>What History would hold for this run. A schedule that is off leaves no entry.</summary>
    public Result? Record => Outcome switch
    {
        PracticeOutcome.Off => null,
        PracticeOutcome.Paused => Result.Skip(Reasons.Decode("pause_all")),
        PracticeOutcome.Locked => Result.Skip(Reasons.Decode("unverified")),
        _ => Result.Unknown(AgentMessages.Panel)
    };
}
