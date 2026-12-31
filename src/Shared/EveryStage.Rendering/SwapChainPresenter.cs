using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;
using Microsoft.Win32.SafeHandles;

namespace EveryStage.Rendering;

/// <summary>How a decoded frame is mapped onto the output surface.</summary>
public enum VideoScaleMode
{
    /// <summary>Fill the whole output, ignoring aspect ratio (the original behavior; still what device
    /// cast mirroring uses).</summary>
    Stretch,
    /// <summary>Keep the frame's aspect ratio and fit it entirely inside the output; the remaining
    /// bars show the video processor's (black) background.</summary>
    Fit,
    /// <summary>Keep the frame's aspect ratio and cover the whole output, cropping the overflow
    /// equally from both sides.</summary>
    Fill,
    /// <summary>Keep the frame's aspect ratio and always use the full output width: a frame taller than
    /// the output is cropped equally top and bottom, a wider one is letterboxed top and bottom.</summary>
    FitWidth,
}

/// <summary>YCbCr matrix used to convert decoded frames to RGB.</summary>
public enum VideoColorMatrix
{
    /// <summary>BT.709 from 720 lines up, BT.601 below — the usual convention for files that do not say.</summary>
    Auto,
    /// <summary>Standard definition, and what the Caster's BGRA→NV12 conversion produces (D3D11's default).</summary>
    Bt601,
    Bt709,
}

/// <summary>A present-path failure tagged with the exact step that threw (2026-12-30 field
/// evidence: a bare E_INVALIDARG from the first cast frame, with nothing in the log saying
/// which D3D call rejected it). <see cref="Exception.HResult"/> carries the inner failure's
/// HRESULT so existing device-lost classification keeps working on the wrapper, and the
/// message names the stage plus the original exception type and message, so
/// <c>CastReceiver</c>'s formatted <c>LastPresentError</c> points at the step directly.</summary>
public sealed class PresentStageException : Exception
{
    public PresentStageException(string stage, Exception inner)
        : base($"[{stage}] {inner.GetType().Name}: {inner.Message}", inner)
    {
        Stage = stage;
        HResult = inner.HResult;
    }

    /// <summary>Parameter-validation failure detected before any driver call; the message
    /// carries the offending values instead of a bare driver E_INVALIDARG.</summary>
    public PresentStageException(string stage, string detail)
        : base($"[{stage}] {detail}")
    {
        Stage = stage;
        HResult = unchecked((int)0x80070057); // E_INVALIDARG, same code the driver would have used
    }

    public string Stage { get; }
}

/// <summary>
/// Presents decoded NV12 DXVA output textures straight to the window's swap chain using the
/// GPU video processor (ID3D11VideoProcessor), i.e. no ID3D11DeviceContext.Map / CPU readback and
/// no separate "download to system memory then re-upload" step. This is what PLANNING.md §4.2
/// means by "D3D11纹理直出 → DXGI SwapChain呈现，全程零拷贝": the only GPU-side work between the
/// decoder's output texture and the screen is a single color-convert + scale blit.
///
/// The swap chain itself is created once and kept alive for the life of the window (matches the
/// "断" behavior described in PLANNING.md §9.2 for the real Terminal: hide/show, don't
/// destroy/recreate) — only Resize() is called on window-size changes.
/// </summary>
public sealed class SwapChainPresenter : IDisposable
{
    private readonly D3D11Device _gpu;
    private readonly ID3D11VideoDevice _videoDevice;
    private readonly ID3D11VideoContext _videoContext;

    private IDXGISwapChain1 _swapChain;
    private readonly SwapChainFlags _swapChainFlags;
    private readonly EventWaitHandle? _frameReady;
    private ID3D11Texture2D _backBuffer;
    private ID3D11VideoProcessorOutputView? _outputView;

    private ID3D11VideoProcessorEnumerator? _enumerator;
    private ID3D11VideoProcessor? _processor;
    private int _inputWidth, _inputHeight, _outputWidth, _outputHeight;

    /// <summary>How decoded YCbCr is converted (audit C-32). Takes effect on the next frame.</summary>
    public VideoColorMatrix ColorMatrix { get; set; } = VideoColorMatrix.Auto;
    private VideoColorMatrix _appliedColorMatrix;

    // Fade-to-black at the source (DEV-18 follow-up): the Brightness image filter, applied by the
    // video processor on the same blit that presents the frame, so the darkening travels through
    // this same swap chain — including any hardware overlay plane DWM promotes it to — where the
    // GDI curtain cannot reach. _brightnessRange is the driver's reported range (null when the
    // filter is unsupported, the range is degenerate, or a filter call was rejected); the applied
    // state is reconciled per frame so a caller that never dims (device casts) always leaves the
    // filter disabled again, and a rebuilt processor starts from unknown state.
    private VideoProcessorFilterRange? _brightnessRange;
    private bool _brightnessFilterBroken;
    private bool _brightnessStateKnown;
    private bool _brightnessApplied;
    private int _brightnessAppliedLevel;

    // Shared by blackout and border clears. Resize drops it with the back buffer.
    private ID3D11RenderTargetView? _blackoutView;

    /// <summary>Applied on every <see cref="PresentFrame"/>; safe to change between frames.</summary>
    public VideoScaleMode ScaleMode { get; set; } = VideoScaleMode.Stretch;

    public SwapChainPresenter(D3D11Device gpu, IntPtr hwnd, int width, int height, bool waitForFrame = false)
    {
        _gpu = gpu;
        _swapChainFlags = waitForFrame ? SwapChainFlags.FrameLatencyWaitableObject : SwapChainFlags.None;

        // Bug fixed here: same "step N succeeds and gets kept, step N+1 throws, nothing disposes
        // step N" shape as D3D11Device's own constructor fix (see that class's doc comment) — this
        // constructor chains four separate COM/DXGI resources (_videoDevice/_videoContext/
        // _swapChain/_backBuffer) with no rollback if a later one fails, e.g. CreateSwapChainForHwnd
        // rejecting this hwnd/format combination after _videoDevice/_videoContext already succeeded.
        // A caller whose `new SwapChainPresenter(...)` throws never gets an instance back to
        // Dispose() whichever of these already succeeded — each would otherwise leak a live COM/GPU
        // resource for the rest of the process's life. Deliberately does NOT dispose _gpu on
        // failure here — this class never owns it (see this class's own field/VideoSurface's doc
        // comment on why), only the four resources this constructor itself creates.
        ID3D11VideoDevice? videoDevice = null;
        ID3D11VideoContext? videoContext = null;
        IDXGISwapChain1? swapChain = null;
        ID3D11Texture2D? backBuffer = null;
        EventWaitHandle? frameReady = null;
        try
        {
            videoDevice = gpu.Device.QueryInterface<ID3D11VideoDevice>();
            videoContext = gpu.ImmediateContext.QueryInterface<ID3D11VideoContext>();

            var desc = new SwapChainDescription1
            {
                Width = (uint)width,
                Height = (uint)height,
                Format = Format.B8G8R8A8_UNorm,
                BufferCount = 2,
                BufferUsage = Usage.RenderTargetOutput,
                SwapEffect = SwapEffect.FlipDiscard,
                SampleDescription = new SampleDescription(1, 0),
                AlphaMode = Vortice.DXGI.AlphaMode.Ignore,
                Flags = _swapChainFlags,
            };

            swapChain = gpu.DxgiFactory.CreateSwapChainForHwnd(gpu.Device, hwnd, desc);
            if (waitForFrame)
            {
                using var swapChain2 = swapChain.QueryInterface<IDXGISwapChain2>();
                swapChain2.MaximumFrameLatency = 1;
                var handle = swapChain2.FrameLatencyWaitableObject;
                if (handle == IntPtr.Zero) throw new InvalidOperationException("Swap chain did not provide a frame wait handle.");
                frameReady = new EventWaitHandle(false, EventResetMode.AutoReset);
                frameReady.SafeWaitHandle = new SafeWaitHandle(handle, ownsHandle: true);
            }
            backBuffer = swapChain.GetBuffer<ID3D11Texture2D>(0);

            _videoDevice = videoDevice;
            _videoContext = videoContext;
            _swapChain = swapChain;
            _backBuffer = backBuffer;
            _frameReady = frameReady;
            _outputWidth = width;
            _outputHeight = height;
            CreateOutputView();
        }
        catch
        {
            frameReady?.Dispose();
            backBuffer?.Dispose();
            swapChain?.Dispose();
            videoContext?.Dispose();
            videoDevice?.Dispose();
            throw;
        }
    }

    public void Resize(int width, int height)
    {
        if (width <= 0 || height <= 0) return;
        _outputView?.Dispose();
        _outputView = null;
        _blackoutView?.Dispose();
        _blackoutView = null;
        _brightnessStateKnown = false;
        _backBuffer.Dispose();

        // The HRESULT used to be discarded although this method has already let go of the back buffer and
        // output view (audit C-27). On failure the buffers keep their old size: take the back buffer back
        // and keep the old dimensions so the presenter stays consistent, and report the failure from the
        // next PresentFrame — whose callers turn it into an error card — rather than throwing into the UI
        // handler that resized the window.
        var result = _swapChain.ResizeBuffers(0, (uint)width, (uint)height, Format.Unknown, _swapChainFlags);
        _backBuffer = _swapChain.GetBuffer<ID3D11Texture2D>(0);
        if (result.Success)
        {
            _outputWidth = width;
            _outputHeight = height;
        }
        else
        {
            _pendingResizeFailure = result;
        }
        CreateOutputView();
        // Output size changed -> processor/enumerator sized for the old target must be rebuilt.
        _processor?.Dispose();
        _processor = null;
        _enumerator?.Dispose();
        _enumerator = null;
    }

    private SharpGen.Runtime.Result? _pendingResizeFailure;

    // Frame-latency wait deadlock self-heal (2026-12-30 field evidence): the waitable object
    // is AutoReset, so a present that throws after the wait consumed the signal (the first
    // cast frame's E_INVALIDARG) leaves it unsignalled forever — every later frame timed out
    // in the wait and was skipped, 565 skips over 130 s with the error counter stuck at 1.
    // Recovery is time-based, not count-based, so zero-wait preview calls (which skip
    // legitimately whenever the swap chain is busy) are not mistaken for a deadlock: only
    // when no present has succeeded for over a second may a caller bypass the wait and
    // present directly, at most once per cooldown. A bypass that succeeds (including an
    // occluded window's DXGI_STATUS_OCCLUDED) refreshes the success stamp and normal
    // waiting resumes; a bypass that throws is retried after the cooldown, never per frame,
    // so an occluded/minimized output is not busy-presented.
    private static readonly TimeSpan PresentSuccessStaleAfter = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan PresentBypassCooldown = TimeSpan.FromMilliseconds(250);
    private ID3D11Texture2D? _validatedTexture;
    private int _validatedArraySize;
    private Format _validatedTextureFormat;
    private string _validatedTextureDescription = "";
    // One-entry cache for the enumerator's format-support answer, keyed by enumerator identity:
    // EnsureProcessor rebuilds the enumerator on size changes, and a new enumerator must be
    // asked again, but steady-state frames must not pay a driver query each.
    private ID3D11VideoProcessorEnumerator? _formatSupportEnumerator;
    private Format _formatSupportFormat;
    private VideoProcessorFormatSupport _formatSupport;
    private long _lastPresentSuccessTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
    private long _lastPresentBypassTimestamp;

    private static TimeSpan ElapsedSince(long timestamp) =>
        System.Diagnostics.Stopwatch.GetElapsedTime(timestamp);

    /// <summary>
    /// Blits one decoded frame (an NV12 texture-array slot from the DXVA decoder pool, identified
    /// by <paramref name="arraySlice"/>) directly onto the current back buffer, then presents.
    /// <paramref name="pictureDim"/> is the fade-to-black picture level (1 = full picture, 0 =
    /// black): above 0 the frame is blitted with the Brightness filter ramped to that level; at
    /// 0 a solid-black frame is presented through this same swap chain instead of the frame, so
    /// the hold is black at the plane level. Callers that never dim pass the default and see no
    /// change: the filter is reconciled to disabled and no extra present is issued.
    /// </summary>
    public bool PresentFrame(ID3D11Texture2D decodedTexture, int arraySlice, int frameWidth, int frameHeight, bool vsync, CancellationToken cancellationToken = default, int waitMilliseconds = 250, double pictureDim = 1.0)
    {
        // Validate before the wait so an invalid frame never consumes the frame-ready signal.
        ValidatePresentParameters(decodedTexture, arraySlice, frameWidth, frameHeight, pictureDim);
        // Rectangles too: they are pure math on current sizes, so checking them here keeps
        // every parameter failure ahead of the wait, not just the scalar ones.
        (RectI Source, RectI Dest)? rects = null;
        if (pictureDim > 0.0)
        {
            rects = ComputeRects(ScaleMode, frameWidth, frameHeight, _outputWidth, _outputHeight);
            if (ValidatePresentRects(rects.Value.Source, rects.Value.Dest, frameWidth, frameHeight, _outputWidth, _outputHeight) is { } rectProblem)
                throw new PresentStageException("参数校验", rectProblem);
        }
        // Bound the wait: an occluded/minimized output must not prevent stop or resize indefinitely.
        if (!TryAcquirePresentSlot(cancellationToken, waitMilliseconds)) return false;
        // A throw below may already have consumed the frame-ready signal; the stale-success
        // bypass in TryAcquirePresentSlot is what lets a later frame retry instead of
        // timing out in the wait forever.
        ThrowPendingResizeFailure();
        if (pictureDim <= 0.0)
        {
            // Fully black: skip the blit entirely — the decoded texture is released by the caller —
            // and present black through this same swap chain, so the hold cannot flash the frame
            // back whatever the driver reports as its darkest brightness.
            PresentBlackout(vsync);
            MarkPresentSucceeded();
            return true;
        }
        Stage($"EnsureProcessor(in={frameWidth}x{frameHeight},out={_outputWidth}x{_outputHeight})",
            () => EnsureProcessor(frameWidth, frameHeight));

        // Ask the enumerator whether this format may be a processor input at all, before the
        // driver answers the same question with a bare E_INVALIDARG from CreateInputView
        // (2026-12-31 cast log: software-decoded NV12 upload rejected there, support unknown).
        var formatSupport = Stage($"CheckVideoProcessorFormat({_validatedTextureFormat})",
            QueryInputFormatSupport);
        if (!formatSupport.HasFlag(VideoProcessorFormatSupport.Input))
            throw new PresentStageException("CheckVideoProcessorFormat",
                $"视频处理器不支持 {_validatedTextureFormat} 作为输入 fmtSupport={formatSupport} tex={_validatedTextureDescription}");
        using var inputView = Stage($"CreateInputView(arraySlice={arraySlice},tex={_validatedTextureDescription},fmtSupport={formatSupport})",
            () => CreateInputView(decodedTexture, arraySlice));

        var stream = new VideoProcessorStream
        {
            Enable = true,
            InputSurface = inputView,
        };

        var (sourceRect, destRect) = rects!.Value; // computed and validated before the wait above
        // FlipDiscard gives no guarantee about prior contents. Clear each bordered frame
        // before the blit, without presenting an intermediate black frame. Leave Preview alone.
        if (ScaleMode != VideoScaleMode.FitWidth && (destRect.Width < _outputWidth || destRect.Height < _outputHeight))
            Stage("ClearBackBuffer", ClearBackBuffer);
        Stage("VideoProcessorSetStreamSourceRect",
            () => _videoContext.VideoProcessorSetStreamSourceRect(_processor!, 0, true, sourceRect));
        Stage("VideoProcessorSetStreamDestRect",
            () => _videoContext.VideoProcessorSetStreamDestRect(_processor!, 0, true, destRect));
        ApplyBrightnessFilter(pictureDim);
        Stage("VideoProcessorBlt",
            () => _videoContext.VideoProcessorBlt(_processor!, _outputView!, 0, 1, new[] { stream }));

        // Result checked, not discarded. Vortice returns the HRESULT rather than throwing, so the
        // previous bare call swallowed DXGI_ERROR_DEVICE_REMOVED / DXGI_ERROR_DEVICE_RESET entirely: a
        // lost GPU left the present loop cheerfully presenting into nothing, forever, with no exception,
        // no failure flag, and therefore no CheckDecodeHealth teardown - the frozen-last-frame shape this
        // pipeline already guards against on the decode side. CheckError only throws on a failed HRESULT,
        // so the success-category DXGI_STATUS_OCCLUDED (window minimised or covered, entirely normal)
        // still passes through untouched.
        Stage("Present", () => _swapChain.Present(vsync ? 1u : 0u, PresentFlags.None).CheckError());
        MarkPresentSucceeded();
        return true;
    }

    /// <summary>Presents solid black through this same swap chain without needing a decoded frame.
    /// The paused-picture path uses it (no frames flow while paused) and the fully-black hold is
    /// the same present. False when the bounded frame wait expired or was cancelled; GPU failures
    /// throw exactly like <see cref="PresentFrame"/>'s, for the caller to classify.</summary>
    public bool PresentBlack(bool vsync = true, CancellationToken cancellationToken = default, int waitMilliseconds = 250)
    {
        if (_outputWidth <= 0 || _outputHeight <= 0)
            throw new PresentStageException("参数校验", $"输出尺寸非法 out={_outputWidth}x{_outputHeight}");
        if (!TryAcquirePresentSlot(cancellationToken, waitMilliseconds)) return false;
        ThrowPendingResizeFailure();
        PresentBlackout(vsync);
        MarkPresentSucceeded();
        return true;
    }

    /// <summary>Runs one present-path step, tagging any failure with the step name. Already
    /// tagged failures pass through untouched so nested stages keep the innermost step.</summary>
    private static void Stage(string stage, Action action)
    {
        try { action(); }
        catch (PresentStageException) { throw; }
        catch (Exception ex) { throw new PresentStageException(stage, ex); }
    }

    private static T Stage<T>(string stage, Func<T> action)
    {
        try { return action(); }
        catch (PresentStageException) { throw; }
        catch (Exception ex) { throw new PresentStageException(stage, ex); }
    }

    private void ThrowPendingResizeFailure()
    {
        if (_pendingResizeFailure is not { } resizeFailure) return;
        _pendingResizeFailure = null;
        Stage($"ResizeBuffers(out={_outputWidth}x{_outputHeight})", () => resizeFailure.CheckError());
    }

    private void ValidatePresentParameters(ID3D11Texture2D decodedTexture, int arraySlice, int frameWidth, int frameHeight, double pictureDim)
    {
        if (_outputWidth <= 0 || _outputHeight <= 0)
            throw new PresentStageException("参数校验", $"输出尺寸非法 out={_outputWidth}x{_outputHeight}");
        if (pictureDim <= 0.0) return; // blackout path never touches the frame
        if (decodedTexture == null)
            throw new PresentStageException("参数校验", "解码纹理为空");
        if (frameWidth <= 0 || frameHeight <= 0)
            throw new PresentStageException("参数校验", $"帧尺寸非法 frame={frameWidth}x{frameHeight} out={_outputWidth}x{_outputHeight}");
        // One-entry cache: decoder pool textures repeat frame to frame, no per-frame GetDesc.
        // The description summary rides along so a CreateInputView failure names the texture
        // (format/size/array/bind flags) in its stage tag — the 2026-12-31 cast E_INVALIDARG
        // was exactly that call, and the bind flags were the missing evidence.
        if (!ReferenceEquals(_validatedTexture, decodedTexture))
        {
            var description = Stage("参数校验(texture.Description)", () => decodedTexture.Description);
            _validatedArraySize = (int)description.ArraySize;
            _validatedTextureFormat = description.Format;
            _validatedTextureDescription =
                $"{description.Format} {description.Width}x{description.Height} array={description.ArraySize} bind=0x{(uint)description.BindFlags:X}";
            _validatedTexture = decodedTexture;
        }
        int arraySize = _validatedArraySize;
        if (arraySlice < 0 || arraySlice >= arraySize)
            throw new PresentStageException("参数校验", $"arraySlice={arraySlice} 超出纹理数组大小 {arraySize} frame={frameWidth}x{frameHeight}");
    }

    /// <summary>Pure rectangle sanity check for <see cref="ComputeRects"/> output: both
    /// rectangles non-empty and inside their bounds. Null when valid, else a description
    /// carrying the offending values. Public so the math is testable without a GPU.</summary>
    public static string? ValidatePresentRects(RectI source, RectI dest, int frameWidth, int frameHeight, int outputWidth, int outputHeight)
    {
        if (source.Width <= 0 || source.Height <= 0 || source.Left < 0 || source.Top < 0
            || source.Left + source.Width > frameWidth || source.Top + source.Height > frameHeight)
            return $"source 矩形非法 source=({source.Left},{source.Top},{source.Width}x{source.Height}) frame={frameWidth}x{frameHeight}";
        if (dest.Width <= 0 || dest.Height <= 0 || dest.Left < 0 || dest.Top < 0
            || dest.Left + dest.Width > outputWidth || dest.Top + dest.Height > outputHeight)
            return $"dest 矩形非法 dest=({dest.Left},{dest.Top},{dest.Width}x{dest.Height}) out={outputWidth}x{outputHeight}";
        return null;
    }

    private void MarkPresentSucceeded() =>
        _lastPresentSuccessTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();

    /// <summary>Bounds the wait on the frame-latency waitable object: an occluded/minimized output
    /// must not prevent stop or resize indefinitely. False when the wait expired or was cancelled.
    /// Deadlock self-heal: when no present has succeeded for over
    /// <see cref="PresentSuccessStaleAfter"/> the signal may have been consumed by a present
    /// that then threw and will never be re-signalled, so one caller per
    /// <see cref="PresentBypassCooldown"/> bypasses the wait and presents directly. The
    /// time-based gate (not a timeout count) keeps zero-wait preview skips — normal whenever
    /// the swap chain is busy — from triggering bypasses while presents are succeeding.</summary>
    private bool TryAcquirePresentSlot(CancellationToken cancellationToken, int waitMilliseconds)
    {
        if (_frameReady == null) return true;
        if (cancellationToken.IsCancellationRequested) return false;
        bool ready = Stage("等待帧就绪", () => cancellationToken.CanBeCanceled
            ? WaitHandle.WaitAny(new[] { _frameReady, cancellationToken.WaitHandle }, waitMilliseconds) == 0
            : _frameReady.WaitOne(waitMilliseconds));
        if (ready) return !cancellationToken.IsCancellationRequested;
        if (cancellationToken.IsCancellationRequested) return false;
        if (ElapsedSince(_lastPresentSuccessTimestamp) < PresentSuccessStaleAfter) return false;
        if (_lastPresentBypassTimestamp != 0 && ElapsedSince(_lastPresentBypassTimestamp) < PresentBypassCooldown) return false;
        _lastPresentBypassTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
        return true;
    }

    /// <summary>Clears the current back buffer to black and presents it. The buffer is what the
    /// overlay plane scans out, so this black reaches the screen by the same path as the video.</summary>
    private void PresentBlackout(bool vsync)
    {
        Stage("ClearBackBuffer", ClearBackBuffer);
        Stage("Present(blackout)", () => _swapChain.Present(vsync ? 1u : 0u, PresentFlags.None).CheckError());
    }

    private void ClearBackBuffer()
    {
        _blackoutView ??= _gpu.Device.CreateRenderTargetView(_backBuffer, null);
        _gpu.ImmediateContext.ClearRenderTargetView(_blackoutView, new Color4(0f, 0f, 0f, 1f));
    }

    /// <summary>Reconciles the Brightness filter to <paramref name="pictureDim"/>: enabled with the
    /// mapped level while dimming, disabled again at full picture. Only issues the context call
    /// when the applied state actually changes, so steady full-picture frames cost nothing extra
    /// and the path is pixel-identical to before. A rejected call disables the ramp for this
    /// presenter (sticky): playback never fails over the fade, and the fully-black present at
    /// level 0 still holds black.</summary>
    private void ApplyBrightnessFilter(double pictureDim)
    {
        if (_brightnessRange is not { } range) return;
        bool enable = pictureDim < 1.0;
        int level = enable ? VideoDimming.BrightnessLevel(pictureDim, range.Minimum, range.Default, range.Multiplier) : 0;
        if (_brightnessStateKnown && _brightnessApplied == enable && (!enable || _brightnessAppliedLevel == level)) return;
        try
        {
            _videoContext.VideoProcessorSetStreamFilter(_processor!, 0, VideoProcessorFilter.Brightness, enable, level);
            _brightnessApplied = enable;
            _brightnessAppliedLevel = level;
            _brightnessStateKnown = true;
        }
        catch (Exception)
        {
            _brightnessRange = null;
            _brightnessFilterBroken = true;
            _brightnessStateKnown = false;
        }
    }

    /// <summary>Queries whether this driver's video processor supports the Brightness filter and
    /// what range it reports. Runs once per processor incarnation; any failure (or a degenerate
    /// range) leaves the ramp unsupported and the per-frame path falls back to presenting black
    /// once the level reaches 0 — the ramp degrades to a cut, never to a failure.</summary>
    private void QueryBrightnessSupport()
    {
        _brightnessRange = null;
        _brightnessStateKnown = false;
        if (_brightnessFilterBroken) return;
        try
        {
            var caps = _enumerator!.VideoProcessorCaps;
            if (!caps.FilterCaps.HasFlag(VideoProcessorFilterCaps.Brightness)) return;
            var range = _enumerator.GetVideoProcessorFilterRange(VideoProcessorFilter.Brightness);
            if (range.Maximum > range.Minimum && range.Multiplier != 0f) _brightnessRange = range;
        }
        catch (Exception)
        {
            _brightnessRange = null;
        }
    }

    /// <summary>Source/destination rectangles for <paramref name="mode"/>. Pure and public so the
    /// aspect-ratio math is testable without a GPU.</summary>
    public static (RectI Source, RectI Dest) ComputeRects(VideoScaleMode mode, int frameWidth, int frameHeight, int outputWidth, int outputHeight)
    {
        var fullSource = new RectI(0, 0, frameWidth, frameHeight);
        var fullDest = new RectI(0, 0, outputWidth, outputHeight);
        if (mode == VideoScaleMode.Stretch || frameWidth <= 0 || frameHeight <= 0 || outputWidth <= 0 || outputHeight <= 0)
            return (fullSource, fullDest);

        if (mode == VideoScaleMode.FitWidth)
        {
            double scale = outputWidth / (double)frameWidth;
            int scaledHeight = (int)Math.Round(frameHeight * scale);
            if (scaledHeight <= outputHeight)
            {
                int h = Math.Max(1, scaledHeight);
                return (fullSource, new RectI(0, (outputHeight - h) / 2, outputWidth, h));
            }
            int croppedHeight = Math.Clamp((int)Math.Round(outputHeight / scale), 1, frameHeight);
            return (new RectI(0, (frameHeight - croppedHeight) / 2, frameWidth, croppedHeight), fullDest);
        }

        double scaleFit = Math.Min(outputWidth / (double)frameWidth, outputHeight / (double)frameHeight);
        if (mode == VideoScaleMode.Fit)
        {
            int w = Math.Clamp((int)Math.Round(frameWidth * scaleFit), 1, outputWidth);
            int h = Math.Clamp((int)Math.Round(frameHeight * scaleFit), 1, outputHeight);
            int x = (outputWidth - w) / 2, y = (outputHeight - h) / 2;
            return (fullSource, new RectI(x, y, w, h));
        }

        double scaleFill = Math.Max(outputWidth / (double)frameWidth, outputHeight / (double)frameHeight);
        int visibleW = Math.Clamp((int)Math.Round(outputWidth / scaleFill), 1, frameWidth);
        int visibleH = Math.Clamp((int)Math.Round(outputHeight / scaleFill), 1, frameHeight);
        int sx = (frameWidth - visibleW) / 2, sy = (frameHeight - visibleH) / 2;
        return (new RectI(sx, sy, visibleW, visibleH), fullDest);
    }

    private void EnsureProcessor(int frameWidth, int frameHeight)
    {
        if (_processor != null && _inputWidth == frameWidth && _inputHeight == frameHeight && _appliedColorMatrix == ColorMatrix) return;

        _processor?.Dispose();
        _enumerator?.Dispose();

        var contentDesc = new VideoProcessorContentDescription
        {
            InputFrameFormat = VideoFrameFormat.Progressive,
            InputWidth = (uint)frameWidth,
            InputHeight = (uint)frameHeight,
            OutputWidth = (uint)_outputWidth,
            OutputHeight = (uint)_outputHeight,
            Usage = VideoUsage.PlaybackNormal,
        };

        _enumerator = Stage($"CreateVideoProcessorEnumerator(in={frameWidth}x{frameHeight},out={_outputWidth}x{_outputHeight})",
            () => _videoDevice.CreateVideoProcessorEnumerator(contentDesc));
        _processor = Stage("CreateVideoProcessor", () => _videoDevice.CreateVideoProcessor(_enumerator, 0));
        _inputWidth = frameWidth;
        _inputHeight = frameHeight;

        // Without this the processor converts with its default matrix, BT.601, while HD video files are
        // BT.709: reds and greens visibly off on every HD file (audit C-32). Files do not say which matrix
        // they use on this path, so Auto takes the convention players use when unspecified — BT.709 from 720
        // lines up, BT.601 below. Device casts are converted to NV12 by the Caster with D3D11's default
        // (BT.601) and must be read back the same way, whatever their size.
        bool bt709 = ColorMatrix == VideoColorMatrix.Bt709 || (ColorMatrix == VideoColorMatrix.Auto && frameHeight >= 720);
        Stage("VideoProcessorSetStreamColorSpace", () => _videoContext.VideoProcessorSetStreamColorSpace(_processor, 0, new VideoProcessorColorSpace
        {
            YCbCr_Matrix = bt709 ? 1u : 0u,
            Nominal_Range = 1, // D3D11_VIDEO_PROCESSOR_NOMINAL_RANGE_16_235
        }));
        Stage("VideoProcessorSetOutputColorSpace",
            () => _videoContext.VideoProcessorSetOutputColorSpace(_processor, new VideoProcessorColorSpace { RGB_Range = 0 })); // 0-255
        _appliedColorMatrix = ColorMatrix;

        // A new processor starts with no filter state: (re)query whether its Brightness filter
        // can carry the fade-to-black ramp, and forget whatever the old processor had applied.
        QueryBrightnessSupport();

        // The enumerator now exists; (re)build the output view that CreateOutputView() deferred
        // in the constructor (and after every Resize()) while _enumerator was still null.
        _outputView?.Dispose();
        Stage("CreateVideoProcessorOutputView", CreateOutputView);
    }

    // MAKEFOURCC('N','V','1','2'): 'N' | 'V'<<8 | '1'<<16 | '2'<<24.
    private const uint Nv12FourCc = 0x3231564E;

    /// <summary>The enumerator's format-support flags for the current frame texture's format,
    /// cached per enumerator+format (see the cache fields). A failed query throws like any
    /// other present step; the caller stage-tags it.</summary>
    private VideoProcessorFormatSupport QueryInputFormatSupport()
    {
        if (ReferenceEquals(_formatSupportEnumerator, _enumerator) && _formatSupportFormat == _validatedTextureFormat)
            return _formatSupport;
        _enumerator!.CheckVideoProcessorFormat(_validatedTextureFormat, out var support).CheckError();
        _formatSupportEnumerator = _enumerator;
        _formatSupportFormat = _validatedTextureFormat;
        _formatSupport = support;
        return support;
    }

    private ID3D11VideoProcessorInputView CreateInputView(ID3D11Texture2D texture, int arraySlice)
    {
        var desc = new VideoProcessorInputViewDescription
        {
            // NV12 named explicitly instead of 0 ("texture's own format"): the 2026-12-31 cast
            // failure was this call rejecting a software-uploaded NV12 texture with E_INVALIDARG
            // while SourceReader pool textures presented fine, and the FourCC is one of the few
            // parameters that can differ in effect between the two. Other formats keep 0.
            FourCC = _validatedTextureFormat == Format.NV12 ? Nv12FourCc : 0,
            ViewDimension = VideoProcessorInputViewDimension.Texture2D,
            Texture2D = new Texture2DVideoProcessorInputView { MipSlice = 0, ArraySlice = (uint)arraySlice },
        };
        return _videoDevice.CreateVideoProcessorInputView(texture, _enumerator!, desc);
    }

    private void CreateOutputView()
    {
        var desc = new VideoProcessorOutputViewDescription
        {
            ViewDimension = VideoProcessorOutputViewDimension.Texture2D,
        };
        // Recreated lazily once _enumerator exists (see EnsureProcessor); guard first call before
        // any frame has arrived by deferring until PresentFrame if no enumerator yet.
        if (_enumerator != null)
        {
            _outputView = _videoDevice.CreateVideoProcessorOutputView(_backBuffer, _enumerator, desc);
        }
    }

    public void Dispose()
    {
        _frameReady?.Dispose();
        _blackoutView?.Dispose();
        _outputView?.Dispose();
        _processor?.Dispose();
        _enumerator?.Dispose();
        _backBuffer.Dispose();
        _swapChain.Dispose();
        _videoContext.Dispose();
        _videoDevice.Dispose();
    }
}
