namespace WinAutoTask.Desktop;

internal static class TimelineLayout
{
    // Preserve two-hour spacing on compact screens, with a 24–32 DIP pointer target.
    internal static double HitWidth(double width) => Math.Clamp(Math.Floor(width / 12), 24, 32);
    // Ranges refer to the ordered occurrences. Pixel grouping never alters the schedule.
    internal readonly record struct Marker(int Start, int End, double Left, double Right)
    {
        public double Center => (Left + Right) / 2;
    }

    internal static List<Marker> Group(RuleRow[] rows, DateTimeOffset from, double width)
    {
        double hitWidth = HitWidth(width);
        var markers = new List<Marker>();
        for (int i = 0; i < rows.Length; i++)
        {
            double x = Math.Clamp((rows[i].Date!.Value - from).TotalDays, 0, 1) * width;
            var current = new Marker(i, i + 1, x, x);
            // Recheck the previous neighbour after moving the centre of a merged marker.
            while (markers.Count > 0 && current.Center - markers[^1].Center < hitWidth)
            {
                var previous = markers[^1];
                markers.RemoveAt(markers.Count - 1);
                current = new Marker(previous.Start, current.End, previous.Left, current.Right);
            }
            markers.Add(current);
        }
        return markers;
    }
}
