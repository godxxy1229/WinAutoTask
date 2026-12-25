using WinAutoTask.Core;

namespace WinAutoTask.Desktop;

[Flags]
internal enum EditPart { None = 0, Name = 1, Condition = 2, Time = 4, Dates = 8, Action = 16, Enabled = 32 }

/// <summary>
/// The service owns identity, revision and temporary skips. A changed trigger takes its whole calendar
/// with it. While the trigger stays the same, time and exception dates can be edited independently.
/// An action always travels with its arguments, privileges, target and coordinate confirmation.
/// </summary>
internal sealed class EditMerge
{
    internal Schedule? Before { get; }
    internal Schedule? Current { get; }
    internal Schedule Mine { get; }
    internal EditPart MineChanged { get; }
    internal EditPart Outside { get; }
    internal EditPart Conflicts { get; }
    internal bool Deleted => Before != null && Current == null;
    internal bool WholeCondition { get; }
    readonly Schedule? copy;

    internal EditMerge(Schedule? before, Schedule? current, Schedule mine)
    {
        Before = before;
        Current = current;
        Mine = mine;
        WholeCondition = before == null || before.Trigger != mine.Trigger || before.Trigger != current?.Trigger;
        if (Deleted)
            copy = ScheduleChanges.Portable(mine) with { Id = Guid.NewGuid(), Revision = 0, Enabled = false };
        if (before == null) return;
        MineChanged = Difference(before, mine, WholeCondition);
        if (current == null) return;
        Outside = Difference(before, current, WholeCondition);
        Conflicts = MineChanged & Outside & Difference(current, mine, WholeCondition);
    }

    const EditPart Timing = EditPart.Condition | EditPart.Time | EditPart.Dates;

    static EditPart Difference(Schedule a, Schedule b, bool whole)
    {
        var changes = EditPart.None;
        if (a.Name != b.Name) changes |= EditPart.Name;
        if (a.Enabled != b.Enabled) changes |= EditPart.Enabled;
        if (a.Action != b.Action || a.Value != b.Value || a.Display != b.Display || a.PhysicalClick != b.PhysicalClick ||
            a.Warn != b.Warn || a.Elevated != b.Elevated || a.Force != b.Force) changes |= EditPart.Action;
        if (a.Trigger != b.Trigger || a.Start != b.Start || a.Days != b.Days || a.Interval != b.Interval ||
            a.Minutes != b.Minutes || a.Hotkey != b.Hotkey) changes |= EditPart.Condition;
        if (a.Time != b.Time) changes |= EditPart.Time;
        if (a.Dates != b.Dates || a.OnlyDates != b.OnlyDates) changes |= EditPart.Dates;
        return whole && (changes & Timing) != 0 ? (changes & ~Timing) | EditPart.Condition : changes;
    }

    static Schedule Apply(Schedule basis, Schedule mine, EditPart parts)
    {
        var r = basis;
        if (parts.HasFlag(EditPart.Name)) r = r with { Name = mine.Name };
        if (parts.HasFlag(EditPart.Enabled)) r = r with { Enabled = mine.Enabled };
        if (parts.HasFlag(EditPart.Action)) r = r with
        {
            Action = mine.Action, Value = mine.Value, Display = mine.Display, PhysicalClick = mine.PhysicalClick,
            Warn = mine.Warn, Elevated = mine.Elevated, Force = mine.Force
        };
        if (parts.HasFlag(EditPart.Condition)) r = r with
        {
            Trigger = mine.Trigger, Start = mine.Start, Days = mine.Days, Interval = mine.Interval,
            Minutes = mine.Minutes, Hotkey = mine.Hotkey
        };
        if (parts.HasFlag(EditPart.Time)) r = r with { Time = mine.Time };
        if (parts.HasFlag(EditPart.Dates)) r = r with { Dates = mine.Dates, OnlyDates = mine.OnlyDates };
        // A Home delay becomes a regular skip on edit. A no-op must not detach its undo mark.
        return r == basis ? basis : r with { SkipUntil = r.Calendar ? basis.SkipUntil : null, Delay = null };
    }

    // The editor trims text and resets hidden controls. Neither is an edit by the operator.
    // A switch, however, opens with Enabled already checked, so always read that choice.
    internal static Schedule Intent(Schedule source, Schedule shown, Schedule saved)
    {
        var result = Apply(source, saved, Difference(shown, saved, false) | EditPart.Enabled);
        if (saved.RequiresReview && !result.RequiresReview) return result with { RequiresReview = true, Delay = null };
        return source.RequiresReview && saved.Enabled && !saved.RequiresReview
            ? result with { RequiresReview = false, Delay = null } : result;
    }

    internal Schedule? Resolve(EditPart takeMine, EditPart keepCurrent)
    {
        if ((takeMine & keepCurrent) != 0 || ((takeMine | keepCurrent) & Conflicts) != Conflicts) return null;
        if (Current == null) return copy ?? Mine;
        var parts = MineChanged & (~Conflicts | takeMine);
        if (WholeCondition && parts.HasFlag(EditPart.Condition)) parts |= Timing;
        var result = Apply(Current, Mine, parts);
        // Consent covers only the draft the editor showed. A new draft or changed timing/action
        // keeps the flag so validation sends an attempted enable back through the editor.
        if (result.RequiresReview && Before is { RequiresReview: true } && Mine.Enabled && !Mine.RequiresReview &&
            parts.HasFlag(EditPart.Enabled) && (Difference(result, Mine, false) & (Timing | EditPart.Action)) == 0)
            result = result with { RequiresReview = false };
        return result;
    }

    internal EditPart Changes(Schedule result) => Current == null ? EditPart.None : Difference(Current, result, WholeCondition);

    internal static Schedule[] Replace(State state, Schedule result, Guid? previousId = null)
    {
        var id = previousId ?? result.Id;
        return state.Rules.Any(r => r.Id == id)
            ? state.Rules.Select(r => r.Id == id ? result : r).ToArray()
            : [.. state.Rules, result];
    }
}
