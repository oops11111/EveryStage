using EveryStage.Terminal.Display;

namespace EveryStage.Terminal.Receiving;

/// <summary>Counts decoded frames and presentation submissions, not physical screen refreshes.
/// <c>KeyframeRequests</c> is the cumulative count of keyframe requests this stream's decoder has
/// raised (access units dropped under backpressure, or decode errors — P-25); it rides along here
/// so <c>DeviceCastController</c> can forward it in the periodic CastStatus report without growing
/// a second statistics channel. It defaults to 0 so test doubles need not report it.</summary>
internal readonly record struct CastFrameStatistics(long Decoded, long ProgramSubmitted, long ProgramSkipped,
    long PreviewSubmitted, long PreviewSkipped, long QueueOverflow, long AudioLateDropped,
    long KeyframeRequests = 0);

internal interface IDeviceCastStream : IDisposable
{
    event Action<IReadOnlyList<ushort>> VideoPacketsMissing;
    event Action<string> AudioDegraded;

    bool AudioMuted { get; set; }
    DateTime LastPacketReceivedAt { get; }
    int ConsecutiveVideoDecodeErrors { get; }
    bool PresentLoopFailed { get; }
    bool DecodeLoopFailed { get; }
    long FramesDecoded { get; }
    CastFrameStatistics FrameStatistics { get; }
    long BytesReceived { get; }
    string? LastError { get; }
    /// <summary>Most recent present exception with type + HRESULT, sticky (see
    /// <c>CastReceiver.LastPresentError</c>); null when no present has ever thrown. Defaulted so
    /// test doubles need not report it.</summary>
    string? LastPresentError => null;
    /// <summary>Consecutive Program/preview present exceptions at this moment (see
    /// <c>CastReceiver.ConsecutiveProgramPresentErrors</c>). Defaulted for test doubles.</summary>
    int ConsecutiveProgramPresentErrors => 0;
    int ConsecutivePreviewPresentErrors => 0;
    /// <summary>"hardware" or "software" once <see cref="Start"/> has opened the decoder, null
    /// before. Defaulted for test doubles.</summary>
    string? DecoderKind => null;
    /// <summary>Why the hardware decoder was not used, when <see cref="DecoderKind"/> is
    /// "software". Defaulted for test doubles.</summary>
    string? HardwareUnavailableReason => null;
    /// <summary>Which H.264 input-type variant the decoder accepted. Defaulted for test doubles.</summary>
    string? InputTypeDescription => null;
    bool HasAudio { get; }
    long AudioBytesReceived { get; }
    string? AudioError { get; }
    long PayloadTypeMismatches { get; }
    double? EstimatedPacketLossPercent { get; }
    long VideoPacketsLost { get; }

    void Start();
    void RequestDefaultAudioMigration();
    void AttachProgram(VideoSurface surface);
    void DetachProgram();
}
