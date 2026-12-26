using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using static WinAutoTask.Core.I18n;

namespace WinAutoTask.Desktop;

/// <summary>
/// One line added above the content of an open dialog. Existing rows move down by one, so input, focus and scroll
/// positions in the dialog stay as they are. It can offer one action, which never closes the dialog.
/// </summary>
internal sealed class WaitingStrip : Border
{
    readonly TextBlock label = new() { TextWrapping = TextWrapping.Wrap, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
    readonly ScrollViewer message = new() { MaxHeight = 80, VerticalAlignment = VerticalAlignment.Center,
        PanningMode = PanningMode.VerticalOnly, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, IsTabStop = false };
    readonly TextBlock glyph = new() { FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 15,
        Margin = new(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center };
    readonly Button button = new() { MinHeight = 32, Padding = new(14, 4, 14, 4), Margin = new(12, 0, 0, 0), BorderThickness = new(1),
        VerticalAlignment = VerticalAlignment.Center, FontWeight = FontWeights.SemiBold, Cursor = Cursors.Hand, FocusVisualStyle = null,
        Visibility = Visibility.Collapsed };
    Action? run;
    Action? restoreLayout;
    IInputElement? before;
    internal string Text => label.Text;
    /// <summary>The offered action, or null while there is none.</summary>
    internal Button? Offer => button.Visibility == Visibility.Visible ? button : null;

    WaitingStrip()
    {
        Padding = new(16, 9, 16, 9);
        BorderThickness = new(0, 0, 0, 1);
        label.SetResourceReference(TextBlock.ForegroundProperty, "Ink");
        AutomationProperties.SetLiveSetting(label, AutomationLiveSetting.Assertive);
        if (Application.Current?.TryFindResource("DialogButton") is ControlTemplate template) button.Template = template;
        button.SetResourceReference(Control.BackgroundProperty, "Card");
        button.SetResourceReference(Control.BorderBrushProperty, "Alert");
        button.SetResourceReference(Control.ForegroundProperty, "Ink");
        button.Click += (_, _) => run?.Invoke();
        // The action goes away once it is used. The focus then returns to the field the user was in.
        button.PreviewGotKeyboardFocus += (_, e) => { if (e.OldFocus != button) before = e.OldFocus; };
        DockPanel.SetDock(glyph, Dock.Left);
        DockPanel.SetDock(button, Dock.Right);
        var row = new DockPanel();
        row.Children.Add(glyph);
        row.Children.Add(button);
        message.Content = label;
        message.ScrollChanged += (_, _) => message.IsTabStop = message.ScrollableHeight > 0;
        row.Children.Add(message);
        Child = row;
    }
    void Tone(bool calm)
    {
        glyph.Text = calm ? "\uE769" : "\uE7BA";
        SetResourceReference(BackgroundProperty, calm ? "Tint" : "Hint");
        SetResourceReference(BorderBrushProperty, calm ? "Blue" : "Alert");
        glyph.SetResourceReference(TextBlock.ForegroundProperty, calm ? "Blue" : "Alert");
    }
    void SetOffer(string? action, string? help, Action? invoke)
    {
        run = action == null ? null : invoke;
        if (action == null)
        {
            bool focused = button.IsKeyboardFocused;
            button.Visibility = Visibility.Collapsed;
            if (focused && before is UIElement { IsVisible: true, IsEnabled: true } field) field.Focus();
            before = null;
            return;
        }
        button.Content = action;
        button.ToolTip = help;
        AutomationProperties.SetName(button, action);
        AutomationProperties.SetHelpText(button, help ?? "");
        button.Visibility = Visibility.Visible;
    }

    static Grid? Root(Window window)
    {
        object? content = window.Content;
        while (content is Decorator outer) content = outer.Child;
        return content as Grid;
    }
    internal static WaitingStrip? Find(Window window) => Root(window)?.Children.OfType<WaitingStrip>().FirstOrDefault();

    // At the minimum window size the native caption still names the dialog.
    // Keep the warning summary, stop action and footer pinned. Give the two
    // scrollable messages independent space, even for a long storage warning.
    void FitConfirmation(Grid root)
    {
        if (root.Children.OfType<DockPanel>().FirstOrDefault() is not { } head ||
            root.Children.OfType<Border>().FirstOrDefault(b => b.Child is WrapPanel) is not { } footer) return;
        var heading = head.Children.OfType<UIElement>().Where(c => DockPanel.GetDock(c) != Dock.Bottom).ToArray();
        var margin = head.Margin;
        var inset = footer.Padding;
        var padding = Padding;
        bool compact = false;
        void Compact(bool value)
        {
            if (compact == value) return;
            compact = value;
            foreach (var part in heading) part.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
            head.Margin = compact ? new(10, 0, 10, 0) : margin;
            footer.Padding = compact ? new(8, 2, 8, 2) : inset;
            Padding = compact ? new(8, 2, 8, 2) : padding;
            message.MaxHeight = compact ? 40 : 80;
        }
        // Auto rows can make ActualHeight taller than the client itself.
        void Resize(object? sender, SizeChangedEventArgs e) => Compact(LayoutInformation.GetLayoutSlot(root).Height < 300);
        root.SizeChanged += Resize;
        Compact(LayoutInformation.GetLayoutSlot(root).Height < 300);
        restoreLayout = () => { root.SizeChanged -= Resize; Compact(false); };
    }

    /// <summary>
    /// Shows the text and an optional action, or removes the line when the text is null. Repeating the same content changes
    /// nothing. A calm line reports a pause that is in place.
    /// </summary>
    internal static void Set(Window window, string? text, string? action = null, string? help = null, Action? run = null, bool calm = false)
    {
        if (Root(window) is not { } root) return;
        var strip = Find(window);
        if (text == null)
        {
            if (strip == null) return;
            strip.SetOffer(null, null, null);
            strip.restoreLayout?.Invoke();
            root.Children.Remove(strip);
            foreach (UIElement child in root.Children) Grid.SetRow(child, Math.Max(0, Grid.GetRow(child) - 1));
            root.RowDefinitions.RemoveAt(0);
            Fit(window);
            return;
        }
        if (strip != null && strip.Text == text && strip.Offer?.Content as string == action) return;
        if (strip == null)
        {
            strip = new WaitingStrip();
            if (root.RowDefinitions.Count == 0) root.RowDefinitions.Add(new RowDefinition());
            foreach (UIElement child in root.Children) Grid.SetRow(child, Grid.GetRow(child) + 1);
            root.RowDefinitions.Insert(0, new RowDefinition { Height = GridLength.Auto });
            Grid.SetColumnSpan(strip, Math.Max(1, root.ColumnDefinitions.Count));
            root.Children.Insert(0, strip);
            if (window is FluentDialog) strip.FitConfirmation(root);
        }
        bool spoken = strip.Text != text;
        strip.label.Text = text;
        if (spoken) strip.message.ScrollToTop();
        strip.Tone(calm);
        strip.SetOffer(action, help, run);
        Fit(window);
        if (spoken && AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged))
            UIElementAutomationPeer.CreatePeerForElement(strip.label)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }
    // A confirmation keeps its buttons visible. Its body scrolls if the work area is too short.
    static void Fit(Window window) { if (window is FluentDialog { IsLoaded: true }) window.SizeToContent = SizeToContent.Height; }
}
