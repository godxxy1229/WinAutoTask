using System.Windows;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using WinAutoTask.Core;
using WinAutoTask.Desktop;
using Trigger = WinAutoTask.Core.Trigger;

namespace WinAutoTask.UiChecks;

partial class Program
{
    // No saved profile, global input, system clipboard or IPC. Exercise the actual WPF fields.
    static async Task CheckEditor()
    {
        var rule = new Schedule { Name = korean ? "대기실 모니터 끄기" : "Waiting room display off",
            Time = new(18, 30), Days = 31, Enabled = true, Revision = 1 };
        Editor Open(Schedule r, bool paused = false) => new(r, new State { Paused = paused }, true)
        {
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000, ShowActivated = false
        };
        static void Type(ClockField field, string digits)
        {
            foreach (char ch in digits)
            {
                var text = new TextComposition(InputManager.Current, field.Digits, ch.ToString());
                field.Digits.RaiseEvent(new TextCompositionEventArgs(Keyboard.PrimaryDevice, text)
                    { RoutedEvent = TextCompositionManager.PreviewTextInputEvent });
            }
        }
        static void Paste(ClockField field, string text)
        {
            var data = new DataObject(DataFormats.UnicodeText, text);
            field.Digits.RaiseEvent(new DataObjectPastingEventArgs(data, false, DataFormats.UnicodeText));
        }
        var editor = Open(rule);
        editor.Show();
        await Task.Delay(260);
        Capture(editor, "editor");
        CheckLanguage(editor, "editor");
        VisualChecks.Run(editor, "editor", output, suffix);
        if (!editor.Save.IsEnabled || !editor.Preview.Text.Contains("18:30") || editor.Following.Text.Length == 0)
            throw new Exception("Missing upcoming runs");
        Press(editor.EnabledBox);
        if (!editor.PausedHint.IsVisible || editor.Preview.Text.Contains(editor.PausedHint.Text))
            throw new Exception("Disabled schedule must separate its status from upcoming dates");
        Press(editor.EnabledBox);
        var dateBox = (DatePickerTextBox)editor.Day.Template.FindName("PART_TextBox", editor.Day);
        dateBox.Text = "2026-02-31";
        if (editor.Save.IsEnabled) throw new Exception("Invalid date can be saved");
        dateBox.Text = rule.Start.ToString("d", CultureInfo.CurrentUICulture);
        var days = editor.Days.Children.Cast<CheckBox>().ToArray();
        int Mask() => days.Select((box, i) => box.IsChecked == true ? 1 << i : 0).Sum();
        if (days.Length != 7 || days.Any(d => AutomationProperties.GetName(d).Length < 3) || Mask() != 31)
            throw new Exception("Incorrect day names or weekday state");
        Press(editor, "Weekend");
        if (Mask() != 96) throw new Exception("Weekend included a weekday");
        Press(days[5]); Press(days[6]);
        if (editor.Save.IsEnabled || editor.Error.Text == "") throw new Exception("Saved an empty week");
        Press(editor, "Daily");
        if (Mask() != 127 || !editor.Save.IsEnabled) throw new Exception("Daily preset failed");
        Press(editor, "Weekdays");
        if (Mask() != 31) throw new Exception("Weekday preset failed");
        editor.Hour.Digits.SelectAll();
        Type(editor.Hour, "24");
        if (editor.Save.IsEnabled || editor.Hour.Number != null) throw new Exception("Accepted invalid hour");
        Type(editor.Hour, "23");
        if (!editor.Save.IsEnabled || editor.Hour.Number != 23) throw new Exception("Direct hour entry failed");
        editor.Hour.Increase.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        editor.Second.Decrease.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        if (editor.Hour.Number != 0 || editor.Minute.Number != 30 || editor.Second.Number != 59)
            throw new Exception("Time fields did not wrap independently");
        Paste(editor.Hour, "08:15:44");
        Paste(editor.Minute, "09:98");
        if (!editor.Preview.Text.Contains("08:15:44")) throw new Exception("Incorrect pasted time");
        foreach (var trigger in Enum.GetValues<Trigger>())
        {
            editor.Repeat.SelectedIndex = (int)trigger;
            var calendar = trigger is Trigger.Weekly or Trigger.Once or Trigger.EveryNDays;
            if (editor.TimeFields.IsVisible != calendar || editor.Day.IsVisible != calendar ||
                editor.Weekly.IsVisible != (trigger == Trigger.Weekly) ||
                editor.Exceptions.IsVisible != calendar ||
                editor.Extra.IsVisible != (trigger is not (Trigger.Weekly or Trigger.Once)))
                throw new Exception("Wrong trigger controls for " + trigger);
        }
        editor.Repeat.SelectedIndex = (int)Trigger.Weekly;
        editor.Kind.SelectedIndex = (int)ActionKind.Shutdown;
        await Task.Delay(200);
        VisualChecks.Run(editor, "editor-review", output, suffix);
        foreach (Action edit in new Action[] { () => editor.Minute.Adjust(1), () => Press(days[0]),
            () => Press(editor, "Weekend"), () => Paste(editor.Hour, "21:13"), () => editor.Day.SelectedDate = DateTime.Today.AddDays(1) })
        {
            Press(editor.Consent);
            if (!editor.Save.IsEnabled) throw new Exception("Review did not enable save: " + editor.Error.Text);
            edit();
            if (editor.Save.IsEnabled || editor.Consent.IsChecked == true) throw new Exception("Consent survived an edit");
        }
        int prompts = 0;
        Dialogs.Answer = _ => ++prompts > 1;
        try
        {
            editor.Close();
            if (!editor.IsVisible) throw new Exception("Ignored keep editing");
            editor.Close();
            if (editor.IsVisible || prompts != 2) throw new Exception("Missing discard prompt");
            // ShowDialog is required for the real save path. No schedule is sent to the service.
            var save = Open(rule, true);
            _ = save.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
            {
                Paste(save.Hour, "7:05:09");
                Press(save, "Weekend");
                Press(save, "Save");
            });
            if (save.ShowDialog() != true || save.Saved != (rule with { Time = new(7, 5, 9), Days = 96 }) || prompts != 2)
                throw new Exception("Saved schedule did not preserve its fields");

            var once = Open(rule with { Trigger = Trigger.Once, Start = rule.Start.AddDays(1) });
            var newDate = rule.Start.AddDays(11);
            _ = once.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
            {
                var date = (DatePickerTextBox)once.Day.Template.FindName("PART_TextBox", once.Day);
                date.Focus();
                date.Text = newDate.ToString("d", CultureInfo.CurrentUICulture);
                // The Ctrl+S path runs before the picker has lost keyboard focus.
                once.Commit(once, new RoutedEventArgs());
                if (once.IsVisible) once.Close();
            });
            if (once.ShowDialog() != true || once.Saved?.Start != newDate)
                throw new Exception("Saving while typing a date used the previous date");
            var risky = Open(rule with { Action = ActionKind.Shutdown, Trigger = Trigger.Once, Start = newDate });
            risky.Show();
            Press(risky.Consent);
            Dialogs.Answer = _ => { risky.Day.SelectedDate = DateTime.Today.AddDays(-1); return true; };
            Press(risky, "Save");
            if (risky.Saved != null || risky.Save.IsEnabled || risky.Error.Text != I18n.T("미래의 시각을 선택하세요."))
                throw new Exception("Expired action survived confirmation");
            Dialogs.Answer = _ => true;
            risky.Close();
        }
        finally { Dialogs.Answer = null; }
        Console.WriteLine("PASS clock input, second precision, weekdays, all triggers, consent reset, discard and modal save");
        await CheckEditorDates();
    }

    /// <summary>
    /// Holiday and exception dates in the editor. One collapsed row by default, picked days and reversed ranges, pasted lists,
    /// a bounded offline TXT list, a preview that names skipped days, only-on dates, a preserved temporary skip, consent reset,
    /// small heights and the unsaved changes prompt. TXT files stay in a private temporary folder that is removed afterwards.
    /// </summary>
    static async Task CheckEditorDates()
    {
        var today = DateOnly.FromDateTime(DateTime.Today);
        static string Iso(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        static DateTime At(DateOnly d) => d.ToDateTime(TimeOnly.MinValue);
        static string Listed(params DateOnly[] days) => DateRules.TryParse(string.Join(",", days.Select(Iso)), out var canonical)
            ? canonical : throw new Exception("DateRules rejected " + string.Join(",", days.Select(Iso)));
        static Button Remove(Editor e, int chip) => (Button)((FrameworkElement)e.DateChips.Children[chip]).Tag;
        static string Label(DateOnly d) => Editor.DateLabel(d);
        var rule = new Schedule { Name = korean ? "로비 모니터 끄기" : "Lobby display off", Time = new(18, 30), Days = 127, Enabled = true, Revision = 1 };
        Editor Open(Schedule r) => new(r, new State { Paused = false }, true)
            { WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000, ShowActivated = false };
        string folder = Path.Combine(Path.GetTempPath(), "WinAutoTask-dates-" + Guid.NewGuid().ToString("N"));
        var opened = new List<Editor>();
        var editor = Open(rule);
        opened.Add(editor);
        editor.Show();
        await Task.Delay(200);
        try
        {
            // Discoverable but compact. Assistive technology sees a named group that expands and collapses.
            var section = UIElementAutomationPeer.CreatePeerForElement(editor.Exceptions);
            if (!editor.Exceptions.IsVisible || editor.Exceptions.IsExpanded || editor.ExceptionSummary.Text != I18n.T("없음") ||
                section.GetPattern(PatternInterface.ExpandCollapse) is not IExpandCollapseProvider expander || string.IsNullOrWhiteSpace(section.GetName()))
                throw new Exception("Holiday and exception dates must start as one labelled, collapsed row");
            // XmlLanguage keeps its tag in lower case. Compare the cultures it stands for.
            if (new[] { editor.Day, editor.AddFrom, editor.AddTo }.Any(p => p.Language.GetEquivalentCulture().Name != CultureInfo.CurrentUICulture.Name))
                throw new Exception("A date picker does not use the app language");
            expander.Expand();
            editor.UpdateLayout();
            foreach (var control in new FrameworkElement[] { editor.SkipMode, editor.OnlyMode, editor.AddFrom, editor.AddTo, editor.AddDates, editor.ImportList })
                if (!control.IsVisible || string.IsNullOrWhiteSpace(UIElementAutomationPeer.CreatePeerForElement(control).GetName()))
                    throw new Exception("Missing or unlabelled date control " + control.Name);
            if (editor.SkipMode.IsChecked != true || editor.OnlyHint.IsVisible || editor.ClearDates.IsVisible || editor.AddDates.IsEnabled)
                throw new Exception("A new exception list must start empty in skip mode");

            // A picked day is pending until added. Once added, the preview moves past it and names it.
            var fromBox = (DatePickerTextBox)editor.AddFrom.Template.FindName("PART_TextBox", editor.AddFrom);
            var first = Planner.Next(editor.Read(), DateTimeOffset.Now, TimeZoneInfo.Local).First();
            var skip = DateOnly.FromDateTime(first.Due.LocalDateTime);
            if (!editor.Preview.Text.Contains(Label(skip)) || editor.Skipped.IsVisible)
                throw new Exception("Unexpected preview before exceptions: " + editor.Preview.Text);
            editor.AddFrom.SelectedDate = At(skip);
            if (fromBox.Text != At(skip).ToString("d", CultureInfo.CurrentUICulture))
                throw new Exception("Date picker formats with another culture: " + fromBox.Text);
            if (editor.Save.IsEnabled || !editor.AddDates.IsEnabled || editor.Error.Text != I18n.T("고른 날짜를 추가하거나 입력란을 비우세요."))
                throw new Exception("A picked date that was not added can be saved");
            if (!editor.Preview.Text.Contains(Label(skip))) throw new Exception("The preview disappeared while a date was picked");
            Press(editor, "AddDates");
            var draft = editor.Read();
            if (!editor.Save.IsEnabled || draft.Dates != Listed(skip) || draft.OnlyDates || fromBox.Text.Length != 0 ||
                editor.ExceptionSummary.Text != I18n.T("하루 건너뜀") || editor.Preview.Text.Contains(Label(skip)) ||
                !editor.Skipped.IsVisible || !editor.Skipped.Text.Contains(Label(skip)) || !editor.ReviewSummary.Text.Contains(I18n.T("하루 건너뜀")))
                throw new Exception($"Preview ignores an excluded day: {editor.Preview.Text} | {editor.Skipped.Text} | {editor.Error.Text}");

            // A reversed range and a bridging day become one chip.
            editor.AddFrom.SelectedDate = At(skip.AddDays(4));
            editor.AddTo.SelectedDate = At(skip.AddDays(2));
            Press(editor, "AddDates");
            editor.AddFrom.SelectedDate = At(skip.AddDays(1));
            Press(editor, "AddDates");
            var week = Enumerable.Range(0, 5).Select(skip.AddDays).ToArray();
            if (editor.DateChips.Children.Count != 1 || editor.Read().Dates != Listed(week) || editor.ExceptionSummary.Text != I18n.T("{0}일 건너뜀", 5) ||
                AutomationProperties.GetName(Remove(editor, 0)) != I18n.T("{0} 삭제", Label(skip) + " ~ " + Label(skip.AddDays(4))))
                throw new Exception("Range entry or grouping failed");

            // A pasted list with a range is added at once and leaves the field empty.
            var later = skip.AddDays(30);
            fromBox.RaiseEvent(new DataObjectPastingEventArgs(new DataObject(DataFormats.UnicodeText,
                $"{Iso(later)}; {Iso(later.AddDays(2))}~{Iso(later.AddDays(3))}"), false, DataFormats.UnicodeText));
            if (editor.Read().Dates != Listed([.. week, later, later.AddDays(2), later.AddDays(3)]) || fromBox.Text.Length != 0 ||
                editor.DateChips.Children.Count != 3 || editor.DateStatus.Text != I18n.T("날짜 {0}개를 추가했습니다.", 3))
                throw new Exception("Pasted dates were not added: " + editor.DateStatus.Text);

            // An impossible typed date is reported and blocks saving until the field is cleared.
            fromBox.Text = $"{today.Year + 1}-02-30";
            fromBox.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(fromBox), 0, Key.Enter)
                { RoutedEvent = Keyboard.PreviewKeyDownEvent });
            if (editor.Save.IsEnabled || editor.DateStatus.Text != I18n.T("날짜를 확인하세요.") || editor.DateChips.Children.Count != 3)
                throw new Exception("An impossible date was accepted: " + editor.DateStatus.Text);
            fromBox.Text = "";
            if (!editor.Save.IsEnabled) throw new Exception("Clearing the date field did not enable save: " + editor.Error.Text);

            Remove(editor, 0).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            if (editor.DateChips.Children.Count != 2 || editor.Read().Dates != Listed(later, later.AddDays(2), later.AddDays(3)) || editor.Skipped.IsVisible)
                throw new Exception("Removing a range failed");

            // Date edits reset the confirmation of a risky action.
            editor.Kind.SelectedIndex = (int)ActionKind.Shutdown;
            Press(editor.Consent);
            if (!editor.Save.IsEnabled) throw new Exception("Review did not enable save: " + editor.Error.Text);
            editor.AddFrom.SelectedDate = At(later.AddDays(5));
            Press(editor, "AddDates");
            if (editor.Save.IsEnabled || editor.Consent.IsChecked == true) throw new Exception("Consent survived a new exception date");
            Press(editor.Consent);
            editor.OnlyMode.IsChecked = true;
            if (editor.Save.IsEnabled || editor.Consent.IsChecked == true) throw new Exception("Consent survived a date mode change");
            editor.SkipMode.IsChecked = true;
            editor.Kind.SelectedIndex = (int)ActionKind.MonitorOff;

            // Only-on dates intersect the repeat rule and need at least one date.
            Dialogs.Answer = _ => true;
            Press(editor, "ClearDates");
            if (editor.Read().Dates != "" || editor.ClearDates.IsVisible || editor.DateStatus.Text != I18n.T("목록을 비웠습니다."))
                throw new Exception("Clear all failed");
            editor.OnlyMode.IsChecked = true;
            if (editor.Save.IsEnabled || editor.Error.Text != I18n.T("실행할 날짜를 하나 이상 추가하세요.") || !editor.OnlyHint.IsVisible)
                throw new Exception("Only-on mode without dates can be saved");
            var only = today.AddDays(40);
            editor.AddFrom.SelectedDate = At(only);
            Press(editor, "AddDates");
            if (!editor.Save.IsEnabled || !editor.Read().OnlyDates || !editor.Preview.Text.Contains(Label(only)) ||
                editor.Skipped.IsVisible || editor.ExceptionSummary.Text != I18n.T("하루에만 실행"))
                throw new Exception("Only-on date preview failed: " + editor.Preview.Text);
            var weekday = editor.Days.Children.Cast<CheckBox>().ElementAt(((int)only.DayOfWeek + 6) % 7);
            Press(weekday);
            if (editor.Save.IsEnabled || editor.Error.Text != I18n.T("목록에서 반복 조건에 맞는 앞으로의 날짜가 없습니다."))
                throw new Exception("An only-on date outside the repeat rule was accepted: " + editor.Error.Text);
            Press(weekday);

            // Calendar rules are dropped from a non-calendar trigger and come back with the calendar trigger.
            editor.Repeat.SelectedIndex = (int)Trigger.Idle;
            var idle = editor.Read();
            if (idle.Dates != "" || idle.OnlyDates || idle.SkipUntil != null || editor.Exceptions.IsVisible)
                throw new Exception("Calendar rules survived a non-calendar trigger");
            editor.Repeat.SelectedIndex = (int)Trigger.Weekly;
            if (editor.Read().Dates != Listed(only) || !editor.Read().OnlyDates) throw new Exception("Switching back lost the dates");
            editor.SkipMode.IsChecked = true;
            Press(editor, "ClearDates");

            // Offline TXT holiday list with notes, names, other separators and a range.
            foreach (var broken in new[] { "2027-01-01~", "~2027-01-01", "2027-01-01 ~ 2027-01" })
                if (DateList.Read(broken, []).Error == null)
                    throw new Exception("A broken range became a single holiday");
            Directory.CreateDirectory(folder);
            int year = today.Year + 1;
            var holidays = new DateOnly[] { new(year, 1, 1), new(year, 2, 6), new(year, 2, 7), new(year, 2, 8), new(year, 3, 1) };
            string list = Path.Combine(folder, "holidays.txt");
            File.WriteAllText(list, $"# {year}\n{year}-01-01 New Year\r\n{year}.03.01\n\n{year}-02-06~{year}-02-08 Lunar New Year # long weekend\nnot a date\n",
                new UTF8Encoding(true));
            await editor.ImportDates(list);
            string oneIgnored = I18n.T("읽지 못한 줄 하나는 건너뛰었습니다.");
            if (editor.Read().Dates != Listed(holidays) || editor.DateStatus.Text != I18n.T("날짜 {0}개를 추가했습니다.", 5) + " " + oneIgnored)
                throw new Exception("Holiday list import failed: " + editor.DateStatus.Text);
            // An invalid line, an oversized file or a list over the limit changes nothing.
            string bad = Path.Combine(folder, "bad.txt"), big = Path.Combine(folder, "big.txt"), many = Path.Combine(folder, "many.txt");
            File.WriteAllText(bad, $"{year}-04-01\n{year}-02-30\n");
            File.WriteAllText(big, string.Concat(Enumerable.Repeat($"{year}-05-01\n", DateList.MaxBytes / 11 + 1)));
            File.WriteAllText(many, $"{year}-06-01~{year}-10-02\n");
            foreach (var (file, message) in new[]
            {
                (bad, I18n.T("{0}번째 줄", 2) + " · " + I18n.T("날짜를 확인하세요.")),
                (big, I18n.T("64 KiB 이하 TXT 파일만 가져올 수 있습니다.")),
                (many, I18n.T("{0}번째 줄", 1) + " · " + I18n.T("날짜는 최대 {0}일까지 지정할 수 있습니다.", DateList.MaxDates))
            })
            {
                await editor.ImportDates(file);
                if (editor.Read().Dates != Listed(holidays) || editor.DateStatus.Text != message)
                    throw new Exception($"Rejected list {Path.GetFileName(file)} changed the dates or was misreported: {editor.DateStatus.Text}");
            }
            string wide = Path.Combine(folder, "wide.txt");
            File.WriteAllText(wide, $"{year}-10-09 한글날\n", Encoding.Unicode);
            await editor.ImportDates(wide);
            holidays = [.. holidays, new(year, 10, 9)];
            if (editor.Read().Dates != Listed(holidays) || editor.DateStatus.Text != I18n.T("날짜 하나를 추가했습니다."))
                throw new Exception("UTF-16 holiday list failed: " + editor.DateStatus.Text);
            await Task.Delay(100);
            editor.UpdateLayout();
            Capture(editor, "editor-dates");
            editor.PickDatesFile = () => list;
            Press(editor, "ImportList");
            await Until(() => editor.ImportList.IsEnabled, 5000, "TXT import did not finish");
            if (editor.Read().Dates != Listed(holidays) || editor.DateStatus.Text != I18n.T("이미 목록에 있는 날짜입니다.") + " " + oneIgnored)
                throw new Exception("Importing the same list again changed the dates: " + editor.DateStatus.Text);

            await Task.Delay(100);
            CheckLanguage(editor, "editor dates");
            VisualChecks.Run(editor, "editor-dates", output, suffix);

            // 200% on a 1080p display. Every date control fits, the footer stays and the fields scroll.
            double width = editor.Width, height = editor.MaxHeight;
            try
            {
                editor.Width = 430;
                editor.MaxHeight = 380;
                editor.UpdateLayout();
                var root = (FrameworkElement)editor.Content;
                foreach (var item in new FrameworkElement[] { editor.Exceptions, editor.SkipMode, editor.OnlyMode, editor.AddFrom, editor.AddTo,
                    editor.AddDates, editor.ImportList, editor.ClearDates, Remove(editor, 0) })
                {
                    var pos = item.TranslatePoint(new Point(), root);
                    if (!item.IsVisible || item.ActualWidth < 24 || pos.X < 0 || pos.X + item.ActualWidth > root.ActualWidth + 1)
                        throw new Exception($"Clipped date control {item.Name} at {pos} with size {item.RenderSize} inside {root.RenderSize}");
                }
                if (editor.AddFrom.ActualWidth < 120 || editor.AddTo.ActualWidth < 120)
                    throw new Exception($"Date fields are too narrow ({editor.AddFrom.ActualWidth:F0}, {editor.AddTo.ActualWidth:F0})");
                var save = editor.Save.TranslatePoint(new Point(), root);
                if (editor.Fields.ScrollableHeight <= 0 || save.Y < 0 || save.Y + editor.Save.ActualHeight > root.ActualHeight + 1)
                    throw new Exception("Footer hidden or fields not scrollable at a small height");
                editor.Exceptions.IsExpanded = false;
                editor.Fields.ScrollToTop();
                editor.UpdateLayout();
                editor.Exceptions.IsExpanded = true;
                await Task.Delay(200);
                if (editor.Fields.VerticalOffset <= 0) throw new Exception("The opened section was not scrolled into view");
            }
            finally
            {
                editor.Width = width;
                editor.MaxHeight = height;
                editor.UpdateLayout();
            }

            // New dates and a picked but unadded date are unsaved edits. Closing the section drops the unadded date.
            int prompts = 0;
            Dialogs.Answer = _ => { prompts++; return false; };
            editor.Close();
            if (!editor.IsVisible || prompts != 1) throw new Exception("Closing with new exception dates did not warn");
            var pending = Open(rule);
            opened.Add(pending);
            pending.Show();
            pending.Exceptions.IsExpanded = true;
            pending.UpdateLayout();
            pending.AddTo.SelectedDate = At(today.AddDays(3));
            pending.Close();
            if (!pending.IsVisible || prompts != 2) throw new Exception("Closing with a picked date did not warn");
            pending.Exceptions.IsExpanded = false;
            pending.Close();
            if (pending.IsVisible || prompts != 2) throw new Exception("A dropped date still blocked closing");

            // A saved list that cannot be read is reported in the open section and never saved again as is.
            var damaged = Open(rule with { Dates = $"{year}-13-01" });
            opened.Add(damaged);
            damaged.Show();
            damaged.UpdateLayout();
            if (!damaged.Exceptions.IsExpanded || !damaged.DateStatus.IsVisible || damaged.Read().Dates != "")
                throw new Exception("A damaged saved list was not reported");
            damaged.Close();
            if (damaged.IsVisible || prompts != 2) throw new Exception("An unchanged damaged list asked to discard");

            // A temporary skip is shown, kept through time edits and dropped only with a non-calendar trigger.
            Dialogs.Answer = _ => true;
            var held = rule with { Dates = Listed(today.AddDays(60)), SkipUntil = first.Due };
            var check = Open(held);
            opened.Add(check);
            check.Show();
            check.UpdateLayout();
            if (!check.Skipped.IsVisible || !check.Skipped.Text.Contains(Label(skip)))
                throw new Exception("A temporary skip is missing from the preview: " + check.Skipped.Text);
            check.Repeat.SelectedIndex = (int)Trigger.Idle;
            if (check.Read().SkipUntil != null || check.Read().Dates != "") throw new Exception("A temporary skip survived a non-calendar trigger");
            check.Repeat.SelectedIndex = (int)Trigger.Weekly;
            if (check.Read() != held) throw new Exception("Switching back changed the schedule");
            check.Close();
            var hold = Open(held);
            _ = hold.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
            {
                hold.Minute.Adjust(1);
                Press(hold, "Save");
            });
            if (hold.ShowDialog() != true || hold.Saved != (held with { Time = new(18, 31) }))
                throw new Exception("Editing the time lost the exception dates or the temporary skip");
        }
        finally
        {
            Dialogs.Answer = _ => true;
            foreach (var window in opened.Where(w => w.IsVisible)) window.Close();
            Dialogs.Answer = null;
            if (Directory.Exists(folder)) Directory.Delete(folder, true);
        }
        Console.WriteLine("PASS holiday and exception dates: compact section, picked days and ranges, paste, bounded TXT import, preview, only-on dates, temporary skip, consent, small height and discard");
    }
}
