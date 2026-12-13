using System.Runtime.CompilerServices;
using EveryStage.Terminal.Data;
using Microsoft.Win32;

namespace EveryStage.Terminal.UI;

public static class ThemeManager
{
    private sealed class RootPalette { public UiPalette? Value; }
    private static readonly ConditionalWeakTable<Control, RootPalette> s_rootPalettes = new();
    private static readonly ConditionalWeakTable<Form, object> s_styledDialogs = new();
    // Test injection never writes Windows settings and is not exposed as a user override.
    internal static Func<bool>? HighContrastProbe { get; set; }
    internal static bool HighContrast => HighContrastProbe?.Invoke() ?? SystemInformation.HighContrast;
    /// <summary>The concrete theme for a configured one: "跟随系统" becomes Light or Dark from Windows'
    /// app mode at the time of the call.</summary>
    public static AppTheme Resolve(AppTheme theme) => theme == AppTheme.System
        ? (WindowsAppearance.SystemUsesLightTheme() ? AppTheme.Light : AppTheme.Dark)
        : theme;

    /// <summary>Re-applies through <paramref name="reapply"/> when Windows switches between light and dark
    /// while the configured theme is "跟随系统". Unsubscribes when <paramref name="owner"/> is disposed —
    /// <see cref="SystemEvents"/> is static and would otherwise keep the window alive.</summary>
    public static void FollowSystemTheme(Control owner, Func<AppTheme> configured, Action reapply)
    {
        UserPreferenceChangedEventHandler handler = (_, e) =>
        {
            if (e.Category is not (UserPreferenceCategory.General or UserPreferenceCategory.Accessibility or UserPreferenceCategory.Color)) return;
            if (owner.IsHandleCreated && !owner.IsDisposed) owner.BeginInvoke(reapply);
        };
        SystemEvents.UserPreferenceChanged += handler;
        owner.Disposed += (_, _) => SystemEvents.UserPreferenceChanged -= handler;
    }

    public static void Apply(Control root, AppTheme theme)
    {
        theme = Resolve(theme);
        var previousGlobal = ModernUi.Palette;
        var palette = UiPalette.For(theme);
        ModernUi.SetPalette(palette, theme);
        ApplyRoot(root, theme, palette, previousGlobal);
        if (root is Form owner) ApplyOwnedDialogs(owner, theme, palette, previousGlobal);
    }

    internal static void RegisterStyledDialog(Form dialog)
    {
        s_styledDialogs.GetValue(dialog, _ => new object());
        s_rootPalettes.GetOrCreateValue(dialog).Value = ModernUi.Palette;
    }

    private static void ApplyOwnedDialogs(Form owner, AppTheme theme, UiPalette palette, UiPalette previousGlobal)
    {
        foreach (Form child in owner.OwnedForms)
        {
            if (child.IsDisposed || child.Disposing) continue;
            if (s_styledDialogs.TryGetValue(child, out _)) ApplyRoot(child, theme, palette, previousGlobal);
            ApplyOwnedDialogs(child, theme, palette, previousGlobal);
        }
    }

    private static void ApplyRoot(Control root, AppTheme theme, UiPalette palette, UiPalette previousGlobal)
    {
        var rootPalette = s_rootPalettes.GetOrCreateValue(root);
        var previous = rootPalette.Value ?? previousGlobal;
        if (root.FindForm() is Form form) WindowsAppearance.ApplyTitleBarTheme(form, !HighContrast && theme != AppTheme.Light);
        ApplyRecursive(root, palette, previous);
        rootPalette.Value = palette;
        RefreshThemeAwareControls(root);
        ThemeScrollbars(root);
        root.Invalidate(true);
    }

    /// <summary>Brings a control tree that wasn't attached when <see cref="Apply"/> ran up to the current
    /// palette, mapping from <paramref name="themedWith"/> — the palette it was last themed with.
    /// MainWindow keeps only the visible page in its tree, so the other pages miss both the startup
    /// theme and any theme switch made on 设置 until they are shown.</summary>
    internal static void Reapply(Control root, UiPalette themedWith)
    {
        // Before the early return: a page shown for the first time under the startup palette still
        // needs its scrollbar hooks even though no colour mapping is due.
        ThemeScrollbars(root);
        var palette = ModernUi.Palette;
        if (themedWith == palette) return;
        ApplyRecursive(root, palette, themedWith);
        RefreshThemeAwareControls(root);
        root.Invalidate(true);
    }

    private static readonly ConditionalWeakTable<Control, object> s_scrollbarHooks = new();

    /// <summary>Native scrollbars that match the palette on every scrolling control under
    /// <paramref name="root"/>: applied now where a handle exists, and from HandleCreated for controls
    /// (hidden pages, unselected tab pages) whose handle comes later or gets recreated.</summary>
    private static void ThemeScrollbars(Control root)
    {
        if (root is ScrollableControl { AutoScroll: true } or ListView or TreeView or ListBox)
        {
            if (!s_scrollbarHooks.TryGetValue(root, out _))
            {
                s_scrollbarHooks.Add(root, new object());
                root.HandleCreated += (_, _) => WindowsAppearance.ApplyScrollbarTheme(root, ModernUi.CurrentTheme != AppTheme.Light);
            }
            WindowsAppearance.ApplyScrollbarTheme(root, ModernUi.CurrentTheme != AppTheme.Light);
        }
        foreach (Control child in root.Controls) ThemeScrollbars(child);
    }

    private static void RefreshThemeAwareControls(Control control)
    {
        if (control is EveryStage.Terminal.UI.Panels.ActivitiesPanel activities) activities.RefreshTheme();
        if (control is EveryStage.Terminal.UI.Panels.SettingsPanel settings) settings.RefreshTheme();
        if (control is SharedPreviewDock previewDock) previewDock.RefreshTheme();
        if (control is PresenterStrip presenter) presenter.RefreshTheme();
        foreach (Control child in control.Controls) RefreshThemeAwareControls(child);
    }

    private static void ApplyRecursive(Control control, UiPalette palette, UiPalette previous)
    {
        if (control is SharedPreviewDock dock)
        {
            previous = dock.AppliedPalette ?? previous;
            palette = UiPalette.For(AppTheme.Dark);
            dock.AppliedPalette = palette;
        }
        // FL-03: the run-controls strip is monitor chrome even though it now sits at the bottom
        // of the flow page — its whole subtree keeps the fixed dark palette, like the dock's.
        if (control is MonitorChromePanel) palette = UiPalette.For(AppTheme.Dark);
        if (!ModernUi.ApplyForegroundRole(control, palette))
            control.ForeColor = MapForeground(control.ForeColor, palette, previous);
        if (control is GlassPanel glassPanel)
            glassPanel.GlassTint = palette.GlassTint;
        if (!ModernUi.ApplyBackgroundRole(control, palette)) control.BackColor = control switch
        {
            PillButton => Color.Transparent,
            ToggleSwitch => Color.Transparent,
            GlassPanel => Color.Transparent,
            Label or CheckBox or RadioButton => Color.Transparent,
            Button modernButton when modernButton.BackColor == previous.Accent => palette.Accent,
            Button modernButton when modernButton.BackColor == previous.Danger => palette.Danger,
            Button modernButton when modernButton.BackColor == previous.Rail => palette.Rail,
            Button modernButton when modernButton.BackColor == previous.SurfaceRaised => palette.SurfaceRaised,
            Button => palette.Surface,
            ListView => palette.Background,
            TextBoxBase or TreeView or ListBox or ComboBox or NumericUpDown => palette.Surface,
            TabPage => palette.Background,
            UserControl userControl when userControl.BackColor == Color.Transparent => Color.Transparent,
            Panel panel when panel.BackColor == Color.Transparent => Color.Transparent,
            Panel panel when panel.BackColor == previous.Rail => palette.Rail,
            Panel panel when panel.BackColor == previous.Surface => palette.Surface,
            Panel panel when panel.BackColor == previous.SurfaceRaised => palette.SurfaceRaised,
            Control other when other.BackColor == Color.Transparent => Color.Transparent,
            Control other when other.BackColor == previous.Accent => palette.Accent,
            Control other when other.BackColor == previous.Danger => palette.Danger,
            Control other when other.BackColor == previous.Warning => palette.Warning,
            Control other when other.BackColor == previous.Rail => palette.Rail,
            Control other when other.BackColor == previous.SurfaceRaised => palette.SurfaceRaised,
            Control other when other.BackColor == previous.Surface => palette.Surface,
            _ => palette.Background,
        };
        if (control is Button button)
        {
            if (button.BackColor == palette.Accent || button.BackColor == palette.Danger)
                button.ForeColor = button.BackColor == palette.Accent ? ModernUi.AccentForeground : Color.White;
            button.FlatStyle = FlatStyle.Flat;
            button.FlatAppearance.BorderColor = button.FlatAppearance.BorderColor == previous.Danger
                ? palette.Danger
                : button.FlatAppearance.BorderColor == previous.Border ? palette.Border : palette.Accent;
        }
        foreach (Control child in control.Controls) ApplyRecursive(child, palette, previous);
        if (control is Button roleButton) ModernUi.ApplyButtonRole(roleButton, palette);
    }

    private static Color MapForeground(Color current, UiPalette palette, UiPalette previous)
    {
        if (current == previous.Muted || current == Color.DimGray) return palette.Muted;
        if (current == previous.Success || current == Color.SeaGreen) return palette.Success;
        if (current == previous.Danger || current == Color.DarkRed) return palette.Danger;
        if (current == previous.Warning || current == Color.Goldenrod) return palette.Warning;
        if (current == previous.Accent) return palette.Accent;
        return palette.Text;
    }
}
