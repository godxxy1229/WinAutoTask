using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Media;

namespace WinAutoTask.Desktop;

/// <summary>
/// One line added above the content of an open dialog. Existing rows move down by one, so input, focus and scroll
/// positions in the dialog stay as they are.
/// </summary>
internal sealed class WaitingStrip : Border
{
    readonly TextBlock label = new() { TextWrapping = TextWrapping.Wrap, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
    internal string Text => label.Text;

    WaitingStrip()
    {
        Padding = new(16, 9, 16, 9);
        BorderThickness = new(0, 0, 0, 1);
        SetResourceReference(BackgroundProperty, "Hint");
        SetResourceReference(BorderBrushProperty, "Alert");
        var glyph = new TextBlock { Text = "\uE7BA", FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 15,
            Margin = new(0, 2, 10, 0), VerticalAlignment = VerticalAlignment.Top };
        glyph.SetResourceReference(TextBlock.ForegroundProperty, "Alert");
        label.SetResourceReference(TextBlock.ForegroundProperty, "Ink");
        AutomationProperties.SetLiveSetting(label, AutomationLiveSetting.Assertive);
        DockPanel.SetDock(glyph, Dock.Left);
        var row = new DockPanel();
        row.Children.Add(glyph);
        row.Children.Add(label);
        Child = row;
    }

    static Grid? Root(Window window)
    {
        object? content = window.Content;
        while (content is Decorator outer) content = outer.Child;
        return content as Grid;
    }
    internal static WaitingStrip? Find(Window window) => Root(window)?.Children.OfType<WaitingStrip>().FirstOrDefault();

    /// <summary>Shows the text, or removes the line when the text is null. Repeating the same text changes nothing.</summary>
    internal static void Set(Window window, string? text)
    {
        if (Root(window) is not { } root) return;
        var strip = Find(window);
        if (text == null)
        {
            if (strip == null) return;
            root.Children.Remove(strip);
            foreach (UIElement child in root.Children) Grid.SetRow(child, Math.Max(0, Grid.GetRow(child) - 1));
            root.RowDefinitions.RemoveAt(0);
            Fit(window);
            return;
        }
        if (strip?.Text == text) return;
        if (strip == null)
        {
            strip = new WaitingStrip();
            if (root.RowDefinitions.Count == 0) root.RowDefinitions.Add(new RowDefinition());
            foreach (UIElement child in root.Children) Grid.SetRow(child, Grid.GetRow(child) + 1);
            root.RowDefinitions.Insert(0, new RowDefinition { Height = GridLength.Auto });
            Grid.SetColumnSpan(strip, Math.Max(1, root.ColumnDefinitions.Count));
            root.Children.Insert(0, strip);
        }
        strip.label.Text = text;
        Fit(window);
        if (AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged))
            UIElementAutomationPeer.CreatePeerForElement(strip.label)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }
    // A confirmation keeps its buttons visible. Its body scrolls if the work area is too short.
    static void Fit(Window window) { if (window is FluentDialog { IsLoaded: true }) window.SizeToContent = SizeToContent.Height; }
}
