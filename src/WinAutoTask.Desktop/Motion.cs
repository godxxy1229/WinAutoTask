using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace WinAutoTask.Desktop;

// Short input transitions only. No render loop, polling, or per-window subscriptions.
internal static class Motion
{
    internal static bool Enabled => SystemParameters.ClientAreaAnimation && !SystemParameters.HighContrast &&
        Application.Current is not App { Contrast: true };

    static void Tween(IAnimatable target, DependencyProperty property, double from, double to, int ms)
    {
        var animation = new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(ms))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop
        };
        animation.Freeze();
        target.BeginAnimation(property, animation, HandoffBehavior.SnapshotAndReplace);
    }

    internal static void Register()
    {
        EventManager.RegisterClassHandler(typeof(CheckBox), ButtonBase.ClickEvent, new RoutedEventHandler(Checked), true);
        foreach (var routed in new[] { UIElement.MouseEnterEvent, UIElement.MouseLeaveEvent })
            EventManager.RegisterClassHandler(typeof(Button), routed, new MouseEventHandler(ButtonFeedback));
        foreach (var routed in new[] { UIElement.PreviewMouseDownEvent, UIElement.PreviewMouseUpEvent })
            EventManager.RegisterClassHandler(typeof(Button), routed, new MouseButtonEventHandler(ButtonFeedback), true);
    }

    static void ButtonFeedback(object sender, MouseEventArgs e)
    {
        var button = (Button)sender;
        if (!button.IsEnabled || !button.IsVisible || !Enabled) return;
        // Blend the native Fluent hover/press brush transition against the surface behind it.
        Tween(button, UIElement.OpacityProperty, e is MouseButtonEventArgs ? .78 : .88, 1, 100);
    }

    static void Checked(object sender, RoutedEventArgs e)
    {
        // A click (including Space and accessible switch toggles) raises Click. Rebinding a
        // recycled row or loading a preference raises Checked/Unchecked only.
        if (sender is CheckBox box && box == e.OriginalSource) Check(box);
    }

    internal static void Check(CheckBox box)
    {
        if (!Enabled || !box.IsVisible) return;
        bool on = box.IsChecked == true;
        int ms = box is ScheduleSwitch ? 160 : 120;
        if (box.Template?.FindName("ActiveFill", box) is UIElement active)
            Tween(active, UIElement.OpacityProperty, on ? 0 : 1, on ? 1 : 0, ms);
        if (box.Template?.FindName("Thumb", box) is FrameworkElement thumb)
        {
            var translation = new TranslateTransform();
            thumb.RenderTransform = translation;
            Tween(translation, TranslateTransform.XProperty, on ? -20 : 20, 0, ms);
        }
    }

    internal static void Press(UIElement thumb, bool down)
    {
        if (!Enabled) return;
        double start = thumb.RenderTransform is ScaleTransform old ? old.ScaleX : 1;
        double end = down ? .82 : 1;
        var scale = new ScaleTransform(end, end);
        thumb.RenderTransform = scale;
        Tween(scale, ScaleTransform.ScaleXProperty, start, end, 80);
        Tween(scale, ScaleTransform.ScaleYProperty, start, end, 80);
    }

    internal static void Select(DataGridCell cell)
    {
        if (!Enabled || !cell.IsVisible) return;
        if (cell.Template?.FindName("Selection", cell) is UIElement fill)
            Tween(fill, UIElement.OpacityProperty, cell.IsSelected ? 0 : 1, cell.IsSelected ? 1 : 0, 120);
    }

    internal static void Navigate(FrameworkElement page, RadioButton from, RadioButton to)
    {
        if (!Enabled || !to.IsLoaded) return;
        var shift = new TranslateTransform();
        page.RenderTransform = shift;
        Tween(shift, TranslateTransform.YProperty, 8, 0, 180);
        Tween(page, UIElement.OpacityProperty, .25, 1, 180);
        if (to.Template?.FindName("Stripe", to) is FrameworkElement stripe && from.IsLoaded)
        {
            var move = new TranslateTransform();
            stripe.RenderTransform = move;
            Tween(move, TranslateTransform.YProperty, from.TranslatePoint(new Point(), to).Y, 0, 180);
        }
    }

    /// <summary>
    /// Ends every transition started here at its final value. Captures call it, because a frame in the middle of a
    /// transition is partly transparent. Base values are already final, so removing the animation is enough.
    /// </summary>
    internal static void Finish(DependencyObject root)
    {
        if (root is UIElement element)
        {
            if (element.HasAnimatedProperties) element.BeginAnimation(UIElement.OpacityProperty, null);
            if (element.RenderTransform is ScaleTransform { IsFrozen: false } scale)
            {
                scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            }
            else if (element.RenderTransform is TranslateTransform { IsFrozen: false } move)
            {
                move.BeginAnimation(TranslateTransform.XProperty, null);
                move.BeginAnimation(TranslateTransform.YProperty, null);
            }
        }
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++) Finish(VisualTreeHelper.GetChild(root, i));
    }

    internal static void Dialog(Window window)
    {
        if (!Enabled || window.Content is not FrameworkElement root) return;
        var scale = new ScaleTransform();
        root.RenderTransformOrigin = new Point(.5,.5);
        root.RenderTransform = scale;
        Tween(scale, ScaleTransform.ScaleXProperty, .98, 1, 160);
        Tween(scale, ScaleTransform.ScaleYProperty, .98, 1, 160);
        Tween(root, UIElement.OpacityProperty, .2, 1, 160);
    }
}
