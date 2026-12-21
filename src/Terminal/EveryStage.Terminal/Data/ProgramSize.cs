namespace EveryStage.Terminal.Data;

/// <summary>
/// Big-screen picture size （画面尺寸）: the global 设置 value
/// (<see cref="AppSettings.ProgramVideoScaleMode"/> / <see cref="AppSettings.ProgramVideoScalePercent"/>,
/// key names kept from when this was video-only) with an optional per-file override on
/// <see cref="MediaFile"/>. The file wins where it sets a value; each dimension falls back
/// independently, so a file may pin only the mode or only the percent.
/// </summary>
public static class ProgramSize
{
    /// <summary>The percents the right-click menus offer (the settings page allows any 50–100).</summary>
    public static readonly int[] MenuPercents = { 100, 90, 80, 70, 60, 50 };

    /// <summary>The mode/percent actually used for <paramref name="file"/> on the big screen:
    /// per-file override where set, global otherwise, percent clamped to 50–100.</summary>
    public static (ProgramVideoMode Mode, int Percent) Effective(MediaFile? file, AppSettings settings) =>
        (file?.ScaleModeOverride ?? settings.ProgramVideoScaleMode,
         Math.Clamp(file?.ScalePercentOverride ?? settings.ProgramVideoScalePercent, 50, 100));

    /// <summary>True when the file pins either dimension, so changing the global value alone
    /// does not move its picture.</summary>
    public static bool HasOverride(MediaFile? file) =>
        file?.ScaleModeOverride != null || file?.ScalePercentOverride != null;

    /// <summary>Only video and image take a picture size; documents and audio always show
    /// whole at 100% (a stretched document or cropped page helps nobody).</summary>
    public static bool AppliesTo(MediaFile? file) => file?.Kind is MediaKind.Video or MediaKind.Image;

    public static string Caption(ProgramVideoMode mode) => mode switch
    {
        ProgramVideoMode.Fill => "填充",
        ProgramVideoMode.Stretch => "拉伸",
        _ => "适应",
    };
}
