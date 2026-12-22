using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using WinAutoTask.Core;
using WinAutoTask.Desktop;
using static WinAutoTask.Core.I18n;

namespace WinAutoTask.UiChecks;

partial class Program
{
    /// <summary>A skip that ends a year too late names the run count, the year, the next run and a warning. Rendered on a synthetic snapshot.</summary>
    static void CheckLongSkip(MainWindow w, Snapshot sandbox)
    {
        var now = new DateTimeOffset(new DateTime(2027, 1, 4, 8, 59, 59, DateTimeKind.Local));
        var daily = new Schedule { Start = DateOnly.FromDateTime(now.LocalDateTime), Time = new(9, 0), Enabled = true,
            Action = ActionKind.MonitorOff, Name = korean ? "안내 화면" : "Lobby display" };
        Snapshot View(params Schedule[] rules) => sandbox with { Now = now, Edits = null, Data = sandbox.Data with { Paused = false, Until = null, Rules = rules } };
        string Caption(Button? button) => ((TextBlock)button!.Content).Text;

        var picker = new SkipPicker(View(daily), daily, true);
        var dialog = picker.Dialog(w);
        if (picker.Preview is not { Runs: 1, Long: false } || picker.Warning != "" || !picker.Text.Contains(T("건너뛸 실행 {0:N0}회", 1)) ||
            Caption(dialog.PrimaryButton) != T("적용") || Caption(dialog.CancelButton) != T("돌아가기"))
            throw new Exception("Single skip preview: " + picker.Text);
        picker.Children.OfType<ComboBox>().Single().SelectedIndex = 2;
        var end = picker.Children.OfType<WrapPanel>().Single();
        var date = end.Children.OfType<DatePicker>().Single();
        var clock = end.Children.OfType<StackPanel>().Single().Children.OfType<ClockField>().ToArray();
        clock[0].Set(9); clock[1].Set(59);
        date.SelectedDate = new(2028, 1, 4);
        if (picker.Preview is not { Runs: 366, Long: true } view || view.Next?.Due.LocalDateTime != new DateTime(2028, 1, 5, 9, 0, 0) ||
            !picker.Text.Contains("2028-01-05") || !picker.Text.Contains(T("외 {0}건", 362)) || picker.Warning.Length == 0 ||
            AutomationProperties.GetHelpText(dialog.PrimaryButton) != picker.Warning)
            throw new Exception("Long skip preview: " + picker.Warning + " / " + picker.Text);
        InspectWorkday(dialog, "skip-long", () => picker.Children.OfType<TextBlock>().Any(t => t.IsVisible && t.Text == picker.Warning));
        if (date.DisplayDateEnd?.Year != 2099) throw new Exception("Missing calendar upper bound");
        date.DisplayDateEnd = null; // also exercise the independent guard for invalid text
        date.SelectedDate = new(2100, 1, 1);
        if (picker.Plan != null || picker.Warning != "") throw new Exception("An end after 2099 was accepted");

        // Cancelling a skip names the action. The other button only goes back.
        var until = new DateTimeOffset(new DateTime(2028, 1, 4, 9, 59, 0, DateTimeKind.Local));
        var held = daily with { SkipUntil = until };
        var clearing = new SkipPicker(View(held), held, true);
        dialog = clearing.Dialog(w);
        if (!clearing.Clearing || !dialog.PrimaryButton.IsEnabled || Caption(dialog.PrimaryButton) != T("건너뛰기 취소") ||
            AutomationProperties.GetName(dialog.PrimaryButton) != T("건너뛰기 취소") || Caption(dialog.CancelButton) != T("돌아가기"))
            throw new Exception("Cancel skip buttons are ambiguous");

        // Cards and the table name another year and stay short within this one.
        var row = new Dashboard(View(held)).Filter("", 0, false).Single();
        if (!row.Detail.Contains("2028-01-04 09:59") || !row.CardDetail.Contains("2028-01-05") || row.Next != "2028-01-05 09:00:00")
            throw new Exception($"Dates in another year: {row.Detail} / {row.CardDetail} / {row.Next}");
        row = new Dashboard(View(daily)).Filter("", 0, false).Single();
        if (row.Next.Contains("2027") || row.CardDetail.Contains("2027")) throw new Exception("The current year is repeated: " + row.Next);
        Console.WriteLine("PASS long skip count, year, next run and warning, named cancel action and dates in another year");
    }

    /// <summary>
    /// An undo leaves together with its message. Needs the table with at least two quick
    /// schedules on, and leaves them on.
    /// </summary>
    static async Task CheckUndoExpiry(MainWindow w)
    {
        int limit = w.UndoMilliseconds;
        var answer = Dialogs.Answer;
        bool All(bool on) => w.List.Items.OfType<RuleRow>().All(r => r.Rule.Enabled == on);
        try
        {
            Dialogs.Answer = _ => true;
            w.UndoMilliseconds = 1500;
            Press(w, "BulkOff");
            await Until(() => All(false) && Visible(w, "UndoButton") && Visible(w, "NoteBar"), 6000, "Undo not offered");
            await Until(() => !Visible(w, "UndoButton"), 6000, "Undo did not expire");
            if (Visible(w, "NoteBar") || w.ChangeNote.Text != "") throw new Exception("An expired undo left its message");
            if (w.BulkOff.IsEnabled) throw new Exception("Bulk off is available with every schedule off");
            w.UndoMilliseconds = limit;
            Press(w, "BulkOn");
            await Until(() => All(true) && Visible(w, "UndoButton"), 6000, "Schedules not turned back on");
            Console.WriteLine("PASS undo expires with its message and leaves the current state intact");
        }
        finally { w.UndoMilliseconds = limit; Dialogs.Answer = answer; }
    }
}
