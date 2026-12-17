using System.Windows;
using System.Globalization;
using System.Windows.Automation;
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
    }
}
