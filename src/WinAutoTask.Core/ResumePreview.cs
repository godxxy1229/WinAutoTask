namespace WinAutoTask.Core;

/// <summary>
/// What a direct resume would allow next. It reads the schedules only and never runs anything.
/// Exception dates, skips and slots that passed while paused are excluded, because resuming never runs missed slots.
/// Condition-based schedules have no predictable time, so they are only counted.
/// </summary>
public sealed record ResumePreview(Occurrence? First, Occurrence[] Power, int Conditional)
{
    /// <summary>Power actions due this soon after resuming are listed separately from the first run.</summary>
    public static readonly TimeSpan PowerWindow = TimeSpan.FromMinutes(10);

    /// <param name="notBefore">Start of execution after a service start delay. Slots before it are skipped by the service.</param>
    public static ResumePreview Create(IEnumerable<Schedule> rules, DateTimeOffset now, TimeZoneInfo zone, DateTimeOffset? notBefore = null)
    {
        var active = rules.Where(r => r.Enabled).ToArray();
        var after = notBefore is { } ready && ready > now ? ready.AddTicks(-1) : now;
        var first = active.SelectMany(r => Planner.Next(r, after, zone)).OrderBy(o => o.Due).ThenBy(o => o.Rule.Id)
            .Cast<Occurrence?>().FirstOrDefault();
        var power = Planner.Range(active.Where(r => r.Power), after, now + PowerWindow, zone, 20).ToArray();
        return new(first, power, active.Count(r => !r.Calendar));
    }

    static (Guid, string, DateTimeOffset) Slot(Occurrence o) => (o.Rule.Id, o.Key, o.Due);

    /// <summary>True when the next run and the power list are unchanged. A change means the user must confirm again.</summary>
    public bool Same(ResumePreview other) =>
        Conditional == other.Conditional &&
        (First is { } a ? other.First is { } b && Slot(a) == Slot(b) && a.Rule == b.Rule : other.First == null) &&
        Power.Select(Slot).SequenceEqual(other.Power.Select(Slot));
}
