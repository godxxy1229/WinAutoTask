using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using WinAutoTask.Core;
using WinAutoTask.Desktop;
using static WinAutoTask.Core.I18n;
using Area = WinAutoTask.Windows.ClickTarget.Area;

namespace WinAutoTask.UiChecks;

partial class Program
{
    /// <summary>
    /// A click position is marked as physical only by the tick in the save dialog, and only for the coordinate shown there.
    /// Synthetic screens. The cursor is never moved and nothing is sent to the service.
    /// </summary>
    static async Task CheckClickConfirmation()
    {
        var legacy = new Schedule { Name = korean ? "접수 화면 클릭" : "Reception click", Action = ActionKind.Click, Value = "2500.500",
            Time = new(18, 30), Enabled = true, Revision = 1 };
        Editor Open(Schedule r) => new(r, new State { Paused = false }, true)
        {
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000, ShowActivated = false
        };
        string held = T("배율이 다른 화면의 좌표입니다. 실제 픽셀 위치를 확인하고 저장해야 실행됩니다."),
            earlier = T("이전 버전 기준으로는 실제 픽셀 {0}.{1} 근처입니다.", 3080, 1000),
            outside = T("지금 연결된 화면 밖의 좌표입니다. 이 배치에서는 건너뜁니다.");
        var read = Editor.ReadScreens;
        // A primary screen at 100% and a 3840x2160 screen at 200% on its right.
        Editor.ReadScreens = () => [new(new(0, 0, 1920, 1080), new(0, 0, 1920, 1080)), new(new(1920, 0, 3840, 2160), new(1920, 0, 1920, 1080))];
        // Saves through ShowDialog, the real path. A failure inside the callback is rethrown here.
        Schedule? Save(Schedule rule, Action<Editor> act)
        {
            Exception? failure = null;
            var editor = Open(rule);
            _ = editor.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
            {
                try { act(editor); }
                catch (Exception ex) { failure = ex; }
                if (editor.IsVisible) { Dialogs.Present = _ => true; editor.Close(); }
            });
            editor.ShowDialog();
            return failure == null ? editor.Saved : throw failure;
        }
        try
        {
            Dialogs.Present = _ => true;
            var view = Open(legacy);
            view.Show();
            await Task.Delay(200);
            CheckLanguage(view, "editor-click");
            Capture(view, "editor-click");
            if (!view.Help.Text.Contains(held) || !view.Help.Text.Contains(earlier) || view.Help.Text.Contains(outside))
                throw new Exception("A held click does not explain itself: " + view.Help.Text);
            view.Value.Text = "9000.10";
            if (!view.Help.Text.Contains(outside) || view.Help.Text.Contains(held)) throw new Exception("A position outside every screen is not reported");
            view.Value.Text = "100.100";
            if (view.Help.Text.Contains(outside) || view.Help.Text.Contains(held)) throw new Exception("An unambiguous position shows a warning");
            view.Close();

            int asked = 0;
            var confirmed = Save(legacy, editor =>
            {
                Press(editor.Consent);
                Dialogs.Present = dialog =>
                {
                    asked++;
                    string text = AutomationProperties.GetHelpText(dialog);
                    if (dialog.Input is not CheckBox tick || tick.IsChecked == true || dialog.PrimaryButton.IsEnabled ||
                        !text.Contains(held) || !text.Contains(earlier)) throw new Exception("The save dialog does not ask for the position");
                    // Accepting without the tick must not confirm anything.
                    if (asked == 2) tick.IsChecked = true;
                    return true;
                };
                Press(editor, "Save");
                if (editor.Saved != null || editor.Read().PhysicalClick) throw new Exception("Saved without a confirmed position");
                Press(editor, "Save");
            });
            if (asked != 2 || confirmed != legacy with { PhysicalClick = true }) throw new Exception("The confirmed position was not saved");

            var again = Save(confirmed!, editor =>
            {
                if (editor.Help.Text.Contains(held)) throw new Exception("A confirmed position is still shown as held");
                editor.Value.Text = "2501.500";
                if (editor.Read().PhysicalClick) throw new Exception("The confirmation survived another position");
                editor.Value.Text = confirmed!.Value;
                editor.RuleName.Text += " 2";
                Press(editor.Consent);
                Dialogs.Present = dialog => dialog.Input == null ? true : throw new Exception("A confirmed position was asked again");
                Press(editor, "Save");
            });
            if (again is not { PhysicalClick: true }) throw new Exception("An unrelated edit dropped the confirmation");

            var other = Open(confirmed!);
            other.Kind.SelectedIndex = (int)ActionKind.Keys;
            other.Value.Text = confirmed!.Value;
            if (other.Read().PhysicalClick) throw new Exception("Another action carries a click confirmation");
            // A copy starts at revision 0 and needs its own confirmation.
            if (Open(confirmed with { Id = Guid.NewGuid(), Revision = 0 }).Read().PhysicalClick) throw new Exception("A copy inherited the confirmation");
            // A schedule that is off saves without the dialog and stays unconfirmed.
            Dialogs.Present = _ => throw new Exception("A schedule that is off asked for a confirmation");
            if (Save(legacy with { Enabled = false }, editor => Press(editor, "Save")) is not { PhysicalClick: false })
                throw new Exception("A schedule that is off was confirmed");
        }
        finally { Dialogs.Present = null; Editor.ReadScreens = read; }
        Console.WriteLine("PASS click position in physical pixels, hold on another scaling, confirmation per coordinate and copy");
    }
}
