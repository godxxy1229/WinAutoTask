using static WinAutoTask.Core.I18n;

namespace WinAutoTask.Core;

public enum ImportMode { Preserve, EnableEligible, Disabled }
public enum ImportDisposition { Enabled, Disabled, Review, Conflict, Duplicate, Excluded }
public sealed record ImportRow(ImportLine Source, ImportDisposition Status, Schedule? Added, string? Reason);
public sealed record ImportPreview(ImportRow[] Rows, Schedule[] Added, string? Error);
public sealed record EnablePlan(Schedule[] Rules, int Changed, int Review, int Conflicts, string? FirstConflict = null);

/// <summary>Pure planning. Only the reviewed version of the complete state is submitted to the service.</summary>
public static class ScheduleChanges
{
    public static bool CanQuickEnable(Schedule rule) => !rule.Elevated && !rule.Force &&
        rule.Action is ActionKind.MonitorOn or ActionKind.MonitorOff or ActionKind.Notice or ActionKind.Volume or ActionKind.Sound;

    public static ImportPlan FromJson(string text)
    {
        // A missing action would be deserialized as MonitorOff. Do not turn such a row on.
        using var document = System.Text.Json.JsonDocument.Parse(text);
        var cfg = Json.Read<Configuration>(text);
        if (cfg.Format != 1 || cfg.Settings == null || cfg.Rules == null || cfg.Rules.Length > 256)
            throw new InvalidDataException();
        var rules = document.RootElement.GetProperty(nameof(Configuration.Rules));
        return new(cfg.Rules.Select((r, i) =>
        {
            if (r == null || !rules[i].TryGetProperty(nameof(Schedule.Action), out _))
                throw new InvalidDataException();
            return Validation.Rule(r) is { } error
                ? new ImportLine(i + 1, r.Name ?? "", T("변환 필요"), error)
                : new ImportLine(i + 1, r.Name, T("적용 가능"), r.Enabled ? T("원본에서 켜짐") : T("원본에서 꺼짐"), r);
        }).ToArray(), cfg.Settings);
    }

    // Already enabled schedules take precedence. Within an import, earlier rows win.
    static ImportDisposition Decide(Schedule rule, bool requested, List<Schedule> enabled,
        Preferences prefs, DateTimeOffset now, TimeZoneInfo zone, out string? reason)
    {
        reason = null;
        if (!CanQuickEnable(rule))
        {
            reason = T("개별 편집에서 동작을 확인한 후 켜세요.");
            return ImportDisposition.Review;
        }
        if (!requested) return ImportDisposition.Disabled;
        reason = Validation.ActivationError(rule, prefs, enabled);
        if (reason == null && rule.Calendar && !Planner.Next(rule, now, zone).Any())
            reason = T("미래의 시각을 선택하세요.");
        if (reason != null) return ImportDisposition.Conflict;
        enabled.Add(rule);
        return ImportDisposition.Enabled;
    }

    public static EnablePlan Enable(State state, IEnumerable<Guid> ids, DateTimeOffset now, TimeZoneInfo zone)
    {
        var targets = ids.ToHashSet();
        var rules = state.Rules.ToArray();
        var enabled = rules.Where(r => r.Enabled).ToList();
        int changed = 0, review = 0, conflicts = 0;
        string? firstConflict = null;
        for (int i = 0; i < rules.Length; i++)
        {
            var rule = rules[i];
            if (rule.Enabled || !targets.Contains(rule.Id)) continue;
            var candidate = rule with { Enabled = true };
            switch (Decide(candidate, true, enabled, state.Settings, now, zone, out var reason))
            {
                case ImportDisposition.Enabled: rules[i] = candidate; changed++; break;
                case ImportDisposition.Review: review++; break;
                case ImportDisposition.Conflict: conflicts++; firstConflict ??= reason; break;
            }
        }
        return new(rules, changed, review, conflicts, firstConflict);
    }

    public static ImportPreview Preview(State state, ImportPlan input, bool isJson, ImportMode mode,
        bool applySettings, DateTimeOffset now, TimeZoneInfo zone)
    {
        var prefs = applySettings ? input.Settings : state.Settings;
        var enabled = state.Rules.Where(r => r.Enabled).ToList();
        var seen = state.Rules.Select(Identity).ToHashSet();
        List<ImportRow> rows = [];
        List<Schedule> added = [];
        string? error = Validation.All(state.Rules, prefs);
        foreach (var line in input.Lines)
        {
            // Valid TXT preferences are compared separately, not counted as rejected schedules.
            if (line.IsPreference) continue;
            if (line.Rule is not { } rule)
            {
                rows.Add(new(line, ImportDisposition.Excluded, null, null));
                continue;
            }
            if (!seen.Add(Identity(rule)))
            {
                rows.Add(new(line, ImportDisposition.Duplicate, null, T("이미 있는 예약 · 제외")));
                continue;
            }
            if (state.Rules.Length + added.Count >= 256)
            {
                error ??= T("예약은 256개, 시작 지연은 86,400초까지 가능합니다.");
                rows.Add(new(line, ImportDisposition.Excluded, null, error));
                continue;
            }
            bool requested = mode == ImportMode.EnableEligible || mode == ImportMode.Preserve && (!isJson || rule.Enabled);
            var candidate = rule with { Id = Guid.NewGuid(), Revision = 0, Enabled = true };
            var status = Decide(candidate, requested, enabled, prefs, now, zone, out var reason);
            if (status != ImportDisposition.Enabled) candidate = candidate with { Enabled = false };
            rows.Add(new(line, status, candidate, reason));
            added.Add(candidate);
        }
        error ??= Validation.All([.. state.Rules, .. added], prefs);
        return new([.. rows], [.. added], error);
    }

    static Schedule Identity(Schedule rule) => rule with
    {
        Id = Guid.Empty, Enabled = false, Revision = 0, Name = "",
        Start = rule.Trigger == Trigger.Weekly ? DateOnly.MinValue : rule.Start
    };
}
