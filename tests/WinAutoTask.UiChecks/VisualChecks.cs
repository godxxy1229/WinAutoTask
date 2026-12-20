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
    internal static void Timeline(System.Windows.Controls.Canvas track)
    {
        track.UpdateLayout();
        var ring = track.Children.OfType<System.Windows.Controls.Button>().Select(b => b.Content).OfType<System.Windows.Controls.Border>()
            .FirstOrDefault(b => b.Child is System.Windows.Shapes.Ellipse)
            ?? throw new Exception("Missing single-schedule timeline marker");
        var background = ((SolidColorBrush)ring.Background).Color;
        foreach (int dpi in new[] { 96, 120, 144, 168, 192 })
        {
            // Measure the centre of the rendered dot independently of the font and antialiasing.
            double scale = dpi / 96d, center = ring.ActualWidth * scale / 2;
            int n = (int)Math.Ceiling(center * 2);
            var bitmap = new RenderTargetBitmap(n, n, dpi, dpi, PixelFormats.Pbgra32);
            bitmap.Render(ring);
            byte[] pixels = new byte[n * n * 4];
            bitmap.CopyPixels(pixels, n * 4, 0);
            double weight = 0, dx = 0, dy = 0;
            for (int y = 0; y < n; y++)
            for (int x = 0; x < n; x++)
            {
                double u = x + .5 - center, v = y + .5 - center;
                if (u * u + v * v > 36 * scale * scale) continue; // exclude the outer ring
                int i = (y * n + x) * 4;
                int w = Math.Abs(pixels[i] - background.B) + Math.Abs(pixels[i+1] - background.G) + Math.Abs(pixels[i+2] - background.R);
                weight += w; dx += u * w; dy += v * w;
            }
            if (weight == 0 || Math.Abs(dx / weight) > .5 || Math.Abs(dy / weight) > .5)
                throw new Exception($"Timeline dot displaced at {dpi} dpi: ({dx / weight:F2}, {dy / weight:F2})");
        }
        Console.WriteLine("PASS geometric timeline dot centered within half a pixel at 100/125/150/175/200%");
    }

    internal static void Run(Window window, string page, string output, string suffix)
    {
        if (Application.Current is not App { OffscreenCheck: true } app)
            throw new InvalidOperationException("Offscreen UI check only");
        var root = (FrameworkElement)window.Content;
        double width = window.Width, height = window.Height, maxHeight = window.MaxHeight;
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
                if (contrast && Motion.Enabled) throw new InvalidOperationException("Animations enabled in high contrast");
                bool dialog = window is FluentDialog or Editor;
                window.Width = scale == 2 ? window is Editor ? 430 : dialog ? 380 : 960 : width;
                if (window is Editor) window.MaxHeight = scale == 2 ? 492 : maxHeight;
                else window.Height = scale == 2 ? dialog ? 285 : 540 : height;
                window.UpdateLayout();
                if (root.FindResource("Ink") is not SolidColorBrush ink ||
                    root.FindResource("Canvas") is not SolidColorBrush canvas || ink.Color == canvas.Color ||
                    dark && ink.Color.R < canvas.Color.R ||
                    contrast && (ink.Color != SystemColors.WindowTextColor || canvas.Color != SystemColors.WindowColor))
                    throw new InvalidOperationException("Invalid foreground/background for " + mode);
                if (window is Editor editor)
                {
                    foreach (FrameworkElement item in editor.Days.Children.Cast<FrameworkElement>()
                        .Concat([editor.Save, editor.Cancel, editor.EnabledBox, editor.Day, editor.Repeat, editor.Consent]))
                    {
                        if (item.Visibility != Visibility.Visible) continue;
                        var pos = item.TranslatePoint(new Point(), root);
                        if (!item.IsVisible || item.ActualWidth < 32 || pos.X < 0 || pos.X + item.ActualWidth > root.ActualWidth + 1 ||
                            (item == editor.Save || item == editor.Cancel || item == editor.Consent) &&
                            (pos.Y < 0 || pos.Y + item.ActualHeight > root.ActualHeight + 1))
                            throw new Exception($"Clipped editor control {item.Name} in {mode} at {pos} with size {item.RenderSize} inside {root.RenderSize}");
                    }
                }
                if (window is FluentDialog prompt)
                {
                    if (prompt.Input is SkipPicker picker)
                    {
                        var layout = picker.Children.OfType<System.Windows.Controls.WrapPanel>().Single();
                        var pair = layout.Children.OfType<System.Windows.Controls.StackPanel>().Single()
                            .Children.OfType<ClockField>().ToArray();
                        var a = pair[0].TranslatePoint(new Point(), root);
                        var b = pair[1].TranslatePoint(new Point(), root);
                        if (a.Y != b.Y || a.X < 0 || b.X + pair[1].ActualWidth > root.ActualWidth)
                            throw new InvalidOperationException($"Split or clipped clock in {mode}");
                    }
                    foreach (var button in new[] { prompt.PrimaryButton, prompt.CancelButton! })
                    {
                        var pos = button.TranslatePoint(new Point(), root);
                        if (!button.IsVisible || button.ActualWidth < 1 || pos.X < 0 || pos.Y < 0 ||
                            pos.X + button.ActualWidth > root.ActualWidth + 1 || pos.Y + button.ActualHeight > root.ActualHeight + 1)
                            throw new InvalidOperationException($"Clipped dialog action in {mode}");
                    }
                }
                var panels = dialog || page == "timeline" ? Array.Empty<string>() : window is ImportReview
                    ? new[] { "Methods", "Modes", "Chips" } : new[] { "NavBar" };
                foreach (var panel in panels)
                {
                    if (window.FindName(panel) is not System.Windows.Controls.Panel group)
                        throw new InvalidOperationException($"{page} {mode}: missing panel {panel}");
                    foreach (var option in group.Children.OfType<System.Windows.Controls.RadioButton>())
                        if (option.IsVisible && option.IsChecked != true && option.Foreground is SolidColorBrush fg && fg.Color != ink.Color)
                            throw new InvalidOperationException($"{page} {mode}: unreadable {panel} option");
                }
                foreach (var name in dialog ? Array.Empty<string>() : page == "match" ? new[] { "Apply", "Body", "ConfirmReplace", "MethodReplace" } :
                    window is ImportReview ? new[] { "Apply", "Body" } :
                    page == "timeline" ? new[] { "Track", "List", "TrackHint" } :
                    page == "cards" ? new[] { "ScheduleTools", "NewRule", "CardsMode", "TableMode", "Timeline" } : new[] { "BulkOn", "BulkOff", "List" })
                {
                    if (window.FindName(name) is not FrameworkElement e || !e.IsVisible || e.ActualHeight < 1 || e.ActualWidth < 1)
                        throw new InvalidOperationException($"{page} {mode}: missing {name}");
                    var pos = e.TranslatePoint(new Point(), root);
                    // Vertical scrolling is available except for the import footer.
                    if (pos.X < -1 || pos.X + e.ActualWidth > root.ActualWidth + 1 ||
                        name is "Apply" or "ConfirmReplace" && (pos.Y < 0 || pos.Y + e.ActualHeight > root.ActualHeight + 1))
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
            window.MaxHeight = maxHeight;
            if (window is not Editor) window.Height = height;
            window.UpdateLayout();
        }
#pragma warning restore WPF0001
        Console.WriteLine($"PASS {page}{suffix}: dark theme, high contrast palette and 192 dpi simulation");
    }
}
