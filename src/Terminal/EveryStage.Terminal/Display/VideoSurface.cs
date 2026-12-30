using EveryStage.Rendering;
using Vortice.Direct3D11;

namespace EveryStage.Terminal.Display;

/// <summary>
/// The single D3D11 device + swap chain bound to <see cref="OverlayWindow.VideoHost"/>'s HWND, kept
/// alive for the Terminal's whole lifetime and shared between whichever of the two things that can
/// put video on that HWND is currently active: local file playback
/// (<c>ContentEngine.VideoContentController</c>) or a live device cast
/// (<c>Receiving.CastReceiver</c>).
///
/// This exists to fix a real bug found during self-review: before this class, each of those two
/// consumers created its own independent <see cref="D3D11Device"/>/<see cref="SwapChainPresenter"/>
/// bound to the very same HWND. Two swap chains for one window is already dubious, but the sharper
/// problem is concurrent presentation — if a local video's decode/present thread were still running
/// when a device cast started (or the other way around), both would call
/// <c>SwapChainPresenter.PresentFrame</c> on their own separate presenter instances against the same
/// window with no coordination at all. Sharing one presenter here doesn't by itself make that safe
/// either — <see cref="SwapChainPresenter"/> isn't documented as safe for concurrent callers, its
/// `_processor`/`_enumerator`/`_outputView` fields get mutated by `EnsureProcessor` — so the actual
/// mutual-exclusion fix is still on the callers: <c>PlaybackEngine.StopForDeviceCast</c> and
/// <c>TerminalApplicationContext</c>'s handling of <c>PlaybackEngine.LocalPlaybackStarting</c> make
/// sure only one of the two is ever actively decoding/presenting at a time. This class only removes
/// the "two swap chains, two D3D devices, one HWND" half of the original problem; see this project's
/// README for the parts that remain caller responsibility rather than something this class enforces
/// on its own.
///
/// A second, independent concurrency gap found later (also self-review, not a hypothetical): a
/// display-configuration change can call <see cref="Resize"/> (<c>Program.cs</c>'s
/// <c>HandleDisplaySettingsChanged</c>, on the UI thread) at any time, including while whichever of
/// <c>VideoContentController</c>/<c>CastReceiver</c> is currently active is mid-<c>PresentFrame</c>
/// on its own background thread — and <see cref="SwapChainPresenter.Resize"/> disposes and recreates
/// the exact same swap chain/back buffer/video processor fields <see cref="SwapChainPresenter.PresentFrame"/>
/// reads. <see cref="_lock"/> now serializes <see cref="Resize"/> against <see cref="PresentFrame"/>
/// here, on the actually-shared <see cref="Presenter"/>, rather than in either consumer separately —
/// a lock inside just one consumer (this class used to have one, removed when this one was added)
/// can never cover a call arriving through the other consumer or through <see cref="Resize"/> itself.
/// Both <c>VideoContentController</c> and <c>CastReceiver</c> now call <see cref="PresentFrame"/>
/// here instead of touching <see cref="Presenter"/> directly.
/// </summary>
public sealed class VideoSurface : IDisposable
{
    private readonly object _lock = new();
    private readonly bool _ownsGpu;

    public D3D11Device Gpu { get; }
    // Private so every access goes through the lock (audit C-22: public, "use the wrappers" was only a convention).
    private SwapChainPresenter Presenter { get; }
    private bool _disposed;

    public VideoSurface(IntPtr hostHandle, int width, int height)
    {
        // Bug fixed here: same "step one succeeds and is assigned, step two throws, nothing
        // disposes step one" shape this session already found and fixed inside D3D11Device's own
        // constructor and six separate MFStartup-based constructors (see EveryStage.Rendering's
        // README) — this is that identical pattern one level up, between two DIFFERENT classes
        // instead of within one. Gpu is a real GPU device; if SwapChainPresenter's own constructor
        // throws (a bad hostHandle, an unsupported swap-chain format for this adapter), this
        // constructor never completes, so the caller never gets a VideoSurface reference back and
        // can never call Dispose() on it — Gpu would otherwise leak for the rest of the process's
        // life. TerminalApplicationContext's own try/catch around `new VideoSurface(...)` already
        // stops that failure from crashing the whole Terminal (see this project's README), but it
        // has no way to reach into a constructor that never returned an object to clean up the GPU
        // device that constructor's first line already created.
        Gpu = new D3D11Device();
        _ownsGpu = true;
        try
        {
            Presenter = new SwapChainPresenter(Gpu, hostHandle, width, height, waitForFrame: true);
        }
        catch
        {
            Gpu.Dispose();
            throw;
        }
    }

    public VideoSurface(D3D11Device sharedGpu, IntPtr hostHandle, int width, int height)
    {
        Gpu = sharedGpu ?? throw new ArgumentNullException(nameof(sharedGpu));
        _ownsGpu = false;
        Presenter = new SwapChainPresenter(Gpu, hostHandle, width, height, waitForFrame: true);
    }

    public VideoScaleMode ScaleMode
    {
        get { lock (_lock) return Presenter.ScaleMode; }
        set => SetVideoSize(value);
    }

    public void SetVideoSize(VideoScaleMode mode)
    {
        lock (_lock) Presenter.ScaleMode = mode;
    }

    /// <summary>Auto for local media; BT.601 for device casts (how the Caster converts to NV12).</summary>
    public VideoColorMatrix ColorMatrix
    {
        get { lock (_lock) return Presenter.ColorMatrix; }
        set { lock (_lock) Presenter.ColorMatrix = value; }
    }

    public void Resize(int width, int height)
    {
        lock (_lock) { if (!_disposed) Presenter.Resize(width, height); }
    }

    /// <summary>Thread-safe wrapper <see cref="ContentEngine.VideoContentController"/> and
    /// <see cref="Receiving.CastReceiver"/> both call instead of touching <see cref="Presenter"/>
    /// directly — see this class's own doc comment for why calling
    /// <see cref="SwapChainPresenter.PresentFrame"/> without going through this method (or
    /// concurrently with <see cref="Resize"/>) is unsafe. <paramref name="pictureDim"/> is the
    /// fade-to-black picture level and only the local-playback caller ever passes below 1;
    /// device casts keep the default and are unaffected.</summary>
    public bool PresentFrame(ID3D11Texture2D decodedTexture, int arraySlice, int frameWidth, int frameHeight, bool vsync, CancellationToken cancellationToken = default, int waitMilliseconds = 250, double pictureDim = 1.0)
    {
        lock (_lock)
        {
            if (_disposed) return false; // a late frame during teardown is not an error
            try
            {
                return Presenter.PresentFrame(decodedTexture, arraySlice, frameWidth, frameHeight, vsync, cancellationToken, waitMilliseconds, pictureDim);
            }
            // Present failures arrive stage-tagged (PresentStageException carrying the inner
            // HRESULT); device-lost classification must recognize both shapes.
            catch (Exception ex) when ((ex is SharpGen.Runtime.SharpGenException or PresentStageException) && IsDeviceLost(ex.HResult))
            {
                ReportDeviceRemoved(ex.HResult);
                throw;
            }
        }
    }

    /// <summary>Presents solid black through this surface's swap chain without a decoded frame —
    /// the paused-picture blackout (no frames flow while paused). Best-effort: false when the
    /// surface is disposed, the bounded wait expires, or the present fails (a lost device is
    /// still reported through <see cref="DeviceRemoved"/>); never throws into the UI-thread
    /// caller that drives the blackout.</summary>
    public bool PresentBlack()
    {
        lock (_lock)
        {
            if (_disposed) return false;
            try
            {
                return Presenter.PresentBlack();
            }
            catch (Exception ex) when ((ex is SharpGen.Runtime.SharpGenException or PresentStageException) && IsDeviceLost(ex.HResult))
            {
                ReportDeviceRemoved(ex.HResult);
                return false;
            }
            catch (Exception)
            {
                return false;
            }
        }
    }

    /// <summary>DXGI_ERROR_DEVICE_REMOVED / DXGI_ERROR_DEVICE_RESET / DXGI_ERROR_DEVICE_HUNG: the GPU
    /// (driver reset, TDR, unplugged eGPU) is gone. Raised once per surface, on the presenting thread,
    /// with <c>GetDeviceRemovedReason</c>; the application switches the big screen to safe black and
    /// tells the operator. Recreating the device automatically is not done yet.</summary>
    public static event Action<string>? DeviceRemoved;

    private bool _deviceRemovedReported;

    private static bool IsDeviceLost(int hresult) => unchecked((uint)hresult) is 0x887A0005 or 0x887A0007 or 0x887A0006;

    private void ReportDeviceRemoved(int presentResult)
    {
        if (_deviceRemovedReported) return;
        _deviceRemovedReported = true;
        string reason;
        try { reason = $"0x{unchecked((uint)Gpu.Device.DeviceRemovedReason.Code):X8}"; }
        catch (Exception) { reason = "未知"; }
        string message = $"Present 0x{unchecked((uint)presentResult):X8}，GetDeviceRemovedReason {reason}";
        try { DeviceRemoved?.Invoke(message); } catch (Exception) { /* reporting must not mask the failure */ }
    }

    /// <summary>Takes the same lock as every other access (audit C-22): the most destructive operation
    /// used to be the only one that bypassed it, safe today only because callers stop all presenting
    /// threads first.</summary>
    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            Presenter.Dispose();
            if (_ownsGpu) Gpu.Dispose();
        }
    }
}
