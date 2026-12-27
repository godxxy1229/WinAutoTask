using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows.Forms.Automation;
using Microsoft.Win32;
using WinAutoTask.Core;
using static WinAutoTask.Core.I18n;

namespace WinAutoTask.Agent;

static class Countdown
{
    public static async Task<DialogResult> ShowAsync(Dispatch job, CancellationToken ct, Func<bool> available)
    {
        using var view = new CountdownForm(job, CountdownPalette.Current());
        if (!available() || ct.IsCancellationRequested || DateTimeOffset.UtcNow >= job.Expires) return DialogResult.Abort;
        view.Show();
        return await view.RunAsync(ct, available);
    }
}

enum CountdownTheme { Light, Dark, Contrast }

// Fluent 2 neutral, caution and accent colors. High contrast uses only system colors.
sealed record CountdownPalette(CountdownTheme Theme, Color Back, Color Footer, Color Text, Color Muted, Color Caution, Color Track, Color Accent, Color OnAccent, Color Control, Color Stroke)
{
    public static CountdownPalette Current() => For(SystemInformation.HighContrast ? CountdownTheme.Contrast : AppsDark() ? CountdownTheme.Dark : CountdownTheme.Light);
    static bool AppsDark()
    {
        try { return Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1) is 0; }
        catch (Exception) { return false; }
    }
    static Color C(int rgb) => Color.FromArgb(255, Color.FromArgb(rgb));
    // Settings > Accessibility > Text size, read per dialog so a long-running agent follows later changes.
    public static float TextScale()
    {
        try { return Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Accessibility", "TextScaleFactor", 100) is int v ? v / 100f : 1f; }
        catch (Exception) { return 1f; }
    }
    public static CountdownPalette For(CountdownTheme theme) => theme switch
    {
        CountdownTheme.Dark => new(theme, C(0x2B2B2B), C(0x202020), C(0xFFFFFF), C(0xC5C5C5), C(0xFCE100), C(0x484848), C(0x60CDFF), C(0x000000), C(0x373737), C(0x484848)),
        CountdownTheme.Contrast => new(theme, SystemColors.Window, SystemColors.Window, SystemColors.WindowText, SystemColors.WindowText, SystemColors.WindowText,
            SystemColors.GrayText, SystemColors.Highlight, SystemColors.HighlightText, SystemColors.ButtonFace, SystemColors.WindowText),
        _ => new(theme, C(0xFFFFFF), C(0xF3F3F3), C(0x1A1A1A), C(0x5D5D5D), C(0x9D5D00), C(0xE0E0E0), C(0x005FB8), C(0xFFFFFF), C(0xFBFBFB), C(0xD1D1D1))
    };
    public static Color Mix(Color a, Color b, float t) => Color.FromArgb((int)(a.R + (b.R - a.R) * t), (int)(a.G + (b.G - a.G) * t), (int)(a.B + (b.B - a.B) * t));
    public static GraphicsPath Round(Rectangle r, int radius)
    {
        var path = new GraphicsPath();
        int d = Math.Max(1, Math.Min(radius * 2, Math.Min(r.Width, r.Height)));
        path.AddArc(r.X, r.Y, d, d, 180, 90); path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90); path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }
}

// Sizes are Fluent type ramp and spacing values at 96 DPI, scaled by DPI and the Windows text size setting.
sealed class CountdownForm : Form
{
    static readonly string? IconFamily = new[] { "Segoe Fluent Icons", "Segoe MDL2 Assets" }.FirstOrDefault(name => { using var f = new Font(name, 10); return f.Name == name; });
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(nint hwnd, int attribute, ref int value, int size);
    readonly Dispatch job;
    readonly CountdownPalette palette;
    readonly Func<DateTimeOffset> clock;
    readonly TaskCompletionSource<DialogResult> choice = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly Label glyph = NewLabel("glyph"), heading = NewLabel("heading"), count = NewLabel("count"), body = NewLabel("body"), due = NewLabel("due");
    // The title bar X, Alt+F4 and Esc all mean cancel. The dialog says so instead of leaving it to be found out.
    readonly Label hint = NewLabel("hint");
    readonly Meter meter;
    readonly Panel footer = new() { Name = "footer" };
    internal readonly FluentButton Cancel, Defer;
    readonly bool fixedScale;
    readonly float textScale;
    readonly Size work;
    float ratio, total;
    List<Font> fonts = [];
    internal int Seconds { get; private set; }

    public CountdownForm(Dispatch job, CountdownPalette palette, float? dpi = null, float? text = null, Size? work = null, Func<DateTimeOffset>? clock = null)
    {
        this.job = job; this.palette = palette; this.clock = clock ?? (() => DateTimeOffset.UtcNow);
        fixedScale = dpi != null;
        ratio = dpi ?? DeviceDpi / 96f;
        textScale = Math.Clamp(text ?? CountdownPalette.TextScale(), 1f, 2.25f);
        this.work = work ?? Screen.FromPoint(MousePosition).WorkingArea.Size;
        SuspendLayout();
        Text = AccessibleName = T("WinAutoTask · 전원 예약");
        AccessibleRole = AccessibleRole.Dialog;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = ShowIcon = false;
        StartPosition = FormStartPosition.CenterScreen;
        TopMost = true;
        AutoScaleMode = AutoScaleMode.None;
        BackColor = palette.Back; ForeColor = palette.Text;
        string action = T(job.Rule.Label);
        glyph.Text = "\uE7E8"; glyph.Visible = IconFamily != null; glyph.ForeColor = palette.Caution;
        glyph.AccessibleRole = AccessibleRole.Graphic; glyph.AccessibleName = action;
        heading.Text = action;
        count.ForeColor = palette.Caution;
        body.Text = Message(0).Split('\n')[^1].Trim();
        due.Text = T("예정 시각") + "  " + job.Expires.ToLocalTime().ToString("T", CultureInfo.CurrentCulture);
        due.ForeColor = palette.Muted;
        hint.Text = T("이 창을 닫거나 Esc 키를 누르면 이번 예약이 취소됩니다.");
        hint.ForeColor = palette.Muted;
        meter = new Meter(palette) { Name = "meter" };
        Defer = new FluentButton(palette, false) { Name = "defer", Text = T("10분 연기"), Enabled = !job.Deferred, TabIndex = 0 };
        Cancel = new FluentButton(palette, true) { Name = "cancel", Text = T("이번 예약 취소"), TabIndex = 1 };
        footer.BackColor = palette.Footer;
        footer.Controls.AddRange([Defer, Cancel]);
        footer.Paint += PaintFooterEdge;
        AccessibleDescription = Cancel.AccessibleDescription = hint.Text;
        Controls.AddRange([glyph, heading, count, meter, body, due, hint, footer]);
        CancelButton = Cancel;
        ActiveControl = Cancel;
        Cancel.Click += (_, _) => choice.TrySetResult(DialogResult.Cancel);
        Defer.Click += (_, _) => { if (Defer.Enabled && !job.Deferred) choice.TrySetResult(DialogResult.Retry); };
        Tick(job.Expires - this.clock());
        Fit();
        ResumeLayout(false);
    }
    static Label NewLabel(string name) => new() { Name = name, AutoSize = false, UseMnemonic = false };
    string Message(int seconds) => T("{0}초 후 {1} 예정입니다.\n현재 작업을 저장하세요.", seconds, heading.Text);

    // A click is checked first, then session loss or cancellation, then the real deadline.
    internal async Task<DialogResult> RunAsync(CancellationToken ct, Func<bool> available, int interval = 150)
    {
        while (!choice.Task.IsCompleted)
        {
            if (ct.IsCancellationRequested || !available()) return DialogResult.Abort;
            var left = job.Expires - clock();
            if (left <= TimeSpan.Zero) return DialogResult.OK;
            Tick(left);
            await Task.Delay(interval);
        }
        return await choice.Task;
    }
    internal void Tick(TimeSpan left)
    {
        if (total <= 0) total = Math.Max(60f, (float)left.TotalSeconds);
        meter.Show((float)(left.TotalSeconds / total));
        int seconds = Math.Max(1, (int)Math.Ceiling(left.TotalSeconds));
        if (seconds == Seconds) return;
        Seconds = seconds;
        count.Text = T("{0}초", seconds);
        count.AccessibleName = meter.AccessibleName = Message(seconds).Replace('\n', ' ');
        if (seconds is 30 or 10) Announce();
    }
    void Announce(string more = "")
    {
        if (IsHandleCreated && Visible)
            count.AccessibilityObject.RaiseAutomationNotification(AutomationNotificationKind.Other, AutomationNotificationProcessing.ImportantMostRecent, (count.AccessibleName + " " + more).Trim());
    }
    // Large text shrinks in steps only when the dialog would not fit the work area height.
    int HeightLimit => work.Height - (int)Math.Round(56 * ratio);
    void Fit()
    {
        for (float t = textScale; ; t = Math.Max(1f, t - 0.25f))
        {
            Arrange(t);
            if (ClientSize.Height <= HeightLimit || t <= 1f) return;
        }
    }
    void Arrange(float t)
    {
        float s = ratio;
        int S(float v) => (int)Math.Round(v * s);
        bool korean = I18n.IsKorean;
        string regular = korean ? "Malgun Gothic" : "Segoe UI", strong = korean ? "Malgun Gothic" : "Segoe UI Semibold";
        var weight = korean ? FontStyle.Bold : FontStyle.Regular;
        var old = fonts; fonts = [];
        Font F(string family, float px, FontStyle style = FontStyle.Regular) { var f = new Font(family, px * s, style, GraphicsUnit.Pixel); fonts.Add(f); return f; }
        heading.Font = F(strong, 20 * t, weight);
        count.Font = F(strong, 40 * Math.Min(t, 1.5f), weight);
        body.Font = F(regular, 14 * t);
        due.Font = hint.Font = F(regular, 12 * t);
        if (IconFamily != null) glyph.Font = F(IconFamily, 24 * t);
        Defer.Font = Cancel.Font = F(regular, 14 * t);
        foreach (var f in old) f.Dispose();
        Defer.Ratio = Cancel.Ratio = s;

        int pad = S(24), gap = S(8), inset = Defer.Inset;
        Size a = TextRenderer.MeasureText(Defer.Text, Defer.Font), b = TextRenderer.MeasureText(Cancel.Text, Cancel.Font);
        int bw = Math.Max(S(120), Math.Max(a.Width, b.Width) + S(24)) + 2 * inset;
        int bh = Math.Max(S(32), Math.Max(a.Height, b.Height) + S(10)) + 2 * inset;
        int avail = Math.Max(S(280), work.Width - 2 * pad - S(48));
        bool stack = 2 * bw + gap > avail;
        int w = Math.Min(avail, Math.Max(stack ? bw : 2 * bw + gap, (int)(S(400) * Math.Min(t, 1.5f))));
        int x = pad, y = pad;
        var gs = IconFamily != null ? glyph.GetPreferredSize(Size.Empty) : Size.Empty;
        int hx = x + (gs.Width > 0 ? gs.Width + S(12) : 0), hw = w - (hx - x);
        int hh = heading.GetPreferredSize(new Size(hw, 0)).Height, row = Math.Max(hh, gs.Height);
        glyph.Bounds = new(x, y + (row - gs.Height) / 2, gs.Width, gs.Height);
        heading.Bounds = new(hx, y + (row - hh) / 2, hw, hh);
        y = Place(count, y + row + S(12), S(4));
        meter.Bounds = new(x, y, w, Math.Max(2, S(4)));
        y = Place(body, meter.Bottom + S(16), S(4));
        y = Place(due, y, S(4));
        y = Place(hint, y, pad);
        int fp = pad - inset, bgap = Math.Max(0, gap - 2 * inset);
        int fh = 2 * fp + (stack ? 2 * bh + bgap : bh);
        footer.Bounds = new(0, y, w + 2 * pad, fh);
        if (stack) { Defer.Bounds = new(fp, fp, w + 2 * inset, bh); Cancel.Bounds = new(fp, fp + bh + bgap, w + 2 * inset, bh); }
        else { Cancel.Bounds = new(footer.Width - fp - bw, fp, bw, bh); Defer.Bounds = new(Cancel.Left - bgap - bw, fp, bw, bh); }
        ClientSize = new(footer.Width, y + fh);
        int Place(Label label, int top, int after)
        {
            int h = label.GetPreferredSize(new Size(w, 0)).Height;
            label.Bounds = new(x, top, w, h);
            return top + h + after;
        }
    }
    void PaintFooterEdge(object? sender, PaintEventArgs e)
    {
        using var pen = new Pen(palette.Stroke);
        e.Graphics.DrawLine(pen, 0, 0, footer.Width, 0);
    }
    // Used by --check-countdown. Reports layout and keyboard problems without creating a window handle.
    internal IEnumerable<string> Problems()
    {
        if (ClientSize.Width > work.Width) yield return "wider than work area";
        if (ClientSize.Height > HeightLimit) yield return "taller than work area";
        Control[] stackOrder = [heading, count, meter, body, due, hint, footer];
        for (int i = 1; i < stackOrder.Length; i++)
            if (stackOrder[i].Top < stackOrder[i - 1].Bottom) yield return "overlap " + stackOrder[i].Name;
        foreach (Control c in Controls.Cast<Control>().Concat(footer.Controls.Cast<Control>()))
        {
            if (c == glyph && IconFamily == null) continue;
            if (c.Width <= 0 || c.Height <= 0 || !c.Parent!.ClientRectangle.Contains(c.Bounds)) yield return "clipped " + c.Name;
            if (c is Label l && l.GetPreferredSize(new Size(l.Width, 0)) is var p && (p.Height > l.Height || p.Width > l.Width)) yield return "text cut " + c.Name;
            if (c is Button btn && TextRenderer.MeasureText(btn.Text, btn.Font) is var m && (m.Width + 2 * Defer.Inset > btn.Width || m.Height + 2 * Defer.Inset > btn.Height)) yield return "button text cut " + c.Name;
        }
        if (Defer.Bounds.IntersectsWith(Cancel.Bounds)) yield return "buttons overlap";
        if (CancelButton != Cancel || ActiveControl != Cancel || Defer.TabIndex >= Cancel.TabIndex || !Cancel.TabStop) yield return "keyboard";
        if (!TopMost || MinimizeBox || MaximizeBox || FormBorderStyle != FormBorderStyle.FixedDialog) yield return "window style";
        if (palette.Theme == CountdownTheme.Contrast && (Cancel.FlatStyle != FlatStyle.System || Defer.FlatStyle != FlatStyle.System)) yield return "high contrast buttons";
        if (Cancel.Text != T("이번 예약 취소") || Defer.Text != T("10분 연기") || Text != T("WinAutoTask · 전원 예약") || !due.Text.StartsWith(T("예정 시각"), StringComparison.Ordinal)
            || count.Text != T("{0}초", Seconds) || heading.Text != T(job.Rule.Label)
            || hint.Text != T("이 창을 닫거나 Esc 키를 누르면 이번 예약이 취소됩니다.") || Cancel.AccessibleDescription != hint.Text) yield return "strings";
        if (!I18n.IsKorean && new[] { Text, heading.Text, count.Text, body.Text, hint.Text, Defer.Text, Cancel.Text, count.AccessibleName ?? "" }.Any(v => v.Any(ch => ch is >= '\uAC00' and <= '\uD7A3')))
            yield return "untranslated text";
    }
    protected override void OnShown(EventArgs e) { base.OnShown(e); Announce(hint.Text); }
    protected override void OnFormClosed(FormClosedEventArgs e) { choice.TrySetResult(DialogResult.Cancel); base.OnFormClosed(e); }
    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        int dark = palette.Theme == CountdownTheme.Dark ? 1 : 0;
        if (dark == 1) _ = DwmSetWindowAttribute(Handle, 20, ref dark, sizeof(int));
    }
    // Only reached in per-monitor DPI mode. Fonts and spacing are rebuilt for the new monitor.
    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        if (fixedScale || e.DeviceDpiNew <= 0) return;
        ratio = e.DeviceDpiNew / 96f;
        Fit();
    }
    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (!disposing) return;
        foreach (var f in fonts) f.Dispose();
        fonts.Clear();
    }
}

// Rounded Fluent button drawn over the native Button, so focus, Space, Enter, Escape and UI Automation stay native.
sealed class FluentButton : Button
{
    readonly CountdownPalette p;
    readonly bool accent;
    bool hover, down;
    internal float Ratio = 1;
    internal int Inset => FlatStyle == FlatStyle.System ? 0 : 3 * Math.Max(1, (int)Math.Round(Ratio));
    public FluentButton(CountdownPalette palette, bool accent)
    {
        p = palette; this.accent = accent; UseMnemonic = false;
        if (p.Theme == CountdownTheme.Contrast) { FlatStyle = FlatStyle.System; return; }
        FlatStyle = FlatStyle.Flat; UseVisualStyleBackColor = false; BackColor = p.Footer; ForeColor = p.Text;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
    }
    internal void Press() => OnClick(EventArgs.Empty);
    protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { hover = down = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnMouseDown(MouseEventArgs e) { down = e.Button == MouseButtons.Left; Invalidate(); base.OnMouseDown(e); }
    protected override void OnMouseUp(MouseEventArgs e) { down = false; Invalidate(); base.OnMouseUp(e); }
    protected override void OnPaint(PaintEventArgs e)
    {
        if (FlatStyle == FlatStyle.System) { base.OnPaint(e); return; }
        var g = e.Graphics;
        g.Clear(Parent?.BackColor ?? p.Footer);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        int ring = Math.Max(1, (int)Math.Round(Ratio)), radius = Math.Max(2, (int)Math.Round(4 * Ratio));
        var face = Rectangle.Inflate(ClientRectangle, -Inset, -Inset);
        face.Width--; face.Height--;
        Color fill, fore, edge;
        if (!Enabled) { fill = accent ? CountdownPalette.Mix(p.Back, p.Text, 0.16f) : p.Control; fore = CountdownPalette.Mix(p.Back, p.Text, 0.45f); edge = p.Stroke; }
        else if (accent) { fill = CountdownPalette.Mix(p.Accent, p.Back, down ? 0.2f : hover ? 0.1f : 0f); fore = p.OnAccent; edge = fill; }
        else { fill = CountdownPalette.Mix(p.Control, p.Text, down ? 0.02f : hover ? 0.04f : 0f); fore = down ? p.Muted : p.Text; edge = p.Stroke; }
        using (var path = CountdownPalette.Round(face, radius))
        using (var brush = new SolidBrush(fill))
        using (var pen = new Pen(edge)) { g.FillPath(brush, path); g.DrawPath(pen, path); }
        TextRenderer.DrawText(g, Text, Font, face, fore, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
        if (!Focused || !ShowFocusCues) return;
        var outer = Rectangle.Inflate(ClientRectangle, -ring, -ring);
        outer.Width--; outer.Height--;
        using var focus = new Pen(p.Text, 2 * ring);
        using var ringPath = CountdownPalette.Round(outer, radius + 2 * ring);
        g.DrawPath(focus, ringPath);
    }
}

// Remaining time bar. Caution color in light and dark themes, system highlight in high contrast.
sealed class Meter : Control
{
    readonly CountdownPalette p;
    float fraction = 1;
    public Meter(CountdownPalette palette)
    {
        p = palette; TabStop = false; AccessibleRole = AccessibleRole.ProgressBar;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        SetStyle(ControlStyles.Selectable, false);
    }
    internal void Show(float value)
    {
        value = float.IsFinite(value) ? Math.Clamp(value, 0f, 1f) : 0f;
        if (Math.Abs(value - fraction) < 0.002f) return;
        fraction = value; Invalidate();
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Parent?.BackColor ?? p.Back);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var r = ClientRectangle;
        if (r.Width < 2 || r.Height < 1) return;
        using (var track = new SolidBrush(p.Track)) using (var path = CountdownPalette.Round(r, r.Height / 2)) g.FillPath(track, path);
        int w = (int)Math.Round(r.Width * fraction);
        if (w <= 0) return;
        using var fill = new SolidBrush(p.Theme == CountdownTheme.Contrast ? p.Accent : p.Caution);
        using var bar = CountdownPalette.Round(new Rectangle(r.X, r.Y, Math.Max(w, r.Height), r.Height), r.Height / 2);
        g.FillPath(fill, bar);
    }
}

// WinAutoTask.Agent.exe --check-countdown  (result on stdout, exit code 0 = pass)
// Builds the real dialog without showing it and drives the real decision loop with a fake clock.
// It does not take the agent mutex, start the tray, contact the service, read the session or run any action.
static class CountdownCheck
{
    public static int Run()
    {
        var fails = new List<string>();
        int layouts = 0, decisions = 0;
        void Expect(bool ok, string what) { if (!ok && fails.Count < 100) fails.Add(what); }
        var start = new DateTimeOffset(2026, 1, 1, 9, 0, 0, TimeSpan.Zero);
        static Dispatch Job(DateTimeOffset at, ActionKind kind = ActionKind.Shutdown, bool deferred = false) =>
            new(Guid.NewGuid(), Guid.NewGuid(), 1, at.AddSeconds(60), new Schedule { Action = kind }, Prompt: true, Deferred: deferred);
        try
        {
            foreach (var lang in new[] { "ko", "en" })
            {
                Environment.SetEnvironmentVariable("WAT_TEST_LANGUAGE", lang);
                I18n.Refresh();
                foreach (var theme in Enum.GetValues<CountdownTheme>())
                foreach (float dpi in new[] { 1f, 1.25f, 1.5f, 1.75f, 2f })
                foreach (float text in new[] { 1f, 1.5f, 2.25f })
                foreach (var kind in new[] { ActionKind.Shutdown, ActionKind.Restart, ActionKind.RandomShutdown, ActionKind.Hibernate, ActionKind.LogOff, ActionKind.Sleep })
                {
                    bool deferred = kind is ActionKind.RandomShutdown or ActionKind.LogOff;
                    using var view = new CountdownForm(Job(start, kind, deferred), CountdownPalette.For(theme), dpi, text, new Size((int)(960 * dpi), (int)(540 * dpi)), () => start);
                    string tag = $"{lang} {theme} {dpi:0.##}x text {text:0.##}x {kind}: ";
                    foreach (var problem in view.Problems()) Expect(false, tag + problem);
                    Expect(view.Defer.Enabled == !deferred, tag + "deferral restriction");
                    Expect(view.Seconds == 60, tag + "initial seconds");
                    layouts++;
                }
            }
            foreach (var theme in new[] { CountdownTheme.Light, CountdownTheme.Dark })
            {
                var p = CountdownPalette.For(theme);
                Expect(Contrast(p.Text, p.Back) >= 7 && Contrast(p.Text, p.Control) >= 7, theme + " text contrast");
                Expect(Contrast(p.Muted, p.Back) >= 4.5 && Contrast(p.Caution, p.Back) >= 4.5 && Contrast(p.OnAccent, p.Accent) >= 4.5, theme + " secondary contrast");
            }
            (DialogResult Result, int Seconds, DateTimeOffset Now) Decide(Dispatch job, Func<int, CountdownForm, bool> poll, CancellationToken ct = default)
            {
                var now = start;
                using var view = new CountdownForm(job, CountdownPalette.For(CountdownTheme.Light), 1, 1, new Size(1280, 720), () => now = now.AddSeconds(0.5));
                int n = 0;
                var result = Pump(view.RunAsync(ct, () => poll(++n, view), 0), 5);
                decisions++;
                return (result, view.Seconds, now);
            }
            var expiry = Decide(Job(start), (_, _) => true);
            Expect(expiry.Result == DialogResult.OK && expiry.Now >= start.AddSeconds(60) && expiry.Now < start.AddSeconds(61) && expiry.Seconds == 1, "expiry returns OK only at the deadline");
            Expect(Decide(Job(start), (n, v) => { if (n == 3) v.Cancel.Press(); return true; }).Result == DialogResult.Cancel, "cancel button");
            Expect(Decide(Job(start), (n, v) => { if (n == 3) v.Defer.Press(); return true; }).Result == DialogResult.Retry, "defer button");
            // A window handle is created but the dialog is never shown. This is the message the title bar X and Alt+F4 send.
            Expect(Decide(Job(start), (n, v) => { if (n == 3) { _ = v.Handle; v.Close(); } return true; }).Result == DialogResult.Cancel, "closing the window cancels");
            Expect(Decide(Job(start, deferred: true), (n, v) => { if (n == 3) v.Defer.Press(); return !v.Defer.Enabled; }).Result == DialogResult.OK, "second deferral is refused");
            using (var cts = new CancellationTokenSource())
                Expect(Decide(Job(start), (n, _) => { if (n == 3) cts.Cancel(); return true; }, cts.Token).Result == DialogResult.Abort, "session cancellation");
            Expect(Decide(Job(start), (n, _) => n < 3).Result == DialogResult.Abort, "console session lost");
            var live = new Dispatch(Guid.NewGuid(), Guid.NewGuid(), 1, DateTimeOffset.UtcNow.AddSeconds(1.2), new Schedule { Action = ActionKind.Shutdown }, Prompt: true);
            using (var view = new CountdownForm(live, CountdownPalette.For(CountdownTheme.Light), 1, 1, new Size(1280, 720)))
            {
                var watch = Stopwatch.StartNew();
                var result = Pump(view.RunAsync(CancellationToken.None, () => true), 10);
                Expect(result == DialogResult.OK && watch.Elapsed.TotalSeconds is >= 1.0 and < 5, "real clock expiry");
                decisions++;
            }
        }
        catch (Exception ex) { fails.Add("exception " + ex); }
        finally { Environment.SetEnvironmentVariable("WAT_TEST_LANGUAGE", null); }
        string report = (fails.Count == 0 ? "PASS" : "FAIL") + $" countdown check: {layouts} layouts, {decisions} decisions"
            + string.Concat(fails.Select(f => Environment.NewLine + "  " + f));
        Console.Out.WriteLine(report);
        Console.Out.Flush();
        return fails.Count == 0 ? 0 : 1;
    }
    // The first control installs the WinForms synchronization context, so awaits resume through this thread's message queue.
    static DialogResult Pump(Task<DialogResult> task, int seconds)
    {
        var watch = Stopwatch.StartNew();
        while (!task.IsCompleted)
        {
            if (watch.Elapsed.TotalSeconds > seconds) throw new TimeoutException("countdown loop did not finish");
            Application.DoEvents();
            Thread.Sleep(10);
        }
        return task.GetAwaiter().GetResult();
    }
    static double Contrast(Color a, Color b)
    {
        static double L(Color c)
        {
            static double F(int v) { double x = v / 255.0; return x <= 0.03928 ? x / 12.92 : Math.Pow((x + 0.055) / 1.055, 2.4); }
            return 0.2126 * F(c.R) + 0.7152 * F(c.G) + 0.0722 * F(c.B);
        }
        double x = L(a), y = L(b);
        return (Math.Max(x, y) + 0.05) / (Math.Min(x, y) + 0.05);
    }
}
