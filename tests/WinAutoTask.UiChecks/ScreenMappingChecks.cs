using WinAutoTask.Core;
using WinAutoTask.Desktop;
using Screens = WinAutoTask.Windows.Screens;
using static WinAutoTask.Core.I18n;

namespace WinAutoTask.UiChecks;

partial class Program
{
    /// <summary>A file from another PC names a screen that is not here. Synthetic screens only, nothing is read or controlled.</summary>
    static void CheckScreenMapping(State state)
    {
        const string here = "0123456789ABCDEF", elsewhere = "FEDCBA9876543210";
        var off = new Schedule { Name = korean ? "안내 화면 끄기" : "Lobby display off", Enabled = true,
            Action = ActionKind.MonitorOff, Time = new(21, 0), Display = elsewhere };
        var plan = ScheduleChanges.FromJson(Json.Write(new Configuration(1, state.Settings, [off])));
        var review = Offscreen(new ImportReview(state with { Rules = [], VerifiedDisplays = [] }, plan, true, "screens.json", true, "",
            [new Screens.ScreenChoice(here, "LOBBY 24", 1920, 1080, 0, 0, true)]));
        review.Show();
        try
        {
            review.UpdateLayout();
            if (review.ScreenBoxes.Count != 1 || review.Rows.Length != 1 || review.Rows[0].Status != ImportDisposition.Enabled ||
                review.Rows[0].Tone != "Alert" || !review.Rows[0].StatusText.Contains(T("실행 보류")) ||
                !review.Rows[0].Reason.Contains(T("이 PC에 없는 화면")))
                throw new Exception("A screen of another PC must be shown as held even though the schedule is on");
            CheckLanguage(review, "import-screens");
            Capture(review, "import-screens");
            var box = review.ScreenBoxes[0];
            box.SelectedIndex = 1;
            var wheel = new System.Windows.Input.MouseWheelEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0, 120)
                { RoutedEvent = System.Windows.Input.Mouse.PreviewMouseWheelEvent };
            box.RaiseEvent(wheel);
            if (!wheel.Handled || box.SelectedIndex != 1) throw new Exception("Scrolling changed the target screen");
            if (review.Current?.Added.Single().Display != here || !review.Rows[0].Reason.Contains(T("이 PC에서 승인 전")) || !review.Apply.IsEnabled)
                throw new Exception("Mapping to a local screen must change the target and still ask for an approval");
            box.SelectedIndex = 0;
            if (review.Current?.Added.Single().Display != elsewhere) throw new Exception("Removing the mapping must restore the file's target");
            Console.WriteLine("PASS held screens and mapping of imported schedules");
        }
        finally { review.Close(); }
    }
}
