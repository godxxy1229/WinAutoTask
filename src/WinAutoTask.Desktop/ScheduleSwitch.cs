using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Input;

namespace WinAutoTask.Desktop;

/// <summary>Own the pointer gesture before DataGridCell can select the row, even with Ctrl held.
/// All input methods share the Click handler and its service-side save and confirmation logic.</summary>
public sealed class ScheduleSwitch : CheckBox
{
    // CheckBoxAutomationPeer normally calls OnToggle, bypassing Click and the save.
    protected override AutomationPeer OnCreateAutomationPeer() => new SwitchPeer(this);
    sealed class SwitchPeer(ScheduleSwitch owner) : CheckBoxAutomationPeer(owner), IToggleProvider
    {
        void IToggleProvider.Toggle()
        {
            if (!IsEnabled()) throw new ElementNotEnabledException();
            ((ScheduleSwitch)Owner).OnClick();
        }
    }

    RuleRow? pressedRow;
    UIElement? Dot => Template?.FindName("Dot", this) as UIElement;

    public ScheduleSwitch()
    {
        DataContextChanged += (_, _) =>
        {
            if (IsMouseCaptured) ReleaseMouseCapture();
            if (Template?.FindName("ActiveFill", this) is UIElement fill)
                fill.BeginAnimation(OpacityProperty, null);
            if (Template?.FindName("Thumb", this) is FrameworkElement thumb)
                thumb.ClearValue(RenderTransformProperty);
        };
    }

    protected override void OnPreviewMouseDown(MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) { base.OnPreviewMouseDown(e); return; }
        e.Handled = true;
        if (e.ClickCount != 1 || !IsEnabled || DataContext is not RuleRow row || !CaptureMouse()) return;
        pressedRow = row;
        Focus();
        if (Dot is { } dot) Motion.Press(dot, true);
    }

    protected override void OnPreviewMouseUp(MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) { base.OnPreviewMouseUp(e); return; }
        e.Handled = true;
        var point = e.GetPosition(this);
        bool click = IsMouseCaptured && IsEnabled && pressedRow != null && pressedRow == DataContext &&
            point.X >= 0 && point.Y >= 0 && point.X < ActualWidth && point.Y < ActualHeight;
        if (IsMouseCaptured) ReleaseMouseCapture();
        if (click) OnClick();
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        if (pressedRow != null && Dot is { } dot) Motion.Press(dot, false);
        pressedRow = null;
        base.OnLostMouseCapture(e);
    }
}
