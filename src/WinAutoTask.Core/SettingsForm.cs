namespace WinAutoTask.Core;

/// <summary>
/// The values on the settings page. StartWait is null while the text box does not hold a whole number.
/// Drafts are compared by value, so changing a field back to its saved value leaves nothing to save.
/// </summary>
public sealed record SettingsForm(int? StartWait, bool DoubleClick, bool EarlyNotice, bool IgnoreKana, bool RecoverMonitor)
{
    /// <summary>Field keys in page order.</summary>
    public static readonly string[] Keys = [nameof(StartWait), nameof(DoubleClick), nameof(EarlyNotice), nameof(IgnoreKana), nameof(RecoverMonitor)];

    public static SettingsForm Of(State state) => new(state.Settings.StartWait, state.Settings.DoubleClick,
        state.Settings.EarlyNotice, state.Settings.IgnoreKana, state.RecoverMonitor);

    object? Get(string key) => key switch
    {
        nameof(StartWait) => StartWait,
        nameof(DoubleClick) => DoubleClick,
        nameof(EarlyNotice) => EarlyNotice,
        nameof(IgnoreKana) => IgnoreKana,
        nameof(RecoverMonitor) => RecoverMonitor,
        _ => throw new ArgumentOutOfRangeException(nameof(key))
    };

    /// <summary>Keys whose values differ from <paramref name="other"/>, in page order.</summary>
    public string[] Changes(SettingsForm other) => Keys.Where(k => !Equals(Get(k), other.Get(k))).ToArray();

    /// <summary>A copy with the given fields taken from <paramref name="source"/>.</summary>
    public SettingsForm Take(SettingsForm source, IEnumerable<string> keys)
    {
        var set = keys.ToHashSet(StringComparer.Ordinal);
        return new(set.Contains(nameof(StartWait)) ? source.StartWait : StartWait,
            set.Contains(nameof(DoubleClick)) ? source.DoubleClick : DoubleClick,
            set.Contains(nameof(EarlyNotice)) ? source.EarlyNotice : EarlyNotice,
            set.Contains(nameof(IgnoreKana)) ? source.IgnoreKana : IgnoreKana,
            set.Contains(nameof(RecoverMonitor)) ? source.RecoverMonitor : RecoverMonitor);
    }

    /// <summary>
    /// Three-way comparison after a save from elsewhere. Only fields changed in this draft are compared with the latest values.
    /// A field that both sides changed to different values is a conflict and must not be overwritten.
    /// Merged holds the latest values plus this draft's changes. It is safe to save only when there are no conflicts.
    /// </summary>
    public static (SettingsForm Merged, string[] Conflicts) Rebase(SettingsForm saved, SettingsForm draft, SettingsForm latest)
    {
        var mine = draft.Changes(saved);
        var conflicts = mine.Where(k => !Equals(latest.Get(k), saved.Get(k)) && !Equals(latest.Get(k), draft.Get(k))).ToArray();
        return (latest.Take(draft, mine), conflicts);
    }

    /// <summary>Preferences to send. Values the page does not show come from <paramref name="basis"/>.</summary>
    public Preferences ToPreferences(Preferences basis) => basis with
    {
        StartWait = StartWait ?? basis.StartWait, DoubleClick = DoubleClick, EarlyNotice = EarlyNotice, IgnoreKana = IgnoreKana
    };
}
