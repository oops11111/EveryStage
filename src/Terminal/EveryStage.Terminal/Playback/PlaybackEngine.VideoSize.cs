using EveryStage.Terminal.Data;
using ScaleMode = EveryStage.Rendering.VideoScaleMode;

namespace EveryStage.Terminal.Playback;

public sealed partial class PlaybackEngine
{
    private int _videoScalePercent = 100;

    /// <summary>Settings changed: re-resolve the big-screen picture size for whatever is on air
    /// (a file with its own override keeps it — see <see cref="ProgramSize.Effective"/>).</summary>
    internal void ApplyProgramVideoSize(AppSettings settings) => RefreshProgramSize();

    /// <summary>
    /// Re-applies the effective 画面尺寸 (mode + percent) to the Program surfaces. Called when
    /// the global setting changes, when a file starts, on stop/failure (back to 适应/100), and
    /// from the right-click menus via MainWindow when a per-file override is edited — pass the
    /// edited <paramref name="changed"/> file so an on-air copy with the same Id (the library
    /// entry vs. the activity clone) picks the new override up live.
    ///
    /// Program channel only: Preview keeps its FitWidth picture. Only video and image take a
    /// size; documents/audio/other content are forced to 适应/100 so a previous item's 拉伸 can
    /// never leak onto a page. While a device cast owns the big screen the surfaces are the
    /// cast's (Stretch) and are not touched — the size is re-applied when local content
    /// returns (the restore replays the file, which lands here again).
    /// </summary>
    public void RefreshProgramSize(MediaFile? changed = null)
    {
        if (Channel != PlaybackChannel.Program) return;
        if (changed != null && _currentFile != null && changed.Id == _currentFile.Id
            && !ReferenceEquals(changed, _currentFile))
        {
            _currentFile.ScaleModeOverride = changed.ScaleModeOverride;
            _currentFile.ScalePercentOverride = changed.ScalePercentOverride;
        }
        var file = _currentFile;
        var (mode, percent) = ProgramSize.AppliesTo(file)
            ? ProgramSize.Effective(file, _settingsStore.Current)
            : (ProgramVideoMode.Fit, 100);
        _videoScaleMode = mode switch
        {
            ProgramVideoMode.Fill => ScaleMode.Fill,
            ProgramVideoMode.Stretch => ScaleMode.Stretch,
            _ => ScaleMode.Fit,
        };
        _videoScalePercent = percent;
        if (_stateMachine?.Source == StateMachine.ProgramSource.DeviceCast) return;
        _videoSurface?.SetVideoSize(_videoScaleMode, _videoScalePercent);
        _output.ContentSurface.ScaleMode = _videoScaleMode;
        _output.ContentSurface.ScalePercent = _videoScalePercent;
    }
}
