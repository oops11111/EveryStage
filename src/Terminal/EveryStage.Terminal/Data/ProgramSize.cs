namespace EveryStage.Terminal.Data;

/// <summary>
/// Big-screen picture size （画面尺寸）: the global 设置 value
/// (<see cref="AppSettings.ProgramVideoScaleMode"/>, key name kept from when this was
/// video-only) with an optional per-file override on <see cref="MediaFile"/>. The file wins
/// where it sets a value; unset follows the global.
/// </summary>
public static class ProgramSize
{
    /// <summary>The mode actually used for <paramref name="file"/> on the big screen:
    /// per-file override where set, global otherwise.</summary>
    public static ProgramVideoMode Effective(MediaFile? file, AppSettings settings) =>
        file?.ScaleModeOverride ?? settings.ProgramVideoScaleMode;

    /// <summary>True when the file pins its own mode, so changing the global value alone
    /// does not move its picture.</summary>
    public static bool HasOverride(MediaFile? file) => file?.ScaleModeOverride != null;

    /// <summary>Only video and image take a picture size; documents and audio always show
    /// whole (a stretched document or cropped page helps nobody).</summary>
    public static bool AppliesTo(MediaFile? file) => file?.Kind is MediaKind.Video or MediaKind.Image;

    public static string Caption(ProgramVideoMode mode) => mode switch
    {
        ProgramVideoMode.Fill => "填充",
        ProgramVideoMode.Stretch => "拉伸",
        _ => "适应",
    };
}
