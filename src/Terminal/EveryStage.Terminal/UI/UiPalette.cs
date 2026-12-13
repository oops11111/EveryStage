using EveryStage.Terminal.Data;

namespace EveryStage.Terminal.UI;

/// <summary>Semantic design tokens shared by the application frame and its panels.
/// Text/icon colours and filled-button colours have separate roles. Preview, Program and selection
/// use independent tokens so live output cannot be confused with a selected item.</summary>
internal sealed record UiPalette(
    Color Background,
    Color Rail,
    Color Surface,
    Color SurfaceRaised,
    Color Border,
    Color Text,
    Color Muted,
    Color Accent,
    Color Danger,
    Color Warning,
    Color Success,
    Color GlassTint)
{
    public Color AccentFill { get; init; } = Color.FromArgb(40, 90, 190);
    public Color DangerFill { get; init; } = Color.FromArgb(180, 40, 48);
    public Color ProgramBorder { get; init; } = Color.FromArgb(198, 66, 94);
    public Color Preview { get; init; } = Color.FromArgb(34, 197, 94);
    public Color PreviewForeground { get; init; } = Color.Black;
    public bool IsHighContrast { get; init; }
    public Color AccentFillForeground { get; init; } = Color.White;
    public Color DangerFillForeground { get; init; } = Color.White;
    public Color Focus { get; init; } = Color.FromArgb(66, 132, 245);
    public static UiPalette For(AppTheme theme) => ThemeManager.HighContrast ? SystemContrast() : Normal(theme);
    internal static UiPalette Normal(AppTheme theme) => ThemeManager.Resolve(theme) switch
    {
        // Light: cool porcelain panels with cobalt focus.
        AppTheme.Light => new(
            Color.FromArgb(235, 242, 254), Color.FromArgb(224, 236, 255), Color.White,
            Color.FromArgb(244, 248, 255), Color.FromArgb(169, 193, 229), Color.FromArgb(14, 36, 75),
            Color.FromArgb(70, 92, 126), Color.FromArgb(17, 83, 215), Color.FromArgb(189, 42, 61),
            Color.FromArgb(137, 87, 4), Color.FromArgb(10, 112, 75), Color.FromArgb(209, 248, 252, 255))
            { AccentFill = Color.FromArgb(17, 83, 215), Focus = Color.FromArgb(17, 83, 215),
              Preview = Color.FromArgb(22, 125, 82), PreviewForeground = Color.White },
        // Stage: deep blue surfaces and cyan highlights.
        AppTheme.Tech => new(
            Color.FromArgb(3, 18, 46), Color.FromArgb(6, 35, 76), Color.FromArgb(7, 40, 79),
            Color.FromArgb(12, 55, 102), Color.FromArgb(35, 108, 169), Color.FromArgb(234, 248, 255),
            Color.FromArgb(160, 200, 237), Color.FromArgb(30, 220, 255), Color.FromArgb(255, 110, 130),
            Color.FromArgb(255, 207, 84), Color.FromArgb(55, 225, 165), Color.FromArgb(205, 7, 41, 82))
            { AccentFill = Color.FromArgb(0, 100, 157), Focus = Color.FromArgb(30, 220, 255),
              DangerFill = Color.FromArgb(180, 40, 56) },
        // Dark: neutral graphite with warm amber selection. Keep warning yellow distinct.
        _ => new(
            Color.FromArgb(16, 17, 20), Color.FromArgb(23, 24, 27), Color.FromArgb(32, 33, 37),
            Color.FromArgb(44, 45, 50), Color.FromArgb(78, 81, 89), Color.FromArgb(249, 247, 243),
            Color.FromArgb(187, 190, 198), Color.FromArgb(255, 165, 54), Color.FromArgb(255, 117, 134),
            Color.FromArgb(255, 224, 100), Color.FromArgb(73, 225, 144), Color.FromArgb(210, 33, 34, 38))
            { AccentFill = Color.FromArgb(160, 72, 8), Focus = Color.FromArgb(255, 177, 76) },
    };

    private static UiPalette SystemContrast() => new(
        SystemColors.Window, SystemColors.Control, SystemColors.Window, SystemColors.Control,
        SystemColors.WindowText, SystemColors.WindowText, SystemColors.WindowText,
        SystemColors.Highlight, SystemColors.WindowText, SystemColors.WindowText,
        SystemColors.WindowText, SystemColors.Window)
    {
        IsHighContrast = true,
        AccentFill = SystemColors.Highlight, AccentFillForeground = SystemColors.HighlightText,
        DangerFill = SystemColors.Highlight, DangerFillForeground = SystemColors.HighlightText,
        ProgramBorder = SystemColors.WindowText, Preview = SystemColors.WindowText,
        PreviewForeground = SystemColors.Window, Focus = SystemColors.Highlight,
    };
}
