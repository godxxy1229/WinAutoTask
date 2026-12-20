namespace WinAutoTask.Core;

/// <summary>A reversible local override. Endpoints include the selected slot.</summary>
public sealed record SkipPlan(Schedule[] Rules, int Changed, Occurrence[] Skipped)
{
    public static SkipPlan Create(State state, Guid id, DateTimeOffset now, TimeZoneInfo zone,
        DateTimeOffset? through = null, bool allDisplayOff = false, bool clear = false)
    {
        var selected = state.Rules.FirstOrDefault(r => r.Id == id);
        if (selected is not { Calendar: true } || !clear && !selected.Enabled ||
            allDisplayOff && (selected.Action != ActionKind.MonitorOff || through == null || clear))
            return new(state.Rules, 0, []);
        var changed = state.Rules.ToArray();
        List<Occurrence> skipped = [];
        int count = 0;
        for (int i = 0; i < changed.Length; i++)
        {
            var r = changed[i];
            if (allDisplayOff ? !r.Calendar || !r.Enabled || r.Action != ActionKind.MonitorOff : r.Id != id) continue;
            if (clear)
            {
                if (r.SkipUntil == null || r.SkipUntil <= now) continue;
                changed[i] = r with { SkipUntil = null };
            }
            else
            {
                var next = Planner.Next(r, now, zone).FirstOrDefault();
                if (next.Rule == null || next.Due > through) continue;
                var until = through ?? next.Due;
                changed[i] = r with { SkipUntil = until };
                skipped.Add(next);
            }
            count++;
        }
        return new(changed, count, [.. skipped.OrderBy(o => o.Due)]);
    }
}
