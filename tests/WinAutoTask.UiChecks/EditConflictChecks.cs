using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using WinAutoTask.Core;
using WinAutoTask.Desktop;
using Trigger = WinAutoTask.Core.Trigger;
using static WinAutoTask.Core.I18n;

namespace WinAutoTask.UiChecks;

partial class Program
{
    static void CheckEditConflicts(Snapshot sandbox)
    {
        var now = new DateTimeOffset(new DateTime(2028, 1, 10, 17, 50, 0, DateTimeKind.Local));
        var first = new Schedule { Name = korean ? "안내 화면" : "Info display", Time = new(18, 0), Enabled = true,
            Start = DateOnly.FromDateTime(now.LocalDateTime), Revision = 3 };
        var mine = first with { Name = korean ? "로비 화면" : "Lobby display" };
        var other = first with { Revision = 4, Time = new(22, 0), Enabled = false };
        Snapshot View(Schedule rule) => sandbox with { Now = now, Started = now.AddDays(-1), Demo = true,
            Data = sandbox.Data with { Rules = [rule], Version = rule.Revision } };
        var owner = Application.Current.MainWindow;
        var comparison = new EditReview(owner, View(first), View(other), new(first, other, mine));
        // Capture the real dialog in both language runs, including dark, high contrast and 200% variants.
        InspectWorkday(comparison.Dialog, "conflict", () => comparison.Result == (other with { Name = mine.Name }) &&
            comparison.Dialog.CancelButton?.IsCancel == true && !comparison.Dialog.PrimaryButton.IsDefault &&
            AutomationProperties.GetName(comparison.Dialog.PrimaryButton) == T("이름만 저장") &&
            Shown(comparison.Dialog).Contains("18:00") && Shown(comparison.Dialog).Contains("22:00"));
        var skip = other with { SkipUntil = now.AddDays(2), Delay = new(now.AddDays(2), 4) };
        if (new EditMerge(first, skip, mine).Resolve(0, 0) != (skip with { Name = mine.Name, Delay = null }) ||
            new EditMerge(first, skip, first).Resolve(0, 0) != skip)
            throw new Exception("A skip, delay mark or revision was lost");
        var hidden = first with { Minutes = 45, Hotkey = "Ctrl+X" };
        if (EditMerge.Intent(hidden, first, mine) != (hidden with { Name = mine.Name }) ||
            !EditMerge.Intent(other, first, first).Enabled)
            throw new Exception("Control normalization or switch intent was mistaken for a user edit");

        // Two independent choices. Neither radio group starts selected, and both must be resolved.
        var theirs = other with { Name = "B" };
        var ours = mine with { Time = new(20, 0) };
        var overlap = new EditReview(owner, View(first), View(theirs), new(first, theirs, ours));
        try
        {
            var options = overlap.Children.OfType<Grid>().Single().Children.OfType<StackPanel>()
                .SelectMany(p => p.Children.OfType<RadioButton>()).ToArray();
            if (overlap.Dialog.PrimaryButton.IsEnabled || overlap.Result != null || options.Length != 4 ||
                options.Any(o => o.IsChecked == true || string.IsNullOrEmpty(AutomationProperties.GetName(o))))
                throw new Exception("An unresolved conflict can be saved or has unnamed options");
            options[1].IsChecked = true;
            if (overlap.Dialog.PrimaryButton.IsEnabled) throw new Exception("One unresolved choice was enough");
            options[2].IsChecked = true;
            if (!overlap.Dialog.PrimaryButton.IsEnabled || overlap.Result != (theirs with { Name = mine.Name }))
                throw new Exception("A choice overwrote a different group or re-enabled the schedule");
            options[0].IsChecked = true;
            if (overlap.Result != theirs || AutomationProperties.GetName(overlap.Dialog.PrimaryButton) != T("현재 예약 유지"))
                throw new Exception("Keeping all current values should produce no write");
        }
        finally { overlap.Dialog.Close(); }

        var command = first with { Action = ActionKind.Launch, Value = @"C:\a.exe", Elevated = true };
        var screen = first with { Display = "AB123456789ABCDE" };
        var action = new EditMerge(first, command, screen);
        if (action.Resolve(0, 0) != null || action.Resolve(EditPart.Action, 0) != screen ||
            action.Resolve(0, EditPart.Action) != command || action.Resolve(EditPart.Action, EditPart.Action) != null)
            throw new Exception("Action, target and privileges were not resolved together");
        var hotkey = first with { Trigger = Trigger.Hotkey, Hotkey = "Ctrl+M" };
        var dates = first with { Dates = "2028-01-11", OnlyDates = true };
        var trigger = new EditMerge(first, dates, hotkey);
        if (trigger.Resolve(0, 0) != null || trigger.Resolve(EditPart.Condition, 0) != hotkey ||
            !EditConfirmation.Required(first, hotkey) || !EditConfirmation.Required(other, first) ||
            EditConfirmation.Required(first, mine))
            throw new Exception("A hotkey, date filter or activation could slip through");
        var sensitive = new EditReview(owner, View(first), View(command), new(first, command, mine));
        if (!sensitive.Reopen) throw new Exception("Merged executable escaped editor consent");
        sensitive.Dialog.Close();
        var invalid = new EditReview(owner, View(first), View(command), new(first, command, hotkey));
        if (!invalid.Reopen) throw new Exception("A hotkey could be saved with a non-display action");
        invalid.Dialog.Close();

        var click = first with { Action = ActionKind.Click, Value = "10.20", PhysicalClick = true, SkipUntil = skip.SkipUntil };
        var deleted = new EditMerge(click, null, click with { Name = mine.Name });
        var copy = deleted.Resolve(0, 0);
        if (!deleted.Deleted || copy is not { Revision: 0, Enabled: false, PhysicalClick: false, Delay: null, SkipUntil: null } ||
            copy.Id == click.Id || copy.Name != mine.Name || copy != deleted.Resolve(0, 0))
            throw new Exception("Restoration reused an identity, enabled state, skip or local confirmation");

        // A lost reply at capacity followed by more typing must leave room for the submitted copy.
        var full = sandbox.Data with { Rules = [click, .. Enumerable.Range(1, 255).Select(i =>
            first with { Id = Guid.NewGuid(), Name = $"Other {i}", Enabled = false })] };
        var basis = EditMerge.Replace(full, copy, click.Id);
        var retry = copy with { Name = "Further edit" };
        var stored = copy with { Revision = 2, Name = "Edited elsewhere" };
        if (basis.Length != 256 || basis[0] != copy || !basis.Skip(1).SequenceEqual(full.Rules.Skip(1)) ||
            WinAutoTask.Core.Validation.All([.. basis.Where(r => r.Id != retry.Id), retry], full.Settings) != null ||
            new EditMerge(basis[0], stored, retry).Conflicts != EditPart.Name)
            throw new Exception("Retrying a restored copy exceeded capacity or lost the original comparison");

        var view = View(first);
        var earlier = view with { Data = view.Data with { Paused = true, Until = now.AddMinutes(5) } };
        var preview = EditPreview.Create(earlier, mine, true);
        if (preview.Expired || preview.Deadline != earlier.Data.Until || !preview.Text.Contains("18:00") ||
            !preview.Text.Contains(new Dashboard(earlier).ResumeLabel) || !preview.StillCurrent(earlier, earlier, mine, true) ||
            preview.StillCurrent(earlier, earlier with { Now = now.AddMinutes(1) }, mine, true) ||
            preview.StillCurrent(earlier, earlier with { Data = earlier.Data with { Version = 9 } }, mine, true))
            throw new Exception("A changed pause or version can reuse an old preview: " + preview.Text);
        var once = mine with { Trigger = Trigger.Once };
        if (!EditPreview.Create(view with { Now = now.AddMinutes(10) }, once, false).Expired)
            throw new Exception("An expired one-time action was accepted");
        Console.WriteLine("PASS schedule comparison, explicit choices, confirmation, deletion and timing");
    }
}
