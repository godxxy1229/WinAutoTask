using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using WinAutoTask.Desktop;

namespace WinAutoTask.UiChecks;

// Exercise the app's real brushes and Fluent resources without modifying system preferences.
// The compact 192-dpi render simulates the logical area of a 1920x1080 display at 200%.
internal static class VisualChecks
{
    internal static void Run(Window window, string page, string output, string suffix)
    {
        if (Application.Current is not App { OffscreenCheck: true } app)
            throw new InvalidOperationException("Offscreen UI check only");
        var root = (FrameworkElement)window.Content;
        double width = window.Width, height = window.Height;
#pragma warning disable WPF0001 // Test-only dynamic Windows Fluent theme selection.
        var saved = window.ThemeMode;
        try
        {
            foreach (var mode in new[] { "dark", "contrast", "200pct" })
            {
                bool dark = mode == "dark", contrast = mode == "contrast";
                int scale = mode == "200pct" ? 2 : 1;
                window.ThemeMode = dark ? ThemeMode.Dark : ThemeMode.Light;
                app.ApplyPalette(dark, contrast);
                window.Width = scale == 2 ? 960 : width;
                window.Height = scale == 2 ? 540 : height;
                window.UpdateLayout();
                if (root.FindResource("Ink") is not SolidColorBrush ink ||
                    root.FindResource("Canvas") is not SolidColorBrush canvas || ink.Color == canvas.Color ||
                    dark && ink.Color.R < canvas.Color.R ||
                    contrast && (ink.Color != SystemColors.WindowTextColor || canvas.Color != SystemColors.WindowColor))
                    throw new InvalidOperationException("Invalid foreground/background for " + mode);
                var panels = page == "import" ? new[] { "Modes", "Chips" } : new[] { "NavBar" };
                foreach (var panel in panels)
                {
                    var group = (System.Windows.Controls.Panel)window.FindName(panel);
                    foreach (var option in group.Children.OfType<System.Windows.Controls.RadioButton>())
                        if (option.IsVisible && option.IsChecked != true && option.Foreground is SolidColorBrush fg && fg.Color != ink.Color)
                            throw new InvalidOperationException($"{page} {mode}: unreadable {panel} option");
                }
                foreach (var name in page == "import" ? new[] { "Apply", "Body" } : new[] { "BulkOn", "BulkOff", "List" })
                {
                    if (window.FindName(name) is not FrameworkElement e || !e.IsVisible || e.ActualHeight < 1 || e.ActualWidth < 1)
                        throw new InvalidOperationException($"{page} {mode}: missing {name}");
                    var pos = e.TranslatePoint(new Point(), root);
                    // Vertical scrolling is available except for the import footer.
                    if (pos.X < -1 || pos.X + e.ActualWidth > root.ActualWidth + 1 ||
                        name == "Apply" && (pos.Y < 0 || pos.Y + e.ActualHeight > root.ActualHeight + 1))
                        throw new InvalidOperationException($"{page} {mode}: clipped {name}");
                }
                var bmp = new RenderTargetBitmap((int)Math.Ceiling(root.ActualWidth * scale),
                    (int)Math.Ceiling(root.ActualHeight * scale), 96 * scale, 96 * scale, PixelFormats.Pbgra32);
                bmp.Render(root);
                var png = new PngBitmapEncoder();
                png.Frames.Add(BitmapFrame.Create(bmp));
                using var file = File.Create(Path.Combine(output, $"{page}-{mode}{suffix}.png"));
                png.Save(file);
            }
        }
        finally
        {
            window.ThemeMode = saved;
            app.ApplyPalette(false, false);
            window.Width = width;
            window.Height = height;
            window.UpdateLayout();
        }
#pragma warning restore WPF0001
        Console.WriteLine($"PASS {page}{suffix}: dark theme, high contrast palette and 192 dpi simulation");
    }
}
