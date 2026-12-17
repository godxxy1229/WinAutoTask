using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using static WinAutoTask.Core.I18n;

namespace WinAutoTask.Desktop;

/// <summary>A single independent field of a 24-hour wall clock. Stepping never changes the date.</summary>
public partial class ClockField : UserControl
{
    int limit;
    internal Action? Changed;
    internal Action<TimeOnly>? PasteTime;
    ClockField? next, previous;
    internal int? Number => Digits.Text.Length is 1 or 2 &&
        int.TryParse(Digits.Text, NumberStyles.None, CultureInfo.InvariantCulture, out int n) && n >= 0 && n < limit ? n : null;

    public ClockField()
    {
        InitializeComponent();
        Digits.TextChanged += (_, _) => Changed?.Invoke();
        DataObject.AddPastingHandler(Digits, Paste);
    }

    internal void Configure(string label, int count, int value, ClockField? next)
    {
        limit = count;
        this.next = next;
        if (next != null) next.previous = this;
        AutomationProperties.SetName(Digits, label);
        AutomationProperties.SetName(Increase, T("{0} 늘리기", label));
        AutomationProperties.SetName(Decrease, T("{0} 줄이기", label));
        Increase.ToolTip = AutomationProperties.GetName(Increase);
        Decrease.ToolTip = AutomationProperties.GetName(Decrease);
        Digits.ToolTip = T("{0} 입력 (00~{1}) · ↑ ↓ 조절", label, count - 1);
        AutomationProperties.SetHelpText(Digits, (string)Digits.ToolTip);
        Set(value);
    }

    internal void Set(int n) => Digits.Text = n.ToString("00", CultureInfo.InvariantCulture);

    void FocusDigits(object sender, MouseButtonEventArgs e)
    {
        if (Digits.IsKeyboardFocused) return;
        e.Handled = true;
        Digits.Focus();
    }

    void SelectDigits(object sender, KeyboardFocusChangedEventArgs e) => Digits.SelectAll();
    void Pad(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (Digits.Text.Length == 1 && Number is int n) Set(n);
    }

    void Step(object sender, RoutedEventArgs e) => Adjust(sender == Increase ? 1 : -1);
    internal void Adjust(int delta)
    {
        int n = Number ?? (delta > 0 ? -1 : 0);
        Set((n + delta + limit) % limit);
        if (Digits.IsKeyboardFocused) Digits.SelectAll();
    }

    void Move(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.None) return;
        switch (e.Key)
        {
            case Key.Up: Adjust(1); break;
            case Key.Down: Adjust(-1); break;
            case Key.PageUp: Adjust(10); break;
            case Key.PageDown: Adjust(-10); break;
            case Key.Left when previous != null: previous.Digits.Focus(); break;
            case Key.Right when next != null: next.Digits.Focus(); break;
            default: return;
        }
        e.Handled = true;
    }

    void TypeDigits(object sender, TextCompositionEventArgs e)
    {
        e.Handled = true;
        // Two digits have already advanced focus. A separator in e.g. 18:30 must not skip minutes.
        if (e.Text == ":")
        {
            if (Digits.Text.Length == 1) next?.Digits.Focus();
            return;
        }
        if (e.Text.Length == 0 || !e.Text.All(char.IsAsciiDigit)) return;
        if (Digits.SelectionLength == 0 && Digits.Text.Length == 2) Digits.SelectAll();
        if (Digits.Text.Length - Digits.SelectionLength + e.Text.Length > 2) return;
        Digits.SelectedText = e.Text;
        Digits.CaretIndex = Digits.Text.Length;
        if (Digits.Text.Length == 2)
        {
            if (Number != null && next != null) next.Digits.Focus();
            else Digits.SelectAll();
        }
    }

    void Paste(object sender, DataObjectPastingEventArgs e)
    {
        e.CancelCommand();
        if (e.DataObject.GetData(DataFormats.UnicodeText) is not string text) return;
        text = text.Trim();
        if (text.Length is 1 or 2 && text.All(char.IsAsciiDigit))
        {
            Digits.Text = text;
            Digits.SelectAll();
        }
        else if (TimeOnly.TryParseExact(text, ["H:mm", "HH:mm", "H:mm:ss", "HH:mm:ss"],
            CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)) PasteTime?.Invoke(time);
    }
}
