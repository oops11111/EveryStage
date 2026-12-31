using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using EveryStage.Rendering;
using Vortice.Direct3D11;
using Vortice.MediaFoundation;
using static EveryStage.Caster.Encode.EncoderGuids;

namespace EveryStage.Caster.Encode;

/// <summary>
/// Drives a hardware H.264 encoder MFT directly (PLANNING.md §4.2: "视频编码：H.264 硬件编码
/// (NVENC/QuickSync/AMF)，禁用B帧，零延迟预设，CBR码率控制，短GOP").
///
/// This is the highest-risk, least-verifiable code in this entire repository — more so than the
/// Phase 0 decode pipeline or screen capture. The reason isn't just "more DirectX interop": the
/// Phase 0 demo's IMFSourceReader is a synchronous, pull-based API (call ReadSample, get a sample
/// back) that this repo already worked through once. Hardware encoder MFTs are near-universally
/// *asynchronous* transforms instead — the transform tells you via an IMFMediaEventGenerator when
/// it wants input or has output ready (METransformNeedInput / METransformHaveOutput events), and
/// you're required to explicitly "unlock" async processing via an attribute before any of that
/// works at all. That's a meaningfully different, more error-prone protocol, and this file has
/// never been compiled, let alone run against a real encoder. See this project's README "已知风险"
/// for the specific points to check first — there are more of them here than anywhere else in
/// this repo, and several concern things (COM PROPVARIANT marshaling for ICodecAPI, exact
/// MFT_MESSAGE_TYPE/MediaEventType enum member names) this session has lower confidence in than
/// the raw-GUID-literal risk pattern used everywhere else.
///
/// Pipeline: ScreenCaptureSource (BGRA texture) -> BgraToNv12Converter (NV12 texture) -> this
/// class (NV12 in, Annex-B H.264 access units out) -> AnnexBNalSplitter + H264RtpPacketizer
/// (EveryStage.Transport) -> RtpSession. LiveCastSession wires this chain for production casting;
/// the remaining uncertainty is hardware-specific runtime validation, not missing ownership.
/// </summary>
public sealed class H264HardwareEncoder : IDisposable
{
    private const int InputStreamId = 0;
    private const int OutputStreamId = 0;

    private readonly IMFTransform _encoder;
    private readonly IMFMediaEventGenerator? _events; // null for the synchronous software encoder.
    private readonly bool _outputProvidesOwnSamples;
    private readonly long _sampleDurationTicks; // 100ns units.

    // Bounded, drop-oldest input queue (README risk #17's second half: "没有实现任何编码器跟不上时
    // 该丢帧还是该等的策略"). Frames are fully independent units (unlike the NAL units in
    // LiveCastSession's send queue, splitting one access unit across a drop boundary would corrupt
    // it) — dropping the oldest queued frame outright, GPU texture and all, is the natural low-
    // latency choice: an encoder that's falling behind gains nothing from eventually encoding a
    // stale frame, and holding more than a couple of NV12 textures here just burns GPU memory
    // without buying anything. _frameAvailable's count is kept exactly in sync with
    // _pendingFrames.Count: SubmitFrame only calls Release when a drop did NOT happen (net queue
    // depth actually grew), since a drop-then-enqueue leaves the depth unchanged.
    private const int MaxPendingFrames = 3;
    private readonly ConcurrentQueue<(ID3D11Texture2D Texture, int ArraySlice, long? SampleTime)> _pendingFrames = new();
    private readonly SemaphoreSlim _frameAvailable = new(0);
    private int _framesDroppedForBackpressure;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _eventLoopTask;
    private long _nextSampleTime;
    private int _disposed;
    private readonly object _lifecycleGate = new();
    private readonly D3D11Device _gpu;
    private int _encodeLoopFailed;

    // Silent-hardware-encoder diagnostics (2026-12-31: hardware encoder accepted setup,
    // produced nothing, session fell back to software every time with no record of whether
    // NeedInput events ever arrived or ProcessInput was ever called). Counters only;
    // LiveCastSession reads EncoderDiagnosticsSummary into the cast_encoder_fallback log.
    private int _needInputEvents;
    // Outstanding METransformNeedInput credits, event-loop thread only (diagnostic mirror is
    // written by that same thread). An async MFT raises NeedInput once per input slot and
    // does not raise it again until that slot is fed, so a credit arriving before the first
    // captured frame must be remembered — waiting 200ms for a frame and then dropping the
    // credit starved a real hardware encoder completely (2026-12-31: the encoder is built
    // and BeginStreaming'd before SendCastStartAsync is even sent, capture starts after the
    // terminal ack, so the first NeedInput always arrived with an empty queue and expired;
    // needInput=1, ProcessInput never called, silent fallback to software every session).
    private int _needInputCredits;
    private int _haveOutputEvents;
    private int _otherEvents;
    private int _processInputAccepted;
    private int _processInputRejected;
    private volatile string _lastProcessInputResult = "none";
    private volatile string _firstInputTextureDescription = "none";
    private bool _isAsynchronous;

    /// <summary>One-line encoder activity summary for the session log: async or sync MFT,
    /// event counts, ProcessInput outcomes and the first input texture's description.</summary>
    public string EncoderDiagnosticsSummary =>
        $"async={_isAsynchronous} needInput={Volatile.Read(ref _needInputEvents)} "
        + $"needInputCredits={Volatile.Read(ref _needInputCredits)} "
        + $"haveOutput={Volatile.Read(ref _haveOutputEvents)} otherEvents={Volatile.Read(ref _otherEvents)} "
        + $"processInputAccepted={Volatile.Read(ref _processInputAccepted)} "
        + $"processInputRejected={Volatile.Read(ref _processInputRejected)} "
        + $"lastProcessInput={_lastProcessInputResult} firstInputTexture={_firstInputTextureDescription}";

    /// <summary>True once the encoder's event loop has died (MFT error event, lost GPU device): no access
    /// unit will ever be produced again. The decoder's <c>DecodeLoopFailed</c> twin — without it the
    /// capture loop kept capturing into a dead encoder forever, the cast looking "running" (audit A-21).</summary>
    public bool EncodeLoopFailed => Volatile.Read(ref _encodeLoopFailed) != 0;

    /// <summary>Raised from the background event-loop thread with one Annex-B-framed encoded
    /// access unit — not yet split into RTP-sized packets, that's <c>AnnexBNalSplitter</c> +
    /// <c>H264RtpPacketizer</c>'s job (EveryStage.Transport) — and the sample time (100 ns) of the frame
    /// it encodes: the capture time passed to <see cref="SubmitFrame"/> when one was given.</summary>
    public event Action<byte[], long>? AccessUnitEncoded;

    /// <summary>Frames dropped whole (GPU texture disposed, never handed to the encoder) because
    /// <see cref="_pendingFrames"/> was already <see cref="MaxPendingFrames"/> deep when
    /// <see cref="SubmitFrame"/> was called — see that method for the drop policy. Should stay at 0
    /// whenever the encoder can keep up with the capture rate; a climbing count means this machine's
    /// hardware encoder is the pipeline's bottleneck, not the network.</summary>
    public int FramesDroppedForBackpressure => Volatile.Read(ref _framesDroppedForBackpressure);

    /// <summary>Raised from the background event-loop thread if it dies from an unhandled
    /// exception — same "don't let a background thread vanish silently" reasoning as
    /// VideoContentController.PlaybackFailed on the Terminal side.</summary>
    public event Action<Exception>? EncodingFailed;

    /// <param name="frameRateNumerator">Assumes an integer frame rate (e.g. 30 or 60) — a real
    /// implementation would want a proper rational frame-rate type to also support rates like
    /// 29.97 correctly; this is a simplification.</param>
    /// <param name="forceSoftware">Skip the hardware encoder (used when one was tried and produced
    /// nothing — see LiveCastSession's no-output fallback).</param>
    public H264HardwareEncoder(D3D11Device gpu, int width, int height, int frameRateNumerator, int bitrateBps, bool forceSoftware = false)
    {
        _sampleDurationTicks = 10_000_000L / frameRateNumerator;
        _gpu = gpu;

        // A hardware encoder (NVENC / Quick Sync / AMF) first. A machine without one — no GPU encoder,
        // a virtual machine, a Remote Desktop session, the basic display driver — used to stop right
        // here with "No matching Media Foundation transform was found."; it now falls back to Windows'
        // own software H.264 encoder (synchronous, fed from system memory: more CPU, same stream).
        Exception? hardwareFailure = null;
        (IMFTransform Encoder, IMFMediaEventGenerator? Events, bool OwnSamples, string Tuning, bool IsAsynchronous)? opened = null;
        if (forceSoftware) hardwareFailure = new InvalidOperationException("显卡编码器没有输出画面，已改用软件编码。");
        else
        {
            try
            {
                opened = Open(hardware: true, gpu, width, height, frameRateNumerator, bitrateBps);
            }
            catch (Exception ex)
            {
                hardwareFailure = ex;
            }
        }
        if (hardwareFailure != null)
        {
            try
            {
                opened = Open(hardware: false, gpu, width, height, frameRateNumerator, bitrateBps);
                UsesSoftwareEncoder = true;
                HardwareUnavailableReason = Describe(hardwareFailure);
            }
            catch (Exception softwareFailure)
            {
                throw new InvalidOperationException(
                    "本机没有可用的 H.264 视频编码器，无法投屏。"
                    + $"显卡硬件编码：{Describe(hardwareFailure)}；Windows 自带软件编码：{Describe(softwareFailure)}。"
                    + "请更新显卡驱动；如果是 Windows N / KN 版，请先安装「媒体功能包」。", softwareFailure);
            }
        }
        var encoderParts = opened!.Value;
        _encoder = encoderParts.Encoder;
        _events = encoderParts.Events;
        _outputProvidesOwnSamples = encoderParts.OwnSamples;
        TuningSummary = encoderParts.Tuning;
        _isAsynchronous = encoderParts.IsAsynchronous;

        // A hardware candidate that does not report MF_TRANSFORM_ASYNC never raises
        // NeedInput/HaveOutput events; running the event loop for it is exactly the silent
        // no-output failure seen 2026-12-31. Sync MFTs (software, or sync hardware) take
        // the synchronous loop instead.
        _eventLoopTask = _isAsynchronous ? Task.Run(() => RunEventLoop(_cts.Token)) : Task.Run(() => RunSyncLoop(_cts.Token));
    }

    /// <summary>Queues one NV12 frame for encoding. Ownership of <paramref name="texture"/> passes
    /// to this encoder — do not dispose it yourself; the event loop disposes it after
    /// <c>ProcessInput</c> accepts it (or immediately, on shutdown, or on a backpressure drop, if it
    /// never gets that far). Called from the capture loop's thread (see <c>LiveCastSession.RunLoop</c>
    /// / <c>EncodeSelfTestRunner.RunLoop</c>), never blocks. <paramref name="captureTime"/> (100 ns, the
    /// session clock when the frame was captured) becomes the frame's sample time and comes back with its
    /// access unit, so the RTP timestamp reflects capture rather than encode completion (audit A-2).</summary>
    public void SubmitFrame(ID3D11Texture2D texture, int arraySlice = 0, long? captureTime = null)
    {
        lock (_lifecycleGate)
        {
            if (_disposed != 0)
            {
                // Teardown is not an error — same as the decoder: a capture loop still running when a
                // stop disposes the encoder used to leave "投屏出错: Cannot access a disposed object" on
                // screen after an ordinary 停止投屏 (audit C-19).
                texture.Dispose();
                return;
            }
            bool dropped = false;
            if (_pendingFrames.Count >= MaxPendingFrames && _pendingFrames.TryDequeue(out var stale))
            {
                stale.Texture.Dispose();
                dropped = true;
                Interlocked.Increment(ref _framesDroppedForBackpressure);
            }

            _pendingFrames.Enqueue((texture, arraySlice, captureTime));

            // Only signal a net increase in queue depth — a drop-then-enqueue leaves depth (and
            // therefore how many permits TryFeedOneFrame should be able to Wait for) unchanged.
            if (!dropped) _frameAvailable.Release();
        }
    }

    private void RunEventLoop(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                // Feed first whenever the MFT is owed a frame and one is queued: the credit
                // may have arrived long before the frame did (see _needInputCredits).
                if (Volatile.Read(ref _needInputCredits) > 0 && TryFeedOneFrame())
                {
                    Interlocked.Decrement(ref _needInputCredits);
                    continue;
                }

                IMFMediaEvent mediaEvent;
                try
                {
                    // MF_EVENT_FLAG_NO_WAIT = 1. Vortice exposes the native DWORD directly.
                    mediaEvent = _events!.GetEvent(1);
                }
                catch (Exception ex) when (ex.HResult == Vortice.MediaFoundation.ResultCode.NoEventsAvailable.Code)
                {
                    token.WaitHandle.WaitOne(TimeSpan.FromMilliseconds(5));
                    continue;
                }
                using (mediaEvent)
                {

                // NOTE: IMFMediaEvent::GetType() almost certainly isn't exposed as literally
                // `GetType()` in the C# binding (that would collide with object.GetType()) —
                // this is a placeholder name for "however Vortice actually exposes the native
                // event type", likely a differently-named method or a property.
                    var eventType = mediaEvent.EventType;

                    if (eventType == MediaEventTypes.TransformNeedInput)
                    {
                        Interlocked.Increment(ref _needInputEvents);
                        Interlocked.Increment(ref _needInputCredits);
                    }
                    else if (eventType == MediaEventTypes.TransformHaveOutput)
                    {
                        Interlocked.Increment(ref _haveOutputEvents);
                        HandleHaveOutput();
                    }
                    else if (eventType == MediaEventTypes.Error)
                    {
                        throw new InvalidOperationException("H.264 encoder MFT reported an error event.");
                    }
                    else
                    {
                        Interlocked.Increment(ref _otherEvents);
                    }
                }
                // Other event types (drain complete, etc.) are ignored — this encoder never calls
                // MFT_MESSAGE_COMMAND_DRAIN, so METransformDrainComplete should never occur; if a
                // real run does see other event types, that's itself a finding worth investigating,
                // not something to silently swallow forever.
            }
        }
        catch (Exception ex)
        {
            Volatile.Write(ref _encodeLoopFailed, 1);
            EncodingFailed?.Invoke(ex);
        }
    }

    // Bounded wait for the synchronous loop's frame queue: if capture ever stops calling
    // SubmitFrame altogether (session stopping, capture already failed) that loop must not
    // park forever — it re-checks the cancellation token every lap. 200ms is comfortably
    // longer than one frame interval at any realistic capture rate (33ms at 30fps) without
    // meaningfully delaying shutdown. (The async loop no longer waits here at all: it holds
    // NeedInput credits until a frame exists — see _needInputCredits.)
    private static readonly TimeSpan NeedInputWaitTimeout = TimeSpan.FromMilliseconds(200);

    /// <summary>Feeds one queued frame against an outstanding NeedInput credit, if one is
    /// queued. _frameAvailable's count exactly tracks _pendingFrames.Count (see SubmitFrame),
    /// so the permit is the gate and a successful Wait(0) means the dequeue below should
    /// essentially always succeed; single-consumer (this event-loop thread), single-producer
    /// (whichever thread calls SubmitFrame). Returns false when nothing is queued yet — the
    /// credit stays outstanding for the next lap instead of expiring.</summary>
    private bool TryFeedOneFrame()
    {
        bool permit;
        try
        {
            permit = _frameAvailable.Wait(0);
        }
        catch (ObjectDisposedException)
        {
            // Dispose() cancels then waits a bounded 2s before disposing _frameAvailable
            // regardless; if this thread is still lapping when that expires, the semaphore
            // can be disposed under this Wait. Nothing left to feed once torn down — report
            // "fed" so the credit is spent and the outer loop's token check ends it.
            return true;
        }
        if (!permit) return false;

        // A removed/reset GPU (driver update, TDR) makes every later encode fail or produce
        // nothing; detect it per frame like the decoder does and end the loop (audit C-20).
        if (_gpu.Device.DeviceRemovedReason.Failure)
            throw new InvalidOperationException("显卡设备已丢失（驱动重置或更新），无法继续编码。");

        if (!_pendingFrames.TryDequeue(out var frame))
        {
            // Should not normally happen given the semaphore accounting above; if it ever does
            // (e.g. a future change adds a second SubmitFrame caller), there's simply nothing to
            // encode this round rather than a reason to crash the event loop.
            return true;
        }

        using (frame.Texture)
        {
            // NOTE: MFCreateDXGISurfaceBuffer's exact Vortice signature/overloads are unverified —
            // native signature is MFCreateDXGISurfaceBuffer(REFIID riid, IUnknown *punkSurface,
            // UINT uSubresourceIndex, BOOL fBottomUpWhenLinear, IMFMediaBuffer **ppBuffer).
            var buffer = MediaFactory.MFCreateDXGISurfaceBuffer(typeof(ID3D11Texture2D).GUID, frame.Texture, (uint)frame.ArraySlice, false);

            using (buffer)
            {
                var sample = MediaFactory.MFCreateSample();
                using (sample)
                {
                    sample.AddBuffer(buffer);
                    // NOTE: written as method calls (matching IMFSample::SetSampleTime/
                    // SetSampleDuration's native shape) rather than guessed as C# properties —
                    // verify which form Vortice actually exposes.
                    // A capture time, when given, must still increase strictly for the encoder.
                    StampSample(sample, frame.SampleTime);
                    NoteFirstInputTexture(frame.Texture);
                    try
                    {
                        _encoder.ProcessInput(InputStreamId, sample, 0);
                        Interlocked.Increment(ref _processInputAccepted);
                        _lastProcessInputResult = "ok";
                    }
                    catch (Exception ex)
                    {
                        // MF_E_NOTACCEPTING and friends: count and drop this frame instead of
                        // killing the loop — the diagnostic summary separates "never asked"
                        // from "asked but refused".
                        Interlocked.Increment(ref _processInputRejected);
                        _lastProcessInputResult = $"{ex.GetType().Name} 0x{ex.HResult:X8}";
                    }
                }
            }
        }
        return true;
    }

    private bool HandleHaveOutput()
    {
        var outputBuffer = new OutputDataBuffer { StreamID = OutputStreamId };

        if (!_outputProvidesOwnSamples)
        {
            // Self-allocate the output sample from GetOutputStreamInfo's reported buffer size —
            // every hardware encoder this was written against is expected to set
            // MFT_OUTPUT_STREAM_PROVIDES_SAMPLES (see README risk #16), so this branch remains
            // untested by construction, but a machine whose encoder MFT doesn't set that flag no
            // longer hard-fails outright.
            outputBuffer.Sample = CreateOutputSample(_encoder);
        }

        var result = _encoder.ProcessOutput(ProcessOutputFlags.None, 1, ref outputBuffer, out _);

        // NOTE: MF_E_TRANSFORM_NEED_MORE_INPUT is a normal, expected outcome here (the MFT raised
        // METransformHaveOutput speculatively but isn't actually ready) — verify this comparison
        // against however Vortice surfaces that specific failure HRESULT.
        if (result.Failure)
        {
            // A self-allocated sample (if any) was never consumed on this path — release it rather
            // than leaking it; buffers[0].Sample is the same object as outputBuffer.Sample here
            // since ProcessOutput failed before it could have replaced it.
            outputBuffer.Sample?.Dispose();
            return false;
        }

        IMFSample? ownedSample = null;
        try
        {
            ownedSample = outputBuffer.Sample;
            if (ownedSample == null) return false;

            using var contiguousBuffer = ownedSample.ConvertToContiguousBuffer();
            contiguousBuffer.Lock(out var data, out _, out var currentLength);
            var accessUnit = new byte[currentLength];
            System.Runtime.InteropServices.Marshal.Copy(data, accessUnit, 0, currentLength);
            contiguousBuffer.Unlock();

            AccessUnitEncoded?.Invoke(WithParameterSets(accessUnit), ownedSample.SampleTime);
            return true;
        }
        finally
        {
            // Correct either way: when _outputProvidesOwnSamples is true this is an MFT-allocated
            // sample we now own; when false it's the same self-allocated sample CreateOutputSample
            // returned above (buffers[0].Sample, unchanged by a successful ProcessOutput in this
            // mode — the caller-supplied sample is filled in place, not replaced).
            ownedSample?.Dispose();
        }
    }

    /// <summary>A capture time, when given, becomes the sample time; it must still increase strictly
    /// for the encoder.</summary>
    private void StampSample(IMFSample sample, long? captured)
    {
        long sampleTime = captured is { } time ? Math.Max(time, _nextSampleTime) : _nextSampleTime;
        sample.SampleTime = sampleTime;
        sample.SampleDuration = _sampleDurationTicks;
        _nextSampleTime = sampleTime + (captured == null ? _sampleDurationTicks : 1);
    }

    /// <summary>The software encoder's loop: synchronous MFT, so no events — take a queued frame, read
    /// the NV12 texture back into system memory, ProcessInput, then drain every output it has.</summary>
    private void RunSyncLoop(CancellationToken token)
    {
        ID3D11Texture2D? staging = null;
        byte[]? frameBytes = null;
        try
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    if (!_frameAvailable.Wait(NeedInputWaitTimeout, token)) continue;
                }
                catch (OperationCanceledException) { break; }
                catch (ObjectDisposedException) { break; }
                if (_gpu.Device.DeviceRemovedReason.Failure)
                    throw new InvalidOperationException("显卡设备已丢失（驱动重置或更新），无法继续编码。");
                if (!_pendingFrames.TryDequeue(out var frame)) continue;

                IMFSample sample;
                using (frame.Texture)
                    sample = UsesSoftwareEncoder
                        ? ReadBack(frame.Texture, frame.ArraySlice, ref staging, ref frameBytes)
                        : WrapDxgiTexture(frame.Texture, frame.ArraySlice);
                using (sample)
                {
                    StampSample(sample, frame.SampleTime);
                    try
                    {
                        _encoder.ProcessInput(InputStreamId, sample, 0);
                        Interlocked.Increment(ref _processInputAccepted);
                        _lastProcessInputResult = "ok";
                    }
                    catch (Exception ex)
                    {
                        Interlocked.Increment(ref _processInputRejected);
                        _lastProcessInputResult = $"{ex.GetType().Name} 0x{ex.HResult:X8}";
                    }
                }
                while (!token.IsCancellationRequested && HandleHaveOutput()) { }
            }
        }
        catch (Exception ex)
        {
            Volatile.Write(ref _encodeLoopFailed, 1);
            EncodingFailed?.Invoke(ex);
        }
        finally
        {
            staging?.Dispose();
        }
    }

    private void NoteFirstInputTexture(ID3D11Texture2D texture)
    {
        if (_firstInputTextureDescription != "none") return;
        try
        {
            var desc = texture.Description;
            _firstInputTextureDescription =
                $"{desc.Format} {desc.Width}x{desc.Height} array={desc.ArraySize} bind=0x{(uint)desc.BindFlags:X} usage={desc.Usage}";
        }
        catch (Exception) { _firstInputTextureDescription = "unreadable"; }
    }

    /// <summary>Wraps one NV12 texture as a DXGI-surface sample for a synchronous hardware
    /// encoder (the async path builds the same sample inline in TryFeedOneFrame).</summary>
    private IMFSample WrapDxgiTexture(ID3D11Texture2D texture, int arraySlice)
    {
        NoteFirstInputTexture(texture);
        var buffer = MediaFactory.MFCreateDXGISurfaceBuffer(typeof(ID3D11Texture2D).GUID, texture, (uint)arraySlice, false);
        using (buffer)
        {
            var sample = MediaFactory.MFCreateSample();
            sample.AddBuffer(buffer);
            return sample;
        }
    }

    /// <summary>Copies one NV12 texture into a tightly packed (stride = width) system-memory sample.</summary>
    private IMFSample ReadBack(ID3D11Texture2D texture, int arraySlice, ref ID3D11Texture2D? staging, ref byte[]? frameBytes)
    {
        var desc = texture.Description;
        int width = (int)desc.Width, height = (int)desc.Height;
        if (staging == null)
        {
            var stagingDesc = desc;
            stagingDesc.Usage = ResourceUsage.Staging;
            stagingDesc.BindFlags = BindFlags.None;
            stagingDesc.CPUAccessFlags = CpuAccessFlags.Read;
            stagingDesc.MiscFlags = ResourceOptionFlags.None;
            stagingDesc.ArraySize = 1;
            stagingDesc.MipLevels = 1;
            staging = _gpu.Device.CreateTexture2D(stagingDesc);
        }
        int size = width * height * 3 / 2;
        if (frameBytes == null || frameBytes.Length != size) frameBytes = new byte[size];

        var context = _gpu.ImmediateContext;
        context.CopySubresourceRegion(staging, 0, 0, 0, 0, texture, (uint)(arraySlice * Math.Max(1, (int)desc.MipLevels)), null);
        var mapped = context.Map(staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
        try
        {
            int pitch = (int)mapped.RowPitch;
            // NV12 in a mapped D3D11 texture: height rows of Y, then height/2 rows of interleaved UV,
            // both at the same row pitch.
            for (int y = 0; y < height; y++)
                Marshal.Copy(mapped.DataPointer + y * pitch, frameBytes, y * width, width);
            for (int y = 0; y < height / 2; y++)
                Marshal.Copy(mapped.DataPointer + (height + y) * pitch, frameBytes, width * height + y * width, width);
        }
        finally
        {
            context.Unmap(staging, 0);
        }

        var buffer = MediaFactory.MFCreateMemoryBuffer(size);
        using (buffer)
        {
            buffer.Lock(out var data, out _, out _);
            try { Marshal.Copy(frameBytes, 0, data, size); }
            finally { buffer.Unlock(); }
            buffer.CurrentLength = size;
            var sample = MediaFactory.MFCreateSample();
            sample.AddBuffer(buffer);
            return sample;
        }
    }

    // MF_MT_MPEG_SEQUENCE_HEADER: the SPS/PPS (Annex-B) of the negotiated output type.
    private static readonly Guid MfMtMpegSequenceHeader = new("3c036de7-3ad0-4c9e-9216-ee6d6ac21cb3");
    private byte[]? _sequenceHeader;
    private bool _sequenceHeaderRead;

    /// <summary>The Terminal's decoder needs SPS/PPS before every IDR. Encoders that only report them
    /// in the output type's sequence header (rather than in band) get them prepended here.</summary>
    private byte[] WithParameterSets(byte[] accessUnit)
    {
        bool idr = false, sps = false;
        for (int i = 0; i + 3 < accessUnit.Length; i++)
        {
            if (accessUnit[i] != 0 || accessUnit[i + 1] != 0) continue;
            int header = accessUnit[i + 2] == 1 ? i + 3 : accessUnit[i + 2] == 0 && accessUnit[i + 3] == 1 ? i + 4 : -1;
            if (header < 0 || header >= accessUnit.Length) continue;
            int type = accessUnit[header] & 0x1F;
            if (type == 5) idr = true;
            else if (type == 7) sps = true;
            i = header;
        }
        if (!idr || sps) return accessUnit;
        if (!_sequenceHeaderRead)
        {
            _sequenceHeaderRead = true;
            try
            {
                using var type = _encoder.GetOutputCurrentType(OutputStreamId);
                _sequenceHeader = type.GetBlob(MfMtMpegSequenceHeader);
            }
            catch (Exception) { _sequenceHeader = null; }
        }
        if (_sequenceHeader is not { Length: > 0 } parameterSets) return accessUnit;
        var joined = new byte[parameterSets.Length + accessUnit.Length];
        parameterSets.CopyTo(joined, 0);
        accessUnit.CopyTo(joined, parameterSets.Length);
        return joined;
    }

    /// <summary>Builds the caller-allocated output sample <see cref="HandleHaveOutput"/> needs when
    /// <see cref="_outputProvidesOwnSamples"/> is false — see that field and README risk #16. Takes
    /// the encoder itself rather than a pre-fetched <c>GetOutputStreamInfo</c> result, so this
    /// method doesn't have to name that return type explicitly — <see cref="OutputProvidesOwnSamples"/>
    /// already gets away with just <c>var</c>, and there's no need to guess a type name here that
    /// Vortice may not actually call this.</summary>
    private static IMFSample CreateOutputSample(IMFTransform encoder)
    {
        var info = encoder.GetOutputStreamInfo(OutputStreamId);

        // NOTE: exact Vortice property names for MFT_OUTPUT_STREAM_INFO::cbSize/cbAlignment are
        // unverified — guessed as Size/Alignment following the same "drop the cb/dw prefix" pattern
        // OutputProvidesOwnSamples's own NOTE already flags for info.Flags (native: dwFlags). Native
        // cbAlignment's documented meaning is "required alignment minus 1, or 0 for none" (e.g. 15
        // for 16-byte alignment) — MFCreateAlignedMemoryBuffer's alignment parameter uses the exact
        // same "minus 1" convention, so it's passed straight through with no conversion.
        IMFMediaBuffer buffer;
        if (info.Alignment > 0)
            buffer = MediaFactory.MFCreateAlignedMemoryBuffer(info.Size, info.Alignment);
        else
            buffer = MediaFactory.MFCreateMemoryBuffer(info.Size);

        var sample = MediaFactory.MFCreateSample();
        // Same "using (buffer) { sample.AddBuffer(buffer); }" pattern TryFeedOneFrame already uses:
        // AddBuffer shares ownership via its own COM AddRef, so this method's own reference to
        // buffer can (and must) be released right after — unlike TryFeedOneFrame's sample, this
        // method's sample itself must NOT be wrapped in a using here, since it needs to survive
        // this method returning it to the caller (HandleHaveOutput), which owns disposing it.
        using (buffer)
        {
            sample.AddBuffer(buffer);
        }
        return sample;
    }

    /// <summary>True when no hardware encoder could be opened and Windows' software encoder is
    /// used instead (see the constructor).</summary>
    public bool UsesSoftwareEncoder { get; }

    /// <summary>Why the hardware encoder was not used, when <see cref="UsesSoftwareEncoder"/>.</summary>
    public string? HardwareUnavailableReason { get; }

    // The bare enumeration failure reads as 没有找到; when the message carries the attempt
    // diagnostics (counts, candidate failures) keep them — they are the point of the log.
    private static string Describe(Exception ex) =>
        ex.Message == "No matching Media Foundation transform was found." ? "没有找到" : ex.Message;

    /// <summary>Activates and fully configures one encoder MFT. The hardware path is async and D3D11-aware
    /// (fed GPU textures through the DXGI device manager); the software path is Windows' synchronous
    /// encoder, fed NV12 read back into system memory by <see cref="RunSyncLoop"/>. Balanced
    /// MFStartup/MFShutdown on every failure path.</summary>
    private static (IMFTransform Encoder, IMFMediaEventGenerator? Events, bool OwnSamples, string Tuning, bool IsAsynchronous) Open(
        bool hardware, D3D11Device gpu, int width, int height, int frameRateNumerator, int bitrateBps)
    {
        MediaFactory.MFStartup().CheckError();
        try
        {
            var outputType = new RegisterTypeInfo { GuidMajorType = MFMediaType_Video, GuidSubtype = MFVideoFormat_H264 };
            // Hardware enumeration fallbacks, mirroring the decoder side (2026-12-31: a GPU
            // machine enumerated zero hardware MFTs under Hardware|Sortandfilter alone, with no
            // counts recorded). Counts and per-candidate failures land in the thrown message,
            // which becomes HardwareUnavailableReason in the cast_encoder log. The software
            // path keeps its single combination but gains the same candidate retry/diagnostics.
            var attempts = hardware
                ? new[]
                {
                    new MediaFoundationHelpers.TransformEnumAttempt(
                        EnumFlag.EnumFlagHardware | EnumFlag.EnumFlagSortandfilter, null, outputType,
                        "Hardware|Sortandfilter+output"),
                    new MediaFoundationHelpers.TransformEnumAttempt(
                        EnumFlag.EnumFlagHardware | EnumFlag.EnumFlagAsyncmft | EnumFlag.EnumFlagSortandfilter, null, outputType,
                        "Hardware|Asyncmft|Sortandfilter+output"),
                    new MediaFoundationHelpers.TransformEnumAttempt(
                        EnumFlag.EnumFlagHardware | EnumFlag.EnumFlagSortandfilter, null, null,
                        "Hardware|Sortandfilter+no-output-filter"),
                    new MediaFoundationHelpers.TransformEnumAttempt(
                        EnumFlag.EnumFlagAsyncmft | EnumFlag.EnumFlagSortandfilter, null, outputType,
                        "Asyncmft|Sortandfilter+output"),
                }
                : new[]
                {
                    new MediaFoundationHelpers.TransformEnumAttempt(
                        EnumFlag.EnumFlagSyncmft | EnumFlag.EnumFlagLocalmft | EnumFlag.EnumFlagSortandfilter, null, outputType,
                        "Syncmft|Localmft|Sortandfilter+output"),
                };
            return MediaFoundationHelpers.ActivateTransformWithFallbacks(
                MFT_CATEGORY_VIDEO_ENCODER, attempts, hardware ? gpu.AdapterLuid : null,
                encoder => ConfigureEncoder(encoder, hardware, gpu, width, height, frameRateNumerator, bitrateBps));
        }
        catch
        {
            // Keep MFStartup paired on total failure; per-candidate cleanup already happened
            // inside ConfigureEncoder and the helper.
            MediaFactory.MFShutdown();
            throw;
        }
    }

    /// <summary>Full setup for one encoder candidate. On failure cleans up everything except
    /// the transform itself (the enumeration helper disposes that) and rethrows, so the next
    /// candidate can be tried.</summary>
    private static (IMFTransform Encoder, IMFMediaEventGenerator? Events, bool OwnSamples, string Tuning, bool IsAsynchronous) ConfigureEncoder(
        IMFTransform encoder, bool hardware, D3D11Device gpu, int width, int height, int frameRateNumerator, int bitrateBps)
    {
        IMFMediaEventGenerator? events = null;
        bool isAsynchronous = false;
        string step = "unlock";
        try
        {
            if (hardware)
            {
                UnlockAsyncProcessing(encoder);
                step = "read-async-flag";
                isAsynchronous = ReportsAsynchronous(encoder);

                // ORDER IS LOAD-BEARING. An MFT works out whether a D3D11 hardware configuration
                // is available while the media types are being negotiated, so the DXGI device
                // manager has to be attached BEFORE SetOutputType/SetInputType, not after. Bound
                // afterwards the transform negotiates a software configuration and every frame
                // round-trips through system memory. Same fix applied on the decode side in
                // Terminal's H264HardwareDecoder.
                step = "require-d3d11-aware";
                RequireD3D11Aware(encoder);
                step = "bind-device-manager";
                BindDeviceManager(encoder, gpu);
            }

            // Before the media types: several encoders only honour GOP size / B-frame count while
            // negotiating them.
            step = "tuning";
            string tuning = (hardware ? "encoder=hardware " : "encoder=software ") + ApplyLowLatencySettings(encoder, frameRateNumerator, bitrateBps);
            step = "output-type";
            ConfigureOutputType(encoder, width, height, frameRateNumerator, bitrateBps);
            step = "input-type";
            ConfigureInputType(encoder, width, height, frameRateNumerator);

            step = "output-stream-info";
            bool ownSamples = OutputProvidesOwnSamples(encoder);
            step = "event-generator";
            if (isAsynchronous) events = encoder.QueryInterface<IMFMediaEventGenerator>();

            step = "begin-streaming";
            encoder.ProcessMessage(TMessageType.MessageNotifyBeginStreaming, UIntPtr.Zero);
            encoder.ProcessMessage(TMessageType.MessageNotifyStartOfStream, UIntPtr.Zero);
            return (encoder, events, ownSamples, tuning, isAsynchronous);
        }
        catch (Exception ex)
        {
            events?.Dispose();
            throw new InvalidOperationException($"[step={step}] {ex.Message}", ex);
        }
    }

    private static void UnlockAsyncProcessing(IMFTransform encoder)
    {
        // Only meaningful if the MFT actually reports itself as async; setting the unlock
        // attribute on a synchronous MFT is harmless but pointless. Not conditioned on
        // MF_TRANSFORM_ASYNC here — setting the unlock unconditionally is the common pattern in MF
        // sample code, since a sync MFT simply ignores an attribute it doesn't check. A sync
        // MFT may have no attribute store at all (GetAttributes throws E_NOTIMPL), which
        // UnlockAsyncIfSupported tolerates.
        MediaFoundationHelpers.UnlockAsyncIfSupported(encoder);
    }

    private static bool ReportsAsynchronous(IMFTransform encoder)
    {
        IMFAttributes attributes;
        try { attributes = encoder.Attributes; }
        catch (Exception ex) when (ex.HResult == unchecked((int)0x80004001)) { return false; }
        using (attributes)
        {
            try { return attributes.GetUInt32(MF_TRANSFORM_ASYNC) != 0u; }
            catch (Exception) { return false; } // absent reads as MF_E_ATTRIBUTENOTFOUND: sync
        }
    }

    private static void ConfigureOutputType(IMFTransform encoder, int width, int height, int frameRateNumerator, int bitrateBps)
    {
        var type = MediaFactory.MFCreateMediaType();
        using (type)
        {
            type.Set(MF_MT_MAJOR_TYPE, MFMediaType_Video);
            type.Set(MF_MT_SUBTYPE, MFVideoFormat_H264);
            type.Set(MF_MT_FRAME_SIZE, PackUInt64((uint)width, (uint)height));
            type.Set(MF_MT_FRAME_RATE, PackUInt64((uint)frameRateNumerator, 1));
            type.Set(MF_MT_AVG_BITRATE, (uint)bitrateBps);
            type.Set(MF_MT_INTERLACE_MODE, 2u); // 2 = MFVideoInterlace_Progressive.
            type.Set(MF_MT_MAX_KEYFRAME_SPACING, (uint)frameRateNumerator); // one key frame a second

            // Encoders generally require the OUTPUT type set before the INPUT type — the output
            // type is what determines which input types the encoder will subsequently accept.
            encoder.SetOutputType(OutputStreamId, type, 0);
        }
    }

    private static void ConfigureInputType(IMFTransform encoder, int width, int height, int frameRateNumerator)
    {
        var type = MediaFactory.MFCreateMediaType();
        using (type)
        {
            type.Set(MF_MT_MAJOR_TYPE, MFMediaType_Video);
            type.Set(MF_MT_SUBTYPE, MFVideoFormat_NV12);
            type.Set(MF_MT_FRAME_SIZE, PackUInt64((uint)width, (uint)height));
            type.Set(MF_MT_FRAME_RATE, PackUInt64((uint)frameRateNumerator, 1));
            type.Set(MF_MT_INTERLACE_MODE, 2u);
            type.Set(MF_MT_ALL_SAMPLES_INDEPENDENT, 1u);

            encoder.SetInputType(InputStreamId, type, 0);
        }
    }

    /// <summary>Which CodecAPI settings the encoder accepted, e.g. "cbr=ok gop=ok bframes=0x80004001" —
    /// a failed HRESULT means that setting kept the vendor default. For diagnostics on real hardware.</summary>
    public string TuningSummary { get; } = "";

    // CODECAPI_AVEncVideoForceKeyFrame (codecapi.h), defined locally: EncoderGuids collects the
    // keys used during stream setup, while this one is only ever set mid-stream from
    // ForceKeyframe below.
    private static readonly Guid CodecApiAvEncVideoForceKeyFrame = new("f47ceab9-643e-4f49-940d-3200a679fab4");

    private int _forceKeyframeAccepted;
    private volatile string _forceKeyframeSummary = "";

    /// <summary>How many <see cref="ForceKeyframe"/> calls the encoder MFT accepted (returned a
    /// success HRESULT) — requests the MFT refused are visible in
    /// <see cref="ForceKeyframeSummary"/> instead.</summary>
    public int ForceKeyframeAccepted => Volatile.Read(ref _forceKeyframeAccepted);

    /// <summary>The most recent <see cref="ForceKeyframe"/> call's outcome, in the same terse
    /// "name=result" shape <see cref="TuningSummary"/> uses ("forcekeyframe=ok",
    /// "forcekeyframe=0x80004001", ...). Empty until the first call. For diagnostics: a Terminal
    /// whose decoder keeps asking for keyframes while this stays at a failure value explains a
    /// picture that only heals on GOP boundaries.</summary>
    public string ForceKeyframeSummary => _forceKeyframeSummary;

    /// <summary>Asks the encoder MFT to make the next frame it encodes an IDR (P-25) — the
    /// receiving half of the keyframe-request chain: the Terminal's decoder counts a request
    /// whenever it drops access units or fails to decode, the count rides the periodic
    /// CastStatus report, and <c>LiveCastSession</c> calls this whenever the reported count
    /// grows. Goes through the same ICodecAPI channel <see cref="ApplyLowLatencySettings"/>
    /// uses, with a VT_BOOL true (the same marshaling as its lowlatency set). Never throws: a
    /// vendor MFT that refuses keeps its GOP cadence, and the one-second GOP from
    /// <see cref="ConfigureOutputType"/>'s MF_MT_MAX_KEYFRAME_SPACING still bounds how long the
    /// Terminal's picture stays damaged — the outcome is recorded in
    /// <see cref="ForceKeyframeSummary"/> instead.</summary>
    public void ForceKeyframe()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        object? rcw = null;
        try
        {
            rcw = Marshal.GetObjectForIUnknown(_encoder.NativePointer);
            if (rcw is not ICodecApi api)
            {
                _forceKeyframeSummary = "forcekeyframe=codecapi-unsupported";
                return;
            }
            var key = CodecApiAvEncVideoForceKeyFrame;
            object value = true;
            int hr = api.SetValue(ref key, ref value);
            if (hr >= 0)
            {
                Interlocked.Increment(ref _forceKeyframeAccepted);
                _forceKeyframeSummary = "forcekeyframe=ok";
            }
            else
            {
                _forceKeyframeSummary = $"forcekeyframe=0x{hr:x8}";
            }
        }
        catch (Exception ex)
        {
            _forceKeyframeSummary = $"forcekeyframe={ex.GetType().Name}";
        }
        finally
        {
            if (rcw != null && Marshal.IsComObject(rcw)) Marshal.ReleaseComObject(rcw);
        }
    }

    // ICodecAPI (strmif.h). Vortice.MediaFoundation 3.6.2 does not bind it, so it is declared here; only
    // the methods up to SetValue are called, the earlier ones exist to keep the vtable order.
    [ComImport, Guid("901db4c7-31ce-41a2-85dc-8fa0bf41b8da"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ICodecApi
    {
        [PreserveSig] int IsSupported(ref Guid api);
        [PreserveSig] int IsModifiable(ref Guid api);
        [PreserveSig] int GetParameterRange(ref Guid api, IntPtr valueMin, IntPtr valueMax, IntPtr steppingDelta);
        [PreserveSig] int GetParameterValues(ref Guid api, IntPtr values, IntPtr valuesCount);
        [PreserveSig] int GetDefaultValue(ref Guid api, IntPtr value);
        [PreserveSig] int GetValue(ref Guid api, IntPtr value);
        [PreserveSig] int SetValue(ref Guid api, [MarshalAs(UnmanagedType.Struct)] ref object value);
    }

    /// <summary>PLANNING.md §4.2's real-time settings: CBR at the target bitrate, low-latency mode, a
    /// one-second GOP and no B-frames. Without them the encoder ran on vendor defaults, where the GOP can
    /// be many seconds long — a frame lost on the network or dropped for backpressure then left the
    /// Terminal's picture corrupted until the next key frame. Every setting is best effort: a vendor MFT
    /// that rejects one keeps its default, and casting still starts.</summary>
    private static string ApplyLowLatencySettings(IMFTransform encoder, int frameRateNumerator, int bitrateBps)
    {
        object? rcw = null;
        try
        {
            rcw = Marshal.GetObjectForIUnknown(encoder.NativePointer);
            if (rcw is not ICodecApi api) return "codecapi=unsupported";
            string Set(string name, Guid key, object value)
            {
                try
                {
                    int hr = api.SetValue(ref key, ref value);
                    return hr >= 0 ? $"{name}=ok" : $"{name}=0x{hr:x8}";
                }
                catch (Exception ex) { return $"{name}={ex.GetType().Name}"; }
            }
            return string.Join(" ",
                Set("cbr", CODECAPI_AVEncCommonRateControlMode, RateControlModeCbr),
                Set("bitrate", CODECAPI_AVEncCommonMeanBitRate, (uint)bitrateBps),
                Set("lowlatency", CODECAPI_AVLowLatencyMode, true),
                Set("gop", CODECAPI_AVEncMPVGOPSize, (uint)frameRateNumerator),
                Set("bframes", CODECAPI_AVEncMPVDefaultBPictureCount, 0u));
        }
        catch (Exception ex) { return $"codecapi={ex.GetType().Name}"; }
        finally
        {
            if (rcw != null && Marshal.IsComObject(rcw)) Marshal.ReleaseComObject(rcw);
        }
    }

    /// <summary>Refuses a transform that cannot accept a DXGI device manager at all, rather
    /// than sending it MFT_MESSAGE_SET_D3D_MANAGER anyway and hoping. MF_SA_D3D11_AWARE == TRUE
    /// is the documented precondition for that message.</summary>
    private static void RequireD3D11Aware(IMFTransform encoder)
    {
        IMFAttributes? attributes = null;
        try { attributes = encoder.Attributes; }
        catch (Exception ex) when (ex.HResult == unchecked((int)0x80004001)) { }
        using var attributesScope = attributes;
        uint aware;
        try { aware = attributes?.GetUInt32(MF_SA_D3D11_AWARE) ?? 0u; }
        catch (Exception) { aware = 0u; } // absent reads as MF_E_ATTRIBUTENOTFOUND
        if (aware == 0u)
        {
            throw new NotSupportedException(
                "The enumerated H.264 encoder MFT does not report MF_SA_D3D11_AWARE, so it cannot accept a DXGI device manager and cannot encode directly from D3D11 textures. Refusing to continue rather than silently encoding through system memory.");
        }
    }

    private static void BindDeviceManager(IMFTransform encoder, D3D11Device gpu)
    {
        // NOTE: ProcessMessage's second parameter for MFT_MESSAGE_SET_D3D_MANAGER must be the
        // device manager's raw IUnknown pointer — native signature is
        // ProcessMessage(MFT_MESSAGE_TYPE eMessage, ULONG_PTR ulParam). Whether Vortice exposes
        // ulParam as IntPtr (requiring something like Marshal.GetIUnknownForObject or a
        // `.NativePointer`-style property on the device manager wrapper) is unverified.
        encoder.ProcessMessage(TMessageType.MessageSetD3DManager, (UIntPtr)(nuint)gpu.DeviceManager.NativePointer);
    }

    private static bool OutputProvidesOwnSamples(IMFTransform encoder)
    {
        var info = encoder.GetOutputStreamInfo(OutputStreamId);
        // NOTE: exact flag enum member name unverified — native flag is
        // MFT_OUTPUT_STREAM_PROVIDES_SAMPLES.
        return (info.Flags & (int)OutputStreamInfoFlags.OutputStreamProvidesSamples) != 0;
    }

    private static ulong PackUInt64(uint high, uint low) => ((ulong)high << 32) | low;

    public void Dispose()
    {
        lock (_lifecycleGate)
        {
            if (_disposed != 0) return;
            _disposed = 1;
        }
        _cts.Cancel();
        try { _eventLoopTask.GetAwaiter().GetResult(); }
        catch (OperationCanceledException) { }
        _cts.Dispose();

        while (_pendingFrames.TryDequeue(out var frame)) frame.Texture.Dispose();
        _frameAvailable.Dispose();

        _events?.Dispose();
        _encoder.Dispose();

        // Bug fixed here: this class's constructor (via ActivateFirstHardwareEncoder) calls
        // MediaFactory.MFStartup() but this Dispose() never called the matching MFShutdown() —
        // MFStartup/MFShutdown are reference-counted process-wide, so every encoder ever created
        // (one per LiveCastSession.Start(), one per EncodeSelfTestRunner run) bumped that count up
        // with nothing ever bumping it back down for this class's share of it. Every sibling class
        // in this same Encode/Decode family that calls MFStartup in its constructor
        // (AacAudioEncoder, AacAudioDecoder, VideoDecodeSource, AudioDecodeSource) already pairs it
        // with MFShutdown() here in Dispose() — this was the one that didn't.
        MediaFactory.MFShutdown();
    }
}
