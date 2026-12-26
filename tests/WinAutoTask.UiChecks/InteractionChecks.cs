using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Interop;
using System.Windows.Input;
using Trigger = WinAutoTask.Core.Trigger;
using WinAutoTask.Core;
using WinAutoTask.Desktop;
using static WinAutoTask.Core.I18n;

namespace WinAutoTask.UiChecks;

partial class Program
{
    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    static extern nint SendMessage(nint hwnd, uint message, nint flags, nint position);

    [DllImport("user32.dll")]
    static extern nint WindowFromPoint(System.Drawing.Point point);

    // Exercise WPF hit-testing and tunnelling on this test's own off-screen HWND only.
    // No cursor movement, focus activation, global input or interaction with another application.
    static async Task Pointer(MainWindow w, CheckBox box, bool dragAway = false)
    {
        if (Application.Current is not App { OffscreenCheck: true } || w.Left > -1000 || w.Top > -1000 ||
            Window.GetWindow(box) != w || box is not ScheduleSwitch || !box.IsEnabled || !box.IsVisible)
            throw new InvalidOperationException("Expected an off-screen schedule switch");
        var source = (HwndSource)PresentationSource.FromVisual(w);
        nint At(double x)
        {
            var p = source.CompositionTarget.TransformToDevice.Transform(box.TranslatePoint(new Point(x, box.ActualHeight / 2), w));
            return ((int)p.Y << 16) | ((int)p.X & 0xffff);
        }
        // Wait for the actual target under the requested point. Layout can settle
        // after a scheduled page transition or a service refresh. Never retry a click.
        double x = dragAway ? 7 : 32;
        bool Ready()
        {
            w.UpdateLayout();
            var center = box.TranslatePoint(new Point(x, box.ActualHeight / 2), w);
            return w.InputHitTest(center) is DependencyObject hit && (hit == box || box.IsAncestorOf(hit));
        }
        await Until(Ready, 3000, "Switch is obscured or outside the viewport");
        // CaptureMode.SubTree also checks the native top-level window at this
        // point. Parallel off-screen runners can occupy the same coordinates.
        bool IsOurWindow()
        {
            var p = box.PointToScreen(new Point(x, box.ActualHeight / 2));
            return WindowFromPoint(new((int)p.X, (int)p.Y)) == source.Handle;
        }
        if (!IsOurWindow())
        {
            int slot = (Environment.ProcessId / 4) % 16;
            for (int n = 0; n < 16 && !IsOurWindow(); n++, slot = (slot + 1) % 16)
            {
                w.Left = Math.Min(SystemParameters.VirtualScreenLeft, 0) - 2800 - slot % 4 * 1500;
                w.Top = Math.Min(SystemParameters.VirtualScreenTop, 0) - 2500 - slot / 4 * 1200;
                await w.Dispatcher.InvokeAsync(w.UpdateLayout, System.Windows.Threading.DispatcherPriority.ContextIdle);
            }
            if (!IsOurWindow() || !Ready()) throw new Exception("Could not isolate the test window for the switch");
            Console.WriteLine("PASS relocated overlapping off-screen window before input");
        }
        // SendMessage can reuse the timestamp of the last queued message. Use two
        // distinct points so these separate gestures aren't mistaken for a double-click.
        var inside = At(x);
        var up = dragAway ? At(box.ActualWidth + 15) : inside;
        // Allow WPF to hit-test inside an inactive HWND outside the desktop.
        if (!Mouse.Capture(w, CaptureMode.SubTree)) throw new Exception("Could not capture offscreen input");
        try
        {
            SendMessage(source.Handle, 0x200, 0, At(x + 1));
            SendMessage(source.Handle, 0x200, 0, inside);
            var position = Mouse.GetPosition(box);
            var hit = Mouse.DirectlyOver?.GetType().Name;
            SendMessage(source.Handle, 0x201, 1, inside);
            bool captured = box.IsMouseCaptured;
            if (dragAway) SendMessage(source.Handle, 0x200, 1, up);
            SendMessage(source.Handle, 0x202, 0, up);
            if (!captured || box.IsMouseCaptured)
                throw new Exception($"Switch capture failed: drag={dragAway}, position={position}, target={hit}, captured={captured}");
        }
        finally { Mouse.Capture(null); }
    }

    static void AccessibleToggle(CheckBox box)
    {
        var peer = UIElementAutomationPeer.CreatePeerForElement(box)!;
        if (peer.GetPattern(PatternInterface.Toggle) is not IToggleProvider toggle || string.IsNullOrWhiteSpace(peer.GetName()))
            throw new Exception("Switch has no accessible toggle or label");
        toggle.Toggle();
    }

    static FrameworkElement CardFor(ItemsControl cards, Guid id)
    {
        cards.UpdateLayout();
        var row = cards.Items.OfType<RuleRow>().Single(r => r.Rule.Id == id);
        return (FrameworkElement)cards.ItemContainerGenerator.ContainerFromItem(row);
    }

    static void CheckCardLayout(MainWindow w)
    {
        var cards = (ItemsControl)w.FindName("RuleCards");
        var width = w.Width;
        foreach (int test in new[] { 560, 1040, 1400 })
        {
            w.Width = test;
            w.UpdateLayout();
            int cols = Math.Clamp((int)(cards.ActualWidth / 348), 1, 4);
            var first = (FrameworkElement)cards.ItemContainerGenerator.ContainerFromIndex(0);
            var next = (FrameworkElement)cards.ItemContainerGenerator.ContainerFromIndex(cols);
            if (Math.Abs(first.ActualWidth * cols - cards.ActualWidth) > cols ||
                next.TranslatePoint(new Point(), cards).Y < first.ActualHeight - 1)
                throw new Exception("Cards failed to reflow at window width " + test);
            var face = Child<Button>(first)!;
            var toggle = Child<ScheduleSwitch>(first)!;
            var p = toggle.TranslatePoint(new Point(), face);
            if (p.X < 0 || p.X + toggle.ActualWidth > face.ActualWidth || p.Y < 0 || p.Y + toggle.ActualHeight > face.ActualHeight)
                throw new Exception("Switch is outside its card at width " + test);
            if (test == 560) Capture(w, "cards-narrow");
        }
        w.Width = width;
        w.UpdateLayout();
        var more = (ToggleButton)w.FindName("MoreActions");
        more.IsChecked = true;
        w.UpdateLayout();
        foreach (var name in new[] { "BulkOn", "BulkOff", "ListImport", "ListExport" })
            if (!Visible(w, name)) throw new Exception("Missing card toolbar action: " + name);
        more.IsChecked = false;
        var search = (ToggleButton)w.FindName("SearchOptions");
        search.IsChecked = true;
        ((TextBox)w.FindName("Search")).Text = "no such schedule";
        if (!Visible(w, "CardEmpty") || cards.Items.Count != 0) throw new Exception("Card search failed");
        search.IsChecked = false;
        if (Visible(w, "Filters") || cards.Items.Count != 6) throw new Exception("Filter stayed active while hidden");
        Console.WriteLine("PASS compact cards, reflow, toolbar and search reset");
    }

    static void CheckOrder(Snapshot snapshot)
    {
        Schedule Rule(string name, Trigger type, int value) => new()
        {
            Name = name, Trigger = type, Minutes = value, Time = new(value, 0), Enabled = false
        };
        var rules = new[]
        {
            Rule("key", Trigger.Hotkey, 1), Rule("late", Trigger.Once, 22),
            Rule("idle", Trigger.Idle, 1), Rule("boot2", Trigger.AfterBoot, 20),
            Rule("first", Trigger.Weekly, 8), Rule("second", Trigger.EveryNDays, 8), Rule("boot1", Trigger.AfterBoot, 10)
        };
        var model = new Dashboard(snapshot with { Data = snapshot.Data with { Rules = rules },
            Issues = [T("Windows 예약 대조 중"), "test failure"] });
        if (model.Filter("", 0, false).Select(x => x.Rule.Name).ToArray() is not ["first", "second", "late", "boot1", "boot2", "idle", "key"])
            throw new Exception("Configured time, stable ties or condition order changed");
        if (!model.CheckingWindows || !model.Warnings.Contains("test failure") || model.Warnings.Contains(T("Windows 예약 대조 중")))
            throw new Exception("Windows task checks must not hide failures or show a progress banner");
        var day = new RuleRow(rules[4] with { Days = 21 }, null, "");
        if (day.WeekDays.Select(x => x.Included).ToArray() is not [true, false, true, false, true, false, false] ||
            day.CardTime != "08:00" || new RuleRow(rules[2], null, "").CardTime != T("{0}분", 1) ||
            new RuleRow(rules[0] with { Hotkey = "Ctrl.F5" }, null, "").CardTime != "Ctrl+F5")
            throw new Exception("Wrong days, time, idle interval or hotkey in card");
    }

    static async Task CheckResume(MainWindow w, bool empty)
    {
        FluentDialog? capture = null;
        Dialogs.Present = dialog => { capture = dialog; return false; };
        try
        {
            // The global action is available from the tray even if Home has no schedules.
            var button = (Button)w.FindName(empty ? "Pause" : "NextAction");
            button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, button));
            await Until(() => capture != null, 6000, "Missing resume confirmation after refresh");
        }
        finally { Dialogs.Present = null; }
        var resume = capture ?? throw new Exception("Missing resume confirmation");
        void Show(FluentDialog dialog)
        {
            dialog.WindowStartupLocation = WindowStartupLocation.Manual;
            dialog.Left = dialog.Top = -20000;
            dialog.ShowActivated = false;
            dialog.Show();
        }
        try
        {
            Show(resume);
            await Task.Delay(275);
            var message = Child<TextBox>(resume)?.Text ?? "";
            if (resume.Title != T("자동화 재개") || resume.Tone != (empty ? DialogTone.Info : DialogTone.Warning) ||
                resume.Owner != w || resume.CancelButton?.IsCancel != true || resume.PrimaryButton.IsDefault ||
                resume.Confirmed || message.Length == 0 || Hangul(message) != korean)
                throw new Exception("Incorrect resume dialog, language or default action");
            CheckLanguage(resume, "resume");
            Capture(resume, empty ? "resume-empty" : "resume");
            if (!empty) VisualChecks.Run(resume, "resume", output, suffix);
        }
        finally { resume.Close(); }
        if (resume.Confirmed) throw new Exception("Window close confirmed the request");
        if (empty) return;
        var consent = new CheckBox { Content = T("확인") };
        var danger = Dialogs.Create(w, T("백업 복원"), string.Join("\n", Enumerable.Repeat(T("백업 복원"), 60)),
            T("복원"), T("취소"), DialogTone.Danger, consent);
        try
        {
            Show(danger);
            danger.UpdateLayout();
            if (danger.PrimaryButton.IsEnabled || danger.Confirmed || Child<ScrollViewer>(danger)?.ScrollableHeight is not > 0)
                throw new Exception("Missing consent or scroll area on a long warning");
            for (int i = 0; i < 100; i++) Press(consent);
            Press(consent);
            // Check the settled frame, not a particular dispatcher timeslice on a busy VM.
            await Until(() => consent.IsChecked == true &&
                consent.Template.FindName("ActiveFill", consent) is UIElement { Opacity: 1 },
                2000, "Check animation left the final state hidden");
            if (!danger.PrimaryButton.IsEnabled || danger.Confirmed) throw new Exception("Consent bypassed explicit confirmation");
            Press(consent);
            if (danger.PrimaryButton.IsEnabled) throw new Exception("Consent could not be withdrawn");
            Press(consent);
            danger.PrimaryButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, danger.PrimaryButton));
            if (!danger.Confirmed) throw new Exception("Explicit confirmation did not complete");
        }
        finally { if (danger.IsVisible) danger.Close(); }
        Console.WriteLine("PASS confirmations: zero/enabled, cancel, scroll, reversible consent and explicit acceptance");
    }
}
