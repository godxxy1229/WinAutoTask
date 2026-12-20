using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using WinAutoTask.Core;
using WinAutoTask.Desktop;
using static WinAutoTask.Core.I18n;

namespace WinAutoTask.UiChecks;

partial class Program
{
    static async Task CheckOperations(MainWindow w, Func<Request, Task<Response>> send)
    {
        async Task<Snapshot> Read() => (await send(new(Operation.Read))).View!;
        var view = await Read();
        if (!view.Demo) throw new Exception("Only run the operations checks in the sandbox");
        var now = view.Now.ToLocalTime();
        Schedule At(int minutes, ActionKind action)
        {
            var at = now.AddMinutes(minutes);
            return new() { Enabled = true, Name = Korean.ActionName(action), Action = action,
                Start = DateOnly.FromDateTime(at.Date), Time = new(at.Hour, at.Minute) };
        }
        var first = At(15, ActionKind.MonitorOff) with { Name = korean ? "로비 모니터 끄기" : "Lobby display off" };
        var later = At(40, ActionKind.MonitorOff) with { Name = korean ? "회의실 모니터 끄기" : "Meeting room display off" };
        var on = At(90, ActionKind.MonitorOn) with { Name = korean ? "로비 모니터 켜기" : "Lobby display on" };
        await send(new(Operation.Pause) { Until = now.AddHours(1) });
        await send(new(Operation.Save) { Rules = [first, later, on], Version = (await Read()).Data.Version });
        w.Width = 1100;
        ((RadioButton)w.NavBar.Children[0]).IsChecked = true;
        await Until(() => w.NextHeading.Text == T("재개 후 첫 예약"), 7000, "Timed pause missing");
        if (w.NextTime.Text != on.Time.ToString("HH:mm", Ui.Culture) || Visible(w, "NextStepCard"))
            throw new Exception("Timed pause should show exactly one first eligible run, without a manual-resume prompt");
        var pauseView = await Read();
        var timeline = new Dashboard(pauseView).Filter("", 0, true);
        if (!timeline.Select(row => row.Status).SequenceEqual(new[] { T("건너뜀 예정"), T("건너뜀 예정"), T("재개 후 예정") }))
            throw new Exception("Timed pause timeline status");
        await Task.Delay(250);
        CheckLanguage(w, "timed-pause");
        Capture(w, "timed-pause");
        if (!Visible(w, "KeepPaused")) throw new Exception("No way to stay paused without first resuming");
        try
        {
            Dialogs.Answer = _ => false;
            Press(w, "KeepPaused");
            if ((await Read()).Data.Until != pauseView.Data.Until) throw new Exception("Dismissal changed the pause");
            Dialogs.Answer = _ => true;
            Press(w, "KeepPaused");
            await Until(() => !Visible(w, "KeepPaused") && w.NextAction.Tag as string == "resume", 7000, "Timer still active");
            if ((await Read()).Data is not { Paused: true, Until: null }) throw new Exception("Automation resumed during pause change");
        }
        finally { Dialogs.Answer = null; }
        var delayed = new Dashboard(pauseView with { Started = pauseView.Now, Data = pauseView.Data with
            { Settings = pauseView.Data.Settings with { StartWait = 6000 } } });
        if (delayed.First?.Rule.Id != first.Id || delayed.Filter("", 0, true).Any(row => row.Status != T("건너뜀 예정")))
            throw new Exception("Startup delay must exclude early slots even after a timed pause");
        var oldSkip = first with { Dates = "2027-01-01", SkipUntil = now.AddDays(-1) };
        var oldRow = new Dashboard(pauseView with { Data = pauseView.Data with { Rules = [oldSkip] } }).Filter("", 0, false).Single();
        if (oldRow.Next == oldRow.Detail || !oldRow.Next.Contains(first.Time.ToString("HH:mm", Ui.Culture)))
            throw new Exception("An expired skip hid the next time");
        w.ShowIncidents(new(0, 2, 1));
        if (!Visible(w, "IncidentLink") || w.IncidentText.Text.Contains(T("실패 {0}건", 0)))
            throw new Exception("Review link should show only non-zero counts");
        Press(w, "IncidentLink");
        await Until(() => w.HistoryFilter.SelectedIndex == 5 && w.NoIncidents.IsVisible, 6000, "Review link did not apply the history filter");
        if (w.Log.Items.Count != 0) throw new Exception("Successes leaked into incidents");
        w.HistoryFilter.SelectedIndex = 0;
        ((RadioButton)w.NavBar.Children[1]).IsChecked = true;
        w.TableMode.IsChecked = true;
        await Until(() => w.List.Items.OfType<RuleRow>().Any(row => row.Rule.Id == first.Id) &&
            w.Pause.IsEnabled, 6000, "Missing operations rows");
        // Let the new indefinite-pause version reach the UI before issuing a save.
        await Task.Delay(500);
        RuleRow First() => w.List.Items.OfType<RuleRow>().Single(row => row.Rule.Id == first.Id);
        w.List.SelectedItems.Clear();
        w.List.SelectedItem = First();
        if (!Visible(w, "LastChangeLabel") || !Visible(w, "SkipButton")) throw new Exception("Missing edit metadata or skip command");
        try
        {
            bool inspected = false;
            Dialogs.Present = dialog =>
            {
                if (dialog.Input is not SkipPicker picker) throw new Exception("Unexpected skip dialog " + dialog.Title);
                if (picker.Plan?.Changed != 1 || !dialog.PrimaryButton.IsEnabled) throw new Exception("Missing next-run preview");
                dialog.WindowStartupLocation = WindowStartupLocation.Manual;
                dialog.Left = -20000; dialog.Top = -20000; dialog.ShowActivated = false;
                dialog.Show();
                try
                {
                    var choices = picker.Children.OfType<ComboBox>().Single();
                    choices.SelectedIndex = 2;
                    var group = picker.Children.OfType<CheckBox>().Single();
                    group.IsChecked = true;
                    dialog.UpdateLayout();
                    if (picker.Plan?.Changed != 2 || picker.Plan.Rules[2].SkipUntil != null) throw new Exception("Display skip scope");
                    if (!korean && Hangul(Child<DatePicker>(dialog)!.Text)) throw new Exception("Date picker did not follow app language");
                    CheckLanguage(dialog, "skip");
                    Capture(dialog, "skip");
                    VisualChecks.Run(dialog, "skip", output, suffix);
                    group.IsChecked = false;
                    choices.SelectedIndex = 0;
                    inspected = true;
                }
                finally { dialog.Close(); }
                return true;
            };
            Press(w, "SkipButton");
            await Until(() => inspected && Visible(w, "UndoButton") && First().Rule.SkipUntil != null, 6000, "Skip did not persist");
            var skipped = await Read();
            if (!skipped.Data.Paused || skipped.Data.Rules.Count(r => r.SkipUntil != null) != 1) throw new Exception("Skip affected other rules");
            Dialogs.Present = null;
            Dialogs.Answer = _ => true;
            Press(w, "UndoButton");
            await Until(() => First().Rule.SkipUntil == null && !Visible(w, "UndoButton"), 6000, "Skip undo failed");
            w.List.SelectedItem = First();
            Press(w, "DeleteButton");
            await Until(() => w.List.Items.Count == 2 && Visible(w, "UndoButton"), 6000, "Deletion not undoable");
            Press(w, "UndoButton");
            await Until(() => w.List.Items.Count == 3 && !Visible(w, "UndoButton"), 6000, "Delete undo failed");
            if (First().Rule.Id != first.Id) throw new Exception("Undo lost schedule identity");
            Press(w, "BulkOff");
            await Until(() => w.List.Items.OfType<RuleRow>().All(row => !row.Rule.Enabled) && Visible(w, "UndoButton"), 6000, "Bulk undo missing");
            Press(w, "UndoButton");
            await Until(() => w.List.Items.OfType<RuleRow>().All(row => row.Rule.Enabled) && !Visible(w, "UndoButton"), 6000, "Bulk undo failed");
            ((RadioButton)w.NavBar.Children[3]).IsChecked = true;
            await Until(() => w.InstallInfo.Text.Contains(".NET ") && w.SavePrefs.IsEnabled, 6000, "Missing runtime information");
            await Task.Delay(250);
            if (w.RecoverMonitor.IsChecked != false) throw new Exception("Display recovery must be opt-in");
            Press(w.RecoverMonitor);
            Press(w, "SavePrefs");
            await Until(() => w.SavePrefs.IsEnabled, 6000, "Preference save timed out");
            var saved = await Read();
            if (!saved.Data.RecoverMonitor || !saved.Data.Paused) throw new Exception("Recovery preferences did not save safely");
            await CheckFileMatch(w, saved, send);
        }
        finally { Dialogs.Present = null; Dialogs.Answer = null; }
        Console.WriteLine("PASS timed pause, date-aware skip and group preview, edits, three undo paths, runtime and recovery setting");
    }

    static async Task CheckFileMatch(MainWindow w, Snapshot view, Func<Request, Task<Response>> send)
    {
        var state = view.Data;
        var earlier = state.Rules[0] with { Id = Guid.NewGuid(), Time = state.Rules[0].Time.AddMinutes(-5),
            Dates = DateTime.Today.AddDays(7).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) };
        var notice = state.Rules[2] with { Id = Guid.NewGuid(), Action = ActionKind.Notice,
            Name = korean ? "점검 알림" : "Maintenance reminder", Value = korean ? "장비 점검" : "Check equipment" };
        var file = new Configuration(1, state.Settings, [earlier, state.Rules[2], notice]);
        var folder = Directory.CreateDirectory(Path.Combine(output, Guid.NewGuid().ToString("N")));
        string path = Path.Combine(folder.FullName, korean ? "안내 화면.json" : "Reception.json");
        Exception? error = null;
        try
        {
            await File.WriteAllTextAsync(path, Json.Write(file));
            w.PickImportFile = () => path;
            w.ShowImport = dialog =>
            {
                Offscreen(dialog);
                dialog.ContentRendered += (_, _) =>
                {
                    try
                    {
                        if (dialog.MatchFile) throw new Exception("Default should append");
                        dialog.Choose(ImportMode.Preserve, false, true);
                        dialog.UpdateLayout();
                        if (dialog.Current?.Replacement?.Length != 3 || dialog.Current.Diff is not { Added: 1, Updated: 1, Removed: 1, Unchanged: 1 } ||
                            dialog.Apply.IsEnabled || dialog.ConfirmReplace.Visibility != Visibility.Visible)
                            throw new Exception("Unconfirmed deletion or incomplete diff");
                        if (!dialog.Table.Items.OfType<ImportView>().Any(v => v.Details.Contains(earlier.Dates) && v.Action.Contains(earlier.Dates)))
                            throw new Exception("The preview must identify actual exception dates");
                        foreach (var option in new[] { dialog.MethodAppend, dialog.MethodReplace, dialog.ModeKeep, dialog.ModeEligible, dialog.ModeOff })
                        {
                            if (option.FocusVisualStyle == null || string.IsNullOrWhiteSpace(AutomationProperties.GetName(option)) ||
                                option.Template.FindName("Card", option) is not Border card || card.Padding.Left + card.BorderThickness.Left != 15 ||
                                card.BorderThickness.Left != (option.IsChecked == true ? 2 : 1))
                                throw new Exception("Import option focus, accessible name or stable selection outline is missing");
                        }
                        CheckLanguage(dialog, "match");
                        Capture(dialog, "match");
                        VisualChecks.Run(dialog, "match", output, suffix);
                        dialog.ConfirmReplace.IsChecked = true;
                        dialog.Choose(ImportMode.Disabled, false, true);
                        if (dialog.Apply.IsEnabled || dialog.ConfirmReplace.IsChecked == true) throw new Exception("Stale replacement confirmation");
                        dialog.Choose(ImportMode.Preserve, false, true);
                        dialog.ConfirmReplace.IsChecked = true;
                        Press(dialog, "Apply");
                    }
                    catch (Exception ex) { error = ex; dialog.Close(); }
                };
                return dialog.ShowDialog();
            };
            ((RadioButton)w.NavBar.Children[1]).IsChecked = true;
            w.TableMode.IsChecked = true;
            await Task.Delay(350);
            Press(w, "ListImport");
            await Until(() => error != null || w.List.Items.OfType<RuleRow>().Any(r => r.Rule.Dates == earlier.Dates) &&
                w.ListImport.IsEnabled, 12000, "Replacement did not save");
            if (error != null) throw new InvalidOperationException("Checking replacement preview", error);
            var result = (await send(new(Operation.Read))).View!;
            if (!result.Data.Paused || !result.Data.RecoverMonitor || result.Data.Rules.Length != 3 ||
                result.Data.Rules[0].Id != state.Rules[0].Id || result.Data.Rules[0].Dates != earlier.Dates || result.Data.Rules[1].Id != state.Rules[2].Id ||
                result.Diagnostics?.Backups.Length != 1) throw new Exception("Replacing schedules lost local policy, backup, dates or IDs");
            var same = Offscreen(new ImportReview(result.Data, ScheduleChanges.FromJson(Json.Write(file)), true, "same.json", true));
            same.Choose(ImportMode.Preserve, false, true);
            if (same.Apply.IsEnabled || same.Current?.Diff?.Changes != 0) throw new Exception("A repeated sync must be a no-op");
            same.Close();
            using (var oversize = File.Open(path, FileMode.Create, FileAccess.Write)) oversize.SetLength(1048577);
            try { await MainWindow.ReadImport(path); throw new Exception("Oversize import allowed"); }
            catch (InvalidDataException) { }
            Console.WriteLine("PASS explicit match, change invalidates consent, verified snapshot, schedule identity and repeat import");
        }
        finally
        {
            w.ShowImport = null; w.PickImportFile = null;
            File.Delete(path);
            folder.Delete();
        }
    }
}
