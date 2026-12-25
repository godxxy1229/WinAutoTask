using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using WinAutoTask.Core;
using WinAutoTask.Desktop;
using WinAutoTask.Windows;

namespace WinAutoTask.UiChecks;

partial class Program
{
    /// <summary>
    /// The 30-second practice from the first-schedule card and again from Settings. Call it while the isolated demo is still
    /// empty and Home is open. The demo engine must hold exactly the same data and history afterwards.
    /// </summary>
    static async Task CheckPractice(MainWindow w)
    {
        async Task<string> Stored()
        {
            var view = (await Transport.Call(new(Operation.Read), true)).View!;
            return Json.Write(view.Data) + Json.Write(view.History);
        }
        var nav = (StackPanel)w.FindName("NavBar");
        string before = await Stored();
        int opened = 0;
        Dialogs.Present = dialog =>
        {
            var view = dialog.Input as PracticeView ?? throw new Exception("Practice opened another dialog");
            if (view.State != new Practice()) throw new Exception("Practice kept the state of the last visit");
            dialog.WindowStartupLocation = WindowStartupLocation.Manual;
            dialog.Left = -20000; dialog.Top = -20000; dialog.ShowActivated = false;
            dialog.Show();
            try
            {
                if (opened++ == 0) InspectPractice(dialog, view);
                else view.Show(new(true, false, true, true));
            }
            finally { dialog.Close(); }
            return true;
        };
        try
        {
            Press(w, "PracticeStart");
            ((RadioButton)nav.Children[3]).IsChecked = true;
            await Task.Delay(250);
            CheckLanguage(w, "settings help");
            Press(w, "PracticeHelp");
            Press(w, "PracticeHelp");
        }
        finally
        {
            Dialogs.Present = null;
            ((RadioButton)nav.Children[0]).IsChecked = true;
        }
        await Task.Delay(250);
        if (opened != 3) throw new Exception("Practice did not open from both places: " + opened);
        if (await Stored() != before) throw new Exception("Practice changed the demo engine");
        Console.WriteLine("PASS practice" + suffix + ": lesson, replay, 16 states, themes and 192 dpi, nothing stored");
    }

    static void InspectPractice(FluentDialog dialog, PracticeView view)
    {
        static void Click(Button b) => b.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, b));
        // Screen readers toggle through the peer, which raises no Click.
        static void Toggle(CheckBox box) => ((IToggleProvider)new CheckBoxAutomationPeer(box)).Toggle();
        void Expect(Practice state, PracticeOutcome outcome, string step)
        {
            if (view.State != state || view.State.Outcome != outcome) throw new Exception($"Practice {step}: {view.State}");
        }
        dialog.UpdateLayout();
        // The first step gets the focus once the content is on screen.
        dialog.Dispatcher.Invoke(() => { }, DispatcherPriority.Input);
        if (FocusManager.GetFocusedElement(dialog) != view.ResumeButton) throw new Exception("Practice does not start on its first step");
        Control[] stops = [view.EnabledSwitch, view.ResumeButton, view.LockSwitch, view.RunButton, dialog.PrimaryButton];
        foreach (var stop in stops)
            if (!stop.IsVisible || !stop.IsEnabled || !stop.Focusable || !stop.IsTabStop ||
                string.IsNullOrWhiteSpace(UIElementAutomationPeer.CreatePeerForElement(stop).GetName()))
                throw new Exception("Practice control without keyboard access or a name: " + stop.Name);
        if (!dialog.PrimaryButton.IsCancel) throw new Exception("Escape does not close the practice");

        // The lesson: paused, resumed, result, locked, off, start again.
        Expect(new(), PracticeOutcome.Paused, "start");
        CheckLanguage(dialog, "practice");
        Capture(dialog, "practice");
        Click(view.ResumeButton);
        Expect(new(true, false), PracticeOutcome.Requested, "resumed");
        Click(view.RunButton);
        Expect(new(true, false, false, true), PracticeOutcome.Requested, "result");
        if (view.OutcomeText.Text != I18n.T("연습 완료") || view.WhyText.Text != I18n.T("실제 모니터에는 명령을 보내지 않았습니다.") ||
            view.RecordText.Text != I18n.T("기록 예시") + " · " + I18n.T("화면 상태 미확인") ||
            AutomationProperties.GetName(view.OutcomeText) != view.OutcomeText.Text + " " + view.WhyText.Text)
            throw new Exception("The result and its accessible name must make clear that no display command was sent");
        CheckLanguage(dialog, "practice result");
        Capture(dialog, "practice-result");
        Toggle(view.LockSwitch);
        Expect(new(true, false, true), PracticeOutcome.Locked, "locked");
        Toggle(view.EnabledSwitch);
        Expect(new(false, false, true), PracticeOutcome.Off, "off");
        Click(view.RunButton);
        Expect(new(false, false, true, true), PracticeOutcome.Off, "off result");
        Click(view.RunButton);
        Expect(new(), PracticeOutcome.Paused, "start again");
        if (view.EnabledSwitch.IsChecked != true || view.LockSwitch.IsChecked != false) throw new Exception("Practice switches kept their old state");

        var app = (App)Application.Current;
        var root = (FrameworkElement)dialog.Content;
        double width = dialog.Width, height = dialog.Height;
#pragma warning disable WPF0001 // Test-only dynamic Windows Fluent theme selection.
        var saved = dialog.ThemeMode;
        try
        {
            CheckStates("light");
            foreach (var mode in new[] { "dark", "contrast", "200pct" })
            {
                bool compact = mode == "200pct";
                dialog.ThemeMode = mode == "dark" ? ThemeMode.Dark : ThemeMode.Light;
                app.ApplyPalette(mode == "dark", mode == "contrast");
                dialog.Width = compact ? 380 : width;
                dialog.Height = compact ? 500 : height;
                CheckStates(mode);
                view.Show(new(true, false, false, true));
                var png = new PngBitmapEncoder();
                png.Frames.Add(BitmapFrame.Create(VisualChecks.Render(dialog, compact ? 2 : 1)));
                using var file = File.Create(Path.Combine(output, $"practice-{mode}{suffix}.png"));
                png.Save(file);
            }
        }
        finally
        {
            dialog.ThemeMode = saved;
            app.ApplyPalette(false, false);
            dialog.Width = width; dialog.Height = height;
        }
#pragma warning restore WPF0001

        void CheckStates(string mode)
        {
            double? steady = null;
            for (int i = 0; i < 16; i++)
            {
                view.Show(new((i & 1) == 0, (i & 2) == 0, (i & 4) != 0, (i & 8) != 0));
                dialog.UpdateLayout();
                string at = $"practice {mode} {view.State}";
                if (view.State.Ran && !AutomationProperties.GetName(view.OutcomeText).Contains(
                        view.State.Outcome == PracticeOutcome.Requested ? I18n.T("실제 모니터에는 명령을 보내지 않았습니다.") : I18n.T("모의 실행 결과")))
                    throw new Exception(at + ": practice outcome lacks a simulation cue");
                if (!korean && Shown(dialog).FirstOrDefault(Hangul) is { } bad) throw new Exception(at + ": untranslated text: " + bad);
                int accents = stops.OfType<Button>().Count(b => b.Background == b.TryFindResource("Blue"));
                if (accents > 1) throw new Exception(at + ": more than one accent button");
                foreach (FrameworkElement item in stops.Concat<FrameworkElement>([view.OutcomeText, view.WhyText, view.HintText]))
                {
                    var pos = item.TranslatePoint(new Point(), root);
                    if (item.ActualWidth < 32 || pos.X < 0 || pos.X + item.ActualWidth > root.ActualWidth + 1)
                        throw new Exception($"{at}: {item.Name} is clipped at {pos} with size {item.RenderSize}");
                }
                var end = dialog.PrimaryButton.TranslatePoint(new Point(0, dialog.PrimaryButton.ActualHeight), root);
                if (end.Y > root.ActualHeight + 1) throw new Exception(at + ": close button is outside the window");
                // The wide layout keeps its height, so the controls stay under the pointer.
                if (mode == "200pct") continue;
                if (Math.Abs((steady ??= view.ActualHeight) - view.ActualHeight) > 1) throw new Exception($"{at}: height changed from {steady} to {view.ActualHeight}");
            }
        }
    }
}
