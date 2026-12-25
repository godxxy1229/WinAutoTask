using System.Text.Json;
using static WinAutoTask.Core.I18n;

namespace WinAutoTask.Core;

public enum ImportMode { Preserve, EnableEligible, Disabled }
public enum ImportDisposition { Enabled, Disabled, Review, Conflict, Duplicate, Excluded }
/// <summary>What happens to one schedule when the list is made to match a file.</summary>
public enum ImportChange { Add, Update, Unchanged, Remove }
/// <summary>Parts of a matched schedule that a replacement changes. Skip means a temporary skip is cleared.</summary>
[Flags] public enum ImportFields { None = 0, Name = 1, Enabled = 2, Timing = 4, Effect = 8, Skip = 16 }
public sealed record ImportRow(ImportLine Source, ImportDisposition Status, Schedule? Added, string? Reason);
/// <summary>
/// One schedule of a replacement. Before is the local schedule and After the schedule that Replace saves.
/// Line is the file item and 0 for a removal. Held means the file or mode asked for on but the schedule stays off.
/// </summary>
public sealed record ImportEntry(ImportChange Change, int Line, Schedule? Before, Schedule? After, ImportFields Fields,
    string? Reason, bool Held = false);
public sealed record ImportDiff(ImportEntry[] Entries)
{
    public int Added => Entries.Count(e => e.Change == ImportChange.Add);
    public int Updated => Entries.Count(e => e.Change == ImportChange.Update);
    public int Unchanged => Entries.Count(e => e.Change == ImportChange.Unchanged);
    public int Removed => Entries.Count(e => e.Change == ImportChange.Remove);
    /// <summary>Additions, updates and removals. Zero means the list already matches the file.</summary>
    public int Changes => Entries.Length - Unchanged;
}
/// <summary>
/// Append when Replacement is null. Save [.. state.Rules, .. Added] then.
/// When the user chose to match the file, Replacement is the complete new list in file order and Diff explains it.
/// Send exactly that list with Operation.Replace and the previewed state version. In that case Rows describe each file item,
/// Added holds only the new schedules and a row's Added is the schedule that is saved for that item.
/// Replacement is null whenever Error is set.
/// </summary>
public sealed record ImportPreview(ImportRow[] Rows, Schedule[] Added, string? Error, Schedule[]? Replacement = null, ImportDiff? Diff = null);
public sealed record EnablePlan(Schedule[] Rules, int Changed, int Review, int Conflicts, string? FirstConflict = null);

/// <summary>Pure planning. Only the reviewed version of the complete state is submitted to the service.</summary>
public static class ScheduleChanges
{
    public static bool CanQuickEnable(Schedule rule) => !rule.RequiresReview && !rule.Elevated && !rule.Force &&
        rule.Action is ActionKind.MonitorOn or ActionKind.MonitorOff or ActionKind.Notice or ActionKind.Volume or ActionKind.Sound;

    /// <summary>Reads a format 1 export. Problems with the whole file are thrown as InvalidDataException with a message for the user.</summary>
    public static ImportPlan FromJson(string text)
    {
        using var document = Parse(() => JsonDocument.Parse(text,
            // A repeated member would silently replace the first one. A file must not mean two things.
            new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = Json.Options.MaxDepth }));
        var cfg = Parse(() => document.RootElement.Deserialize<Configuration>(Json.Options));
        if (cfg == null || cfg.Format != 1 || cfg.Settings == null || cfg.Rules == null)
            throw new InvalidDataException(T("WinAutoTask에서 내보낸 형식 1 JSON 파일이 아닙니다."));
        if (cfg.Rules.Length > 256) throw new InvalidDataException(T("예약은 256개, 시작 지연은 86,400초까지 가능합니다."));
        var rules = document.RootElement.GetProperty(nameof(Configuration.Rules));
        var lines = new ImportLine[cfg.Rules.Length];
        int i = 0;
        foreach (var item in rules.EnumerateArray())
        {
            var r = cfg.Rules[i++];
            // A missing action would be deserialized as MonitorOff. Do not turn such a row on.
            if (r == null || !item.TryGetProperty(nameof(Schedule.Action), out _))
                throw new InvalidDataException(T("{0}번 항목에 동작이 없습니다.", i));
            // A temporary skip belongs to the PC that set it. Dates use the canonical sorted form, so "" and null compare equal.
            r = Portable(r);
            if (r.RequiresReview) r = r with { Enabled = false };
            if (r.CalendarDates == "") r = r with { Dates = "" };
            var error = Validation.Rule(r);
            if (error != null && r.CalendarDates is { Length: > 0 } input && DateRules.TryParse(input, out var dates))
            {
                r = r with { Dates = dates };
                error = Validation.Rule(r);
            }
            if (error != null)
                lines[i - 1] = new(i, r.Name ?? "", T("변환 필요"), error);
            else if (ReviewReason(item, r) is { } reason)
                lines[i - 1] = new(i, r.Name, T("변환 필요"), reason, r with { Enabled = false, RequiresReview = true })
                    { RequiresReview = true };
            else
                lines[i - 1] = new(i, r.Name, T("적용 가능"), r.Enabled ? T("원본에서 켜짐") : T("원본에서 꺼짐"), r);
        }
        return new(lines, cfg.Settings);
    }

    // Older format-1 exports lack optional fields such as Display, Dates and OnlyDates.
    // Check presence separately from validity: editor defaults are valid schedules too.
    static string? ReviewReason(JsonElement item, Schedule rule)
    {
        List<string>? missing = null;
        void Require(string name)
        {
            if (!item.TryGetProperty(name, out _)) (missing ??= []).Add(name);
        }
        Require(nameof(Schedule.Enabled));
        Require(nameof(Schedule.Trigger));
        if (rule.Calendar)
        {
            Require(nameof(Schedule.Start));
            Require(nameof(Schedule.Time));
        }
        switch (rule.Trigger)
        {
            case Trigger.Weekly: Require(nameof(Schedule.Days)); break;
            case Trigger.EveryNDays: Require(nameof(Schedule.Interval)); break;
            case Trigger.AfterBoot:
            case Trigger.Idle: Require(nameof(Schedule.Minutes)); break;
            case Trigger.Hotkey: Require(nameof(Schedule.Hotkey)); break;
        }
        if (missing != null) return T("파일에 {0} 항목이 없습니다. 기본값을 사용했으니 편집에서 확인한 뒤 켜세요.", string.Join(", ", missing));
        return rule.RequiresReview ? T("개별 편집에서 동작을 확인한 후 켜세요.") : null;
    }

    static TResult Parse<TResult>(Func<TResult> read)
    {
        try { return read(); }
        catch (JsonException) { throw new InvalidDataException(T("JSON 내용을 읽을 수 없습니다. 항목 이름과 값, 같은 항목의 중복을 확인하세요.")); }
    }

    /// <summary>
    /// A schedule without the state of this PC. Use it for an export and for everything read from a file.
    /// A confirmed click position is valid only for the screens where it was confirmed.
    /// </summary>
    public static Schedule Portable(Schedule rule) => rule with { SkipUntil = null, Delay = null, PhysicalClick = false };

    static Schedule Incoming(ImportLine line, Schedule rule) =>
        Portable(rule) with { RequiresReview = rule.RequiresReview || line.RequiresReview };

    /// <summary>
    /// Points the schedules of a file at screens of this PC. A key is a screen ID from the file and its value a local screen ID.
    /// Only the target changes. The local screen still needs its own approval before anything runs.
    /// </summary>
    public static ImportPlan MapScreens(ImportPlan input, IReadOnlyDictionary<string, string> screens) =>
        screens.Count == 0 ? input : input with
        {
            Lines = [.. input.Lines.Select(line => line.Rule is { Monitor: true, Display: { } id } rule &&
                screens.TryGetValue(id, out var local) && DisplayTargets.Valid(local)
                    ? line with { Rule = rule with { Display = local } } : line)]
        };

    // Already enabled schedules take precedence. Within an import, earlier rows win.
    static ImportDisposition Decide(Schedule rule, bool requested, Validation.Activations enabled,
        DateTimeOffset now, TimeZoneInfo zone, out string? reason, ImportLine? line = null)
    {
        reason = null;
        if (line is { RequiresReview: true })
        {
            reason = line.Message;
            return ImportDisposition.Review;
        }
        if (!CanQuickEnable(rule))
        {
            reason = T("개별 편집에서 동작을 확인한 후 켜세요.");
            return ImportDisposition.Review;
        }
        if (!requested) return ImportDisposition.Disabled;
        reason = enabled.TryAdd(rule, future: (now, zone));
        return reason == null ? ImportDisposition.Enabled : ImportDisposition.Conflict;
    }

    public static EnablePlan Enable(State state, IEnumerable<Guid> ids, DateTimeOffset now, TimeZoneInfo zone)
    {
        var targets = ids.ToHashSet();
        var rules = state.Rules.ToArray();
        var enabled = new Validation.Activations(state.Settings);
        foreach (var rule in rules) if (rule.Enabled) enabled.TryAdd(rule);
        int changed = 0, review = 0, conflicts = 0;
        string? firstConflict = null;
        for (int i = 0; i < rules.Length; i++)
        {
            var rule = rules[i];
            if (rule.Enabled || !targets.Contains(rule.Id)) continue;
            var candidate = rule with { Enabled = true };
            switch (Decide(candidate, true, enabled, now, zone, out var reason))
            {
                case ImportDisposition.Enabled: rules[i] = candidate; changed++; break;
                case ImportDisposition.Review: review++; break;
                case ImportDisposition.Conflict: conflicts++; firstConflict ??= reason; break;
            }
        }
        return new(rules, changed, review, conflicts, firstConflict);
    }

    /// <summary>
    /// Appends by default. With <paramref name="replace"/> the preview makes the whole list match a JSON file instead.
    /// Neither changes the pause state.
    /// </summary>
    public static ImportPreview Preview(State state, ImportPlan input, bool isJson, ImportMode mode,
        bool applySettings, DateTimeOffset now, TimeZoneInfo zone, bool replace = false)
    {
        if (replace) return Replace(state, input, isJson, mode, applySettings, now, zone);
        var prefs = applySettings ? input.Settings : state.Settings;
        var enabled = new Validation.Activations(prefs);
        var seen = state.Rules.Select(Identity).ToHashSet();
        List<ImportRow> rows = [];
        List<Schedule> added = [];
        string? error = Validation.All(state.Rules, prefs, enabled);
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
            var candidate = Incoming(line, rule) with { Id = Guid.NewGuid(), Revision = 0, Enabled = true };
            var status = Decide(candidate, requested, enabled, now, zone, out var reason, line);
            if (status != ImportDisposition.Enabled) candidate = candidate with { Enabled = false };
            rows.Add(new(line, status, candidate, reason));
            added.Add(candidate);
        }
        error ??= Validation.PreviewError([.. state.Rules, .. added], prefs, state);
        return new([.. rows], [.. added], error);
    }

    /// <summary>
    /// Makes the list match a JSON file. Schedules are matched by what they do and when, never by an ID in the file.
    /// A matched schedule keeps its local ID, revision and temporary skip. An action that needs review stays on only
    /// when Replace saves its local record unchanged, so nothing that needs review is newly turned on.
    /// Importing the same file again reports no changes.
    /// </summary>
    static ImportPreview Replace(State state, ImportPlan input, bool isJson, ImportMode mode, bool applySettings,
        DateTimeOffset now, TimeZoneInfo zone)
    {
        if (!isJson) return new([], [], T("TXT 파일은 목록에 추가만 할 수 있습니다."));
        var prefs = applySettings ? input.Settings : state.Settings;
        var locals = state.Rules;
        List<ImportRow> rows = [];
        List<(ImportLine Line, Schedule Rule)> incoming = [];
        var firstLine = new Dictionary<Schedule, int>();
        (int First, int Again)? repeated = null;
        foreach (var line in input.Lines)
        {
            if (line.IsPreference) continue;
            if (line.Rule is not { } raw)
            {
                rows.Add(new(line, ImportDisposition.Excluded, null, null));
                continue;
            }
            var rule = Incoming(line, raw);
            var key = Identity(rule);
            if (firstLine.TryGetValue(key, out int first))
            {
                // Two items for one schedule are ambiguous even if only the name or on state differs.
                rows.Add(new(line, ImportDisposition.Duplicate, null, T("{0}번 항목과 같은 예약", first)));
                repeated ??= (first, line.Line);
                continue;
            }
            firstLine[key] = line.Line;
            incoming.Add((line, rule));
        }
        var invalid = rows.Where(r => r.Status == ImportDisposition.Excluded).Select(r => r.Source.Line).ToArray();
        string? error = invalid.Length > 0
            ? T("{0}번 항목은 변환이 필요해 목록을 바꿀 수 없습니다. 파일을 고친 뒤 다시 가져오세요.",
                string.Join(", ", invalid.Take(5)) + (invalid.Length > 5 ? ", …" : ""))
            : repeated is { } pair ? T("{0}번 항목과 {1}번 항목이 같은 예약입니다. 하나만 남긴 뒤 다시 가져오세요.", pair.First, pair.Again)
            : incoming.Count == 0 ? T("파일에 예약이 없습니다. 빈 목록으로는 바꿀 수 없습니다.")
            : !state.Paused ? T("목록을 바꾸려면 먼저 자동화를 ‘직접 재개할 때까지’ 일시 중지하세요.")
            : state.Until != null ? T("홈에서 ‘자동 재개 취소’를 누른 뒤 파일을 다시 가져오세요.")
            : null;

        // Match the same schedule first. Among local copies prefer the same name, then the same on state, then list order.
        var used = new bool[locals.Length];
        var match = Enumerable.Repeat(-1, incoming.Count).ToArray();
        var byIdentity = locals.Select((r, i) => (Key: Identity(r), Index: i)).ToLookup(p => p.Key, p => p.Index);
        for (int k = 0; k < incoming.Count; k++)
        {
            var rule = incoming[k].Rule;
            int best = -1, score = -1;
            foreach (int i in byIdentity[Identity(rule)])
            {
                int s = (locals[i].Name == rule.Name ? 2 : 0) + (locals[i].Enabled == rule.Enabled ? 1 : 0);
                if (!used[i] && s > score) (best, score) = (i, s);
            }
            if (best < 0) continue;
            used[best] = true;
            match[k] = best;
        }
        // An item edited in the file updates the local schedule when name and action pair them one to one.
        var looseLocal = Enumerable.Range(0, locals.Length).Where(i => !used[i])
            .GroupBy(i => (locals[i].Name, locals[i].Action)).Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => g.Single());
        foreach (var group in Enumerable.Range(0, incoming.Count).Where(k => match[k] < 0)
            .GroupBy(k => (incoming[k].Rule.Name, incoming[k].Rule.Action)).Where(g => g.Count() == 1))
        {
            if (!looseLocal.TryGetValue(group.Key, out int i)) continue;
            used[i] = true;
            match[group.Single()] = i;
        }

        bool Requested(Schedule r) => mode switch
        {
            ImportMode.Preserve => r.Enabled,
            ImportMode.EnableEligible => r.Enabled || CanQuickEnable(r),
            _ => false
        };
        // The same schedule keeps its local record and takes only the name and start date from the file.
        // An edited schedule takes the file's content under its local ID. A new one gets a new ID.
        Schedule Merge(int k)
        {
            var rule = incoming[k].Rule;
            if (match[k] < 0) return rule with { Id = Guid.NewGuid(), Revision = 0 };
            var local = locals[match[k]];
            // Neither an exact match nor a name/action match constitutes an editor review.
            bool review = local.RequiresReview || rule.RequiresReview;
            return Identity(local) == Identity(rule) ? local with { Name = rule.Name, Start = rule.Start, RequiresReview = review }
                : rule with { Id = local.Id, Revision = local.Revision, RequiresReview = review };
        }

        var results = new Schedule?[incoming.Count];
        var statuses = new ImportDisposition[incoming.Count];
        var reasons = new string?[incoming.Count];
        var enabled = new Validation.Activations(prefs);
        // Schedules that are on now and stay the same keep precedence over anything newly turned on.
        for (int k = 0; k < incoming.Count; k++)
        {
            if (incoming[k].Rule.RequiresReview || match[k] < 0 || locals[match[k]] is not { Enabled: true, RequiresReview: false } local || !Requested(incoming[k].Rule) ||
                Identity(local) != Identity(incoming[k].Rule)) continue;
            var kept = Merge(k) with { Enabled = true };
            // The service accepts an enabled action that needs review only as the unchanged local record.
            if (!CanQuickEnable(kept) && kept != local) continue;
            if (enabled.TryAdd(kept) is { } problem)
            {
                (results[k], statuses[k], reasons[k]) = (kept with { Enabled = false }, ImportDisposition.Conflict, problem);
                continue;
            }
            (results[k], statuses[k]) = (kept, ImportDisposition.Enabled);
        }
        for (int k = 0; k < incoming.Count; k++)
        {
            if (results[k] != null) continue;
            var candidate = Merge(k) with { Enabled = true };
            statuses[k] = Decide(candidate, Requested(incoming[k].Rule), enabled, now, zone, out reasons[k], incoming[k].Line);
            results[k] = statuses[k] == ImportDisposition.Enabled ? candidate : candidate with { Enabled = false };
        }

        List<ImportEntry> entries = [];
        for (int k = 0; k < incoming.Count; k++)
        {
            var after = results[k]!;
            var before = match[k] < 0 ? null : locals[match[k]];
            var change = before == null ? ImportChange.Add : before == after ? ImportChange.Unchanged : ImportChange.Update;
            bool held = Requested(incoming[k].Rule) && !after.Enabled;
            entries.Add(new(change, incoming[k].Line.Line, before, after, Fields(before, after),
                held || change == ImportChange.Add || after.RequiresReview ? reasons[k] : null, held));
            rows.Add(new(incoming[k].Line, statuses[k], after, reasons[k]));
        }
        for (int i = 0; i < locals.Length; i++)
            if (!used[i]) entries.Add(new(ImportChange.Remove, 0, locals[i], null, ImportFields.None, null));
        var list = results.Select(r => r!).ToArray();
        error ??= Validation.PreviewError(list, prefs, state);
        return new([.. rows.OrderBy(r => r.Source.Line)], [.. entries.Where(e => e.Change == ImportChange.Add).Select(e => e.After!)],
            error, error == null ? list : null, new([.. entries]));
    }

    static ImportFields Fields(Schedule? before, Schedule? after)
    {
        if (before == null || after == null) return ImportFields.None;
        var fields = ImportFields.None;
        if (before.Name != after.Name) fields |= ImportFields.Name;
        if (before.Enabled != after.Enabled) fields |= ImportFields.Enabled;
        if (Timing(before) != Timing(after)) fields |= ImportFields.Timing;
        if (Effect(before) != Effect(after)) fields |= ImportFields.Effect;
        if (before.SkipUntil != null && after.SkipUntil == null) fields |= ImportFields.Skip;
        return fields;
    }

    // What a schedule does and when. Local bookkeeping and the temporary skip are not part of it.
    static Schedule Plain(Schedule rule) => rule with
    {
        Id = Guid.Empty, Enabled = false, RequiresReview = false, Revision = 0, Name = "", SkipUntil = null, Delay = null, PhysicalClick = false, Dates = rule.Dates
    };
    // The start date of a weekly schedule does not make it a different schedule.
    static Schedule Identity(Schedule rule) => Plain(rule) with { Start = rule.Trigger == Trigger.Weekly ? DateOnly.MinValue : rule.Start };
    static Schedule Timing(Schedule rule) => Plain(rule) with { Action = default, Value = "", Warn = false, Elevated = false, Force = false };
    static Schedule Effect(Schedule rule) => Plain(rule) with
    {
        Trigger = default, Start = default, Time = default, Days = 0, Interval = 0, Minutes = 0, Hotkey = "", Dates = "", OnlyDates = false
    };
}
