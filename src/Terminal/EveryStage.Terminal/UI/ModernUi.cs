using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace EveryStage.Terminal.UI;

internal enum UiForegroundRole { Text, Muted, Accent, Warning, Success, Danger }
internal enum UiBackgroundRole { Transparent, Background, Rail, Surface, SurfaceRaised, ContentRaised, Accent, Warning, Danger, MediaBlack }

/// <summary>Marks a panel as monitor chrome: everything inside it keeps the monitor's fixed
/// dark palette, wherever the panel itself is docked. (FL-03 moved the run-controls strip out
/// of the monitor column; its dark identity moved with it — the strip's text is light, so its
/// background must stay dark too.)</summary>
internal sealed class MonitorChromePanel : Panel { }

internal static class ModernUi
{
    private sealed class ForegroundRole { public UiForegroundRole Value; }
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Control, ForegroundRole> ForegroundRoles = new();
    private sealed class BackgroundRole { public UiBackgroundRole Value; }
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Control, BackgroundRole> BackgroundRoles = new();
    internal static T SetBackgroundRole<T>(T control, UiBackgroundRole role) where T : Control
    {
        BackgroundRoles.GetOrCreateValue(control).Value = role;
        ApplyBackgroundRole(control, PaletteFor(control));
        return control;
    }
    internal static bool ApplyBackgroundRole(Control control, UiPalette palette)
    {
        if (!BackgroundRoles.TryGetValue(control, out var role)) return false;
        control.BackColor = role.Value switch
        {
            UiBackgroundRole.Transparent => Color.Transparent,
            UiBackgroundRole.Rail => palette.Rail,
            UiBackgroundRole.Surface => palette.Surface,
            UiBackgroundRole.SurfaceRaised => palette.SurfaceRaised,
            UiBackgroundRole.ContentRaised => palette.IsHighContrast ? palette.Surface : palette.SurfaceRaised,
            UiBackgroundRole.Accent => palette.IsHighContrast ? palette.Text : palette.Accent,
            UiBackgroundRole.Warning => palette.Warning,
            UiBackgroundRole.Danger => palette.Danger,
            UiBackgroundRole.MediaBlack => Color.Black,
            _ => palette.Background,
        };
        return true;
    }
    internal static Color Foreground(UiForegroundRole role, UiPalette palette) => role switch
    {
        UiForegroundRole.Muted => palette.Muted,
        UiForegroundRole.Accent => palette.IsHighContrast ? palette.Text : palette.Accent,
        UiForegroundRole.Warning => palette.Warning,
        UiForegroundRole.Success => palette.Success,
        UiForegroundRole.Danger => palette.Danger,
        _ => palette.Text,
    };
    internal static T SetForegroundRole<T>(T control, UiForegroundRole role) where T : Control
    {
        ForegroundRoles.GetOrCreateValue(control).Value = role;
        ApplyForegroundRole(control, PaletteFor(control));
        return control;
    }
    internal static bool ApplyForegroundRole(Control control, UiPalette palette)
    {
        if (!ForegroundRoles.TryGetValue(control, out var role)) return false;
        control.ForeColor = Foreground(role.Value, palette);
        return true;
    }
    private sealed class ButtonRole { public bool Primary; public bool Danger; }
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Button, ButtonRole> ButtonRoles = new();
    internal static bool ApplyButtonRole(Button button, UiPalette palette)
    {
        if (!ButtonRoles.TryGetValue(button, out var role)) return false;
        button.BackColor = role.Primary ? (role.Danger ? palette.DangerFill : palette.AccentFill) : palette.Surface;
        button.ForeColor = role.Primary ? (role.Danger ? palette.DangerFillForeground : palette.AccentFillForeground) : role.Danger ? palette.Danger : palette.Text;
        button.FlatAppearance.BorderColor = role.Danger ? palette.Danger : palette.Border;
        return true;
    }

    internal static ContextMenuStrip CreateThemedMenu(Control owner, bool showCheckMargin = false)
    {
        var menu = new ContextMenuStrip
        {
            ShowImageMargin = false,
            ShowCheckMargin = showCheckMargin,
            Renderer = new ThemedMenuRenderer(() => PaletteFor(owner)),
        };
        menu.Opening += (_, _) =>
        {
            var palette = PaletteFor(owner);
            menu.BackColor = palette.Surface;
            menu.ForeColor = palette.Text;
        };
        return menu;
    }
    /// <summary>The UI text font: Windows 11's Segoe UI Variable (Text optical size) when it is installed
    /// AND Windows links it to Microsoft YaHei UI for Chinese (HKLM FontLink\SystemLink); otherwise Segoe
    /// UI. The link check matters: the UI is mostly Chinese, Segoe UI Variable has no CJK glyphs, and a
    /// machine without that link (seen in the wild) renders the Chinese with a worse fallback or as boxes.</summary>
    internal static readonly string UiFont = EveryStage.SharedUi.UiFonts.Text;

    /// <summary>Semibold counterpart of <see cref="UiFont"/> (headings, labels).</summary>
    internal static readonly string UiFontSemibold = EveryStage.SharedUi.UiFonts.TextSemibold;

    private static UiPalette _palette = UiPalette.For(EveryStage.Terminal.Data.AppTheme.Dark);
    private static EveryStage.Terminal.Data.AppTheme _currentTheme = EveryStage.Terminal.Data.AppTheme.Dark;
    internal static UiPalette Palette => _palette;
    /// <summary>Monitor controls use a fixed dark palette; Windows high contrast still takes precedence.</summary>
    internal static UiPalette PaletteFor(Control control)
    {
        for (Control? current = control; current != null; current = current.Parent)
            if (current is SharedPreviewDock or MonitorChromePanel) return UiPalette.For(EveryStage.Terminal.Data.AppTheme.Dark);
        return _palette;
    }
    internal static EveryStage.Terminal.Data.AppTheme CurrentTheme => _currentTheme;
    public static Color Background => _palette.Background;
    public static Color Rail => _palette.Rail;
    public static Color Surface => _palette.Surface;
    public static Color SurfaceRaised => _palette.SurfaceRaised;
    public static Color Border => _palette.Border;
    public static Color Text => _palette.Text;
    public static Color Muted => _palette.Muted;
    public static Color Accent => _palette.Accent;
    public static Color AccentForeground => Palette.IsHighContrast ? Palette.AccentFillForeground :
        _currentTheme == EveryStage.Terminal.Data.AppTheme.Light ? Color.White : Color.FromArgb(10, 20, 30);
    public static Color Danger => _palette.Danger;

    /// <summary>Accent used as text/icon colour on the rail: the accent itself on Light, lifted toward
    /// white on the dark themes where the plain accent is too dim for small glyphs.</summary>
    public static Color AccentText => Palette.IsHighContrast ? SystemColors.WindowText : _currentTheme == EveryStage.Terminal.Data.AppTheme.Light
        ? Accent : Mix(Accent, Color.White, 0.35f);

    /// <summary>Fill behind the selected rail item: the rail tinted toward the accent.</summary>
    public static Color NavActive => Palette.IsHighContrast ? SystemColors.Highlight : Mix(Rail, Accent, _currentTheme == EveryStage.Terminal.Data.AppTheme.Light ? 0.11f : 0.14f);

    public static Color Mix(Color from, Color to, float amount) => Color.FromArgb(
        (int)Math.Round(from.R + (to.R - from.R) * amount),
        (int)Math.Round(from.G + (to.G - from.G) * amount),
        (int)Math.Round(from.B + (to.B - from.B) * amount));
    public static Color Warning => _palette.Warning;
    public static Color Success => _palette.Success;

    // ── Border geometry ─────────────────────────────────────────────────────────────────────────
    // One convention for every self-drawn border, replacing the per-control copies that each
    // guessed their own "-1" adjustment: the caller passes the OUTER bounds the shape occupies
    // (device pixels) and the outer corner radius. A fill covers exactly those bounds; a stroke
    // is centred half a pen-width inside them, so its outer edge lands on the bounds. A 1-device-
    // pixel hairline therefore runs along pixel centres (0.5, 0.5, W-1, H-1) and covers one full
    // column/row on every side — the old integer-coordinate paths straddled two columns at half
    // alpha each, which is what made borders look washed out, white-edged or dashed at
    // 125 %/150 %, and edge-flush lines (y=0/x=0) lost their outer half to the control edge entirely.
    // Hairlines stay a constant 1 device pixel at every DPI (crisp, if relatively finer);
    // emphasis borders keep whatever width the caller chose — only the alignment is fixed here.

    /// <summary>Rounded-rectangle path covering exactly <paramref name="bounds"/> (for fills/clips).</summary>
    internal static GraphicsPath RoundedFillPath(Rectangle bounds, float radius) =>
        RoundedPath(new RectangleF(bounds.X, bounds.Y, bounds.Width, bounds.Height), radius);

    /// <summary>Rounded-rectangle centreline for stroking inside <paramref name="bounds"/> with a
    /// pen of <paramref name="penWidth"/> device pixels.</summary>
    internal static GraphicsPath RoundedStrokePath(Rectangle bounds, float radius, float penWidth)
    {
        float inset = penWidth / 2f;
        var rect = new RectangleF(bounds.X + inset, bounds.Y + inset,
            Math.Max(0.1f, bounds.Width - penWidth), Math.Max(0.1f, bounds.Height - penWidth));
        return RoundedPath(rect, Math.Max(0f, radius - inset));
    }

    private static GraphicsPath RoundedPath(RectangleF rect, float radius)
    {
        var path = new GraphicsPath();
        float r = Math.Min(radius, Math.Min(rect.Width, rect.Height) / 2f);
        if (r <= 0.01f) { path.AddRectangle(rect); return path; }
        float d = r * 2f;
        path.AddArc(rect.Left, rect.Top, d, d, 180, 90);
        path.AddArc(rect.Right - d, rect.Top, d, d, 270, 90);
        path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
        path.AddArc(rect.Left, rect.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    internal static void FillRounded(Graphics g, Brush brush, Rectangle bounds, float radius)
    {
        using var path = RoundedFillPath(bounds, radius);
        g.FillPath(brush, path);
    }

    internal static void StrokeRounded(Graphics g, Pen pen, Rectangle bounds, float radius)
    {
        using var path = RoundedStrokePath(bounds, radius, pen.Width);
        g.DrawPath(pen, path);
    }

    /// <summary>A straight 1-device-pixel hairline: <paramref name="rect"/> must be exactly one
    /// pixel thick. Filled, not stroked, so it covers its row/column at full alpha instead of
    /// splitting across two at half alpha (or losing half to the control edge when flush).</summary>
    internal static void Hairline(Graphics g, Color color, Rectangle rect)
    {
        using var brush = new SolidBrush(color);
        g.FillRectangle(brush, rect);
    }

    internal static void SetPalette(UiPalette palette, EveryStage.Terminal.Data.AppTheme theme)
    {
        _palette = palette;
        _currentTheme = theme;
    }

    public static void StyleButton(Button button, bool primary = false, bool danger = false)
    {
        var role = ButtonRoles.GetOrCreateValue(button);
        role.Primary = primary;
        role.Danger = danger;
        button.FlatStyle = FlatStyle.Flat;
        button.FlatAppearance.BorderSize = primary ? 0 : 1;
        button.FlatAppearance.BorderColor = danger ? Danger : Border;
        button.BackColor = primary ? (danger ? Danger : Accent) : Surface;
        button.ForeColor = primary ? (danger ? Color.White : AccentForeground) : Text;
        ApplyButtonRole(button, PaletteFor(button));
        button.Cursor = Cursors.Hand;
        button.Font = new Font(ModernUi.UiFont, 10F, FontStyle.Regular);
        button.Padding = new Padding(8, 0, 8, 0);
        ApplyRoundedButtonRegion(button);
        button.SizeChanged -= RefreshRoundedButtonRegion;
        button.SizeChanged += RefreshRoundedButtonRegion;
    }

    private static void RefreshRoundedButtonRegion(object? sender, EventArgs e)
    {
        if (sender is Control control) ApplyRoundedButtonRegion(control);
    }

    private static void ApplyRoundedButtonRegion(Control control)
    {
        if (control.Width < 4 || control.Height < 4) return;
        var bounds = new Rectangle(0, 0, control.Width, control.Height);
        bounds.Inflate(-1, -1);
        int diameter = Math.Min(16, bounds.Height);
        using var path = new GraphicsPath();
        path.AddArc(bounds.Left, bounds.Top, diameter, diameter, 180, 90);
        path.AddArc(bounds.Right - diameter, bounds.Top, diameter, diameter, 270, 90);
        path.AddArc(bounds.Right - diameter, bounds.Bottom - diameter, diameter, diameter, 0, 90);
        path.AddArc(bounds.Left, bounds.Bottom - diameter, diameter, diameter, 90, 90);
        path.CloseFigure();
        var previous = control.Region;
        control.Region = new Region(path);
        previous?.Dispose();
    }

    /// <summary>A 60×58 item for the 72px icon rail: glyph above a short label.</summary>
    public static NavItem RailButton(NavIcon icon, string text) => new(icon, text) { Rail = true, Size = new Size(60, 58), Font = new Font(UiFont, 9F) };

    public static void SetNavActive(IEnumerable<NavItem> buttons, NavItem active)
    {
        foreach (var button in buttons)
        {
            button.Selected = ReferenceEquals(button, active);
            button.Invalidate();
        }
    }

    public static void MakeResponsiveToolbar(FlowLayoutPanel toolbar, int minimumHeight = 44)
    {
        toolbar.MinimumSize = new Size(0, minimumHeight);
        toolbar.WrapContents = true;
        toolbar.Padding = new Padding(6, 5, 6, 5);
        toolbar.BackColor = Background;
        toolbar.Layout += (_, _) =>
        {
            if (toolbar.Controls.Count == 0) return;
            int required = toolbar.Controls.Cast<Control>().Max(control => control.Bottom + control.Margin.Bottom)
                + toolbar.Padding.Bottom;
            required = Math.Max(minimumHeight, required);
            if (toolbar.Height != required) toolbar.Height = required;
        };
    }

    public static void StyleComboBox(ComboBox comboBox)
    {
        comboBox.DrawMode = DrawMode.OwnerDrawFixed;
        comboBox.FlatStyle = FlatStyle.Flat;
        comboBox.BackColor = SurfaceRaised;
        comboBox.ForeColor = Text;
        comboBox.ItemHeight = 26;
        comboBox.DrawItem += (_, e) =>
        {
            if (e.Index < 0) return;
            bool selected = (e.State & DrawItemState.Selected) != 0;
            var palette = PaletteFor(comboBox);
            Color fill = selected
                ? palette.IsHighContrast ? SystemColors.Highlight : Mix(palette.SurfaceRaised, palette.Accent, 0.18f)
                : palette.SurfaceRaised;
            Color foreground = selected && palette.IsHighContrast ? SystemColors.HighlightText : palette.Text;
            using var background = new SolidBrush(fill);
            e.Graphics.FillRectangle(background, e.Bounds);
            TextRenderer.DrawText(e.Graphics, comboBox.GetItemText(comboBox.Items[e.Index]),
                comboBox.Font, new Rectangle(e.Bounds.Left + 8, e.Bounds.Top, e.Bounds.Width - 12, e.Bounds.Height),
                foreground, TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            if ((e.State & DrawItemState.Focus) != 0) e.DrawFocusRectangle();
        };
        // The drop-down list above is owner-drawn, but the closed box is still WinForms' Flat frame,
        // which ignores BackColor for its border and button face (white outlines on the dark themes).
        // ComboChrome repaints the closed box; the rounded region matches StyleButton's buttons.
        ComboChrome.Attach(comboBox);
        ApplyRoundedButtonRegion(comboBox);
        comboBox.SizeChanged -= RefreshRoundedButtonRegion;
        comboBox.SizeChanged += RefreshRoundedButtonRegion;
    }

    public static void StyleDialog(Form dialog)
    {
        dialog.SuspendLayout();
        // The dialogs are laid out in code in 96-DPI pixels. AutoScaleMode alone scaled nothing: with no
        // AutoScaleDimensions WinForms' scale factor is 1, so at 125–150 % only the (point-sized) fonts
        // grew and text was clipped by the fixed boxes (the pairing code, checkbox captions). Declaring
        // the design DPI makes ResumeLayout scale every bound by DeviceDpi / 96 — a no-op at 100 %.
        dialog.AutoScaleMode = AutoScaleMode.Dpi;
        dialog.AutoScaleDimensions = new SizeF(96F, 96F);
        dialog.BackColor = Background;
        dialog.ForeColor = Text;
        dialog.Font = new Font(ModernUi.UiFont, 9.5F);
        WindowsAppearance.UseDarkTitleBar(dialog);
        StyleDialogChildren(dialog, dialog.AcceptButton as Button);
        ThemeManager.RegisterStyledDialog(dialog);
        dialog.ResumeLayout(true);
    }

    private static void StyleDialogChildren(Control parent, Button? primaryButton)
    {
        foreach (Control child in parent.Controls)
        {
            // Dialog hints and warnings declare their roles where they are created.
            if (!ApplyForegroundRole(child, Palette))
                SetForegroundRole(child, UiForegroundRole.Text);
            child.BackColor = child switch
            {
                Label or CheckBox or RadioButton => Color.Transparent,
                TextBoxBase or ListBox or ListView or TreeView or NumericUpDown => SurfaceRaised,
                Panel => Surface,
                _ => child.BackColor,
            };
            if (child is TextBoxBase or ListBox or ListView or TreeView or NumericUpDown)
                SetBackgroundRole(child, UiBackgroundRole.SurfaceRaised);

            switch (child)
            {
                case Button button:
                    StyleButton(button, primary: ReferenceEquals(button, primaryButton));
                    break;
                case ComboBox comboBox when comboBox.DrawMode == DrawMode.Normal:
                    StyleComboBox(comboBox);
                    break;
                case TextBox textBox:
                    textBox.BorderStyle = BorderStyle.FixedSingle;
                    break;
                case ListBox listBox:
                    listBox.BorderStyle = BorderStyle.FixedSingle;
                    break;
            }
            StyleDialogChildren(child, primaryButton);
        }
    }

    /// <summary>
    /// Repaints the closed box of a <see cref="StyleComboBox"/> combo (fill, current item, chevron,
    /// border) right after WinForms' own WM_PAINT, in the current palette. Hooked as a
    /// <see cref="NativeWindow"/> rather than a ComboBox subclass so every existing
    /// <c>new ComboBox</c> + <see cref="StyleComboBox"/> call site — panels and dialogs alike — picks it
    /// up unchanged. Only DropDownList combos are styled this way (all of this app's are); an editable
    /// combo's text box child would paint over this. Colours are read at paint time, so theme
    /// switches need no re-attach.
    /// </summary>
    private sealed class ComboChrome : NativeWindow
    {
        private const int WM_PAINT = 0x000F;
        private const int WM_PRINT = 0x0317;
        private const int WM_PRINTCLIENT = 0x0318;
        private readonly ComboBox _combo;
        private bool _hot;

        private ComboChrome(ComboBox combo)
        {
            _combo = combo;
            if (combo.IsHandleCreated) AssignHandle(combo.Handle);
            combo.HandleCreated += (_, _) => AssignHandle(combo.Handle);
            combo.HandleDestroyed += (_, _) => ReleaseHandle();
            combo.MouseEnter += (_, _) => { _hot = true; combo.Invalidate(); };
            combo.MouseLeave += (_, _) => { _hot = false; combo.Invalidate(); };
            combo.GotFocus += (_, _) => combo.Invalidate();
            combo.LostFocus += (_, _) => combo.Invalidate();
            combo.DropDownClosed += (_, _) => combo.Invalidate();
            combo.EnabledChanged += (_, _) => combo.Invalidate();
            combo.SelectedIndexChanged += (_, _) => combo.Invalidate();
        }

        public static void Attach(ComboBox combo)
        {
            if (combo.DropDownStyle == ComboBoxStyle.DropDownList) _ = new ComboChrome(combo);
        }

        protected override void WndProc(ref Message m)
        {
            base.WndProc(ref m);
            if (!_combo.IsHandleCreated || _combo.IsDisposed) return;
            if (m.Msg == WM_PAINT)
            {
                using var g = Graphics.FromHwnd(_combo.Handle);
                Paint(g);
            }
            else if (m.Msg is WM_PRINT or WM_PRINTCLIENT && m.WParam != IntPtr.Zero)
            {
                // DrawToBitmap/PrintWindow go through WM_PRINT, not WM_PAINT — paint the same chrome there.
                using var g = Graphics.FromHdc(m.WParam);
                Paint(g);
            }
        }

        private void Paint(Graphics g)
        {
            int w = _combo.ClientSize.Width, h = _combo.ClientSize.Height;
            if (w < 8 || h < 8) return;
            bool enabled = _combo.Enabled;
            bool active = enabled && (_combo.Focused || _combo.DroppedDown);
            var palette = PaletteFor(_combo);

            // Same geometry as ApplyRoundedButtonRegion's clip; the border sits inside it.
            var box = new Rectangle(1, 1, w - 2, h - 2);
            float radius = Math.Min(8f, box.Height / 2f);

            Color fill = enabled && _hot && !palette.IsHighContrast ? Blend(palette.SurfaceRaised, palette.Text, 0.05f) : palette.SurfaceRaised;
            // WM_PRINT can ignore the window region. Cover the native frame, including the
            // four corners, without clearing the shared DC outside this control.
            var backdrop = _combo.Parent is { BackColor.A: 255 } parent ? parent.BackColor : palette.Surface;
            // Anti-aliased rectangle edges only partly cover the first row and column.
            g.SmoothingMode = SmoothingMode.None;
            using (var background = new SolidBrush(backdrop))
                g.FillRectangle(background, 0, 0, w, h);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var brush = new SolidBrush(fill))
                FillRounded(g, brush, box, radius);
            using (var pen = new Pen(active ? palette.Accent : enabled && _hot && !palette.IsHighContrast ? Blend(palette.Border, palette.Text, 0.25f) : palette.Border, 1F))
                StrokeRounded(g, pen, box, radius);

            int button = Math.Min(h, 28);
            var textRect = Rectangle.FromLTRB(10, 0, w - button - 2, h);
            TextRenderer.DrawText(g, _combo.GetItemText(_combo.SelectedItem), _combo.Font, textRect,
                enabled ? palette.Text : palette.IsHighContrast ? SystemColors.GrayText : palette.Muted, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);

            float cx = w - button / 2f - 2, cy = h / 2f;
            using var chevron = new Pen(enabled ? palette.Muted : palette.IsHighContrast ? SystemColors.GrayText : palette.Border, 1.6F) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
            g.DrawLines(chevron, new[] { new PointF(cx - 4.5f, cy - 2f), new PointF(cx, cy + 2.5f), new PointF(cx + 4.5f, cy - 2f) });
        }

        private static Color Blend(Color baseColor, Color overlay, float amount) => Color.FromArgb(
            (int)(baseColor.R + (overlay.R - baseColor.R) * amount),
            (int)(baseColor.G + (overlay.G - baseColor.G) * amount),
            (int)(baseColor.B + (overlay.B - baseColor.B) * amount));
    }
}

public class GradientForm : Form
{
    private Size _logicalMinimumSize;
    protected Size NormalWindowAspectRatio { get; set; }

    /// <summary>The window's minimum size in logical (96-DPI) pixels. Setting it records the
    /// logical value and applies the device-pixel MinimumSize for the current DPI, so
    /// FitToCurrentWorkingArea re-derives the same logical minimum on every monitor instead of
    /// reverse-engineering it from whatever device size the window happened to open with
    /// (150 % first-open used to shrink the logical minimum for the rest of the session).</summary>
    protected Size LogicalMinimumSize
    {
        get => _logicalMinimumSize;
        set
        {
            _logicalMinimumSize = value;
            MinimumSize = LogicalToDeviceUnits(value);
        }
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct SizingRect { public int Left, Top, Right, Bottom; }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct MinMaxInfo
    {
        public Point Reserved, MaxSize, MaxPosition, MinTrackSize, MaxTrackSize;
    }

    public GradientForm()
    {
        DoubleBuffered = true;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
    }

    protected override void OnShown(EventArgs e)
    {
        CaptureLogicalMinimumSize();
        FitToCurrentWorkingArea(clampPosition: true);
        base.OnShown(e);
    }

    // Dragged onto a monitor with another scale: fit the size there, but leave the position to the
    // operator (clamping it mid-drag made the window jump back).
    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        FitToCurrentWorkingArea(clampPosition: false);
    }

    private Size _sizeAtResizeBegin;

    protected override void OnResizeBegin(EventArgs e)
    {
        _sizeAtResizeBegin = Size;
        base.OnResizeBegin(e);
    }

    private void CaptureLogicalMinimumSize()
    {
        if (!_logicalMinimumSize.IsEmpty || MinimumSize.IsEmpty) return;
        _logicalMinimumSize = new Size(
            Math.Max(1, MinimumSize.Width * 96 / DeviceDpi),
            Math.Max(1, MinimumSize.Height * 96 / DeviceDpi));
    }

    /// <summary>Keeps the window no larger than the screen it is on. With <paramref name="clampPosition"/>
    /// (first show) it is also placed fully inside the working area; otherwise the operator may leave it
    /// partly off screen — it is only brought back if its title bar can no longer be grabbed.</summary>
    private void FitToCurrentWorkingArea(bool clampPosition)
    {
        if (WindowState != FormWindowState.Normal) return;

        CaptureLogicalMinimumSize();
        Rectangle workingArea = Screen.FromControl(this).WorkingArea;
        int margin = LogicalToDeviceUnits(12);
        int maximumWidth = Math.Max(LogicalToDeviceUnits(320), workingArea.Width - margin * 2);
        int maximumHeight = Math.Max(LogicalToDeviceUnits(320), workingArea.Height - margin * 2);

        if (!_logicalMinimumSize.IsEmpty)
        {
            MinimumSize = new Size(
                Math.Min(LogicalToDeviceUnits(_logicalMinimumSize.Width), maximumWidth),
                Math.Min(LogicalToDeviceUnits(_logicalMinimumSize.Height), maximumHeight));
        }

        var available = new Size(Math.Min(Width, maximumWidth), Math.Min(Height, maximumHeight));
        if (!NormalWindowAspectRatio.IsEmpty)
        {
            var maximum = AspectRatioSizing.Fit(new Size(maximumWidth, maximumHeight), NormalWindowAspectRatio);
            MinimumSize = new Size(Math.Min(MinimumSize.Width, maximum.Width), Math.Min(MinimumSize.Height, maximum.Height));
            Size = AspectRatioSizing.Resize(available, MinimumSize, maximum, NormalWindowAspectRatio, false);
        }
        else Size = available;
        if (clampPosition)
            Location = new Point(
                Math.Clamp(Left, workingArea.Left + margin, Math.Max(workingArea.Left + margin, workingArea.Right - margin - Width)),
                Math.Clamp(Top, workingArea.Top + margin, Math.Max(workingArea.Top + margin, workingArea.Bottom - margin - Height)));
        else KeepTitleBarReachable();
    }

    /// <summary>Partly off screen is fine; lost is not: if no screen shows at least a 120×24 px piece of the
    /// title bar (the strip the window is dragged by), move the window just far enough to show one.</summary>
    private void KeepTitleBarReachable()
    {
        int grab = LogicalToDeviceUnits(24);
        var titleBar = new Rectangle(Left, Top, Width, grab);
        foreach (var screen in Screen.AllScreens)
        {
            var visible = Rectangle.Intersect(titleBar, screen.WorkingArea);
            if (visible.Width >= LogicalToDeviceUnits(120) && visible.Height >= grab) return;
        }
        var area = Screen.FromRectangle(Bounds).WorkingArea;
        int keep = LogicalToDeviceUnits(120);
        Location = new Point(
            Math.Clamp(Left, area.Left - Width + keep, area.Right - keep),
            Math.Clamp(Top, area.Top, area.Bottom - grab));
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        if (ModernUi.Palette.IsHighContrast)
        {
            e.Graphics.Clear(ModernUi.Background);
            return;
        }
        using var background = new LinearGradientBrush(ClientRectangle,
            ModernUi.Background, ModernUi.Surface, 32F);
        e.Graphics.FillRectangle(background, ClientRectangle);
        var accent = ModernUi.Accent;
        using var glow = new SolidBrush(Color.FromArgb(22, accent.R, accent.G, accent.B));
        e.Graphics.FillEllipse(glow, ClientSize.Width / 3, -ClientSize.Height / 2,
            ClientSize.Width, ClientSize.Height);
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == 0x214 && !NormalWindowAspectRatio.IsEmpty && WindowState == FormWindowState.Normal)
        {
            var rect = System.Runtime.InteropServices.Marshal.PtrToStructure<SizingRect>(m.LParam);
            int edge = m.WParam.ToInt32();
            var area = Screen.FromControl(this).WorkingArea;
            int margin = LogicalToDeviceUnits(12);
            var size = AspectRatioSizing.Resize(new Size(rect.Right - rect.Left, rect.Bottom - rect.Top),
                MinimumSize, new Size(area.Width - margin * 2, area.Height - margin * 2),
                NormalWindowAspectRatio, edge is 3 or 6);
            if (edge is 1 or 4 or 7) rect.Left = rect.Right - size.Width;
            else rect.Right = rect.Left + size.Width;
            if (edge is 3 or 4 or 5) rect.Top = rect.Bottom - size.Height;
            else rect.Bottom = rect.Top + size.Height;
            System.Runtime.InteropServices.Marshal.StructureToPtr(rect, m.LParam, false);
            m.Result = new IntPtr(1);
            return;
        }
        if (m.Msg == 0x24 && FormBorderStyle == FormBorderStyle.None) // WM_GETMINMAXINFO
        {
            // A borderless window maximizes to the whole monitor, covering the task bar. Limit it to
            // the work area of the monitor it is on (position is relative to that monitor).
            base.WndProc(ref m);
            var screen = Screen.FromHandle(Handle);
            var info = System.Runtime.InteropServices.Marshal.PtrToStructure<MinMaxInfo>(m.LParam);
            info.MaxPosition = new Point(screen.WorkingArea.Left - screen.Bounds.Left, screen.WorkingArea.Top - screen.Bounds.Top);
            info.MaxSize = new Point(screen.WorkingArea.Width, screen.WorkingArea.Height);
            System.Runtime.InteropServices.Marshal.StructureToPtr(info, m.LParam, false);
            return;
        }
        if (m.Msg == 0x84 && WindowState == FormWindowState.Normal)
        {
            var p = PointToClient(Cursor.Position);
            int g = LogicalToDeviceUnits(7);
            bool l = p.X <= g, r = p.X >= ClientSize.Width - g, t = p.Y <= g, b = p.Y >= ClientSize.Height - g;
            if (l && t) { m.Result = new IntPtr(13); return; }
            if (r && t) { m.Result = new IntPtr(14); return; }
            if (l && b) { m.Result = new IntPtr(16); return; }
            if (r && b) { m.Result = new IntPtr(17); return; }
            if (l) { m.Result = new IntPtr(10); return; }
            if (r) { m.Result = new IntPtr(11); return; }
            if (t) { m.Result = new IntPtr(12); return; }
            if (b) { m.Result = new IntPtr(15); return; }
        }
        if (HandleSnapMaximizeButton(ref m)) return;
        base.WndProc(ref m);
    }

    /// <summary>WinForms leaves the minimize/maximize box styles off a borderless form. Without
    /// WS_MINIMIZEBOX clicking the task-bar button cannot minimize the window, and without
    /// WS_MAXIMIZEBOX Windows 11 does not treat the window as having a maximize button for Snap
    /// Layouts. Neither style draws anything on a window without a caption.</summary>
    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            if (FormBorderStyle == FormBorderStyle.None)
            {
                if (MinimizeBox) cp.Style |= 0x00020000; // WS_MINIMIZEBOX
                if (MaximizeBox) cp.Style |= 0x00010000; // WS_MAXIMIZEBOX
            }
            return cp;
        }
    }

    // ── Windows 11 Snap Layouts on the custom maximize button ─────────────────────────────────────
    // Windows 11 opens its snap-layout flyout when the pointer rests on a window's maximize button,
    // which for a custom title bar means WM_NCHITTEST must answer HTMAXBUTTON there. The button (and
    // the title bar under it) answer HTTRANSPARENT so the hit test reaches this form; the clicks and
    // hover then arrive here as non-client messages, handled below rather than by DefWindowProc, which
    // would paint a classic caption button over ours.

    private const int HtMaxButton = 9;
    private const int WmNcMouseMove = 0xA0, WmNcLButtonDown = 0xA1, WmNcLButtonUp = 0xA2, WmNcLButtonDblClk = 0xA3, WmNcMouseLeave = 0x2A2;
    private bool _trackingNonClientLeave;

    /// <summary>The title bar's maximize button, when it should offer Snap Layouts (set by AppTitleBar).</summary>
    internal CaptionButton? SnapMaximizeButton { get; set; }

    internal bool IsOverSnapMaximizeButton(Point screenPoint) =>
        SnapMaximizeButton is { Visible: true, IsHandleCreated: true } button
        && button.RectangleToScreen(button.ClientRectangle).Contains(screenPoint);

    [StructLayout(LayoutKind.Sequential)]
    private struct TrackMouseEventInfo { public int Size, Flags; public IntPtr Window; public int HoverTime; }

    [DllImport("user32.dll")]
    private static extern bool TrackMouseEvent(ref TrackMouseEventInfo info);

    private bool HandleSnapMaximizeButton(ref Message m)
    {
        var button = SnapMaximizeButton;
        if (button == null || !WindowsAppearance.IsWindows11) return false;
        switch (m.Msg)
        {
            case 0x84 when IsOverSnapMaximizeButton(Cursor.Position):
                m.Result = new IntPtr(HtMaxButton);
                return true;
            case WmNcMouseMove:
                button.SetNonClientState(hot: m.WParam.ToInt32() == HtMaxButton, pressed: null);
                if (!_trackingNonClientLeave)
                {
                    var track = new TrackMouseEventInfo { Size = Marshal.SizeOf<TrackMouseEventInfo>(), Flags = 0x2 | 0x10, Window = Handle };
                    _trackingNonClientLeave = TrackMouseEvent(ref track); // TME_LEAVE | TME_NONCLIENT
                }
                return false; // DefWindowProc still sees the move (the flyout is driven by the hover)
            case WmNcMouseLeave:
                _trackingNonClientLeave = false;
                button.SetNonClientState(hot: false, pressed: false);
                return false;
            case WmNcLButtonDown or WmNcLButtonDblClk when m.WParam.ToInt32() == HtMaxButton:
                button.SetNonClientState(hot: true, pressed: true);
                m.Result = IntPtr.Zero;
                return true;
            case WmNcLButtonUp when m.WParam.ToInt32() == HtMaxButton:
                bool click = button.NonClientPressed;
                button.SetNonClientState(hot: true, pressed: false);
                if (click) button.RaiseClick();
                m.Result = IntPtr.Zero;
                return true;
        }
        return false;
    }

    // WinForms raises ResizeEnd after a move too. A move is left where the operator dropped it (only a
    // title bar dragged out of reach is brought back); a real resize is still limited to the screen.
    protected override void OnResizeEnd(EventArgs e)
    {
        base.OnResizeEnd(e);
        if (Size != _sizeAtResizeBegin) FitToCurrentWorkingArea(clampPosition: false);
        else if (WindowState == FormWindowState.Normal) KeepTitleBarReachable();
    }
}

internal class GlassPanel : Panel
{
    public int CornerRadius { get; set; } = 16;
    public Color GlassTint { get; set; } = Color.FromArgb(205, 13, 30, 50);

    public GlassPanel()
    {
        DoubleBuffered = true;
        BackColor = Color.Transparent;
        SetStyle(ControlStyles.SupportsTransparentBackColor | ControlStyles.OptimizedDoubleBuffer, true);
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        base.OnPaintBackground(e);
        if (ClientSize.Width < 2 || ClientSize.Height < 2) return;
        int scaledRadius = LogicalToDeviceUnits(CornerRadius);
        var palette = ModernUi.PaletteFor(this);
        if (palette.IsHighContrast)
        {
            using var flat = new SolidBrush(palette.Surface);
            using var edge = new Pen(palette.Border, 2);
            ModernUi.FillRounded(e.Graphics, flat, ClientRectangle, scaledRadius);
            ModernUi.StrokeRounded(e.Graphics, edge, ClientRectangle, scaledRadius);
            return;
        }
        using var fill = new LinearGradientBrush(ClientRectangle,
            Color.FromArgb(Math.Min(255, GlassTint.A + 24), GlassTint), GlassTint, 110F);
        ModernUi.FillRounded(e.Graphics, fill, ClientRectangle, scaledRadius);
        using var highlight = new Pen(Color.FromArgb(70, palette.Accent.R, palette.Accent.G, palette.Accent.B), 1F);
        ModernUi.StrokeRounded(e.Graphics, highlight, ClientRectangle, scaledRadius);
        var inset = ClientRectangle;
        inset.Inflate(-2, -2);
        using var inner = new Pen(Color.FromArgb(22, 255, 255, 255), 1F);
        ModernUi.StrokeRounded(e.Graphics, inner, inset, Math.Max(2, scaledRadius - LogicalToDeviceUnits(2)));
    }
}

internal sealed class PillButton : Control
{
    public bool Selected { get; set; }

    public PillButton()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint
            | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw
            | ControlStyles.SupportsTransparentBackColor | ControlStyles.Selectable, true);
        BackColor = Color.Transparent;
        Height = 38;
        Padding = new Padding(16, 0, 16, 0);
        Cursor = Cursors.Hand;
        TabStop = true;
    }

    public override Size GetPreferredSize(Size proposedSize)
    {
        var textSize = TextRenderer.MeasureText(Text, Font);
        return new Size(Math.Max(42, textSize.Width + Padding.Horizontal),
            Math.Max(Height, textSize.Height + Padding.Vertical));
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        var rect = ClientRectangle;
        rect.Inflate(-1, -1);
        using var fill = new SolidBrush(Selected ? ModernUi.Accent
            : !Enabled ? ModernUi.Surface : ModernUi.SurfaceRaised);
        using var border = new Pen(Selected ? Color.FromArgb(150, ModernUi.Accent.R, ModernUi.Accent.G, ModernUi.Accent.B)
            : ModernUi.Border);
        ModernUi.FillRounded(e.Graphics, fill, ClientRectangle, ClientSize.Height / 2f);
        ModernUi.StrokeRounded(e.Graphics, border, ClientRectangle, ClientSize.Height / 2f);
        TextRenderer.DrawText(e.Graphics, Text, Font, rect,
            Enabled ? (Selected ? ModernUi.AccentForeground : ModernUi.Text) : ModernUi.Muted,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        if (Focused && ShowFocusCues) ControlPaint.DrawFocusRectangle(e.Graphics, Rectangle.Inflate(rect, -6, -6));
    }
}

internal sealed class AppTitleBar : Panel
{
    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();
    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    private readonly Form _form;

    public AppTitleBar(Form form, string product)
    {
        _form = form;
        Dock = DockStyle.Top;
        Height = 32;
        BackColor = ModernUi.Rail;

        var title = new Label
        {
            Text = $"EveryStage {product}", Dock = DockStyle.Left, Width = 220,
            Padding = new Padding(4, 0, 0, 0), TextAlign = ContentAlignment.MiddleLeft,
            ForeColor = ModernUi.Text, Font = new Font(ModernUi.UiFontSemibold, 10F),
        };
        var close = new CaptionButton(CaptionButton.CloseGlyph, isClose: true);
        var maximize = new CaptionButton(CaptionButton.MaximizeGlyph);
        var minimize = new CaptionButton(CaptionButton.MinimizeGlyph);
        close.Click += (_, _) => _form.Close();
        maximize.Click += (_, _) => ToggleMaximize();
        minimize.Click += (_, _) => _form.WindowState = FormWindowState.Minimized;
        if (_form is GradientForm gradientForm)
        {
            maximize.PassHitTestToForm = true;
            gradientForm.SnapMaximizeButton = maximize;
        }
        // Win11 swaps the maximize glyph for "restore" while the window is maximized.
        _form.Resize += (_, _) => maximize.Glyph = _form.WindowState == FormWindowState.Maximized
            ? CaptionButton.RestoreGlyph : CaptionButton.MaximizeGlyph;

        Controls.Add(title);
        // Dock=Right stacks so that the LAST-added control ends up right-most. Windows order left→
        // right is minimize, maximize, close (close at the far right), so add in that same order.
        Controls.Add(minimize);
        Controls.Add(maximize);
        Controls.Add(close);
        title.MouseDown += DragWindow;
        MouseDown += DragWindow;
        title.DoubleClick += (_, _) => ToggleMaximize();
        DoubleClick += (_, _) => ToggleMaximize();
    }

    /// <summary>Puts a status control (e.g. 「● 大屏输出中」) just left of the caption buttons; dragging
    /// on it moves the window like the rest of the bar.</summary>
    public void AddStatus(Control status)
    {
        status.Dock = DockStyle.Right;
        Controls.Add(status);
        // Dock=Right controls dock from the highest index down (close first, at the far right), so
        // index 1 — just after the title — places the status left of minimize.
        Controls.SetChildIndex(status, 1);
        status.MouseDown += DragWindow;
    }

    public void AddAction(Control action)
    {
        action.Dock = DockStyle.Right;
        Controls.Add(action);
        Controls.SetChildIndex(action, 1);
    }

    private void DragWindow(object? sender, MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left) return;
        ReleaseCapture();
        SendMessage(_form.Handle, 0xA1, new IntPtr(2), IntPtr.Zero);
    }

    private void ToggleMaximize() => _form.WindowState = _form.WindowState == FormWindowState.Maximized
        ? FormWindowState.Normal : FormWindowState.Maximized;

    protected override void WndProc(ref Message m)
    {
        // Under the maximize button, let the hit test fall through to the form (Snap Layouts).
        if (m.Msg == 0x84 && _form is GradientForm form && WindowsAppearance.IsWindows11
            && form.IsOverSnapMaximizeButton(Cursor.Position))
        {
            m.Result = new IntPtr(-1); // HTTRANSPARENT
            return;
        }
        base.WndProc(ref m);
    }
}

internal sealed class RoundedActionButton : Button
{
    /// <summary>Optional Segoe MDL2 Assets glyph drawn before the text (the reference buttons carry a
    /// line icon, e.g. upload / add). Null keeps the plain text button.</summary>
    public string? IconGlyph { get; set; }

    /// <summary>Draws a trailing chevron, for buttons that open a drop-down menu.</summary>
    public bool ShowDropDownArrow { get; set; }

    public RoundedActionButton()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint
            | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        FlatStyle = FlatStyle.Flat;
        FlatAppearance.BorderSize = 1;
    }

    /// <summary>Width that fits the icon, text and chevron with the button's horizontal padding.</summary>
    public int PreferredContentWidth()
    {
        int width = TextRenderer.MeasureText(Text, Font).Width + Padding.Horizontal + 12;
        if (IconGlyph != null)
            using (var iconFont = IconFont())
                width += TextRenderer.MeasureText(IconGlyph, iconFont, Size.Empty, TextFormatFlags.NoPadding).Width + 8;
        if (ShowDropDownArrow) width += 22;
        return width;
    }

    private Font IconFont() => new("Segoe MDL2 Assets", Font.SizeInPoints + 1F);

    // The corners outside the rounded shape show what is behind the button. This used to be an empty
    // override: those pixels were never painted, and with double buffering they kept whatever the
    // shared back buffer last held — stray fragments of other controls at the button's corners.
    protected override void OnPaintBackground(PaintEventArgs pevent)
    {
        if (Parent != null) ButtonRenderer.DrawParentBackground(pevent.Graphics, ClientRectangle, this);
        else using (var back = new SolidBrush(ModernUi.Background)) pevent.Graphics.FillRectangle(back, ClientRectangle);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        var bounds = ClientRectangle;
        bounds.Inflate(-1, -1);
        float radius = Math.Min(LogicalToDeviceUnits(8), ClientSize.Height / 2f);
        // Disabled: fade the fill toward the surface and drop the accent/danger border, so a primary or
        // danger button that can't be used right now doesn't look exactly like one that can.
        var palette = ModernUi.PaletteFor(this);
        Color fillColor = Enabled ? BackColor : palette.IsHighContrast ? SystemColors.Control : Blend(BackColor, palette.Surface, 0.7);
        using var fill = new SolidBrush(fillColor);
        ModernUi.FillRounded(e.Graphics, fill, ClientRectangle, radius);
        if (FlatAppearance.BorderSize > 0)
        {
            using var border = new Pen(Enabled ? FlatAppearance.BorderColor : palette.Border, FlatAppearance.BorderSize);
            ModernUi.StrokeRounded(e.Graphics, border, ClientRectangle, radius);
        }
        Color textColor = Enabled ? ForeColor : palette.IsHighContrast ? SystemColors.GrayText : palette.Muted;
        var textBounds = bounds;
        if (ShowDropDownArrow)
        {
            // Chevron at the right edge; the text stays left-aligned like the reference drop-down.
            int cx = bounds.Right - LogicalToDeviceUnits(16), cy = bounds.Top + bounds.Height / 2;
            using var chevron = new Pen(textColor, 1.6F) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
            e.Graphics.DrawLines(chevron, new[] { new PointF(cx - 5, cy - 2.5f), new PointF(cx, cy + 2.5f), new PointF(cx + 5, cy - 2.5f) });
            textBounds = Rectangle.FromLTRB(bounds.Left + Padding.Left + LogicalToDeviceUnits(4), bounds.Top, bounds.Right - LogicalToDeviceUnits(28), bounds.Bottom);
            TextRenderer.DrawText(e.Graphics, Text, Font, textBounds, textColor,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        }
        else if (IconGlyph != null)
        {
            // Icon + text centered as one group.
            using var iconFont = IconFont();
            var iconSize = TextRenderer.MeasureText(IconGlyph, iconFont, Size.Empty, TextFormatFlags.NoPadding);
            int textWidth = Math.Min(TextRenderer.MeasureText(Text, Font).Width, Math.Max(0, bounds.Width - iconSize.Width - 20));
            int left = bounds.Left + Math.Max(4, (bounds.Width - iconSize.Width - 8 - textWidth) / 2);
            TextRenderer.DrawText(e.Graphics, IconGlyph, iconFont,
                new Rectangle(left, bounds.Top, iconSize.Width, bounds.Height), textColor,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
            TextRenderer.DrawText(e.Graphics, Text, Font,
                new Rectangle(left + iconSize.Width + 8, bounds.Top, textWidth, bounds.Height), textColor,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        }
        else
        {
            TextRenderer.DrawText(e.Graphics, Text, Font, bounds, textColor,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        }
        if (Focused && ShowFocusCues)
        {
            using var focus = new Pen(palette.IsHighContrast ? ForeColor : palette.Focus, 2) { DashStyle = DashStyle.Dot };
            e.Graphics.DrawRectangle(focus, Rectangle.Inflate(bounds, -LogicalToDeviceUnits(5), -LogicalToDeviceUnits(5)));
        }
    }

    private static Color Blend(Color from, Color to, double amount) => Color.FromArgb(
        from.A,
        (int)(from.R + (to.R - from.R) * amount),
        (int)(from.G + (to.G - from.G) * amount),
        (int)(from.B + (to.B - from.B) * amount));

}

internal sealed class ToggleSwitch : Control
{
    private bool _checked;
    public event EventHandler? CheckedChanged;
    public bool Checked
    {
        get => _checked;
        set
        {
            if (_checked == value) return;
            _checked = value;
            Invalidate();
            CheckedChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public ToggleSwitch()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint
            | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw
            | ControlStyles.SupportsTransparentBackColor | ControlStyles.Selectable, true);
        BackColor = Color.Transparent;
        Size = new Size(52, 28);
        Cursor = Cursors.Hand;
        TabStop = true;
    }

    protected override void OnClick(EventArgs e)
    {
        Checked = !Checked;
        base.OnClick(e);
    }

    protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
    protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyCode is Keys.Space or Keys.Enter)
        {
            Checked = !Checked;
            e.Handled = true;
            e.SuppressKeyPress = true;
            return;
        }
        base.OnKeyDown(e);
    }

    // The background used to be left unpainted (an empty OnPaintBackground): everything outside the
    // rounded track kept whatever pixels were there before, which on screen showed as stray text
    // under the switch. The base call paints the parent's background through the transparent areas.

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        var track = ClientRectangle;
        track.Inflate(-1, -3);
        using var trackBrush = new SolidBrush(Checked ? ModernUi.Accent : ModernUi.Border);
        ModernUi.FillRounded(e.Graphics, trackBrush, track, track.Height / 2f);
        int d = track.Height - 6;
        int x = Checked ? track.Right - d - 3 : track.Left + 3;
        using var knob = new SolidBrush(Color.White);
        e.Graphics.FillEllipse(knob, x, track.Top + 3, d, d);
        if (Focused && ShowFocusCues)
        {
            var palette = ModernUi.PaletteFor(this);
            using var focus = new Pen(palette.IsHighContrast ? ForeColor : palette.Focus, 2) { DashStyle = DashStyle.Dot };
            e.Graphics.DrawRectangle(focus, Rectangle.Inflate(ClientRectangle, -2, -2));
        }
    }

}

/// <summary>品牌标记——设计图左上角的蓝色叠层方块 logo，纯 GDI+ 绘制，不引资源。</summary>
internal sealed class BrandMark : Control
{
    private readonly Image _image;

    public BrandMark()
    {
        // SupportsTransparentBackColor must be enabled BEFORE assigning a transparent BackColor —
        // a bare Control rejects Color.Transparent otherwise ("控件不支持透明的背景色").
        SetStyle(ControlStyles.SupportsTransparentBackColor | ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint, true);
        BackColor = Color.Transparent;
        _image = ProductIcon.LoadBitmap();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
        e.Graphics.DrawImage(_image, ClientRectangle);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _image.Dispose();
        base.Dispose(disposing);
    }
}

internal enum NavIcon { Files, Activities, Devices, Settings, Keyboard }

/// <summary>PLANNING.md §8.1 的左侧导航项——设计图里是「圆角图标 + 文字」的一整块，选中态是一个
/// 圆角高亮块（非之前的字形按钮）。图标用 GDI+ 矢量绘制，不引入任何图标字体/图片资源依赖。
///
/// 继承自 <see cref="Control"/> 而非 <see cref="Button"/>：<see cref="Button"/> 会自绘一遍自己的
/// <c>Text</c>，叠在这里 <see cref="OnPaint"/> 画的文字上形成重影（曾出现「篓佛」这类叠字乱码）。
/// 裸 <see cref="Control"/> 完全由本类接管绘制，杜绝重复绘制，同时仍抛出 <see cref="Control.Click"/>。</summary>
internal sealed class NavItem : Control
{
    private readonly NavIcon _icon;
    private readonly string _label;
    private bool _hover;
    public bool Selected { get; set; }

    /// <summary>Icon-rail layout: glyph centred above a small label, tinted fill when selected.</summary>
    public bool Rail { get; init; }

    public NavItem(NavIcon icon, string text)
    {
        _icon = icon;
        _label = text;
        Cursor = Cursors.Hand;
        Font = new Font(ModernUi.UiFont, 11.5F);
        SetStyle(ControlStyles.SupportsTransparentBackColor | ControlStyles.OptimizedDoubleBuffer
            | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.ResizeRedraw
            | ControlStyles.Selectable, true);
        BackColor = Color.Transparent;
        TabStop = true;
        AccessibleName = text;
        AccessibleRole = AccessibleRole.PushButton;
    }

    protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
    protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyCode is Keys.Enter or Keys.Space)
        {
            OnClick(EventArgs.Empty);
            e.Handled = true;
            e.SuppressKeyPress = true;
            return;
        }
        if (e.KeyCode is Keys.Up or Keys.Down)
        {
            var siblings = Parent?.Controls.OfType<NavItem>().OrderBy(c => c.Top).ToList();
            if (siblings != null)
            {
                int i = siblings.IndexOf(this) + (e.KeyCode == Keys.Down ? 1 : -1);
                if (i >= 0 && i < siblings.Count) siblings[i].Focus();
            }
            e.Handled = true;
            return;
        }
        base.OnKeyDown(e);
    }

    /// <summary>The dotted focus ring, in the same style as <see cref="RoundedActionButton"/>.</summary>
    private void DrawFocusRing(Graphics g, Rectangle rect)
    {
        if (!Focused || !ShowFocusCues) return;
        var palette = ModernUi.PaletteFor(this);
        using var focus = new Pen(palette.IsHighContrast ? ForeColor : palette.Focus, 2) { DashStyle = DashStyle.Dot };
        g.DrawRectangle(focus, Rectangle.Inflate(rect, -3, -3));
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var rect = ClientRectangle;
        if (Rail)
        {
            PaintRail(g, rect);
            return;
        }
        rect.Inflate(-2, -3);

        if (Selected)
        {
            // 对齐效果图：选中项为实心品牌蓝整条 + 白字（不再是半透明浅色块）。
            using var fill = new SolidBrush(ModernUi.Accent);
            ModernUi.FillRounded(g, fill, rect, LogicalToDeviceUnits(12));
        }
        else if (_hover)
        {
            using var fill = new SolidBrush(Color.FromArgb(28, ModernUi.Accent.R, ModernUi.Accent.G, ModernUi.Accent.B));
            ModernUi.FillRounded(g, fill, rect, LogicalToDeviceUnits(12));
        }

        Color fg = Selected ? ModernUi.AccentForeground : ModernUi.Muted;
        int iconSize = LogicalToDeviceUnits(20);
        int iconLeft = rect.Left + LogicalToDeviceUnits(14);
        var iconRect = new Rectangle(iconLeft, rect.Top + (rect.Height - iconSize) / 2, iconSize, iconSize);
        VectorIcons.Draw(g, _icon, iconRect, fg);
        var textRect = new Rectangle(iconRect.Right + LogicalToDeviceUnits(12), rect.Top,
            rect.Right - iconRect.Right - LogicalToDeviceUnits(12), rect.Height);
        TextRenderer.DrawText(g, _label, Font, textRect, fg,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        DrawFocusRing(g, rect);
    }

    private void PaintRail(Graphics g, Rectangle rect)
    {
        if (Selected || _hover)
        {
            using var fill = new SolidBrush(Selected ? ModernUi.NavActive
                : ModernUi.Palette.IsHighContrast ? SystemColors.Control : Color.FromArgb(24, ModernUi.Text.R, ModernUi.Text.G, ModernUi.Text.B));
            ModernUi.FillRounded(g, fill, rect, LogicalToDeviceUnits(5));
        }
        Color fg = Selected ? (ModernUi.Palette.IsHighContrast ? SystemColors.HighlightText : ModernUi.AccentText) : ModernUi.Muted;
        int iconSize = LogicalToDeviceUnits(22);
        int textHeight = TextRenderer.MeasureText(_label, Font).Height;
        int top = rect.Top + (rect.Height - iconSize - LogicalToDeviceUnits(3) - textHeight) / 2;
        VectorIcons.Draw(g, _icon, new Rectangle(rect.Left + (rect.Width - iconSize) / 2, top, iconSize, iconSize), fg);
        TextRenderer.DrawText(g, _label, Font, new Rectangle(rect.Left, top + iconSize + LogicalToDeviceUnits(3), rect.Width, textHeight), fg,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.Top | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);
        DrawFocusRing(g, rect);
    }
}

/// <summary>共用的矢量图标绘制（导航 / 文件类型角标 / Caster 终端卡片都会用到），纯 GDI+ 描边，
/// 不引入图标字体或图片资源——符合"复用平台原生能力、不加依赖"的原则。</summary>
internal static class VectorIcons
{
    public static void Draw(Graphics g, NavIcon icon, Rectangle r, Color color)
    {
        using var pen = new Pen(color, Math.Max(1.6f, r.Width / 11f)) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round };
        using var brush = new SolidBrush(color);
        switch (icon)
        {
            case NavIcon.Files: DrawFolder(g, r, pen); break;
            case NavIcon.Activities: DrawCalendar(g, r, pen); break;
            case NavIcon.Devices: DrawMonitor(g, r, pen); break;
            case NavIcon.Settings: DrawGear(g, r, pen, brush); break;
            case NavIcon.Keyboard: DrawKeyboard(g, r, pen, brush); break;
        }
    }

    private static void DrawFolder(Graphics g, Rectangle r, Pen pen)
    {
        float x = r.Left, y = r.Top, w = r.Width, h = r.Height;
        using var path = new GraphicsPath();
        path.AddLine(x + w * 0.06f, y + h * 0.28f, x + w * 0.40f, y + h * 0.28f);
        path.AddLine(x + w * 0.40f, y + h * 0.28f, x + w * 0.50f, y + h * 0.42f);
        path.AddLine(x + w * 0.50f, y + h * 0.42f, x + w * 0.94f, y + h * 0.42f);
        path.AddLine(x + w * 0.94f, y + h * 0.42f, x + w * 0.94f, y + h * 0.86f);
        path.AddLine(x + w * 0.94f, y + h * 0.86f, x + w * 0.06f, y + h * 0.86f);
        path.CloseFigure();
        g.DrawPath(pen, path);
    }

    private static void DrawCalendar(Graphics g, Rectangle r, Pen pen)
    {
        var body = new RectangleF(r.Left + r.Width * 0.08f, r.Top + r.Height * 0.16f, r.Width * 0.84f, r.Height * 0.74f);
        g.DrawRectangle(pen, body.X, body.Y, body.Width, body.Height);
        g.DrawLine(pen, body.Left, body.Top + body.Height * 0.28f, body.Right, body.Top + body.Height * 0.28f);
        g.DrawLine(pen, r.Left + r.Width * 0.30f, r.Top + r.Height * 0.06f, r.Left + r.Width * 0.30f, body.Top + 2);
        g.DrawLine(pen, r.Left + r.Width * 0.70f, r.Top + r.Height * 0.06f, r.Left + r.Width * 0.70f, body.Top + 2);
    }

    private static void DrawMonitor(Graphics g, Rectangle r, Pen pen)
    {
        var screen = new RectangleF(r.Left + r.Width * 0.06f, r.Top + r.Height * 0.14f, r.Width * 0.88f, r.Height * 0.56f);
        g.DrawRectangle(pen, screen.X, screen.Y, screen.Width, screen.Height);
        g.DrawLine(pen, r.Left + r.Width * 0.5f, screen.Bottom, r.Left + r.Width * 0.5f, r.Top + r.Height * 0.86f);
        g.DrawLine(pen, r.Left + r.Width * 0.30f, r.Top + r.Height * 0.90f, r.Left + r.Width * 0.70f, r.Top + r.Height * 0.90f);
    }

    private static void DrawKeyboard(Graphics g, Rectangle r, Pen pen, SolidBrush brush)
    {
        var body = new RectangleF(r.Left + r.Width * 0.04f, r.Top + r.Height * 0.22f, r.Width * 0.92f, r.Height * 0.56f);
        g.DrawRectangle(pen, body.X, body.Y, body.Width, body.Height);
        // Two rows of key dots and a spacebar line — reads as a keyboard at rail-icon size.
        foreach (float fy in new[] { 0.38f, 0.52f })
            foreach (float fx in new[] { 0.24f, 0.42f, 0.58f, 0.76f })
            {
                float d = Math.Max(2f, r.Width * 0.07f);
                g.FillEllipse(brush, r.Left + r.Width * fx - d / 2, r.Top + r.Height * fy - d / 2, d, d);
            }
        g.DrawLine(pen, r.Left + r.Width * 0.32f, r.Top + r.Height * 0.68f, r.Left + r.Width * 0.68f, r.Top + r.Height * 0.68f);
    }

    private static void DrawGear(Graphics g, Rectangle r, Pen pen, SolidBrush brush)
    {
        float cx = r.Left + r.Width / 2f, cy = r.Top + r.Height / 2f;
        float outer = r.Width * 0.42f, inner = r.Width * 0.18f;
        using var path = new GraphicsPath();
        for (int i = 0; i < 8; i++)
        {
            double a1 = i * Math.PI / 4 + Math.PI / 16;
            double a2 = i * Math.PI / 4 + Math.PI / 8 - Math.PI / 16;
            double a3 = i * Math.PI / 4 + Math.PI / 8 + Math.PI / 16;
            float tooth = r.Width * 0.50f;
            path.AddLine((float)(cx + outer * Math.Cos(i * Math.PI / 4 - Math.PI / 16)), (float)(cy + outer * Math.Sin(i * Math.PI / 4 - Math.PI / 16)),
                         (float)(cx + tooth * Math.Cos(a1)), (float)(cy + tooth * Math.Sin(a1)));
            path.AddLine((float)(cx + tooth * Math.Cos(a1)), (float)(cy + tooth * Math.Sin(a1)),
                         (float)(cx + tooth * Math.Cos(a2)), (float)(cy + tooth * Math.Sin(a2)));
            path.AddLine((float)(cx + tooth * Math.Cos(a2)), (float)(cy + tooth * Math.Sin(a2)),
                         (float)(cx + outer * Math.Cos(a3)), (float)(cy + outer * Math.Sin(a3)));
        }
        path.CloseFigure();
        g.DrawPath(pen, path);
        g.DrawEllipse(pen, cx - inner, cy - inner, inner * 2, inner * 2);
    }
}

/// <summary>A Windows 11 caption button: Segoe Fluent Icons glyph (Segoe MDL2 Assets on Windows 10, the
/// same code points), 46 px wide, a faint text-coloured fill on hover/press and the system red behind a
/// white glyph for close. Painted from the current palette, so theme switches need no remapping.</summary>
internal sealed class CaptionButton : Control
{
    public const string MinimizeGlyph = "\uE921", MaximizeGlyph = "\uE922", RestoreGlyph = "\uE923", CloseGlyph = "\uE8BB";

    private static readonly string IconFontFamily = PickIconFont();
    private readonly bool _isClose;
    private string _glyph;
    private bool _hot, _pressed;

    public CaptionButton(string glyph, bool isClose = false)
    {
        _glyph = glyph;
        _isClose = isClose;
        Dock = DockStyle.Right;
        Width = 46;
        TabStop = false;
        // Styles first: a transparent BackColor throws unless SupportsTransparentBackColor is already set.
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer
            | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
        SetStyle(ControlStyles.Selectable, false);
        BackColor = Color.Transparent;
        Font = new Font(IconFontFamily, 7.5F);
    }

    public string Glyph
    {
        get => _glyph;
        set { if (_glyph != value) { _glyph = value; Invalidate(); } }
    }

    /// <summary>Answer HTTRANSPARENT to hit tests (Windows 11 only) so the form can report HTMAXBUTTON
    /// for Snap Layouts; hover and clicks then come through <see cref="SetNonClientState"/>.</summary>
    internal bool PassHitTestToForm { get; set; }

    internal bool NonClientPressed => _pressed;

    internal void SetNonClientState(bool hot, bool? pressed)
    {
        bool newPressed = pressed ?? _pressed;
        if (_hot == hot && _pressed == newPressed) return;
        _hot = hot;
        _pressed = newPressed;
        Invalidate();
    }

    internal void RaiseClick() => OnClick(EventArgs.Empty);

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == 0x84 && PassHitTestToForm && WindowsAppearance.IsWindows11)
        {
            m.Result = new IntPtr(-1); // HTTRANSPARENT
            return;
        }
        base.WndProc(ref m);
    }

    private static string PickIconFont()
    {
        using var installed = new System.Drawing.Text.InstalledFontCollection();
        var names = installed.Families.Select(f => f.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return names.Contains("Segoe Fluent Icons") ? "Segoe Fluent Icons"
            : names.Contains("Segoe MDL2 Assets") ? "Segoe MDL2 Assets" : "Segoe UI Symbol";
    }

    protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); _hot = true; Invalidate(); }
    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); _hot = false; _pressed = false; Invalidate(); }
    protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); if (e.Button == MouseButtons.Left) { _pressed = true; Invalidate(); } }
    protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); _pressed = false; Invalidate(); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var background = Parent?.BackColor ?? ModernUi.Rail;
        Color fill = background, ink = ModernUi.Text;
        if (_isClose && (_hot || _pressed))
        {
            fill = _pressed ? Color.FromArgb(148, 22, 15) : Color.FromArgb(196, 43, 28);
            ink = Color.White;
        }
        else if (_pressed) fill = Mix(background, ModernUi.Text, 0.06);
        else if (_hot) fill = Mix(background, ModernUi.Text, 0.09);
        using (var brush = new SolidBrush(fill)) e.Graphics.FillRectangle(brush, ClientRectangle);
        TextRenderer.DrawText(e.Graphics, IconFontFamily == "Segoe UI Symbol" ? FallbackText() : _glyph, Font, ClientRectangle,
            Enabled ? ink : ModernUi.Muted, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
    }

    private string FallbackText() => _glyph switch
    {
        CloseGlyph => "×", MinimizeGlyph => "—", RestoreGlyph => "❐", _ => "□",
    };

    private static Color Mix(Color a, Color b, double amount) => Color.FromArgb(
        (int)(a.R + (b.R - a.R) * amount), (int)(a.G + (b.G - a.G) * amount), (int)(a.B + (b.B - a.B) * amount));
}

/// <summary>The app's themed menu renderer (palette colours via <see cref="Panels.FilesPanel.FileMenuColorTable"/>)
/// plus Windows 11 small rounded corners on every menu window it draws, submenus included.</summary>
internal sealed class ThemedMenuRenderer : ToolStripProfessionalRenderer
{
    private readonly Func<UiPalette> _palette;
    public ThemedMenuRenderer(Func<UiPalette>? palette = null) : base(new Panels.FilesPanel.FileMenuColorTable(palette)) =>
        _palette = palette ?? (() => ModernUi.Palette);

    protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
    {
        var palette = _palette();
        e.TextColor = palette.IsHighContrast
            ? !e.Item.Enabled ? SystemColors.GrayText : e.Item.Selected ? SystemColors.HighlightText : SystemColors.WindowText
            : e.Item.Enabled ? palette.Text : palette.Muted;
        base.OnRenderItemText(e);
    }

    protected override void Initialize(ToolStrip toolStrip)
    {
        base.Initialize(toolStrip);
        if (!WindowsAppearance.IsWindows11) return;
        if (toolStrip is ToolStripDropDown dropDown) dropDown.Opened += (_, _) => WindowsAppearance.UseMenuCorners(dropDown);
        foreach (ToolStripItem item in toolStrip.Items) HookSubmenu(item);
        toolStrip.ItemAdded += (_, e) => HookSubmenu(e.Item);
    }

    private static void HookSubmenu(ToolStripItem? item)
    {
        if (item is ToolStripDropDownItem owner)
            owner.DropDownOpened += (_, _) => WindowsAppearance.UseMenuCorners(owner.DropDown);
    }
}
