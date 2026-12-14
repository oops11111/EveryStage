using EveryStage.Terminal.Data;
using ScaleMode = EveryStage.Rendering.VideoScaleMode;

namespace EveryStage.Terminal.Playback;

public sealed partial class PlaybackEngine
{
    private int _videoScalePercent = 100;

    /// <summary>Remember local sizing even while a cast owns the shared Program surface.</summary>
    internal void ApplyProgramVideoSize(AppSettings settings)
    {
        if (Channel != PlaybackChannel.Program) return;
        var mode = settings.ProgramVideoScaleMode switch
        {
            ProgramVideoMode.Fill => ScaleMode.Fill,
            ProgramVideoMode.Stretch => ScaleMode.Stretch,
            _ => ScaleMode.Fit,
        };
        if (_videoScaleMode == mode && _videoScalePercent == settings.ProgramVideoScalePercent) return;
        _videoScaleMode = mode;
        _videoScalePercent = settings.ProgramVideoScalePercent;
        if (_currentFile?.Kind == MediaKind.Video && _stateMachine?.Source == StateMachine.ProgramSource.LocalMedia)
            _videoSurface?.SetVideoSize(_videoScaleMode, _videoScalePercent);
    }
}
