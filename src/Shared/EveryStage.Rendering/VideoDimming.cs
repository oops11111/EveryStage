namespace EveryStage.Rendering;

/// <summary>
/// Maps the fade-to-black picture level onto a D3D11 video-processor Brightness filter level.
/// The D3D11 video processor has no ProcAmp control; its Brightness image filter is the
/// equivalent, applied by the video processor on the same blit that presents the frame — so the
/// darkening travels through the same swap chain (and any hardware overlay plane) as the video
/// itself, where a GDI overlay window cannot reach.
///
/// The driver reports the filter's range (Minimum/Maximum/Default are actual filter values;
/// Multiplier translates between the integer level passed to the filter call and the actual
/// value: Actual = Set × Multiplier). The level interpolates linearly from Default at full
/// picture to Minimum at black. Pure, so it is unit-tested without a GPU; it takes the range as
/// plain numbers rather than the Vortice range struct so this file stays dependency-free and can
/// be linked into the core self-tests. Callers must treat a zero multiplier (or a maximum that
/// does not exceed the minimum) as an unusable range and fall back, never call this with it.
/// </summary>
public static class VideoDimming
{
    /// <summary>Integer Brightness filter level for <paramref name="pictureDim"/> (1 = full
    /// picture, 0 = black; out-of-range values clamp). Returns 0 for a degenerate range
    /// (zero multiplier) — callers treat that range as unsupported.</summary>
    public static int BrightnessLevel(double pictureDim, float minimum, float defaultValue, float multiplier)
    {
        if (multiplier == 0f) return 0;
        double dim = Math.Clamp(pictureDim, 0.0, 1.0);
        double actual = defaultValue + (minimum - defaultValue) * (1.0 - dim);
        return (int)Math.Round(actual / multiplier, MidpointRounding.AwayFromZero);
    }
}
