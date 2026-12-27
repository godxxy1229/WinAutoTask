using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using WinAutoTask.Core;
using static WinAutoTask.Core.I18n;

namespace WinAutoTask.Desktop;

// Holiday and exception dates of one calendar schedule. The editor keeps distinct days and saves them in the
// canonical DateRules form. Picking, pasting, importing and removing change only the draft until Save.
public partial class Editor
{
    static readonly FontFamily Icons = new("Segoe Fluent Icons, Segoe MDL2 Assets");
    readonly SortedSet<DateOnly> dates = [];
    string? datesText;
    bool importing;
    /// <summary>Offscreen check hook that replaces the TXT file dialog.</summary>
    internal Func<string?>? PickDatesFile;

    void InitDates()
    {
        if (source.Calendar && source.Dates is { Length: > 0 } stored)
        {
            var saved = new SortedSet<DateOnly>();
            if (DateRules.TryParse(stored, out var canonical) && DateList.Read(canonical, saved).Error == null) dates.UnionWith(saved);
            else
            {
                Exceptions.IsExpanded = true;
                ShowDateStatus(T("저장된 날짜 목록을 읽지 못했습니다. 날짜를 다시 추가하세요."), true);
            }
        }
        (source.OnlyDates ? OnlyMode : SkipMode).IsChecked = true;
        SkipMode.Checked += (_, _) => Update();
        OnlyMode.Checked += (_, _) => Update();
        foreach (var picker in new[] { AddFrom, AddTo })
        {
            picker.SelectedDateChanged += (_, _) => Update();
            picker.AddHandler(TextBoxBase.TextChangedEvent, new TextChangedEventHandler((_, _) => Update()), true);
            picker.PreviewKeyDown += PickerKey;
            picker.DateValidationError += (_, _) => ShowDateStatus(T("날짜를 확인하세요."), true);
            DataObject.AddPastingHandler(picker, PasteDates);
        }
        // Opening the section at a small height scrolls it into view. Closing it drops a date that was never added.
        Exceptions.Expanded += (_, _) => Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => Exceptions.BringIntoView());
        Exceptions.Collapsed += (_, _) => { ClearPicker(AddFrom); ClearPicker(AddTo); };
        ShowDates();
    }

    static DatePickerTextBox? Box(DatePicker picker) => picker.Template?.FindName("PART_TextBox", picker) as DatePickerTextBox;
    // DatePicker.SelectedDate lags behind typed text until the field loses focus.
    static string Typed(DatePicker picker) => Box(picker) is { } box ? box.Text.Trim() :
        picker.SelectedDate is DateTime day ? day.ToString("d", Ui.Culture) : "";
    static DateOnly? Picked(DatePicker picker) => DateOnly.TryParse(Typed(picker), Ui.Culture, out var day) ? day : null;
    static void ClearPicker(DatePicker picker)
    {
        picker.SetCurrentValue(DatePicker.SelectedDateProperty, null);
        if (Box(picker) is { } box) box.Text = "";
    }
    static void FocusPicker(DatePicker picker)
    {
        if (Box(picker) is { } box) box.Focus(); else picker.Focus();
    }
    bool PendingDates => Typed(AddFrom).Length > 0 || Typed(AddTo).Length > 0;

    string DatesText()
    {
        if (datesText != null) return datesText;
        var joined = string.Join(",", dates.Select(d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)));
        return datesText = joined.Length > 0 && DateRules.TryParse(joined, out var canonical) ? canonical : joined;
    }

    string DateSummary()
    {
        int n = dates.Count;
        if (n == 0) return T("없음");
        if (OnlyMode.IsChecked == true) return n == 1 ? T("하루에만 실행") : T("{0}일에만 실행", n);
        return n == 1 ? T("하루 건너뜀") : T("{0}일 건너뜀", n);
    }

    /// <summary>Refreshes the date section and returns a problem of the saved list, if any. An unadded pick is checked after the preview.</summary>
    string? CheckDates(Schedule r)
    {
        Exceptions.Visibility = V(r.Calendar);
        OnlyHint.Visibility = V(OnlyMode.IsChecked == true);
        AddDates.IsEnabled = PendingDates;
        ExceptionSummary.Text = DateSummary();
        AutomationProperties.SetHelpText(Exceptions, ExceptionSummary.Text);
        if (!r.Calendar) return null;
        if (r.OnlyDates && r.Dates.Length == 0) return T("실행할 날짜를 하나 이상 추가하세요.");
        return DateRules.TryParse(r.Dates, out var canonical) && canonical == r.Dates ? null : T("날짜 목록을 확인하세요.");
    }

    static Schedule Plain(Schedule r) => r with { Dates = "", OnlyDates = false, SkipUntil = null };

    string NoRunReason(Schedule r, DateTimeOffset now) =>
        Planner.Incomplete(basis, r) ? T("이전 실행 기록을 확인할 수 없어 다음 실행 시각을 알 수 없습니다.") :
        Planner.Next(r, now, TimeZoneInfo.Local).Any() ? T("이미 처리한 예약 시각입니다. 다른 날짜나 시각을 선택하세요.") :
        EditPreview.SkipHidesLastRun(r, now, basis) ? T("건너뛰기로 남은 실행이 없습니다. 예약 목록에서 ‘건너뛰기 취소’를 선택하세요.") :
        r.Dates.Length == 0 && r.SkipUntil == null || !Planner.Next(Plain(r), now, TimeZoneInfo.Local).Any() ? T("미래의 시각을 선택하세요.") :
        r.OnlyDates ? T("목록에서 반복 조건에 맞는 앞으로의 날짜가 없습니다.") : T("건너뛰는 날짜 때문에 다음 실행이 없습니다.");

    /// <summary>Names the runs that exception dates or a temporary skip remove from the preview.</summary>
    void ShowSkipped(Schedule r, DateTimeOffset now, Occurrence[] next, bool valid)
    {
        Skipped.Visibility = Visibility.Collapsed;
        if (!valid || !r.Calendar || r.OnlyDates || r.Dates.Length == 0 && r.SkipUntil == null) return;
        const int scan = 24;
        var limit = next.Length > 0 ? next[^1].Due : DateTimeOffset.MaxValue;
        var kept = next.Select(o => o.Due).ToHashSet();
        var plain = Planner.Next(Plain(r), now, TimeZoneInfo.Local, next.Length + scan).TakeWhile(o => o.Due <= limit).ToArray();
        var days = plain.Where(o => !kept.Contains(o.Due)).Select(o => DateLabel(DateOnly.FromDateTime(o.Due.LocalDateTime))).ToArray();
        if (days.Length == 0) return;
        string list = string.Join("  ·  ", days.Take(2));
        Skipped.Text = plain.Length == next.Length + scan ? T("{0} 등 건너뜀", list) :
            days.Length <= 2 ? T("{0} 건너뜀", list) : T("{0} 외 {1}회 건너뜀", list, days.Length - 2);
        Skipped.Visibility = Visibility.Visible;
    }

    /// <summary>The same date format as the run preview. The year appears only outside the current year.</summary>
    internal static string DateLabel(DateOnly day) =>
        Ui.Local(new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0))), day.Year == DateTime.Today.Year ? "MM.dd (ddd)" : "yyyy-MM-dd (ddd)");

    void ShowDates()
    {
        datesText = null;
        DateChips.Children.Clear();
        var today = DateOnly.FromDateTime(DateTime.Today);
        foreach (var (start, end) in DateList.Runs(dates))
        {
            string label = start == end ? DateLabel(start) : DateLabel(start) + " ~ " + DateLabel(end);
            var text = new TextBlock { Text = label, FontSize = 13, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(11, 0, 2, 0) };
            text.SetResourceReference(TextBlock.ForegroundProperty, end < today ? "Muted" : "Ink");
            var remove = new Button
            {
                Template = (ControlTemplate)FindResource("DialogButton"), Width = 28, Height = 28, MinWidth = 0, MinHeight = 0,
                Padding = new Thickness(0), BorderThickness = new Thickness(0), Background = Brushes.Transparent, Cursor = Cursors.Hand,
                FocusVisualStyle = null, VerticalAlignment = VerticalAlignment.Center,
                Content = new TextBlock { Text = "\uE711", FontFamily = Icons, FontSize = 10 }
            };
            remove.SetResourceReference(Control.ForegroundProperty, "Muted");
            string name = T("{0} 삭제", label);
            AutomationProperties.SetName(remove, name);
            remove.ToolTip = name;
            remove.Click += (_, _) => RemoveDates(start, end, remove);
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(text);
            row.Children.Add(remove);
            var chip = new Border
            {
                CornerRadius = new CornerRadius(15), BorderThickness = new Thickness(1), Padding = new Thickness(0, 1, 2, 1),
                Margin = new Thickness(0, 0, 6, 6), Child = row, Tag = remove, ToolTip = end < today ? T("지난 날짜") : null
            };
            chip.SetResourceReference(Border.BackgroundProperty, "Rail");
            chip.SetResourceReference(Border.BorderBrushProperty, "Line");
            DateChips.Children.Add(chip);
        }
        DateChips.Visibility = V(dates.Count > 0);
        ClearDates.Visibility = V(dates.Count > 0);
    }

    void ShowDateStatus(string message, bool problem)
    {
        DateStatus.Text = message;
        DateStatus.SetResourceReference(TextBlock.ForegroundProperty, problem ? "Alert" : "Muted");
        DateStatus.Visibility = V(message.Length > 0);
        if (message.Length > 0 && AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged))
            UIElementAutomationPeer.CreatePeerForElement(DateStatus)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    void Apply(SortedSet<DateOnly> next, int ignored)
    {
        int added = next.Count - dates.Count;
        dates.UnionWith(next);
        string message = added == 0 ? T("이미 목록에 있는 날짜입니다.") : added == 1 ? T("날짜 하나를 추가했습니다.") : T("날짜 {0}개를 추가했습니다.", added);
        if (ignored > 0) message += " " + (ignored == 1 ? T("읽지 못한 줄 하나는 건너뛰었습니다.") : T("읽지 못한 줄 {0}개는 건너뛰었습니다.", ignored));
        ShowDateStatus(message, false);
        ShowDates();
        Update();
    }

    /// <summary>Adds every date of a pasted text or list. Nothing changes unless the whole text is valid.</summary>
    bool AddDateText(string text)
    {
        var next = new SortedSet<DateOnly>(dates);
        var read = DateList.Read(text, next);
        if (read.Error != null || read.Found == 0)
        {
            ShowDateStatus(read.Error ?? T("가져올 날짜가 없습니다. 2027-01-01 또는 2027-01-01~2027-01-03 형식으로 적으세요."), true);
            return false;
        }
        Apply(next, read.Ignored);
        return true;
    }

    void PickerKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || Keyboard.Modifiers != ModifierKeys.None || ((DatePicker)sender).IsDropDownOpen) return;
        e.Handled = true;
        AddPicked();
    }

    void AddPickedDates(object sender, RoutedEventArgs e) => AddPicked();

    void AddPicked()
    {
        string fromText = Typed(AddFrom), toText = Typed(AddTo);
        DateOnly? from = Picked(AddFrom), to = Picked(AddTo);
        // A list or range typed into the first field is read like a paste.
        if (from == null && fromText.Length > 0 && toText.Length == 0 && DateList.Count(fromText) > 0)
        {
            if (AddDateText(fromText)) { ClearPicker(AddFrom); FocusPicker(AddFrom); }
            return;
        }
        if (fromText.Length > 0 && from == null || toText.Length > 0 && to == null)
        {
            ShowDateStatus(T("날짜를 확인하세요."), true);
            return;
        }
        if ((from ?? to) is not DateOnly start) return;
        var next = new SortedSet<DateOnly>(dates);
        if (DateList.Add(next, start, to ?? start) is { } error)
        {
            ShowDateStatus(error, true);
            return;
        }
        ClearPicker(AddFrom);
        ClearPicker(AddTo);
        Apply(next, 0);
        FocusPicker(AddFrom);
    }

    void PasteDates(object sender, DataObjectPastingEventArgs e)
    {
        if (e.DataObject.GetData(DataFormats.UnicodeText) is not string text) return;
        if (text.Length > DateList.MaxBytes)
        {
            e.CancelCommand();
            ShowDateStatus(T("붙여 넣은 내용이 너무 깁니다."), true);
            return;
        }
        // A single date is pasted into the field as usual.
        if (!DateList.IsList(text)) return;
        e.CancelCommand();
        if (AddDateText(text)) ClearPicker((DatePicker)sender);
    }

    void RemoveDates(DateOnly start, DateOnly end, Button button)
    {
        int index = DateChips.Children.OfType<FrameworkElement>().TakeWhile(chip => chip.Tag != button).Count();
        dates.RemoveWhere(d => d >= start && d <= end);
        ShowDateStatus("", false);
        ShowDates();
        Update();
        // The pressed button is gone. Keep keyboard users in the list.
        DateChips.UpdateLayout();
        var buttons = DateChips.Children.OfType<FrameworkElement>().Select(chip => chip.Tag).OfType<Button>().ToArray();
        if (buttons.Length > 0) buttons[Math.Min(index, buttons.Length - 1)].Focus(); else FocusPicker(AddFrom);
    }

    void ClearAllDates(object sender, RoutedEventArgs e)
    {
        if (dates.Count == 0) return;
        if (dates.Count > 1 && !Dialogs.Ask(this, T("날짜 지우기"), T("목록의 날짜 {0}개를 모두 지울까요?", dates.Count), T("모두 지우기"), DialogTone.Warning)) return;
        dates.Clear();
        ShowDateStatus(T("목록을 비웠습니다."), false);
        ShowDates();
        Update();
        FocusPicker(AddFrom);
    }

    async void ImportDatesFile(object sender, RoutedEventArgs e)
    {
        string? path;
        if (Application.Current is App { OffscreenCheck: true }) path = PickDatesFile?.Invoke();
        else
        {
            var file = new OpenFileDialog { Filter = T("텍스트 파일") + "|*.txt", CheckFileExists = true };
            path = file.ShowDialog(this) == true ? file.FileName : null;
        }
        if (path != null) await ImportDates(path);
    }

    /// <summary>Adds the dates of an offline holiday list. Reads at most 64 KiB and changes nothing when a line is invalid.</summary>
    internal async Task ImportDates(string path)
    {
        if (importing) return;
        importing = true;
        ImportList.IsEnabled = false;
        try
        {
            string text;
            try { text = await DateList.ReadFile(path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException
                or ArgumentException or System.Security.SecurityException)
            {
                ShowDateStatus(ex is InvalidDataException ? ex.Message : T("파일을 읽을 수 없습니다."), true);
                return;
            }
            if (IsVisible) AddDateText(text);
        }
        finally
        {
            importing = false;
            ImportList.IsEnabled = true;
        }
    }
}

/// <summary>
/// Reads dates from pasted text or an offline holiday list. A line may hold several yyyy-MM-dd dates or
/// yyyy-MM-dd~yyyy-MM-dd ranges between names. Dots and slashes may also separate the parts. Text after # is a note.
/// </summary>
internal static partial class DateList
{
    internal const int MaxDates = DateRules.Limit, MaxBytes = 64 * 1024;
    internal readonly record struct Outcome(int Found, int Ignored, string? Error);

    [GeneratedRegex(@"(?<![0-9])([0-9]{4})([-./])([0-9]{1,2})\2([0-9]{1,2})(?![0-9])(?:\s*[~～〜]\s*([0-9]{4})([-./])([0-9]{1,2})\6([0-9]{1,2})(?![0-9]))?",
        RegexOptions.CultureInvariant)]
    private static partial Regex Token();

    internal static int Count(string text) => Token().Count(text);

    internal static bool IsList(string text)
    {
        var found = Token().Matches(text);
        return found.Count > 1 || found.Count == 1 && found[0].Groups[5].Success;
    }

    /// <summary>Adds the dates of every line to <paramref name="into"/>. Stops at the first invalid date or past the limit.</summary>
    internal static Outcome Read(string text, SortedSet<DateOnly> into)
    {
        var lines = text.Split('\n');
        int found = 0, ignored = 0;
        for (int i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            int note = line.IndexOf('#');
            if (note >= 0) line = line[..note];
            var tokens = Token().Matches(line);
            if (tokens.Count == 0)
            {
                if (!string.IsNullOrWhiteSpace(line)) ignored++;
                continue;
            }
            foreach (Match token in tokens)
            {
                found++;
                // A malformed range must not silently turn into a single holiday.
                var left = line.AsSpan(0, token.Index).TrimEnd();
                var right = line.AsSpan(token.Index + token.Length).TrimStart();
                if (left is [.., '~' or '～' or '〜'] || right is ['~' or '～' or '〜', ..])
                    return new(found, ignored, T("{0}번째 줄", i + 1) + " · " + T("날짜를 확인하세요."));
                DateOnly? start = Day(token, 1), end = token.Groups[5].Success ? Day(token, 5) : start;
                string? error = start is DateOnly a && end is DateOnly b ? Add(into, a, b) : T("날짜를 확인하세요.");
                if (error != null) return new(found, ignored, lines.Length > 1 ? T("{0}번째 줄", i + 1) + " · " + error : error);
            }
        }
        return new(found, ignored, null);
    }

    static DateOnly? Day(Match token, int group)
    {
        int Part(int offset) => int.Parse(token.Groups[group + offset].Value, NumberStyles.None, CultureInfo.InvariantCulture);
        int year = Part(0), month = Part(2), day = Part(3);
        return year >= 1 && month is >= 1 and <= 12 && day >= 1 && day <= DateTime.DaysInMonth(year, month) ? new DateOnly(year, month, day) : null;
    }

    /// <summary>Adds an inclusive range in either order. Returns a message when a day is outside 2000~2099 or the list would exceed the limit.</summary>
    internal static string? Add(SortedSet<DateOnly> into, DateOnly start, DateOnly end)
    {
        if (end < start) (start, end) = (end, start);
        if (start.Year < 2000 || end.Year > 2099) return T("2000~2099년 날짜만 지정할 수 있습니다.");
        if (end.DayNumber - start.DayNumber >= MaxDates) return Limit;
        for (var day = start; day <= end; day = day.AddDays(1))
            if (into.Add(day) && into.Count > MaxDates) return Limit;
        return null;
    }

    static string Limit => T("날짜는 최대 {0}일까지 지정할 수 있습니다.", MaxDates);

    /// <summary>Consecutive days as inclusive ranges, in order.</summary>
    internal static IEnumerable<(DateOnly Start, DateOnly End)> Runs(IEnumerable<DateOnly> days)
    {
        DateOnly? first = null, last = null;
        foreach (var day in days)
        {
            if (last is DateOnly previous && day.DayNumber == previous.DayNumber + 1) { last = day; continue; }
            if (first is DateOnly open) yield return (open, last!.Value);
            first = last = day;
        }
        if (first is DateOnly final) yield return (final, last!.Value);
    }

    /// <summary>Reads a small local text file. UTF-8, UTF-16 with a byte order mark and ASCII-compatible code pages are accepted.</summary>
    internal static async Task<string> ReadFile(string path)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (stream.Length > MaxBytes) throw TooLarge();
        var buffer = new byte[MaxBytes + 1];
        int total = 0;
        while (total < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(total));
            if (read == 0) break;
            total += read;
        }
        if (total > MaxBytes) throw TooLarge();
        using var reader = new StreamReader(new MemoryStream(buffer, 0, total), new UTF8Encoding(false, false), detectEncodingFromByteOrderMarks: true);
        return await reader.ReadToEndAsync();
    }

    static InvalidDataException TooLarge() => new(T("64 KiB 이하 TXT 파일만 가져올 수 있습니다."));
}
