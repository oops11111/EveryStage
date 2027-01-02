using System.Net;
using EveryStage.Discovery;
using EveryStage.Rendering;
using EveryStage.Terminal.Devices;
using EveryStage.Terminal.Display;
using EveryStage.Terminal.Logging;
using EveryStage.Terminal.Playback;
using EveryStage.Terminal.StateMachine;
using EveryStage.Terminal.UI;

namespace EveryStage.Terminal.Receiving;

/// <summary>UI-thread coordinator for the device-cast preview window and Program attach/detach flow.</summary>
internal sealed class DeviceCastController : IDisposable
{
    private static readonly TimeSpan CastTimeout = TimeSpan.FromSeconds(10);
    private const int MaxConsecutiveDecodeErrorsBeforeDisconnect = 90;

    /// <summary>OP-27: no new decoded frame for this long while a device holds Program counts as
    /// a stalled signal — shown long before the 10 s <see cref="CastTimeout"/> ends the session.
    /// (Whether the frozen frame then persists or the session drops is a real-machine question;
    /// the indicator itself is the fix here.)</summary>
    private static readonly TimeSpan SignalStallAfter = TimeSpan.FromSeconds(2);

    private long _lastFramesDecoded;
    private DateTime _lastFrameAt = DateTime.UtcNow;
    private bool _everDecodedFrame;

    private readonly MainWindow _mainWindow;
    private readonly IDeviceCastTransport _transport;
    private readonly DeviceConnectionLogger _connectionLog;
    private readonly OutputStateMachine _stateMachine;
    private readonly Guid _terminalDeviceId;
    private readonly Func<OverlayWindow?> _overlay;
    private readonly Func<VideoSurface?> _programSurface;
    private readonly Func<PlaybackEngine?> _playback;
    private readonly Func<VideoSurface, int, int, int, bool, int, int, int, bool, byte, byte, Guid, byte[], byte[], IPAddress, IDeviceCastStream> _streamFactory;
    private readonly Func<DiscoveryService.CastStartInfo, string, bool, OverlayWindow, Task<bool>> _confirmReplacement;
    private PendingReplacement? _pendingReplacement;
    private bool _disposed;

    /// <summary>A replacement decision awaiting the operator: its task resolves when the operator
    /// chooses (or dismisses the notice — a dismissal declines). Kept so a superseding connect can
    /// refuse it instead of leaving a stale decision on screen.</summary>
    private sealed class PendingReplacement(Guid deviceId)
    {
        public Guid DeviceId { get; } = deviceId;
        public TaskCompletionSource<bool> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ToastNotification? Toast { get; set; }
    }

    private IDeviceCastStream? _receiver;
    private VideoSurface? _deviceSurface;
    private Guid _deviceId;
    private string? _deviceName;
    private IPEndPoint? _casterEndPoint;
    private bool _onProgram;
    private PlaybackEngine.Snapshot? _restoreSnapshot;
    private Action? _cancelRestore;

    public DeviceCastController(
        MainWindow mainWindow,
        Guid terminalDeviceId,
        IDeviceCastTransport transport,
        DeviceConnectionLogger connectionLog,
        OutputStateMachine stateMachine,
        Func<OverlayWindow?> overlay,
        Func<VideoSurface?> programSurface,
        Func<PlaybackEngine?> playback,
        Func<VideoSurface, int, int, int, bool, int, int, int, bool, byte, byte, Guid, byte[], byte[], IPAddress, IDeviceCastStream>? streamFactory = null,
        Func<DiscoveryService.CastStartInfo, string, bool, OverlayWindow, Task<bool>>? confirmReplacement = null,
        Func<int, int, EveryStage.Rendering.Audio.AudioPlaybackClock>? audioOutputFactory = null,
        Action<string>? audioRecovered = null)
    {
        _mainWindow = mainWindow;
        _terminalDeviceId = terminalDeviceId;
        _transport = transport;
        _connectionLog = connectionLog;
        _stateMachine = stateMachine;
        _overlay = overlay;
        _programSurface = programSurface;
        _playback = playback;
        _streamFactory = streamFactory ?? ((surface, width, height, videoPort, hasAudio, audioSampleRate, audioChannels, audioPort,
            audioIsAac, payloadType, audioPayloadType, mediaSessionId, videoKey, audioKey, allowedSender) =>
            new CastReceiverStream(surface, width, height, videoPort, hasAudio, audioSampleRate, audioChannels, audioPort,
                audioIsAac, payloadType, audioPayloadType, mediaSessionId, videoKey, audioKey, allowedSender, audioOutputFactory, audioRecovered));
        _confirmReplacement = confirmReplacement ?? ShowReplacementToastAsync;
    }

    public bool HasReceiver => _receiver != null;
    public bool IsOnProgram => _onProgram;
    public IPEndPoint? CasterEndPoint => _casterEndPoint;
    public Guid DeviceId => _deviceId;

    public event Action? SessionStarted;
    public event Action? SessionEnded;

    public void OnDefaultAudioOutputChanged() => _receiver?.RequestDefaultAudioMigration();

    public void ResizeDeviceSurface(int width, int height)
    {
        try { _deviceSurface?.Resize(width, height); }
        catch (Exception) { }
    }

    /// <summary>Starts a cast request. DEV-06: the replacement decision is a non-modal notice, so
    /// this awaits the operator instead of blocking the UI thread on a dialog — the current picture
    /// stays until the operator decides, a pending decision never auto-proceeds, and F12 keeps
    /// working throughout. Must be called on the UI thread (Program.cs posts it there); the awaits
    /// resume on that same context, so the control creation below stays on the UI thread.</summary>
    public async Task ConnectAsync(DiscoveryService.CastStartInfo info)
    {
        if (_disposed)
        {
            info.CompleteStart(false, "终端接收服务已关闭。", false);
            return;
        }
        var overlay = _overlay();
        var programSurface = _programSurface();
        if (overlay == null || programSurface == null)
        {
            info.CompleteStart(false, "终端机未绑定扩展显示器。", false);
            return;
        }

        bool sameDeviceWasOnProgram = _receiver != null && info.DeviceId == _deviceId && _onProgram;
        var retainedRestoreSnapshot = _restoreSnapshot;

        if (_receiver != null && info.DeviceId != _deviceId)
        {
            // A decision is already pending for another device: refuse at once instead of stacking
            // a second decision the operator has not seen.
            if (_pendingReplacement != null)
            {
                info.CompleteStart(false, "终端操作员正在确认另一台设备的投屏请求，请稍后再试。", false);
                return;
            }
            info.CompleteStart(false, null, true);
            string current = _deviceName ?? _deviceId.ToString();
            var receiverAtRequest = _receiver;
            bool wasOnProgram = _onProgram;
            var pending = _pendingReplacement = new PendingReplacement(info.DeviceId);
            bool accepted;
            try { accepted = await _confirmReplacement(info, current, _onProgram, overlay); }
            catch (Exception ex)
            {
                if (_pendingReplacement == pending) RefusePendingReplacement();
                info.CompleteStart(false, ex.Message, false);
                return;
            }
            // The toast can be gone while this continuation is still queued. A stop
            // or withdrawal in that interval supersedes even an accepted decision.
            if (_pendingReplacement != pending) accepted = false;
            else _pendingReplacement = null;
            if (!accepted)
            {
                info.CompleteStart(false, "终端操作员拒绝了投屏请求。", false);
                return;
            }
            // A different receiver took over while the operator decided (a same-device reconnect
            // replaces directly): the request this decision was about is stale — refuse it rather
            // than tearing down the live session.
            if (_disposed || wasOnProgram != _onProgram || !ReferenceEquals(_receiver, receiverAtRequest)
                || !ReferenceEquals(overlay, _overlay()) || !ReferenceEquals(programSurface, _programSurface()))
            {
                info.CompleteStart(false, "投屏状态或显示器已变化，请重新发起投屏。", false);
                return;
            }
            RestoreProgram();
        }
        else
        {
            // A direct connect (same device, or no current receiver) supersedes any pending
            // decision: refuse it — its request no longer describes the live receiver.
            RefusePendingReplacement();
        }

        Stop("replaced_by_new_cast");
        try
        {
            _deviceSurface = new VideoSurface(
                programSurface.Gpu,
                _mainWindow.DeviceCastVideoHost.Handle,
                Math.Max(1, _mainWindow.DeviceCastVideoHost.ClientSize.Width),
                Math.Max(1, _mainWindow.DeviceCastVideoHost.ClientSize.Height))
            {
                ScaleMode = VideoScaleMode.Stretch,
                ColorMatrix = VideoColorMatrix.Bt601,
            };
            _receiver = _streamFactory(
                _deviceSurface, info.Width, info.Height, DiscoveryProtocol.VideoRtpPort,
                info.HasAudio, info.AudioSampleRate, info.AudioChannels, DiscoveryProtocol.AudioRtpPort,
                info.AudioIsAac, info.PayloadType, info.AudioPayloadType,
                info.MediaSessionId, info.VideoKey, info.AudioKey, info.CasterEndPoint.Address);
            _receiver.AudioMuted = true;
            _receiver.VideoPacketsMissing += missing =>
                _ = _transport.SendCastNackAsync(info.CasterEndPoint, info.MediaSessionId, missing);
            string castingDevice = info.DeviceId.ToString();
            _receiver.AudioDegraded += reason => _connectionLog.LogCastAudioLost(castingDevice, reason);
            _receiver.Start();
            // Decoder kind + hardware refusal reason, both outcomes: a present failure's texture
            // source (DXVA pool vs software upload) is otherwise invisible in the log.
            if (_receiver.DecoderKind is { } decoderKind)
                _connectionLog.LogCastDecoder(castingDevice, decoderKind, _receiver.HardwareUnavailableReason, _receiver.InputTypeDescription);
            if (sameDeviceWasOnProgram)
            {
                _restoreSnapshot = retainedRestoreSnapshot;
                AttachToProgram(programSurface, overlay);
            }
        }
        catch (Exception ex)
        {
            // The old receiver already surrendered its ports. Roll back to the pre-cast
            // content (or idle) even when the new stream failed before it could attach.
            try
            {
                ReleaseReceiver();
                if (sameDeviceWasOnProgram) RestorePrevious(retainedRestoreSnapshot);
            }
            finally { info.CompleteStart(false, ex.Message, false); }
            return;
        }

        _deviceId = info.DeviceId;
        _deviceName = info.DeviceName;
        _casterEndPoint = info.CasterEndPoint;
        // Fresh stall sampling for this session (OP-27): the previous session's frame count
        // must not make a new session look stalled before its first frame.
        _lastFramesDecoded = _receiver.FramesDecoded;
        _lastFrameAt = DateTime.UtcNow;
        _everDecodedFrame = _lastFramesDecoded > 0;
        _connectionLog.LogConnected(info.DeviceId.ToString());
        SessionStarted?.Invoke();
        _mainWindow.UpdateDeviceCast(_deviceName, connected: true, onProgram: _onProgram);
        info.CompleteStart(true, null, false);
    }

    public void StopForDevice(Guid deviceId)
    {
        if (_pendingReplacement?.DeviceId == deviceId) RefusePendingReplacement();
        if (_receiver == null || deviceId != _deviceId) return;
        RestoreProgram();
        Stop("cast_stop_received");
    }

    public void TakeToProgram()
    {
        if (_onProgram || _disposed) return;
        var programSurface = _programSurface();
        var overlay = _overlay();
        if (_receiver == null || programSurface == null || overlay == null) return;

        ClearRestore();
        var playback = _playback();
        _restoreSnapshot = playback?.CaptureSnapshot();
        playback?.StopForDeviceCast();
        try { AttachToProgram(programSurface, overlay); }
        catch (Exception ex)
        {
            _receiver.AudioMuted = true;
            _receiver.DetachProgram();
            RestorePrevious(_restoreSnapshot);
            _mainWindow.ShowToast($"设备投屏失败，已取消切换。{ex.Message}", ToastSeverity.Warning);
            return;
        }
        _mainWindow.UpdateDeviceCast(_deviceName, connected: true, onProgram: true);
    }

    public void RevertProgram() => RestoreProgram();

    public void DropFromProgram(bool discardRestorePoint)
    {
        // An operator stop or local Take also invalidates a failed restore's retry
        // after the device has already returned to preview.
        if (discardRestorePoint) ClearRestore();
        if (!_onProgram) return;
        _receiver?.DetachProgram();
        if (_receiver != null) _receiver.AudioMuted = true;
        _onProgram = false;
        _mainWindow.UpdateDeviceCast(_deviceName, connected: _receiver != null, onProgram: false);
    }

    public void RetractForCastSwitchOff()
    {
        if (!_onProgram) return;
        RestoreProgram();
    }

    public void CheckLiveness()
    {
        if (_receiver == null) return;
        SampleFrameProgress();
        if (DateTime.UtcNow - _receiver.LastPacketReceivedAt < CastTimeout) return;
        RestoreProgram();
        Stop("caster_silent_" + (int)CastTimeout.TotalSeconds + "s");
    }

    /// <summary>Samples the decoded-frame counter (OP-27): the 1 s liveness tick is the only
    /// regular heartbeat this controller has, so the "last new frame" time is refreshed here.
    /// A session that never decoded a frame is not "stalled" — it is still starting up.</summary>
    private void SampleFrameProgress()
    {
        if (_receiver == null) return;
        long decoded = _receiver.FramesDecoded;
        if (decoded == _lastFramesDecoded) return;
        _lastFramesDecoded = decoded;
        _lastFrameAt = DateTime.UtcNow;
        if (decoded > 0) _everDecodedFrame = true;
    }

    /// <summary>True when a device holds Program but no new frame has been decoded for over
    /// <see cref="SignalStallAfter"/> — the picture on air is frozen, whatever the 10 s
    /// session timeout has yet to decide. Read from the liveness tick, after
    /// <see cref="CheckLiveness"/> has sampled the frame counter.</summary>
    public bool IsSignalStalled => _receiver != null && _onProgram && _everDecodedFrame
        && DateTime.UtcNow - _lastFrameAt >= SignalStallAfter;

    public void CheckDecodeHealth()
    {
        if (_receiver == null) return;
        if (_receiver.ConsecutiveVideoDecodeErrors < MaxConsecutiveDecodeErrorsBeforeDisconnect
            && !_receiver.PresentLoopFailed
            && !_receiver.DecodeLoopFailed)
        {
            return;
        }

        RestoreProgram();
        Stop(_receiver.PresentLoopFailed ? "present_loop_failed" : _receiver.DecodeLoopFailed ? "decode_loop_failed" : "persistent_video_decode_errors");
    }

    public void SendStatus()
    {
        if (_receiver == null || _casterEndPoint == null) return;
        var status = new DiscoveryProtocol.CastStatusMessage
        {
            DeviceId = _terminalDeviceId,
            SentAtUtc = DateTimeOffset.UtcNow,
            FramesDecoded = _receiver.FramesDecoded,
            OnProgram = _onProgram,
            VideoBytesReceived = _receiver.BytesReceived,
            // An ongoing present failure is a video error the Caster should see even though
            // decoding is healthy and LastError keeps being cleared by decoded frames; once
            // presenting recovers (counters back to 0) the sticky LastPresentError stops
            // being reported, so a healed cast does not read as permanently broken.
            VideoError = _receiver.LastError
                ?? (_receiver.ConsecutiveProgramPresentErrors > 0 || _receiver.ConsecutivePreviewPresentErrors > 0
                    ? _receiver.LastPresentError
                    : null),
            HasAudio = _receiver.HasAudio,
            AudioBytesReceived = _receiver.AudioBytesReceived,
            AudioError = _receiver.AudioError,
            PayloadTypeMismatches = _receiver.PayloadTypeMismatches,
            EstimatedPacketLossPercent = _receiver.EstimatedPacketLossPercent,
            VideoPacketsLost = _receiver.VideoPacketsLost,
            KeyframeRequests = _receiver.FrameStatistics.KeyframeRequests,
        };
        _ = _transport.SendCastStatusAsync(_casterEndPoint, status);
    }

    public async Task LogConnectionQualityAsync()
    {
        if (_receiver == null || _casterEndPoint is not { } casterEndPoint) return;
        Guid deviceId = _deviceId;
        var receiver = _receiver;
        TimeSpan? rtt;
        try { rtt = await _transport.PingAsync(casterEndPoint); }
        catch (Exception) { rtt = null; }
        if (_receiver != receiver || _deviceId != deviceId) return;
        _connectionLog.LogQualityMetric(deviceId.ToString(), receiver.EstimatedPacketLossPercent, rtt?.TotalMilliseconds);
    }

    public void Stop(string reason)
    {
        RefusePendingReplacement();
        // A passive session end must not cancel an already initiated local restore.
        if (_onProgram) DropFromProgram(discardRestorePoint: true);
        var receiver = _receiver;
        // The present exception rides along in both lines: without it a present_loop_failed
        // end said nothing about which HRESULT killed the cast (2026-12-30 field log), and
        // the status report that might have carried it never got sent.
        if (receiver != null)
            _connectionLog.LogDisconnected(_deviceId.ToString(),
                "cast_ended: " + reason
                + (receiver.LastPresentError is { } presentError ? $" ({presentError})" : ""));
        ReleaseReceiver();
        if (receiver != null)
            _connectionLog.LogCastFrames(_deviceId.ToString(), reason, receiver.FrameStatistics,
                receiver.LastPresentError,
                receiver.ConsecutiveProgramPresentErrors,
                receiver.ConsecutivePreviewPresentErrors);
        _deviceName = null;
        _casterEndPoint = null;
        _mainWindow.UpdateDeviceCast(null, connected: false, onProgram: false);
        SessionEnded?.Invoke();
    }

    private void ReleaseReceiver()
    {
        var receiver = _receiver;
        var surface = _deviceSurface;
        _receiver = null;
        _deviceSurface = null;
        try { receiver?.Dispose(); }
        finally { surface?.Dispose(); }
    }

    private void AttachToProgram(VideoSurface programSurface, OverlayWindow overlay)
    {
        programSurface.ScaleMode = VideoScaleMode.Stretch;
        programSurface.ColorMatrix = VideoColorMatrix.Bt601;
        _receiver!.AttachProgram(programSurface);
        _receiver.AudioMuted = false;
        overlay.ShowVideoSurface();
        _stateMachine.AcceptDeviceCastRequest();
        _onProgram = true;
    }

    /// <summary>The replacement decision as a sticky notice (DEV-06): 接受 / 拒绝 actions, and
    /// dismissing it without choosing declines. The notice stays until the operator acts, the
    /// current picture stays until then, and no choice ever auto-proceeds.</summary>
    private Task<bool> ShowReplacementToastAsync(DiscoveryService.CastStartInfo info, string currentDeviceName, bool currentOnProgram, OverlayWindow overlay)
    {
        var pending = _pendingReplacement!;
        var completion = pending.Completion;
        string where = currentOnProgram ? "正在大屏上" : "正在预览";
        pending.Toast = _mainWindow.ShowStickyToast(
            $"“{info.DeviceName}”请求投屏，是否替换当前设备“{currentDeviceName}”（{where}）？",
            ToastSeverity.Warning,
            new ToastAction("接受", () => completion.TrySetResult(true)),
            new ToastAction("拒绝", () => completion.TrySetResult(false)));
        pending.Toast.Dismissed += () => completion.TrySetResult(false);
        return completion.Task;
    }

    /// <summary>Refuses a pending replacement decision (a direct connect superseded it): dismissing
    /// the notice resolves its task as refused.</summary>
    private void RefusePendingReplacement()
    {
        var pending = _pendingReplacement;
        _pendingReplacement = null;
        pending?.Completion.TrySetResult(false);
        pending?.Toast?.Dismiss();
    }

    private void RestoreProgram()
    {
        if (!_onProgram) return;
        DropFromProgram(discardRestorePoint: false);
        RestorePrevious(_restoreSnapshot);
    }

    private void ClearRestore()
    {
        _cancelRestore?.Invoke();
        _cancelRestore = null;
        _restoreSnapshot = null;
    }

    private void RestorePrevious(PlaybackEngine.Snapshot? previous)
    {
        ClearRestore();
        if (previous is { } snapshot && _playback() is { } playback
            && playback.RequestPlay(snapshot, PlaybackTrigger.DeviceRestore))
        {
            // RequestPlay raises LocalPlaybackStarting synchronously. Arm only after
            // it returns so that our own local Take cannot invalidate this attempt.
            ArmRestoreConfirmation(playback, snapshot);
            return;
        }
        if (_stateMachine.Source == ProgramSource.DeviceCast) _stateMachine.Disconnect();
    }

    private void ArmRestoreConfirmation(PlaybackEngine playback, PlaybackEngine.Snapshot snapshot)
    {
        // Each retry and queued notification belongs to exactly one restore attempt.
        // A button from an earlier toast must never authorize a different snapshot.
        void Cancel() => playback.StateChanged -= OnState;
        void Retry()
        {
            if (_cancelRestore != Cancel || _onProgram || playback.State == PlaybackChannelState.Loading) return;
            RestorePrevious(snapshot);
        }

        void OnState(PlaybackChannelState state)
        {
            if (_mainWindow.InvokeRequired)
            {
                _mainWindow.BeginInvoke(new Action<PlaybackChannelState>(OnState), state);
                return;
            }
            if (_cancelRestore != Cancel) return;
            if (!ReferenceEquals(playback.CurrentFile, snapshot.File) || state == PlaybackChannelState.Idle)
            {
                ClearRestore();
                return;
            }
            if (state == PlaybackChannelState.Failed)
            {
                _mainWindow.ShowToast(
                    $"恢复失败：{Path.GetFileName(snapshot.File.SourcePath)}，已保留恢复点，可重试恢复。",
                    ToastSeverity.Warning, new ToastAction("重试恢复", Retry));
                return;
            }
            if (state is PlaybackChannelState.Playing or PlaybackChannelState.Paused) ClearRestore();
        }

        _cancelRestore = Cancel;
        playback.StateChanged += OnState;
        OnState(playback.State);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ClearRestore();
        Stop("terminal_exit");
    }
}
