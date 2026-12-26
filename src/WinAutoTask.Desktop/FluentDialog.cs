using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using WinAutoTask.Core;
using static WinAutoTask.Core.I18n;
namespace WinAutoTask.Desktop;

/// <summary>Purpose of a dialog. It sets the icon, the accent colour and which button starts with focus.</summary>
internal enum DialogTone { Info, Question, Warning, Danger }

/// <summary>
/// Owner modal dialog in the style of a Fluent ContentDialog. The title row and the button row stay in place while the
/// message and any input scroll. Escape and the close box always cancel. Confirmations start with focus on Cancel and
/// no button reacts to Enter unless it has focus, so a risky action is never confirmed by accident.
/// A CheckBox input must be ticked before the primary button is enabled.
/// </summary>
internal sealed class FluentDialog : Window
{
    readonly IInputElement? restore;
    readonly bool notice;
    bool accepted, modal;
    internal DialogTone Tone { get; }
    internal Button PrimaryButton { get; }
    internal Button? CancelButton { get; }
    internal FrameworkElement? Input { get; }
    readonly DockPanel head = new() { Margin = new Thickness(24, 22, 24, 0) };
    /// <summary>True only when the primary button was used and any CheckBox input is ticked.</summary>
    internal bool Confirmed => accepted && (Input is not CheckBox gate || gate.IsChecked == true);

    /// <param name="cancel">Cancel button text. Null makes a notice with one button that both closes and cancels.</param>
    internal FluentDialog(Window? owner, string title, string message, string primary, string? cancel = null,
        DialogTone tone = DialogTone.Info, FrameworkElement? input = null, double width = 480)
    {
        Tone = tone; Input = input; notice = cancel == null;
        restore = Keyboard.FocusedElement;
        var area = SystemParameters.WorkArea;
        if (owner is { IsLoaded: true }) Owner = owner;
        Title = title;
        WindowStartupLocation = Owner != null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen;
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.CanResize;
        WindowStyle = WindowStyle.SingleBorderWindow;
        Width = Math.Min(Math.Max(width, 360), area.Width - 32);
        MinWidth = Math.Min(340, area.Width - 32);
        MaxWidth = area.Width;
        MinHeight = Math.Min(220, area.Height - 32);
        MaxHeight = area.Height - 16;
        SizeToContent = SizeToContent.Height;
        UseLayoutRounding = true;
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
        if (owner != null) { FontFamily = owner.FontFamily; Language = owner.Language; FlowDirection = owner.FlowDirection; }
        FontSize = 14;
        SetResourceReference(BackgroundProperty, "Card");
        SetResourceReference(ForegroundProperty, "Ink");
        AutomationProperties.SetName(this, title);
        AutomationProperties.SetHelpText(this, message);

        // Title row with a calm icon. The icon reports the tone to screen readers.
        var icon = new TextBlock
        {
            Text = tone switch { DialogTone.Warning => "\uE7BA", DialogTone.Danger => "\uE783", DialogTone.Question => "\uE9CE", _ => "\uE946" },
            FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
            FontSize = 22, Margin = new Thickness(0, 2, 14, 0), VerticalAlignment = VerticalAlignment.Top
        };
        icon.SetResourceReference(TextBlock.ForegroundProperty, tone is DialogTone.Warning or DialogTone.Danger ? "Alert" : "Blue");
        AutomationProperties.SetName(icon, tone switch
        {
            DialogTone.Warning => T("주의"), DialogTone.Danger => T("위험"), DialogTone.Question => T("질문"), _ => T("정보")
        });
        var heading = new TextBlock { Text = title, FontSize = 20, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetHeadingLevel(heading, AutomationHeadingLevel.Level1);
        DockPanel.SetDock(icon, Dock.Left);
        head.Children.Add(icon); head.Children.Add(heading);

        // Scrolling body. The message text can be selected and copied.
        var body = new StackPanel { Margin = new Thickness(24, 12, 24, 20) };
        var text = new TextBox
        {
            Text = message, IsReadOnly = true, TextWrapping = TextWrapping.Wrap, BorderThickness = new Thickness(0),
            Background = Brushes.Transparent, Padding = new Thickness(0), IsTabStop = false, Focusable = true,
            Cursor = Cursors.Arrow, FontSize = 14
        };
        text.SetResourceReference(TextBox.ForegroundProperty, "Ink");
        text.SetResourceReference(TextBox.SelectionBrushProperty, "Blue");
        text.SetResourceReference(FocusVisualStyleProperty, "KeyboardRing");
        AutomationProperties.SetName(text, message);
        body.Children.Add(text);
        if (tone == DialogTone.Danger)
        {
            // The same warning applies to both deletion and replacement by a backup.
            var strip = new Border { CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1), Padding = new Thickness(12, 9, 12, 9), Margin = new Thickness(0, 16, 0, 0) };
            strip.SetResourceReference(Border.BackgroundProperty, "Hint");
            strip.SetResourceReference(Border.BorderBrushProperty, "Alert");
            var warn = new TextBlock { Text = T("현재 데이터가 변경됩니다. 내용을 확인한 뒤 진행하세요."), TextWrapping = TextWrapping.Wrap, FontWeight = FontWeights.SemiBold };
            warn.SetResourceReference(TextBlock.ForegroundProperty, "Alert");
            strip.Child = warn;
            body.Children.Add(strip);
        }
        if (input != null)
        {
            if (input.Parent is Panel old) old.Children.Remove(input);
            input.Margin = new Thickness(0, 18, 0, 0);
            if (input is Control c) c.MinHeight = Math.Max(c.MinHeight, 32);
            body.Children.Add(input);
        }
        var scroll = new ScrollViewer
        {
            Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Focusable = false, PanningMode = PanningMode.VerticalOnly
        };
        // Short notices need no extra tab stop. In a long warning the message can be
        // focused, read and copied without a mouse. Leave the input's own keys alone.
        scroll.ScrollChanged += (_, _) => text.IsTabStop = scroll.ScrollableHeight > 0;
        void ScrollBody(object sender, KeyEventArgs e)
        {
            if (Keyboard.Modifiers != ModifierKeys.None || scroll.ScrollableHeight <= 0) return;
            switch (e.Key)
            {
                case Key.PageDown: scroll.PageDown(); break;
                case Key.PageUp: scroll.PageUp(); break;
                case Key.Down: scroll.LineDown(); break;
                case Key.Up: scroll.LineUp(); break;
                case Key.Home: scroll.ScrollToTop(); break;
                case Key.End: scroll.ScrollToBottom(); break;
                default: return;
            }
            e.Handled = true;
        }

        // Persistent footer. Cancel sits on the right as in Windows dialogs, the named action before it.
        PrimaryButton = MakeButton(primary, tone == DialogTone.Danger ? "Alert" : "Blue", true);
        PrimaryButton.Click += (_, _) => { accepted = true; if (modal) DialogResult = true; else Close(); };
        var buttons = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        buttons.KeyDown += ScrollBody;
        buttons.Children.Add(PrimaryButton);
        if (notice) PrimaryButton.IsCancel = true;
        else
        {
            CancelButton = MakeButton(cancel!, null, false);
            CancelButton.IsCancel = true;
            CancelButton.Margin = new Thickness(8, 4, 0, 4);
            buttons.Children.Add(CancelButton);
        }
        if (input is CheckBox gate)
        {
            if (gate.Content is TextBlock label && string.IsNullOrEmpty(AutomationProperties.GetName(gate)))
                AutomationProperties.SetName(gate, label.Text);
            PrimaryButton.IsEnabled = gate.IsChecked == true;
            gate.Checked += (_, _) => PrimaryButton.IsEnabled = true;
            gate.Unchecked += (_, _) => PrimaryButton.IsEnabled = false;
        }
        var footer = new Border { Padding = new Thickness(24, 14, 24, 16), BorderThickness = new Thickness(0, 1, 0, 0), Child = buttons };
        footer.SetResourceReference(Border.BackgroundProperty, "Canvas");
        footer.SetResourceReference(Border.BorderBrushProperty, "Line");

        var root = new Grid();
        root.SetResourceReference(Panel.BackgroundProperty, "Card");
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetRow(scroll, 1); Grid.SetRow(footer, 2);
        root.Children.Add(head); root.Children.Add(scroll); root.Children.Add(footer);
        Content = root;

        Loaded += (_, _) =>
        {
            DialogPlacement.Fit(this);
            SizeChanged += (_, _) => DialogPlacement.Fit(this);
            DpiChanged += (_, _) => Dispatcher.InvokeAsync(() => DialogPlacement.Fit(this));
            // After the first layout the user may resize freely. The body scrolls when the window is short.
            SizeToContent = SizeToContent.Manual;
            (notice ? PrimaryButton : CancelButton!).Focus();
            Motion.Dialog(this);
        };
        Closed += (_, _) => RestoreFocus();
    }

    /// <summary>Pin a compact summary below the title. The full, copyable message remains in the body.</summary>
    internal FluentDialog WithSummary(string? summary)
    {
        if (string.IsNullOrWhiteSpace(summary)) return this;
        var line = new TextBlock { Text = summary, TextWrapping = TextWrapping.Wrap, FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 4, 0, 0) };
        line.SetResourceReference(TextBlock.ForegroundProperty, "Alert");
        AutomationProperties.SetName(line, summary);
        DockPanel.SetDock(line, Dock.Bottom);
        head.Children.Insert(1, line);
        AutomationProperties.SetHelpText(CancelButton ?? PrimaryButton, summary);
        return this;
    }

    // Count the reviewed items directly. Names, display language and the body's list limits
    // never affect the pinned warning, even if the operator resizes the dialog.
    internal static string? ResumeSummary(ResumePreview preview)
    {
        int power = preview.Power.Length, missing = preview.DisplayOns.Count(d => d.Plan.Automatic == null);
        if (power == 0 && missing == 0) return null;
        string first = power > 0 ? T("전원 작업 {0}건", power) : "";
        return missing == 0 ? first : (power > 0 ? first + " · " : "") + T("자동 켜기 없음 {0}건", missing);
    }

    Button MakeButton(string label, string? fill, bool primary)
    {
        var b = new Button
        {
            Content = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center },
            MinWidth = 104, MinHeight = 36, Padding = new Thickness(16, 6, 16, 6), Margin = new Thickness(0, 4, 0, 4),
            BorderThickness = new Thickness(1), Template = (ControlTemplate)FindResource("DialogButton"), Cursor = Cursors.Hand, FontWeight = primary ? FontWeights.SemiBold : FontWeights.Normal,
            FocusVisualStyle = null
        };
        AutomationProperties.SetName(b, label);
        if (fill != null)
        {
            b.SetResourceReference(BackgroundProperty, fill);
            b.SetResourceReference(BorderBrushProperty, fill);
            b.SetResourceReference(ForegroundProperty, "Card");
        }
        else
        {
            b.SetResourceReference(BackgroundProperty, "Card");
            b.SetResourceReference(BorderBrushProperty, "Line");
            b.SetResourceReference(ForegroundProperty, "Ink");
        }
        return b;
    }

    void RestoreFocus()
    {
        if (restore is UIElement { IsVisible: true, IsEnabled: true, Focusable: true } e) e.Focus();
        else if (Application.Current is not App { OffscreenCheck: true }) Owner?.Activate();
    }

    /// <summary>Shows the dialog modally and returns <see cref="Confirmed"/>. Uses the offscreen hook when one is set.</summary>
    internal bool Ask()
    {
        if (Dialogs.Present is { } present)
        {
            bool? hooked = present(this);
            if (hooked == true) accepted = true;
            return hooked == true && (Input is not CheckBox gate || gate.IsChecked == true);
        }
        modal = true;
        ShowDialog();
        return Confirmed;
    }
}
