using System.Text.Json;
using static WinAutoTask.Core.I18n;

namespace WinAutoTask.Core;

public enum ImportMode { Preserve, EnableEligible, Disabled }
public enum ImportDisposition { Enabled, Disabled, Review, Conflict, Duplicate, Excluded }
/// <summary>What happens to one schedule when the list is made to match a file.</summary>
public enum ImportChange { Add, Update, Unchanged, Remove }
/// <summary>Parts of a matched schedule that a replacement changes. Skip means a temporary skip is cleared.</summary>
[Flags] public enum ImportFields { None = 0, Name = 1, Enabled = 2, Timing = 4, Effect = 8, Skip = 16 }
public sealed record ImportRow(ImportLine Source, ImportDisposition Status, Schedule? Added, string? Reason)
{
    public bool HeldOff { get; init; }
    public bool HistoryIncomplete { get; init; }
    public bool DisabledLocal { get; init; }
    public DateTimeOffset? FirstDisplay { get; init; }
    public DateTimeOffset? FollowingOn { get; init; }
    public DisplayImpact? Recovery { get; init; }
}
/// <summary>Only the start of an already enabled local ON can be advanced, by explicit choice.</summary>
public sealed record ImportStart(Schedule Before, Schedule After, DateTimeOffset First, DateTimeOffset Overlap, bool Selected);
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
/// Rows stay in source order. Added contains only new schedules. Diff explains a match.
/// Use Request for the reviewed version, complete list and deadline, including any selected start changes.
/// A settings-only match has no Replacement and sends no schedules.
/// </summary>
public sealed record ImportPreview(ImportRow[] Rows, Schedule[] Added, string? Error, Schedule[]? Replacement = null, ImportDiff? Diff = null)
{
    public string PauseNote { get; init; } = "";
    public ImportStart[] Starts { get; init; } = [];
    public Request? Request { get; init; }
}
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
        var settings = document.RootElement.GetProperty(nameof(Configuration.Settings));
        return new(lines, cfg.Settings) { SettingNames = [.. settings.EnumerateObject().Select(p => p.Name)] };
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

    // Already enabled schedules take precedence. Import resolves candidates in Priority order.
    static ImportDisposition Decide(Schedule rule, bool requested, Validation.Activations enabled,
        DateTimeOffset now, TimeZoneInfo zone, out string? reason, ImportLine? line = null, Snapshot? basis = null)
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
        reason = enabled.TryAdd(rule, future: (now, zone), basis: basis);
        return reason == null ? ImportDisposition.Enabled : ImportDisposition.Conflict;
    }

    public static EnablePlan Enable(State state, IEnumerable<Guid> ids, DateTimeOffset now, TimeZoneInfo zone, Snapshot? basis = null)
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
            switch (Decide(candidate, true, enabled, now, zone, out var reason, basis: basis))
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
        bool applySettings, DateTimeOffset now, TimeZoneInfo zone, bool replace = false,
        IReadOnlySet<Guid>? adjustStarts = null, Snapshot? basis = null)
    {
        var prefs = applySettings ? input.SettingsFor(state.Settings) : state.Settings;
        var preview = replace ? Replace(state, input, isJson, mode, prefs, now, zone, basis)
            : Append(state, input, isJson, mode, prefs, now, zone, adjustStarts, basis);
        if (!replace && state.Paused && state.Until is { } end)
            preview = preview with { PauseNote = end > now ? T("중지 중 · {0}까지", At(end, zone))
                : T("자동 재개 시각 {0} 경과 · 재개 여부 확인 대기 중", At(end, zone)) };
        if (preview.Error != null) return preview;
        var settings = prefs == state.Settings ? null : prefs;
        var edits = preview.Starts.Where(s => s.Selected).ToDictionary(s => s.Before.Id, s => s.After);
        if (edits.Count == 0 && (preview.Diff?.Changes ?? preview.Added.Length) == 0)
            return settings == null ? preview : preview with
            {
                Replacement = null,
                Request = new(Operation.Settings) { Version = state.Version, Settings = settings }
            };

        var changed = preview.Diff is { } diff
            ? diff.Entries.Where(e => e.Change != ImportChange.Unchanged).Select(e => e.After).OfType<Schedule>()
            : preview.Added.Concat(edits.Values);
        var deadline = changed.Where(r => r.Enabled && r.Calendar).Select(r => Next(r, now, zone, basis)).Min();
        return preview with
        {
            Request = new(replace ? Operation.Replace : Operation.Save)
            {
                Version = state.Version, Settings = settings, Until = deadline,
                Rules = preview.Replacement ?? [.. state.Rules.Select(r => edits.GetValueOrDefault(r.Id, r)), .. preview.Added]
            }
        };
    }

    static ImportPreview Append(State state, ImportPlan input, bool isJson, ImportMode mode, Preferences prefs,
        DateTimeOffset now, TimeZoneInfo zone, IReadOnlySet<Guid>? adjustStarts, Snapshot? basis)
    {
        bool Requested(Schedule rule) => mode == ImportMode.EnableEligible || mode == ImportMode.Preserve && (!isJson || rule.Enabled);
        var from = ResumePreview.CalendarAfter(state, now, basis?.Started.AddSeconds(prefs.StartWait));
        var items = input.Lines.Where(l => !l.IsPreference && l.Rule != null)
            .Select(l => new Candidate(l, Incoming(l, l.Rule!), Identity(l.Rule!, from, zone)));
        var locals = state.Rules.Select(r => (Rule: r, Key: Identity(r, from, zone))).ToArray();
        var ordered = locals.OrderByDescending(p => p.Rule.Enabled).ThenBy(p => p.Key.First ?? DateTimeOffset.MaxValue).ToArray();
        var seen = ordered.ToLookup(p => p.Key, p => p.Rule);
        var bySeries = ordered.Where(p => !p.Rule.RequiresReview && p.Key.First != null).ToLookup(p => p.Key.Series);
        var disabledKeys = locals.Where(p => !p.Rule.Enabled && p.Rule.Trigger == Trigger.Hotkey)
            .ToLookup(p => p.Key.Series.Hotkey, p => p.Rule);
        var fileKeys = new HashSet<Key>();
        var starts = new Dictionary<Guid, ImportStart>();
        List<Candidate> pending = [];
        List<ImportRow> rows = [.. input.Lines.Where(l => !l.IsPreference && l.Rule == null)
            .Select(l => new ImportRow(l, ImportDisposition.Excluded, null, null))];
        foreach (var item in Priority(items))
        {
            var (line, rule, key) = item;
            bool activate = Requested(rule) && CanQuickEnable(rule);
            if (seen.Contains(key) || !fileKeys.Add(key))
            {
                var existing = seen[key].FirstOrDefault();
                rows.Add(activate && existing is { Enabled: true, Monitor: true, Calendar: true } && Planner.Incomplete(basis, existing)
                    ? new(line, ImportDisposition.Duplicate, null, UnverifiedTime) { HistoryIncomplete = true }
                    : activate && existing is { Enabled: false }
                    ? new(line, ImportDisposition.Duplicate, null, DisabledCopy(existing)) { DisabledLocal = true }
                    : new(line, ImportDisposition.Duplicate, null, T("이미 있는 예약 · 제외")));
                continue;
            }
            if (activate && rule.Trigger == Trigger.Hotkey && disabledKeys[key.Series.Hotkey].FirstOrDefault() is { } hotkey)
            {
                rows.Add(new(line, ImportDisposition.Conflict, null, DisabledCopy(hotkey)));
                continue;
            }
            if (activate && key.First is { } first && bySeries.Contains(key.Series))
            {
                var local = bySeries[key.Series].First();
                if (!local.Rule.Enabled)
                {
                    rows.Add(new(line, ImportDisposition.Conflict, null, DisabledCopy(local.Rule)));
                    continue;
                }
                if (local.Key.First is { } overlap)
                {
                    if (rule.Monitor && Planner.Incomplete(basis, local.Rule))
                    {
                        rows.Add(new(line, ImportDisposition.Conflict, null, UnverifiedTime) { HistoryIncomplete = true });
                        continue;
                    }
                    if (first > overlap)
                    {
                        rows.Add(new(line, ImportDisposition.Duplicate, null,
                            T("기존 예약이 {0}부터 실행되어 파일의 {1} 이후 일정과 겹칩니다.", At(overlap, zone), At(first, zone))));
                        continue;
                    }
                    bool selected = false;
                    if (rule is { Action: ActionKind.MonitorOn, Trigger: Trigger.Weekly } && !starts.ContainsKey(local.Rule.Id))
                    {
                        var earlier = local.Rule with { Start = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(first, zone).Date) };
                        if (!Planner.Incomplete(basis, earlier) && Next(earlier, from, zone, basis) == first &&
                            !state.Rules.Any(r => r.Enabled && r.Id != earlier.Id &&
                            Planner.SameTarget(r, earlier) && Planner.Overlap(r, earlier)))
                        {
                            selected = adjustStarts?.Contains(earlier.Id) == true;
                            starts.Add(earlier.Id, new(local.Rule, earlier, first, overlap, selected));
                        }
                    }
                    rows.Add(selected
                        ? new(line, ImportDisposition.Enabled, null, T("‘{0}’의 첫 켜기를 {1}로 앞당깁니다.", local.Rule.Name, At(first, zone)))
                        : new(line, ImportDisposition.Conflict, null,
                            T("파일의 첫 실행은 {0}입니다. {1}부터 기존 예약과 겹쳐 추가하지 않습니다.", At(first, zone), At(overlap, zone))));
                    continue;
                }
            }
            pending.Add(item);
        }

        var current = state.Rules.Select(r => starts.TryGetValue(r.Id, out var edit) && edit.Selected ? edit.After : r).ToArray();
        var enabled = new Validation.Activations(prefs);
        string? error = Validation.All(current, prefs, enabled);
        var activeSeries = new HashSet<Schedule>();
        int count = current.Length;
        foreach (var (line, rule, key) in pending)
        {
            if (count++ >= 256)
            {
                error ??= T("예약은 256개, 시작 지연은 86,400초까지 가능합니다.");
                rows.Add(new(line, ImportDisposition.Excluded, null, error));
                continue;
            }
            var candidate = rule with { Id = Guid.NewGuid(), Revision = 0, Enabled = true };
            var status = Decide(candidate, Requested(rule), enabled, now, zone, out var reason, line, basis);
            if (status == ImportDisposition.Enabled && !activeSeries.Add(key.Series))
            {
                status = ImportDisposition.Conflict;
                reason = T("‘{0}’ 예약이 같은 대상의 다른 예약과 겹칩니다.", rule.Name);
            }
            if (status != ImportDisposition.Enabled) candidate = candidate with { Enabled = false };
            rows.Add(new(line, status, candidate, reason));
        }
        rows.Sort((a, b) => a.Source.Line.CompareTo(b.Source.Line));
        DisplayTimes(rows, current, null, Requested, from, zone, basis);
        var added = rows.Select(r => r.Added).OfType<Schedule>().ToArray();
        error ??= Validation.PreviewError([.. current, .. added], prefs, state);
        return new([.. rows], added, error) { Starts = [.. starts.Values] };
    }

    static string DisabledCopy(Schedule local) =>
        T("‘{0}’ 예약이 꺼져 있습니다. 복사본을 켜지 않습니다. 예약 목록에서 확인하세요.", local.Name);

    static string At(DateTimeOffset at, TimeZoneInfo zone) =>
        TimeZoneInfo.ConvertTime(at, zone).ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);

    static string UnverifiedTime => T("이전 실행 기록을 확인할 수 없어 다음 실행 시각을 알 수 없습니다.");

    static ImportRow HoldOff(ImportRow row, string reason, bool unverified = false) => row with
    {
        Added = row.Added! with { Enabled = false, RequiresReview = true }, HeldOff = true,
        HistoryIncomplete = unverified, FirstDisplay = null, FollowingOn = null,
        Status = ImportDisposition.Conflict, Reason = reason
    };

    // A manual hotkey, a different panel, or a run before the OFF can't stand in
    // for a lost automatic ON. Incomplete history is distinct from an expired slot.
    static void DisplayTimes(List<ImportRow> rows, Schedule[] retained, Schedule[]? before,
        Func<Schedule, bool> requested, DateTimeOffset from, TimeZoneInfo zone, Snapshot? basis)
    {
        static bool On(Schedule r) => r is { Action: ActionKind.MonitorOn, Calendar: true };
        var after = rows.Select(r => r.Added).OfType<Schedule>();
        var removed = (before?.Except(after) ?? []).Where(r => r.Enabled && On(r)).ToLookup(r => r.Display);
        var unverifiedOns = retained.Concat(removed.SelectMany(group => group))
            .Where(r => r.Enabled && On(r) && Planner.Incomplete(basis, r)).Select(r => r.Display).ToHashSet();
        // Check the final local IDs and times, including a Match that reused an ID
        // at a different time. Do this before looking up a date or visiting any OFF.
        for (int i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            if (row.Added is not { Calendar: true, Action: ActionKind.MonitorOn } on ||
                !(on.Enabled || row.Status == ImportDisposition.Conflict) || !Planner.Incomplete(basis, on)) continue;
            unverifiedOns.Add(on.Display);
            if (before == null || !before.Contains(on))
                row = row with { Added = on with { Enabled = false, RequiresReview = true }, Status = ImportDisposition.Conflict };
            rows[i] = row with { HistoryIncomplete = true, Reason = UnverifiedTime };
        }
        List<(int Index, DateTimeOffset Due)> offs = [];
        for (int i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            if (row.Added is not { Monitor: true, Calendar: true } rule || row.HistoryIncomplete) continue;
            if (rule.Action == ActionKind.MonitorOff && (rule.Enabled || row.Status == ImportDisposition.Conflict))
            {
                bool unknown = Planner.Incomplete(basis, rule);
                // A settings-only Match must not turn into a list replacement.
                if ((unknown || unverifiedOns.Contains(rule.Display)) &&
                    (before == null || !before.Contains(rule) || removed.Contains(rule.Display)))
                {
                    rows[i] = HoldOff(row, T("이전 실행 기록을 확인할 수 없어 끄기 후 자동 켜기 시각이 불확실합니다. 끄기를 보류합니다."), true);
                    continue;
                }
                if (unknown)
                {
                    rows[i] = row with { HistoryIncomplete = true, Reason = UnverifiedTime };
                    continue;
                }
            }
            if (!rule.Enabled || Next(rule, from, zone, basis) is not { } due) continue;
            rows[i] = rows[i] with { FirstDisplay = due };
            if (rule.Action == ActionKind.MonitorOff) offs.Add((i, due));
        }
        if (offs.Count == 0) return;
        var lost = rows.Where(r => r.Source.Rule is { } rule && On(rule) && requested(rule) &&
                !rule.RequiresReview && !r.Source.RequiresReview && (r.Added?.Enabled != true || r.Added.SkipUntil > from ||
                    basis?.ClaimedSlots?.Any(c => c.Id == r.Added.Id) == true))
            .Select(r => Plain(r.Source.Rule!)).Distinct().ToLookup(r => r.Display);
        var final = retained.Concat(after).ToArray();
        var recovery = new DisplayRecovery(final, from, zone, basis);
        var automatic = final.Where(r => r.Enabled && On(r)).ToLookup(r => r.Display);
        // Walk OFF times in order. A cached ON remains the first until an OFF
        // reaches it. Revisions of a local rule may share an ID, so key by instance.
        var slots = new Dictionary<Schedule, DateTimeOffset?>(ReferenceEqualityComparer.Instance);
        DateTimeOffset? FirstAfter(IEnumerable<Schedule> candidates, DateTimeOffset due)
        {
            DateTimeOffset? first = null;
            foreach (var on in candidates)
            {
                if (!slots.TryGetValue(on, out var next) || next <= due) slots[on] = next = Next(on, due, zone, basis);
                if (first == null || next < first) first = next;
            }
            return first;
        }
        foreach (var (i, due) in offs.OrderBy(x => x.Due))
        {
            var row = rows[i];
            var off = row.Added!;
            // An unchanged local OFF is already active. Hold it only when matching
            // the file actually takes an existing way back on away.
            var missing = removed[off.Display];
            if (before == null || !before.Contains(off)) missing = missing.Concat(lost[off.Display]);
            if (recovery.Inspect(off, [.. missing.Distinct()]) is { } risk)
            {
                string reason = risk.Describe(zone, file: before == null) + "\n" + T("개별 편집에서 동작을 확인한 후 켜세요.");
                var held = HoldOff(row, reason, risk.Kind == DisplayImpactKind.History) with { Recovery = risk };
                rows[i] = risk.Kind == DisplayImpactKind.Limit
                    ? held with { Status = ImportDisposition.Review, HeldOff = false } : held;
                continue;
            }
            if (unverifiedOns.Contains(off.Display))
            {
                rows[i] = row with { HistoryIncomplete = true, Reason = UnverifiedTime };
                continue;
            }
            var actual = FirstAfter(automatic[off.Display], due);
            rows[i] = row with { FollowingOn = actual };
        }
    }

    /// <summary>
    /// Makes the list match a JSON file. Schedules are matched by what they do and when, never by an ID in the file.
    /// A matched schedule keeps its local ID, revision and temporary skip. An action that needs review stays on only
    /// when Replace saves its local record unchanged, so nothing that needs review is newly turned on.
    /// Importing the same file again reports no changes.
    /// </summary>
    static ImportPreview Replace(State state, ImportPlan input, bool isJson, ImportMode mode, Preferences prefs,
        DateTimeOffset now, TimeZoneInfo zone, Snapshot? basis)
    {
        if (!isJson) return new([], [], T("TXT 파일은 목록에 추가만 할 수 있습니다."));
        var locals = state.Rules;
        var from = ResumePreview.CalendarAfter(state, now, basis?.Started.AddSeconds(prefs.StartWait));
        List<ImportRow> rows = [];
        List<Candidate> incoming = [];
        var firstLine = new Dictionary<Key, int>();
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
            var key = Identity(rule, from, zone);
            if (firstLine.TryGetValue(key, out int first))
            {
                // Two items for one schedule are ambiguous even if only the name or on state differs.
                rows.Add(new(line, ImportDisposition.Duplicate, null, T("{0}번 항목과 같은 예약", first)));
                repeated ??= (first, line.Line);
                continue;
            }
            firstLine[key] = line.Line;
            incoming.Add(new(line, rule, key));
        }
        var invalid = rows.Where(r => r.Status == ImportDisposition.Excluded).Select(r => r.Source.Line).ToArray();
        string? error = invalid.Length > 0
            ? T("{0}번 항목은 변환이 필요해 목록을 바꿀 수 없습니다. 파일을 고친 뒤 다시 가져오세요.",
                string.Join(", ", invalid.Take(5)) + (invalid.Length > 5 ? ", …" : ""))
            : repeated is { } pair ? T("{0}번 항목과 {1}번 항목이 같은 예약입니다. 하나만 남긴 뒤 다시 가져오세요.", pair.First, pair.Again)
            : incoming.Count == 0 && (locals.Length > 0 || prefs == state.Settings) ? T("파일에 예약이 없습니다. 빈 목록으로는 바꿀 수 없습니다.")
            : !state.Paused ? T("목록을 바꾸려면 먼저 자동화를 ‘직접 재개할 때까지’ 일시 중지하세요.")
            : state.Until != null ? T("홈에서 ‘자동 재개 취소’를 누른 뒤 파일을 다시 가져오세요.")
            : null;

        // Match the same schedule first. Among local copies prefer the same name, then the same on state, then list order.
        var used = new bool[locals.Length];
        var match = Enumerable.Repeat(-1, incoming.Count).ToArray();
        var localKeys = locals.Select(r => Identity(r, from, zone)).ToArray();
        var bySeries = Enumerable.Range(0, locals.Length).ToLookup(i => localKeys[i].Series);
        var indices = incoming.Select((item, index) => (item.Line.Line, index)).ToDictionary(x => x.Line, x => x.index);
        var order = Priority(incoming).Select(item => indices[item.Line.Line]).ToArray();
        // Reserve all exact matches before pairing a changed start with the same local series.
        foreach (bool exact in new[] { true, false })
        foreach (int k in order)
        {
            if (match[k] >= 0) continue;
            var rule = incoming[k].Rule;
            int best = -1, score = -1;
            foreach (int i in bySeries[incoming[k].Key.Series])
            {
                if (used[i] || exact && localKeys[i] != incoming[k].Key) continue;
                int s = (locals[i].RequiresReview == rule.RequiresReview ? 4 : 0) +
                    (locals[i].Name == rule.Name ? 2 : 0) + (locals[i].Enabled == rule.Enabled ? 1 : 0);
                if (s > score) (best, score) = (i, s);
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
        // A past start difference and hidden trigger defaults must not create a replacement.
        // An edited schedule takes the file's content under its local ID. A new one gets a new ID.
        Schedule Merge(int k)
        {
            var rule = incoming[k].Rule;
            if (match[k] < 0) return rule with { Id = Guid.NewGuid(), Revision = 0 };
            var local = locals[match[k]];
            // Neither an exact match nor a name/action match constitutes an editor review.
            bool review = local.RequiresReview || rule.RequiresReview;
            var key = localKeys[match[k]];
            if (key.Series == incoming[k].Key.Series)
                return local with { Name = rule.Name, Start = key == incoming[k].Key ? local.Start : rule.Start, RequiresReview = review };
            return rule with { Id = local.Id, Revision = local.Revision, RequiresReview = review };
        }

        var results = new Schedule?[incoming.Count];
        var statuses = new ImportDisposition[incoming.Count];
        var reasons = new string?[incoming.Count];
        var enabled = new Validation.Activations(prefs);
        var activeSeries = new HashSet<Schedule>();
        // A retained disabled shortcut reserves its chord. Updating that very
        // schedule requires the normal local-change confirmation in Match.
        var reserved = order.Where(k => match[k] >= 0 && !locals[match[k]].Enabled &&
                incoming[k].Rule.Trigger == Trigger.Hotkey && localKeys[match[k]].Series.Hotkey == incoming[k].Key.Series.Hotkey)
            .ToLookup(k => incoming[k].Key.Series.Hotkey, k => locals[match[k]]);
        // Schedules that are on now and stay the same keep precedence over anything newly turned on.
        for (int k = 0; k < incoming.Count; k++)
        {
            if (incoming[k].Rule.RequiresReview || match[k] < 0 || locals[match[k]] is not { Enabled: true, RequiresReview: false } local || !Requested(incoming[k].Rule) ||
                localKeys[match[k]] != incoming[k].Key) continue;
            var kept = Merge(k) with { Enabled = true };
            // The service accepts an enabled action that needs review only as the unchanged local record.
            if (!CanQuickEnable(kept) && kept != local) continue;
            if (enabled.TryAdd(kept) is { } problem)
            {
                (results[k], statuses[k], reasons[k]) = (kept with { Enabled = false }, ImportDisposition.Conflict, problem);
                continue;
            }
            (results[k], statuses[k]) = (kept, ImportDisposition.Enabled);
            activeSeries.Add(incoming[k].Key.Series);
        }
        foreach (int k in order)
        {
            if (results[k] != null) continue;
            var candidate = Merge(k) with { Enabled = true };
            if (candidate.Trigger == Trigger.Hotkey && CanQuickEnable(candidate) && Requested(incoming[k].Rule) &&
                reserved[incoming[k].Key.Series.Hotkey].FirstOrDefault(r => r.Id != candidate.Id) is { } disabled)
            {
                (results[k], statuses[k], reasons[k]) = (candidate with { Enabled = false }, ImportDisposition.Conflict, DisabledCopy(disabled));
                continue;
            }
            statuses[k] = Decide(candidate, Requested(incoming[k].Rule), enabled, now, zone, out reasons[k], incoming[k].Line, basis);
            if (statuses[k] == ImportDisposition.Enabled && !activeSeries.Add(incoming[k].Key.Series))
            {
                statuses[k] = ImportDisposition.Conflict;
                reasons[k] = T("‘{0}’ 예약이 같은 대상의 다른 예약과 겹칩니다.", candidate.Name);
            }
            results[k] = statuses[k] == ImportDisposition.Enabled ? candidate : candidate with { Enabled = false };
        }

        List<ImportRow> planned = [.. incoming.Select((item, k) => new ImportRow(item.Line, statuses[k], results[k], reasons[k]))];
        DisplayTimes(planned, [], locals, Requested, from, zone, basis);
        List<ImportEntry> entries = [];
        for (int k = 0; k < incoming.Count; k++)
        {
            var after = planned[k].Added!;
            var before = match[k] < 0 ? null : locals[match[k]];
            var change = before == null ? ImportChange.Add : before == after ? ImportChange.Unchanged : ImportChange.Update;
            bool held = Requested(incoming[k].Rule) && !after.Enabled;
            entries.Add(new(change, incoming[k].Line.Line, before, after, Fields(before, after),
                held || change == ImportChange.Add || after.RequiresReview || planned[k].HistoryIncomplete ? planned[k].Reason : null, held));
            rows.Add(planned[k]);
        }
        for (int i = 0; i < locals.Length; i++)
            if (!used[i]) entries.Add(new(ImportChange.Remove, 0, locals[i], null, ImportFields.None, null));
        var list = entries.All(e => e.Change == ImportChange.Unchanged) ? locals : planned.Select(r => r.Added!).ToArray();
        error ??= Validation.PreviewError(list, prefs, state, Operation.Replace);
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
    // Ignore hidden editor fields. Within one series the first real occurrence
    // distinguishes a missing prefix from a start difference entirely in the past.
    // Temporary skips stay local: compare the underlying series, check skips before enabling OFF.
    readonly record struct Key(Schedule Series, DateTimeOffset? First);
    static Key Identity(Schedule rule, DateTimeOffset now, TimeZoneInfo zone)
    {
        var series = Plain(rule) with
        {
            Start = rule.Trigger switch
            {
                Trigger.Once => rule.Start,
                Trigger.EveryNDays when rule.Interval > 0 => DateOnly.FromDayNumber(rule.Start.DayNumber % rule.Interval),
                _ => default
            },
            Time = rule.Calendar ? rule.Time : default,
            Days = rule.Trigger == Trigger.Weekly ? rule.Days : 0,
            Interval = rule.Trigger == Trigger.EveryNDays ? rule.Interval : 0,
            Minutes = rule.Trigger is Trigger.AfterBoot or Trigger.Idle ? rule.Minutes : 0,
            Hotkey = rule.Trigger == Trigger.Hotkey ? string.Join(",", InputKeys.Chord(rule.Hotkey)) : "",
            Warn = rule.Power && rule.Warn
        };
        return new(series, rule.Calendar ? Next(Portable(rule), now, zone) : null);
    }

    static DateTimeOffset? Next(Schedule rule, DateTimeOffset after, TimeZoneInfo zone, Snapshot? basis = null) =>
        Planner.Available(basis, rule, after, zone)
            .Select(o => (DateTimeOffset?)o.Due).FirstOrDefault();

    sealed record Candidate(ImportLine Line, Schedule Rule, Key Key);
    // Never let a draft, a disabled copy, or a later recurring start displace a
    // requested, usable schedule. Keep file order separately for review and save.
    static IEnumerable<Candidate> Priority(IEnumerable<Candidate> items) => items
        .OrderByDescending(x => CanQuickEnable(x.Rule)).ThenByDescending(x => x.Rule.Enabled)
        .ThenBy(x => x.Key.First ?? DateTimeOffset.MaxValue)
        .ThenByDescending(x => x.Rule.Action == ActionKind.MonitorOn)
        .ThenBy(x => x.Rule.Action).ThenBy(x => x.Rule.Trigger)
        .ThenBy(x => x.Rule.Display, StringComparer.Ordinal).ThenBy(x => x.Rule.Name, StringComparer.Ordinal)
        .ThenBy(x => x.Rule.Value, StringComparer.Ordinal).ThenBy(x => x.Rule.Start)
        .ThenBy(x => x.Rule.Days).ThenBy(x => x.Rule.Interval).ThenBy(x => x.Rule.OnlyDates)
        .ThenBy(x => x.Rule.Dates, StringComparer.Ordinal).ThenBy(x => x.Rule.Hotkey, StringComparer.Ordinal);

    static Schedule Timing(Schedule rule) => Plain(rule) with { Action = default, Value = "", Warn = false, Elevated = false, Force = false };
    static Schedule Effect(Schedule rule) => Plain(rule) with
    {
        Trigger = default, Start = default, Time = default, Days = 0, Interval = 0, Minutes = 0, Hotkey = "", Dates = "", OnlyDates = false
    };
}
