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
        CheckRapidImport(here, elsewhere);
    }

    // Exercise the real modal Apply recheck without opening a file or sending anything.
    static void CheckRapidImport(string here, string elsewhere)
    {
        var rules = Enumerable.Range(0, 64).Select(i => new Schedule
        {
            Name = $"Lobby {i}", Time = TimeOnly.MinValue.AddMinutes(i),
            Action = ActionKind.MonitorOn, Enabled = true, Display = elsewhere
        }).ToArray();
        var file = new Configuration(1, new(StartWait: 12), rules);
        var local = new State { Rules = [new Schedule { Name = "Current", Action = ActionKind.MonitorOff }] };
        var review = Offscreen(new ImportReview(local, ScheduleChanges.FromJson(Json.Write(file)), true, "rapid.json", true, "",
            [new Screens.ScreenChoice(here, "Lobby", 1920, 1080, 0, 0, true)]));
        Exception? failure = null;
        ImportPreview? reviewed = null;
        review.ContentRendered += async (_, _) =>
        {
            try
            {
                review.Choose(ImportMode.Preserve, false, true);
                await Until(() => review.Current != null, 8000, "Replacement preview did not finish");
                review.ConfirmReplace.IsChecked = true;
                Press(review, "Apply");
                // Change options before the queued Apply recheck runs. Even returning to
                // the same options must not restore the previous confirmation.
                review.Choose(ImportMode.Disabled, true, false);
                review.Choose(ImportMode.Preserve, false, true);
                if (review.Apply.IsEnabled || review.Current != null || review.ConfirmReplace.IsChecked == true)
                    throw new Exception("Stale Apply or confirmation during calculation");
                await Until(() => review.Current != null, 8000, "Latest replacement did not finish");
                if (review.Apply.IsEnabled || review.Result != null) throw new Exception("A superseded Apply survived");
                review.Choose(ImportMode.EnableEligible, false, true);
                review.ScreenBoxes[0].SelectedIndex = 1;
                review.Choose(ImportMode.Disabled, true, false);
                await Until(() => review.Current != null, 8000, "Latest append did not finish");
                reviewed = review.Current;
                if (reviewed is not { Error: null, Replacement: null, Added.Length: 64 } || !review.ApplySettings ||
                    reviewed.Added.Any(r => r.Display != here || r.Enabled) || review.Rows.Any(r => r.Status != ImportDisposition.Disabled))
                    throw new Exception("Displayed another mode, setting or screen");
                CheckLanguage(review, "rapid import");
                Press(review, "Apply");
                await Until(() => review.Result != null, 8000, "Final Apply did not finish");
            }
            catch (Exception ex) { failure = ex; if (review.IsVisible) review.Close(); }
        };
        bool? accepted = review.ShowDialog();
        if (failure != null) throw new InvalidOperationException("Checking rapid imports", failure);
        if (accepted != true || reviewed == null || review.Result != reviewed)
            throw new Exception("Did not apply the exact reviewed schedules");
        Console.WriteLine("PASS latest import mode, mapping, consent and Apply recheck");
    }
}
