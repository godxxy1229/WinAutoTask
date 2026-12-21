using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using WinAutoTask.Core;
using WinAutoTask.Desktop;

namespace WinAutoTask.UiChecks;

partial class Program
{
    static async Task CheckTimeline(MainWindow window, Func<Request, Task<Response>> send)
    {
        var now = new DateTimeOffset(2026, 12, 17, 15, 59, 0, TimeSpan.Zero);
        RuleRow At(int minutes) => new(new Schedule(), now.AddMinutes(minutes), "");
        static void CheckSpacing(List<TimelineLayout.Marker> markers, int count, double width)
        {
            int index = 0;
            double last = -32;
            foreach (var mark in markers)
            {
                if (mark.Center - last < TimelineLayout.HitWidth(width) || mark.Start != index || mark.End <= mark.Start)
                    throw new Exception("Overlapping or missing timeline occurrences");
                index = mark.End;
                last = mark.Center;
            }
            if (index != count) throw new Exception("Last occurrence lost");
        }
        foreach (int width in new[] { 310, 425, 640, 810, 1400 })
        {
            for (int gap = 0; gap <= 40; gap++)
            {
                var markers = TimelineLayout.Group([At(301), At(301 + gap)], now, width);
                CheckSpacing(markers, 2, width);
                if (gap <= 25 && markers.Count != 1) throw new Exception("Missed a near-boundary pair");
            }
            CheckSpacing(TimelineLayout.Group(Enumerable.Range(0, 256).Select(i => At(i * 5)).ToArray(), now, width), 256, width);
            var simultaneous = TimelineLayout.Group(Enumerable.Repeat(At(301), 256).ToArray(), now, width);
            if (simultaneous.Count != 1 || simultaneous[0].End != 256) throw new Exception("Simultaneous count truncated");
        }
        // Use real sandbox data. Keep 21:00 and 21:25 together even if tests run in between.
        // Moving forward to 22:00 would also group midnight at 540 DIP (107.5 minutes
        // from the pair's centre). Use an earlier slot so this is always a two-item test.
        int hour = DateTime.Now.Hour is 20 or 21 ? 19 : 21;
        Schedule Display(int h, int m, bool on = false)
        {
            var action = on ? ActionKind.MonitorOn : ActionKind.MonitorOff;
            return new() { Action = action, Name = Korean.ActionName(action), Time = new(h, m), Enabled = true };
        }
        var rules = new[] { Display(hour, 0), Display(hour, 25), Display(0, 0), Display(2, 0), Display(4, 0), Display(6, 0), Display(9, 0, true) };
        var state = (await send(new(Operation.Read))).View!.Data;
        await send(new(Operation.Save) { Version = state.Version, Rules = rules });
        window.RuleFilter.SelectedIndex = 0;
        window.Search.Clear();
        ((RadioButton)window.NavBar.Children[1]).IsChecked = true;
        window.Timeline.IsChecked = true;
        await Until(() => window.List.Items.OfType<RuleRow>().Any(row => row.Rule.Id == rules[0].Id), 8000, "Missing demo rows");
        foreach (int width in new[] { 1120, 760, 540 })
        {
            window.Width = width;
            window.Scroll.ScrollToTop();
            await Task.Delay(220);
            var buttons = window.Track.Children.OfType<Button>().ToArray();
            if (buttons.Length == 0 || buttons.Zip(buttons.Skip(1)).Any(p => Canvas.GetLeft(p.First) + p.First.Width > Canvas.GetLeft(p.Second) + .01))
                throw new Exception("Overlapping rendered markers");
            var pair = buttons.FirstOrDefault(b => b.Content is Border { Child: TextBlock { Text: "2" } })
                ?? throw new Exception("Missing pair at " + width);
            pair.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, pair));
            window.UpdateLayout();
            if (!window.List.SelectedItems.OfType<RuleRow>().Select(r => r.Rule.Id).ToHashSet().SetEquals(rules.Take(2).Select(r => r.Id)))
                throw new Exception("Marker did not highlight precisely the matching occurrences");
            if (window.List.Items.Count != 7 || window.List.Columns.Count(c => c.Visibility == Visibility.Visible) != 1 ||
                Child<ScrollViewer>(window.List) is { ScrollableWidth: > 1 })
                throw new Exception("Timeline lost rows or requires horizontal scrolling");
            await Task.Delay(180);
            window.Scroll.ScrollToTop();
            Capture(window, "timeline-" + width);
            CheckLanguage(window, "timeline");
            window.List.SelectedItems.Clear();
        }
        VisualChecks.Run(window, "timeline", output, suffix);
        if ((await send(new(Operation.Read))).View!.Data.Version != state.Version + 1)
            throw new Exception("Marker modified a schedule");
        Console.WriteLine("PASS timeline spacing, 256 simultaneous entries, compact rows and read-only group selection");
    }
}
