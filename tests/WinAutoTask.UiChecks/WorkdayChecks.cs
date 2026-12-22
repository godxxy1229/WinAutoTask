using System.Windows;
using System.Windows.Controls;
using WinAutoTask.Core;
using WinAutoTask.Desktop;
using static WinAutoTask.Core.I18n;

namespace WinAutoTask.UiChecks;

partial class Program
{
    static void InspectWorkday(FluentDialog dialog, string name, Func<bool> valid)
    {
        dialog.WindowStartupLocation = WindowStartupLocation.Manual;
        dialog.Left = -20000; dialog.Top = -20000; dialog.ShowActivated = false;
        dialog.Show();
        try
        {
            dialog.UpdateLayout();
            if (!valid() || !dialog.PrimaryButton.IsEnabled) throw new Exception("Incorrect preview in " + name);
            CheckLanguage(dialog, name);
            Capture(dialog, name);
            VisualChecks.Run(dialog, name, output, suffix);
        }
        finally { dialog.Close(); }
    }

    static void CheckDelayPreview(MainWindow w, Snapshot sandbox)
    {
        var day = new DateTime(2028, 1, 10, 20, 30, 0, DateTimeKind.Local);
        Schedule Off(int minute) => new() { Start = DateOnly.FromDateTime(day), Time = new(21, minute), Enabled = true,
            Action = ActionKind.MonitorOff, Name = korean ? "안내 화면" : "Lobby display" };
        var view = sandbox with { Now = day, Data = sandbox.Data with { Paused = false, Until = null, Rules = [Off(0), Off(25)] } };
        var picker = new DelayPicker(view);
        var dialog = Dialogs.Create(w, T("모니터 끄기 미루기"), T("선택한 시각까지 모니터 끄기만 건너뜁니다."),
            T("적용"), T("취소"), DialogTone.Question, picker, 480);
        InspectWorkday(dialog, "delay", () => picker.Ready && picker.Through?.LocalDateTime == day.Date.AddHours(22));

        var until = new DateTimeOffset(day.Date.AddHours(22));
        Schedule Held(int minute, bool home) => Off(minute) with { Revision = 2, SkipUntil = until, Delay = home ? new DelayMark(until, 2) : null };
        DelayPicker Cancel(params Schedule[] rules)
        {
            var result = new DelayPicker(view with { Data = view.Data with { Rules = rules } });
            result.Children.OfType<RadioButton>().Last().IsChecked = true;
            return result;
        }
        FluentDialog Show(DelayPicker content) => Dialogs.Create(w, T("모니터 끄기 미루기"), T("선택한 시각까지 모니터 끄기만 건너뜁니다."),
            T("적용"), T("취소"), DialogTone.Question, content, 480);
        // A running delay next to a separate skip. The cancel covers the delay only.
        var own = Cancel(Held(0, false), Held(25, true));
        InspectWorkday(Show(own), "delay-cancel", () => own.Ready && own.Cancelling && own.Picks.Count == 0);
        // Skips without an origin. Nothing is chosen in advance.
        var unknown = Cancel(Held(0, false), Held(25, false));
        if (unknown.Ready || unknown.Picks.Count != 2 || unknown.Picked.Length != 0) throw new Exception("Skips of unknown origin must be chosen one by one");
        unknown.Picks[1].IsChecked = true;
        InspectWorkday(Show(unknown), "delay-choose", () => unknown.Ready && unknown.Picked.Length == 1);
    }

    static async Task CheckDayOffs(MainWindow w, Guid first, Guid second)
    {
        RuleRow Row(Guid id) => w.List.Items.OfType<RuleRow>().Single(r => r.Rule.Id == id);
        w.List.SelectedItems.Clear();
        w.List.SelectedItems.Add(Row(first));
        w.List.SelectedItems.Add(Row(second));
        bool inspected = false;
        try
        {
            Dialogs.Present = dialog =>
            {
                InspectWorkday(dialog, "day-off", () => dialog.Input is DayOffPicker { Plan.Applied: 2 });
                inspected = true;
                return true;
            };
            Press(w, "DayOffButton");
            await Until(() => inspected && Visible(w, "UndoButton") && !string.IsNullOrEmpty(Row(first).Rule.Dates) &&
                !string.IsNullOrEmpty(Row(second).Rule.Dates), 7000, "Bulk days off not saved");
            Dialogs.Present = null;
            Dialogs.Answer = _ => true;
            Press(w, "UndoButton");
            await Until(() => string.IsNullOrEmpty(Row(first).Rule.Dates) && string.IsNullOrEmpty(Row(second).Rule.Dates) &&
                !Visible(w, "UndoButton"), 7000, "Bulk days off not undone");
        }
        finally { Dialogs.Present = null; Dialogs.Answer = null; }
    }
}
