using System.Drawing;
using System.Windows.Forms;
using EveryStage.Terminal.Data;
using EveryStage.Terminal.Logging;

namespace EveryStage.Terminal.Documents;

public enum OfficeSessionStatus { Opening, Ready, Editing, Disconnected, Ended, Failed, Closed }

/// <summary>
/// One WPS/Office document opened for EveryStage: the application instance (driven on its own STA
/// thread), its window, and the capture of that window. Shared by the Preview and Program channels through
/// <see cref="OfficeSessionManager"/> — both show frames from the same capture, so what Program shows is
/// exactly what the operator's editor or slide show shows (unless Program is frozen).
/// </summary>
public abstract class OfficeSession
{
    private static readonly TimeSpan OpenTimeout = TimeSpan.FromSeconds(60);
    private protected static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(20);

    private protected readonly StaDispatcher Dispatcher;
    private protected OfficeApplicationController Controller;
    private protected WindowCaptureSource? Capture;
    private readonly System.Threading.Timer _health;
    private readonly DocumentLogger _log;
    private SharedFrame? _lastFrame; // survives a lost capture (Program keeps the last frame)
    private readonly object _frameGate = new();
    internal int References;
    internal bool RetainedAfterClose;

    private protected OfficeSession(string path, DocumentFormat format, OfficeSuite suite, OfficeAppKind kind, DocumentLogger log)
    {
        SourcePath = path;
        Format = format;
        _log = log;
        Dispatcher = new StaDispatcher($"EveryStage {format} automation");
        Controller = new OfficeApplicationController(suite, kind);
        _health = new System.Threading.Timer(_ => CheckHealth(), null, Timeout.Infinite, Timeout.Infinite);
    }

    public string SourcePath { get; }
    public DocumentFormat Format { get; }
    public OfficeSuite Suite => Controller.Suite;
    public string SuiteName => Controller.SuiteName;
    public string? Version => Controller.Version;
    public OfficeSessionStatus Status { get; private set; } = OfficeSessionStatus.Opening;
    public string? StatusMessage { get; private set; }
    public OfficeOperationException? Error { get; private set; }
    public WindowCaptureMethod CaptureMethod => Capture?.ActiveMethod ?? WindowCaptureMethod.Auto;
    public string? CaptureFallbackReason => Capture?.FallbackReason;
    public long FrameCount => Capture?.FrameCount ?? 0;

    /// <summary>A WPS/Office dialog is waiting in the editor (answer it there; it never reaches Program).</summary>
    public bool DialogPending { get; private set; }

    /// <summary>Raised on a worker thread when a newer captured frame is available.</summary>
    public event Action? FrameAvailable;

    /// <summary>Raised on any thread when <see cref="Status"/>, the slide position or a flag changes.</summary>
    public event Action? Changed;

    /// <summary>Newest frame with a reference for the caller, or the last frame of a lost capture.</summary>
    public SharedFrame? AcquireLatestFrame()
    {
        var live = Capture?.AcquireLatest();
        if (live != null) return live;
        lock (_frameGate) return _lastFrame?.AddRef();
    }

    private protected void SetStatus(OfficeSessionStatus status, string? message = null)
    {
        Status = status;
        StatusMessage = message;
        RaiseChanged();
    }

    private protected void RaiseChanged()
    {
        try { Changed?.Invoke(); } catch (Exception) { }
    }

    private protected void Fail(Exception ex)
    {
        Error = ex as OfficeOperationException
            ?? new OfficeOperationException(OfficeStage.OpenFile, Controller.SuiteName, Controller.Version, ex.Message, ex);
        _log.LogFailure(OfficeOperationException.StageName(Error.Stage), SourcePath, SuiteName, Version, ex);
        SetStatus(OfficeSessionStatus.Failed, Error.Message);
    }

    private protected void LogEvent(string evt, string? detail = null) => _log.LogEvent(evt, SourcePath, SuiteName, Version, detail);

    /// <summary>Stage timings of the last open, for the show-open summary event (Change 3): starting
    /// the application and opening the file, measured inside the single open dispatch.</summary>
    private protected long _appStartMs;
    private protected long _openFileMs;

    /// <summary>Starts (or restarts) capturing <paramref name="window"/>, optionally cropped.</summary>
    private protected void StartCapture(IntPtr window, Func<Rectangle?>? region)
    {
        StopCapture(keepLastFrame: true);
        var capture = new WindowCaptureSource(window, region);
        capture.FrameAvailable += () => { try { FrameAvailable?.Invoke(); } catch (Exception) { } };
        capture.Disconnected += reason => OnCaptureLost(capture, reason);
        capture.Start();
        Capture = capture;
        LogEvent("capture_started", $"method={capture.ActiveMethod} fallback={capture.FallbackReason}");
        StartHealthChecks();
    }

    private protected void StartHealthChecks() => _health.Change(1000, 1000);

    private protected void StopCapture(bool keepLastFrame)
    {
        var capture = Capture;
        Capture = null;
        if (capture == null) return;
        if (keepLastFrame && capture.AcquireLatest() is { } frame)
        {
            SharedFrame? previous;
            lock (_frameGate) { previous = _lastFrame; _lastFrame = frame; }
            previous?.Release();
        }
        capture.Dispose();
    }

    private void OnCaptureLost(WindowCaptureSource capture, string reason)
    {
        if (!ReferenceEquals(capture, Capture) || Status is OfficeSessionStatus.Closed or OfficeSessionStatus.Editing or OfficeSessionStatus.Ended) return;
        OnWindowLost(reason);
    }

    /// <summary>The captured window went away (application closed, show ended, window recreated).</summary>
    private protected virtual void OnWindowLost(string reason)
    {
        LogEvent("capture_lost", reason);
        SetStatus(OfficeSessionStatus.Disconnected, "文档窗口已断开");
    }

    private void CheckHealth()
    {
        if (Status is OfficeSessionStatus.Closed or OfficeSessionStatus.Failed) return;
        bool dialog = false;
        try { dialog = Controller.HasPendingDialog(); } catch (Exception) { }
        if (dialog != DialogPending)
        {
            DialogPending = dialog;
            RaiseChanged();
        }
        OnHealthTick();
    }

    private protected virtual void OnHealthTick() { }

    /// <summary>The shared open: the first channel starts it, the other awaits the same task (UI thread).</summary>
    public Task EnsureOpenAsync(DocumentPlaybackSettings settings) => OpenTask ??= OpenAsync(settings);

    /// <summary>Open progress for the operator-facing notice (DEV-02): the engine sets this while it
    /// awaits the open, and the open chain reports "正在打开…" / "正在直通放映…" (null when done).
    /// Invoked from the open chain's own thread — the engine marshals it to the UI thread.</summary>
    public Action<string?>? OpenProgress { get; set; }

    private protected void ReportOpenProgress(string? notice) => OpenProgress?.Invoke(notice);

    public Task? OpenTask { get; private set; }

    public async Task OpenAsync(DocumentPlaybackSettings settings)
    {
        try
        {
            ReportOpenProgress("正在打开…");
            if (OfficeApplicationController.IsPasswordProtected(SourcePath))
                throw new OfficeOperationException(OfficeStage.OpenFile, SuiteName, null, "文档受密码保护，无法在 EveryStage 中打开。");
            // DEV-02: two separate bounded dispatches — a hung application start must not be
            // charged to the file-open stage (and the other way round): each timeout fails only
            // its own stage, with that stage's name in the message. Both stay bounded, never infinite.
            var stage = System.Diagnostics.Stopwatch.StartNew();
            try { await Dispatcher.InvokeAsync(() => { Controller.Start(); return true; }, OpenTimeout).ConfigureAwait(false); }
            catch (TimeoutException ex) { throw new OfficeOperationException(OfficeStage.StartApplication, SuiteName, Version, ex.Message, ex); }
            _appStartMs = stage.ElapsedMilliseconds;
            stage.Restart();
            try { await Dispatcher.InvokeAsync(() => { OpenCore(settings); return true; }, OpenTimeout).ConfigureAwait(false); }
            catch (TimeoutException ex) { throw new OfficeOperationException(OfficeStage.OpenFile, SuiteName, Version, ex.Message, ex); }
            _openFileMs = stage.ElapsedMilliseconds;
            LogEvent("opened");
            await AfterOpenAsync(settings).ConfigureAwait(false);
            ReportOpenProgress(null);
        }
        catch (Exception ex)
        {
            ReportOpenProgress(null);
            Fail(ex is TimeoutException ? new OfficeOperationException(OfficeStage.OpenFile, SuiteName, Version, ex.Message, ex) : ex);
            StopCapture(keepLastFrame: false);
            _health.Change(Timeout.Infinite, Timeout.Infinite);
            // ReleaseAsync owns cleanup even on failure. An editor may already
            // have opened before capture failed. Do not bypass its save decision.
            throw Error!;
        }
    }

    /// <summary>Runs on the automation thread: open the document.</summary>
    private protected abstract void OpenCore(DocumentPlaybackSettings settings);

    /// <summary>Runs on any thread after opening: find the window and start capturing.</summary>
    private protected abstract Task AfterOpenAsync(DocumentPlaybackSettings settings);

    /// <summary>Whether the operator can have changed the document in this session. Slide shows are
    /// reported as modified by WPS/PowerPoint just for running or exporting, so only the editor counts.</summary>
    private protected virtual bool MayHaveEdits => true;

    // Unknown is distinct from clean. In particular an Office modal dialog can
    // reject the COM read while there are unsaved changes in the editor.
    internal async Task<bool?> ReadDirtyAsync()
    {
        if (!MayHaveEdits) return false;
        try { return await Dispatcher.InvokeAsync(() => Controller.IsDirty, TimeSpan.FromSeconds(3)).ConfigureAwait(false); }
        catch (Exception) { return null; }
    }

    public async Task<bool> IsDirtyAsync() => await ReadDirtyAsync().ConfigureAwait(false) != false;

    public async Task CloseAsync(bool saveChanges, bool discardChanges = false)
    {
        if (Status == OfficeSessionStatus.Closed) return;
        await Dispatcher.InvokeAsync(() =>
        {
            Controller.CloseDocument(saveChanges, discardChanges || !MayHaveEdits);
            Controller.Quit();
            return true;
        }, TimeSpan.FromSeconds(30)).ConfigureAwait(false);
        StopCapture(keepLastFrame: false);
        _health.Dispose();
        Dispatcher.Dispose();
        SharedFrame? last;
        lock (_frameGate) { last = _lastFrame; _lastFrame = null; }
        last?.Release();
        LogEvent("closed");
        SetStatus(OfficeSessionStatus.Closed);
    }
}

/// <summary>
/// A Word document in a real WPS Writer / Microsoft Word editor window on the operator's screen. The
/// document area (the "_WwG" canvas: no title bar, ribbon, rulers, scrollbars or status bar) is captured
/// for Preview and Program; the operator scrolls and edits in the editor.
/// </summary>
public sealed class WriterSession : OfficeSession
{
    private IntPtr _window;
    private IntPtr _canvas;

    internal WriterSession(string path, OfficeSuite suite, DocumentLogger log)
        : base(path, DocumentFormat.Word, suite, OfficeAppKind.Writer, log) { }

    public bool ReadOnly { get; private set; }
    public string? ReadOnlyReason { get; private set; }
    public IntPtr EditorWindow => _window;

    private protected override void OpenCore(DocumentPlaybackSettings settings)
    {
        bool attributeReadOnly = new FileInfo(SourcePath).IsReadOnly;
        bool locked = OfficeApplicationController.IsLockedByAnotherProcess(SourcePath);
        ReadOnlyReason = !settings.AllowEdit ? "活动设置为不允许编辑" : attributeReadOnly ? "文件为只读" : locked ? "文件被其他程序占用" : null;
        Controller.OpenWriter(SourcePath, ReadOnlyReason != null);
        ReadOnly = ReadOnlyReason != null || Controller.WriterIsReadOnly;
        if (ReadOnly && ReadOnlyReason == null) ReadOnlyReason = "文档以只读方式打开";
        if (settings.InitialScrollPercent > 0) Controller.SetWriterScrollPercent(settings.InitialScrollPercent);
        _window = Controller.WriterWindow();
    }

    private protected override Task AfterOpenAsync(DocumentPlaybackSettings settings)
    {
        ConnectCapture();
        SetStatus(OfficeSessionStatus.Ready, ReadOnlyReason);
        return Task.CompletedTask;
    }

    private void ConnectCapture()
    {
        _canvas = IntPtr.Zero;
        StartCapture(_window, DocumentArea);
    }

    /// <summary>The document canvas on screen (looked up again when the editor recreates it).</summary>
    private Rectangle? DocumentArea()
    {
        if (_canvas == IntPtr.Zero || !NativeMethods.IsWindow(_canvas) || !NativeMethods.IsWindowVisible(_canvas))
            _canvas = NativeMethods.FindLargestChild(_window, "_WwG");
        if (_canvas == IntPtr.Zero) return null; // no canvas found: the whole window
        var rect = NativeMethods.WindowRect(_canvas);
        return rect.Width > 20 && rect.Height > 20 ? rect : null;
    }

    /// <summary>"打开编辑": brings the editor window to the front on the operator's screen.</summary>
    public void BringEditorToFront()
    {
        if (_window != IntPtr.Zero && NativeMethods.IsWindow(_window)) NativeMethods.BringToFront(_window);
    }

    public async Task SaveAsync()
    {
        await Dispatcher.InvokeAsync(() => { Controller.Save(); return true; }, CallTimeout).ConfigureAwait(false);
        LogEvent("saved");
    }

    public async Task SaveAsAsync(string path)
    {
        bool readOnly = await Dispatcher.InvokeAsync(() =>
        {
            Controller.SaveAs(path);
            return Controller.WriterIsReadOnly;
        }, CallTimeout).ConfigureAwait(false);
        LogEvent("saved_as");
        ReadOnly = readOnly;
        ReadOnlyReason = readOnly ? "文档以只读方式打开" : null;
        RaiseChanged();
    }

    /// <summary>Self-test hook: an edit made in the editor.</summary>
    internal Task InsertTextForTestAsync(string text) => Dispatcher.InvokeAsync(() => { Controller.InsertTextAtStart(text); return true; }, CallTimeout);

    /// <summary>"适应页面" (true) / "适应宽度" (false): the editor's own zoom, so the captured canvas
    /// shows the whole page or the page width.</summary>
    public Task SetPageFitAsync(bool wholePage) => Dispatcher.InvokeAsync(() => { Controller.SetWriterPageFit(wholePage); return true; }, CallTimeout);

    /// <summary>"重新连接": finds the editor window again (the application may have recreated it) and
    /// restarts the capture. Fails when the application itself is gone.</summary>
    public async Task ReconnectAsync()
    {
        var window = await Dispatcher.InvokeAsync(() => Controller.WriterWindow(), CallTimeout).ConfigureAwait(false);
        _window = window;
        ConnectCapture();
        SetStatus(OfficeSessionStatus.Ready, ReadOnlyReason);
        LogEvent("reconnected");
    }
}

/// <summary>A running slide show state as read from the application.</summary>
public readonly record struct SlideShowPosition(int Slide, int SlideCount, int Click, int Clicks, SlideShowScreen Screen);

public enum SlideShowScreen { Running = 1, Paused = 2, Black = 3, White = 4, Done = 5 }

/// <summary>UI-thread owned. An in-flight preheat and a Take can share both the document
/// open and the show start. Cancellation belongs to each waiter, not to the shared task.</summary>
internal sealed class DeferredShowStart
{
    private Task? _start;
    internal bool Started => _start != null;

    internal async Task<bool> EnsureAsync(Task open, Func<bool> current, Func<Task> verify, Func<Task> start)
    {
        await open;
        if (!current()) return false;
        if (_start == null)
        {
            await verify();
            if (!current()) return false;
            _start ??= start();
        }
        await _start;
        return current();
    }
}

/// <summary>
/// A presentation played as a native PowerPoint / WPS slide show (animations, transitions, embedded video
/// and audio). The show runs full screen at the Program resolution in a window placed on the Program
/// display below the EveryStage output window (or parked behind the operator's windows when there is no
/// extended display); its window is captured and shown by EveryStage, so Program never shows an editor,
/// title bar, task bar or dialog. Edit mode ends the show and opens the editor; reload restarts the show
/// at the slide it was on.
/// </summary>
public sealed class SlideShowSession : OfficeSession
{
    private IntPtr _showWindow;
    private Rectangle _bounds;
    private int _editSlide = 1;
    private readonly Dictionary<(int Slide, int Width), string> _slideImages = new();
    private readonly string _imageDirectory = Path.Combine(Path.GetTempPath(), "EveryStage", "slides", Guid.NewGuid().ToString("N"));

    internal SlideShowSession(string path, OfficeSuite suite, DocumentLogger log)
        : base(path, DocumentFormat.Presentation, suite, OfficeAppKind.Presentation, log) { }

    public int SlideCount { get; private set; }
    public SlideShowPosition Position { get; private set; }
    public bool ShowRunning { get; private set; }
    public IntPtr ShowWindow => _showWindow;

    /// <summary>Unify the page transitions (strip the deck's own when the show starts), keeping Morph and
    /// timed slides as asked. Set before the session opens; applies to every (re)start of the show.</summary>
    public (bool Unify, bool KeepMorph, bool KeepAutoAdvance) TransitionPolicy { get; set; }

    /// <summary>Only direct sessions can start a show. Captured slide shows are retired.</summary>
    public bool DirectToScreen { get; init; }
    internal bool VisiblePresenterDocument { get; init; }

    // Preheat opens the document only. Only a Take starts a direct show.
    private readonly DeferredShowStart _directStart = new();
    internal bool ShowDeferred => DirectToScreen && Status == OfficeSessionStatus.Ready && !_directStart.Started;
    internal bool CanConfigureDirectShow => DirectToScreen && !_directStart.Started;

    /// <summary>Only a verified show bound to Program may be placed topmost.</summary>
    internal bool OnProgramDisplay { get; set; }

    /// <summary>Slides that kept their own transition (1-based); EveryStage adds none going to them.</summary>
    public IReadOnlySet<int> SlidesWithOwnTransition { get; private set; } = new HashSet<int>();

    /// <summary>Start page requested for the first Take.</summary>
    internal int InitialSlide { get; set; } = 1;
    internal int? EndSlide { get; set; }
    internal bool Loop { get; set; }

    /// <summary>True for an adopted parked show. The next play must verify it
    /// is alive and navigate to the requested slide instead of starting the show again. Consumed
    /// by the adopting play.</summary>
    internal bool AdoptedFromPark { get; set; }

    /// <summary>The transition policy the open document was stripped with (Change 2): stripping
    /// mutates the open document, so a later start of the same session skips it unless the policy
    /// changed. Reset when the document is re-opened (<see cref="ReloadAsync"/>).</summary>
    private (bool Unify, bool KeepMorph, bool KeepAutoAdvance)? _strippedPolicy;

    private protected override void OpenCore(DocumentPlaybackSettings settings)
    {
        Controller.OpenPresentation(SourcePath, withWindow: VisiblePresenterDocument,
            presenterRecipe: VisiblePresenterDocument);
        if (VisiblePresenterDocument) LogEvent("wps_presenter_document", "visible=true readOnly=false appVisible=true");
        SlideCount = Controller.SlideCount;
        if (SlideCount <= 0) throw new OfficeOperationException(OfficeStage.OpenFile, SuiteName, Version, "演示文稿没有幻灯片。");
    }

    private protected override async Task AfterOpenAsync(DocumentPlaybackSettings settings)
    {
        if (!DirectToScreen) throw new InvalidOperationException("放映仅支持本地直通。");
        await ApplyTransitionPolicyAsync().ConfigureAwait(false);
        SetStatus(OfficeSessionStatus.Ready, "已预热，等待上屏");
        LogEvent("show_preheated", $"slide={InitialSlide}");
    }

    internal Task<bool> EnsureDirectShowAsync(DocumentPlaybackSettings settings, Rectangle bounds, Func<bool> current)
        => _directStart.EnsureAsync(EnsureOpenAsync(settings), current, async () =>
        {
            if (!ShowDeferred || !await VerifyDocumentAliveAsync())
                throw new OfficeOperationException(OfficeStage.Control, SuiteName, Version, "预热的文档已断开");
        }, () => StartShowAsync(InitialSlide, bounds, logTiming: true));

    internal bool HasLiveDirectWindow => DirectToScreen && ShowRunning && Status == OfficeSessionStatus.Ready
        && Controller.IsOwnShowWindow(_showWindow);

    /// <summary>A preheated document adopted for a real play: the application and the document must
    /// still be alive (a dead one is never resurrected — the caller cold-starts instead). Never
    /// throws: an unanswerable session counts as dead. Unlike the parked-show check, the show
    /// itself is not running yet, so liveness is the application plus the open document.</summary>
    internal async Task<bool> VerifyDocumentAliveAsync()
    {
        try { return await Dispatcher.InvokeAsync(() => Controller.ApplicationAlive && Controller.IsDocumentOpen, TimeSpan.FromSeconds(3)).ConfigureAwait(false); }
        catch (Exception) { return false; }
    }

    /// <summary>The transition strip, factored out of <see cref="StartShowAsync"/> so a preheated
    /// document is stripped at open time: a cold Take then only pays the show start. Runs at
    /// most once per policy (the strip mutates the open document). Returns the strip stage time.</summary>
    private async Task<long> ApplyTransitionPolicyAsync()
    {
        var policy = TransitionPolicy;
        if (policy.Unify && _strippedPolicy != policy)
        {
            // DEV-02: the strip gets its own bounded dispatch — a hung strip fails only this
            // stage (the show then falls back to static slides) instead of eating the show's
            // budget too. Any other strip failure still degrades to "no strip", as before.
            var stage = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                SlidesWithOwnTransition = await Dispatcher.InvokeAsync(() => Controller.StripSlideTransitions(policy.KeepMorph, policy.KeepAutoAdvance), CallTimeout).ConfigureAwait(false);
                _strippedPolicy = policy;
            }
            catch (TimeoutException ex) { throw new OfficeOperationException(OfficeStage.StripTransitions, SuiteName, Version, ex.Message, ex); }
            catch (Exception) { SlidesWithOwnTransition = new HashSet<int>(); }
            return stage.ElapsedMilliseconds;
        }
        if (!policy.Unify) SlidesWithOwnTransition = Enumerable.Range(1, Math.Max(1, SlideCount)).ToHashSet();
        return 0;
    }

    private async Task StartShowAsync(int slide, Rectangle bounds, bool logTiming = false)
    {
        _bounds = bounds;
        if (!DirectToScreen) throw new InvalidOperationException("放映仅支持本地直通。");
        ReportOpenProgress("正在直通放映…");
        long stripMs = await ApplyTransitionPolicyAsync().ConfigureAwait(false);
        long showMs = 0;
        IntPtr window;
        var showStage = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            window = await Dispatcher.InvokeAsync(() => Controller.StartSlideShow(slide, EndSlide, Loop, bounds, OnProgramDisplay), CallTimeout).ConfigureAwait(false);
        }
        catch (OfficeOperationException ex) when (ex.Stage == OfficeStage.GetWindow)
        {
            LogEvent("show_window_unresolved", Controller.WindowDiagnostics);
            throw;
        }
        catch (TimeoutException ex) { throw new OfficeOperationException(OfficeStage.StartSlideShow, SuiteName, Version, ex.Message, ex); }
        showMs = showStage.ElapsedMilliseconds;
        _showWindow = window;
        ShowRunning = true;
        await RefreshPositionAsync().ConfigureAwait(false);
        if (!ShowRunning || Status is OfficeSessionStatus.Failed or OfficeSessionStatus.Ended or OfficeSessionStatus.Closed)
            throw Error ?? new OfficeOperationException(OfficeStage.StartSlideShow, SuiteName, Version, "放映启动时已结束");
        SetStatus(OfficeSessionStatus.Ready);
        StartHealthChecks();
        LogEvent("show_started", $"slide={slide} bounds={bounds} presenterRequested={Controller.PresenterRequested} visiblePresenterDocument={VisiblePresenterDocument} window={Controller.WindowResolution}");
        // Change 3: one summary event per first open, so a slow Take can be told apart by stage.
        if (logTiming) LogEvent("show_open_timing", $"start={_appStartMs}ms open={_openFileMs}ms strip={stripMs}ms show={showMs}ms");
    }

    /// <summary>Only a positive answer can authorize handoff. Retry an unanswered
    /// poll during Office startup without calling Run a second time.</summary>
    internal async Task<bool> VerifyAliveForAdoptAsync(Func<bool>? current = null)
    {
        var deadline = Environment.TickCount64 + 3000;
        int retries = 0;
        while (Status == OfficeSessionStatus.Ready && ShowRunning && current?.Invoke() != false)
        {
            var remaining = deadline - Environment.TickCount64;
            if (remaining <= 0) break;
            bool? running;
            try
            {
                running = await Dispatcher.InvokeAsync<bool?>(() => Controller.ApplicationAlive
                    ? Controller.ReadShowRunning() : false, TimeSpan.FromMilliseconds(remaining));
            }
            catch (TimeoutException) { break; }
            if (running == false || current?.Invoke() == false) return false;
            if (running == true)
            {
                await RefreshPositionAsync();
                if (retries > 0) LogEvent("show_ready_after_retry", $"retries={retries}");
                return Status == OfficeSessionStatus.Ready && ShowRunning;
            }
            retries++;
            await Task.Delay(100);
        }
        if (Status == OfficeSessionStatus.Ready && ShowRunning && current?.Invoke() != false)
            throw new OfficeOperationException(OfficeStage.Control, SuiteName, Version, "等待放映状态超时，演示程序忙或未响应");
        return false;
    }

    /// <summary>Moves the show to new output bounds (Program attached / detached). A direct show
    /// on the Program display stays topmost there; anywhere else (parked, reattached while
    /// detached) it sinks behind the operator's windows like a captured show.</summary>
    public void PlaceShow(Rectangle bounds)
    {
        _bounds = bounds;
        if (Controller.IsOwnShowWindow(_showWindow)) PlaceShowWindow(_showWindow, bounds);
        else if (DirectToScreen && OnProgramDisplay && ShowRunning)
            throw new OfficeOperationException(OfficeStage.GetWindow, SuiteName, Version, "直通放映窗口已经关闭");
    }

    /// <summary>Places a show window the way <see cref="PlaceShow"/> would at <paramref name="bounds"/>:
    /// direct (topmost, no activation) for a direct show on the Program display, bottom otherwise.</summary>
    private void PlaceShowWindow(IntPtr window, Rectangle bounds)
    {
        if (DirectToScreen && OnProgramDisplay)
        {
            OfficeApplicationController.PlaceShowWindowDirect(window, bounds);
        }
        else OfficeApplicationController.PlaceShowWindow(window, bounds);
    }

    internal bool CanActivatePresenter => DirectToScreen && OnProgramDisplay && HasLiveDirectWindow;

    internal bool TryActivatePresenter(Rectangle operatorArea) =>
        CanActivatePresenter && Controller.ActivatePresenterView(_showWindow, _bounds, operatorArea);

    internal void ReportPresenterActivation(bool activated) =>
        LogEvent(activated ? "presenter_activated" : "presenter_not_activated",
            $"status={Controller.PresenterStatus} {Controller.PresenterDiagnostics}");

    internal string PresenterFailureMessage => Controller.PresenterStatus switch
    {
        PresenterResult.UnsafeDisplay => "无法区分操作屏与观众屏，请把终端机放在操作屏并确认扩展显示。",
        PresenterResult.Ambiguous => "检测到演讲者窗口，无法确认它在操作屏上。请检查放映软件的「放映到」设置。",
        PresenterResult.FocusDenied => $"已找到 {SuiteName} 演讲者窗口，未能切到前台。请在操作屏使用 Alt+Tab 切换。",
        _ => $"未找到 {SuiteName} 演讲者窗口。请点击「演讲者视图」重试，或在下次放映前勾选「显示演讲者视图」。",
    };

    private int _presenterRequestPending;

    internal async Task RequestPresenterAsync(bool manual, bool tryMenu)
    {
        if (!CanActivatePresenter || Interlocked.Exchange(ref _presenterRequestPending, 1) != 0) return;
        try
        {
            var audience = _showWindow;
            long deadline = Environment.TickCount64 + 3000;
            // Ambiguous/FocusDenied must not suppress the menu command: it is
            // the only action that can create the window, and its button-state
            // check already refuses to toggle an active presenter off.
            // UnsafeDisplay stays blocked; the screens cannot be told apart.
            bool Current() => Environment.TickCount64 < deadline && audience == _showWindow && CanActivatePresenter
                && Controller.PresenterStatus is not (PresenterResult.Active or PresenterResult.UnsafeDisplay);
            string result = await Dispatcher.InvokeAsync(() => Controller.RequestPresenterView(Current, tryMenu),
                TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            LogEvent("presenter_requested", $"manual={manual} {result}");
        }
        catch (Exception ex) { LogEvent("presenter_request_failed", ex.Message); }
        finally { Volatile.Write(ref _presenterRequestPending, 0); }
    }

    private int _pollingPosition;

    private protected override void OnHealthTick()
    {
        if (Status == OfficeSessionStatus.Ready && Interlocked.Exchange(ref _pollingPosition, 1) == 0)
            _ = PollPositionAsync();
    }

    private async Task PollPositionAsync()
    {
        try { await RefreshPositionAsync().ConfigureAwait(false); }
        finally { Volatile.Write(ref _pollingPosition, 0); }
    }

    private async Task RefreshPositionAsync()
    {
        if (!ShowRunning || Status is OfficeSessionStatus.Editing or OfficeSessionStatus.Closed) return;
        try
        {
            var (slide, click, clicks, state) = await Dispatcher.InvokeAsync(() => Controller.ReadShowRunning() switch
            {
                true => Controller.ShowPosition(),
                false => (0, 0, 0, Controller.ApplicationAlive ? 5 : -1),
                null => (0, 0, 0, 0),
            }, CallTimeout).ConfigureAwait(false);
            if (state == 0 || !ShowRunning || Status is OfficeSessionStatus.Closed or OfficeSessionStatus.Editing) return;
            if (state < 0) { OnApplicationExited(); return; }
            var position = new SlideShowPosition(slide, SlideCount, click, clicks, (SlideShowScreen)Math.Clamp(state, 1, 5));
            bool ended = position.Screen == SlideShowScreen.Done;
            if (position != Position)
            {
                // Slide 0 is reported for a moment during a transition; keep the previous slide number.
                Position = position.Slide == 0 && !ended ? position with { Slide = Position.Slide } : position;
                RaiseChanged();
            }
            if (ended && Status == OfficeSessionStatus.Ready) SetStatus(OfficeSessionStatus.Ended, "放映已结束");
        }
        catch (Exception) { }
    }

    private int _reattaching;

    private protected override void OnWindowLost(string reason)
    {
        // The application can recreate the show window while the show keeps running: follow the new
        // window once before reporting the show as gone.
        if (Status == OfficeSessionStatus.Ready && Interlocked.Exchange(ref _reattaching, 1) == 0)
        {
            _ = ReattachAsync(reason);
            return;
        }
        ShowRunning = false;
        base.OnWindowLost(reason);
        if (Status == OfficeSessionStatus.Disconnected) SetStatusMessage("放映窗口已关闭");
    }

    /// <summary>The presentation application died during the show (crash, killed): not an ordinary end —
    /// the session fails so playback can fall back to static slides.</summary>
    private void OnApplicationExited()
    {
        if (Status is OfficeSessionStatus.Failed or OfficeSessionStatus.Closed) return;
        ShowRunning = false;
        StopCapture(keepLastFrame: true);
        Fail(new OfficeOperationException(OfficeStage.Control, SuiteName, Version, $"{SuiteName} 演示程序意外退出"));
    }

    private async Task ReattachAsync(string reason)
    {
        IntPtr window = IntPtr.Zero;
        try
        {
            var bounds = _bounds;
            bool alive;
            (window, alive) = await Dispatcher.InvokeAsync(() => (Controller.RefindShowWindow(), Controller.ApplicationAlive), CallTimeout).ConfigureAwait(false);
            if (!alive) { OnApplicationExited(); return; }
            if (window != IntPtr.Zero && window != _showWindow && Status == OfficeSessionStatus.Ready)
            {
                _showWindow = window;
                PlaceShowWindow(window, bounds);
                LogEvent("show_window_reattached", reason);
                return;
            }
        }
        catch (Exception) { }
        finally { Volatile.Write(ref _reattaching, 0); }
        if (Status != OfficeSessionStatus.Ready) return;
        ShowRunning = false;
        base.OnWindowLost(reason);
        SetStatusMessage("放映窗口已关闭");
    }

    private void SetStatusMessage(string message) => SetStatus(Status, message);

    private Task Control(Action<OfficeApplicationController> action) =>
        Dispatcher.InvokeAsync(() => { action(Controller); return true; }, CallTimeout)
            .ContinueWith(async t => { if (t.IsFaulted) throw t.Exception!.InnerException!; await RefreshPositionAsync().ConfigureAwait(false); }, TaskScheduler.Default).Unwrap();

    /// <summary>"下一步": the next animation of the current slide, then the next slide.</summary>
    public Task NextStepAsync() => Control(c => c.ShowNext());
    public Task PreviousStepAsync() => Control(c => c.ShowPrevious());
    public Task NextSlideAsync() => Control(c => { var p = c.ShowPosition(); if (p.Slide < SlideCount) c.ShowGoTo(p.Slide + 1); });
    public Task PreviousSlideAsync() => Control(c => { var p = c.ShowPosition(); if (p.Slide > 1) c.ShowGoTo(p.Slide - 1); });
    public Task GoToSlideAsync(int slide) => Control(c => c.ShowGoTo(Math.Clamp(slide, 1, SlideCount)));

    /// <summary>Black / white / pause toggle; the same screen again returns to the running show.</summary>
    public Task ToggleScreenAsync(SlideShowScreen screen) => Control(c =>
    {
        var current = (SlideShowScreen)c.ShowPosition().State;
        c.ShowSetState(current == screen ? (int)SlideShowScreen.Running : (int)screen);
    });

    public async Task EndShowAsync()
    {
        StopCapture(keepLastFrame: true);
        ShowRunning = false;
        await Dispatcher.InvokeAsync(() => { Controller.ExitShow(); return true; }, CallTimeout).ConfigureAwait(false);
        SetStatus(OfficeSessionStatus.Ended, "放映已结束");
        LogEvent("show_ended");
    }

    /// <summary>"编辑": ends the show (Program keeps the last frame) and opens the presentation in the
    /// editor on the operator's screen.</summary>
    public async Task EnterEditAsync()
    {
        if (_editorOpened) return; // never replace an editor that may have unsaved edits
        _editSlide = Math.Max(1, Position.Slide);
        _editorOpened = true;
        StopCapture(keepLastFrame: true);
        ShowRunning = false;
        SetStatus(OfficeSessionStatus.Editing, "正在编辑演示文稿（大屏保持最后画面）");
        await Dispatcher.InvokeAsync(() =>
        {
            try
            {
                Controller.ExitShow();
                if (Controller.IsDocumentOpen) Controller.CloseDocument(saveChanges: false, discardChanges: true);
                Controller.OpenPresentation(SourcePath, withWindow: true);
                return true;
            }
            catch
            {
                _editorOpened = false;
                SetStatus(OfficeSessionStatus.Disconnected, "编辑器打开失败，请重试。");
                throw;
            }
        }, CallTimeout).ConfigureAwait(false);
        LogEvent("edit_started", $"slide={_editSlide}");
    }

    private bool _editorOpened;

    // The visible presenter document exists only to let WPS create its
    // presenter window: it opens at Take, its frame is hidden while the show
    // runs and again when the show ends, so it is not an editing surface —
    // but WPS still flips Saved just for running the show. Counting it here
    // made every exit with WPS presenter compatibility on stop at a save
    // prompt. Only the real editor (EnterEditAsync) counts; closing the
    // presenter document discards the in-memory transition stripping.
    private protected override bool MayHaveEdits => _editorOpened;

    /// <summary>Whether the editor has unsaved changes (ask before reloading).</summary>
    public Task<bool> EditorIsDirtyAsync() => IsDirtyAsync();

    /// <summary>"重新载入放映": closes the editor (saving when asked) and restarts the show near the slide
    /// it was on.</summary>
    public async Task ReloadAsync(bool saveEdits, bool discardEdits = false)
    {
        int slide = Status == OfficeSessionStatus.Editing ? _editSlide : Math.Max(1, Position.Slide);
        SetStatus(OfficeSessionStatus.Opening, "正在重新载入放映…");
        try
        {
            await Dispatcher.InvokeAsync(() =>
            {
                Controller.ExitShow();
                if (Controller.IsDocumentOpen) Controller.CloseDocument(saveEdits, discardEdits || !_editorOpened);
                _editorOpened = false;
                Controller.OpenPresentation(SourcePath, withWindow: false);
                SlideCount = Controller.SlideCount;
                return true;
            }, CallTimeout).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            SetStatus(_editorOpened ? OfficeSessionStatus.Editing : OfficeSessionStatus.Disconnected, ex.Message);
            throw;
        }
        // The document was re-opened, so its transitions are back: strip again on the next start.
        _strippedPolicy = null;
        lock (_slideImages) _slideImages.Clear();
        await StartShowAsync(Math.Clamp(slide, 1, Math.Max(1, SlideCount)), _bounds).ConfigureAwait(false);
        LogEvent("reloaded", $"slide={slide}");
    }

    /// <summary>A rendered image of <paramref name="slide"/> (1-based) at about <paramref name="width"/>
    /// pixels wide, cached per session. Used for the presenter's "下一张" and for browsing slides in Preview
    /// while Program is frozen.</summary>
    public async Task<Bitmap?> GetSlideImageAsync(int slide, int width)
    {
        if (slide < 1 || slide > SlideCount) return null;
        width = Math.Clamp(width, 160, 1920);
        string? path;
        lock (_slideImages) _slideImages.TryGetValue((slide, width), out path);
        if (path == null)
        {
            Directory.CreateDirectory(_imageDirectory);
            string target = Path.Combine(_imageDirectory, $"{slide}_{width}.png");
            try
            {
                await Dispatcher.InvokeAsync(() =>
                {
                    // Real deck aspect, not a fixed 16:9: 4:3/portrait decks distorted before.
                    double aspect = Controller.SlideAspect() ?? 16.0 / 9.0;
                    int height = Math.Max(1, (int)Math.Round(width / aspect));
                    Controller.ExportSlide(slide, target, width, height);
                    return true;
                }, CallTimeout).ConfigureAwait(false);
            }
            catch (Exception) { return null; }
            if (!File.Exists(target)) return null;
            lock (_slideImages) _slideImages[(slide, width)] = path = target;
        }
        try
        {
            using var stream = File.OpenRead(path);
            using var image = Image.FromStream(stream);
            return new Bitmap(image);
        }
        catch (Exception) { return null; }
    }

    public Task<string> NotesAsync(int slide) =>
        slide < 1 || slide > SlideCount ? Task.FromResult("") : Dispatcher.InvokeAsync(() => Controller.SlideNotes(slide), CallTimeout);

    internal void DeleteImages()
    {
        try { if (Directory.Exists(_imageDirectory)) Directory.Delete(_imageDirectory, true); } catch (Exception) { }
    }
}

/// <summary>
/// Shares WPS/Office sessions between the Preview and Program channels: the same document opened by both
/// is one editor (or one slide show) and one capture. A session closes when neither channel uses it any
/// more; unsaved edits are confirmed with the operator first (<see cref="ConfirmSaveOnClose"/>), so a
/// WPS/Word "save changes?" dialog never appears. Also decides where a slide show window lives.
/// </summary>
public sealed class OfficeSessionManager
{
    private readonly List<OfficeSession> _sessions = new();
    private readonly DocumentLogger _log;
    private Rectangle? _programBounds;

    /// <summary>The one parked slide show (Change 1): a live show whose last channel let go of it,
    /// kept running behind the operator's windows so the next Take reuses it instead of cold-starting
    /// WPS/Office. The slot owns its single reference (References == 1); the session stays in
    /// <see cref="_sessions"/> so CloseAll still finds it.</summary>
    private SlideShowSession? _parked;
    private long _parkedLength = -1;
    private long _parkedLastWriteTicks = -1;

    /// <summary>Preheated documents: sessions whose document is open (and stripped, when the policy
    /// says so) but whose show has not started. One entry per file, each holding the session's
    /// single reference; adopting one moves ownership to the adopting channel without changing
    /// References. The file-identity snapshot beside each entry is checked on adopt.</summary>
    private readonly List<(SlideShowSession Session, long Length, long LastWriteTicks, bool NextOnly)> _prewarmedDocuments = new();

    public OfficeSessionManager(string? logRootOverride = null) => _log = new DocumentLogger(logRootOverride);

    /// <summary>The app-wide instance used by both channels.</summary>
    public static OfficeSessionManager Shared { get; set; } = new();

    public DocumentLogger Log => _log;

    /// <summary>Asked (on the UI thread) when a session with unsaved edits closes: true = save,
    /// false = discard, null = abort the close (DEV-06: the operator dismissed the decision without
    /// choosing — the session stays open with its edits intact, and is asked about again later).
    /// No callback or no answer keeps the document open.</summary>
    public Func<OfficeSession, Task<bool?>>? ConfirmSaveOnClose { get; set; }

    public event Action<string>? CloseBlocked;

    public bool HasPendingClose
    {
        get { lock (_closing) return _closing.Any(task => !task.IsCompleted); }
    }
    public IReadOnlyList<OfficeSession> Sessions => _sessions;

    /// <summary>Screen area where slide shows run when no Program display holds them: the primary screen,
    /// behind every other window.</summary>
    public static Rectangle ParkingBounds => Screen.PrimaryScreen?.Bounds ?? new Rectangle(0, 0, 1920, 1080);

    public WriterSession AcquireWriter(string path, OfficeSuite suite) => Acquire(path, DocumentFormat.Word, () => new WriterSession(path, suite, _log));

    public SlideShowSession AcquireSlideShow(string path, OfficeSuite suite, int startSlide, int? endSlide, bool loop, bool forProgram, Rectangle programBounds, bool directToScreen = false,
        bool visiblePresenterDocument = false)
    {
        if (_parked != null && string.Equals(_parked.SourcePath, path, StringComparison.OrdinalIgnoreCase))
        {
            if (TryAdoptParked(path, suite, endSlide, loop, directToScreen) is { } adopted)
            {
                if (forProgram) BindProgram(adopted, programBounds);
                else adopted.OnProgramDisplay = false;
                return adopted;
            }
            // Same file, unusable park (changed on disk, wrong shape/suite, dead show): close it
            // before opening fresh, so two sessions never hold the same file. A parked session
            // for a different file is left alone — parking another show closes it in its turn.
            ReleaseParkedSession();
        }
        var session = TryAdoptPrewarmedDocument(path, suite, directToScreen, visiblePresenterDocument)
            ?? Acquire(path, DocumentFormat.Presentation, () => new SlideShowSession(path, suite, _log)
            {
                InitialSlide = startSlide,
                EndSlide = endSlide,
                Loop = loop,
                DirectToScreen = directToScreen,
                VisiblePresenterDocument = visiblePresenterDocument,
            }, candidate => candidate.Suite == suite && candidate.DirectToScreen == directToScreen
                && candidate.VisiblePresenterDocument == visiblePresenterDocument
                && (!directToScreen || candidate.CanConfigureDirectShow
                    || (candidate.EndSlide == endSlide && candidate.Loop == loop)));
        // Both a held document and a still-opening sweep share this path. Only the
        // eventual Take knows the requested start slide, end slide and loop policy.
        if (session.CanConfigureDirectShow)
        {
            session.InitialSlide = startSlide;
            session.EndSlide = endSlide;
            session.Loop = loop;
        }
        if (forProgram) BindProgram(session, programBounds);
        return session;
    }

    /// <summary>Reuses the parked show when it is the same file, suite and show shape, still running,
    /// and the file on disk is unchanged since it was parked. Ownership moves from the slot to the
    /// caller without changing References (it stays 1); the caller verifies liveness and navigates
    /// before showing it. Returns null when there is nothing parkable to adopt. A show started
    /// captured is never adopted for a direct play (nor the other way round): the presenter-view
    /// choice was made when the show started and cannot be changed without restarting it.</summary>
    private SlideShowSession? TryAdoptParked(string path, OfficeSuite suite, int? endSlide, bool loop, bool directToScreen)
    {
        var parked = _parked;
        if (parked == null) return null;
        bool matches = string.Equals(parked.SourcePath, path, StringComparison.OrdinalIgnoreCase)
            && parked.Suite == suite
            && parked.Status == OfficeSessionStatus.Ready
            && parked.ShowRunning
            && parked.ShowWindow != IntPtr.Zero && NativeMethods.IsWindow(parked.ShowWindow)
            && parked.EndSlide == endSlide && parked.Loop == loop
            && parked.DirectToScreen == directToScreen
            && ParkedIdentityMatches(parked);
        if (!matches) return null;
        _parked = null;
        _parkedLength = _parkedLastWriteTicks = -1;
        parked.AdoptedFromPark = true;
        _log.LogEvent("show_adopted", parked.SourcePath, parked.SuiteName, parked.Version);
        return parked;
    }

    private bool ParkedIdentityMatches(SlideShowSession parked) =>
        FileIdentityMatches(parked.SourcePath, _parkedLength, _parkedLastWriteTicks);

    /// <summary>The file on disk still has the snapshotted size and write time — the preheated or
    /// parked content is still the file the operator is about to play. Cannot stat the file:
    /// treated as changed.</summary>
    internal static bool FileIdentityMatches(string path, long length, long lastWriteTicks)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Length == length && info.LastWriteTimeUtc.Ticks == lastWriteTicks;
        }
        catch (Exception) { return false; }
    }

    internal static bool TrySnapshotFile(string path, out long length, out long lastWriteTicks)
    {
        try
        {
            var info = new FileInfo(path);
            length = info.Length;
            lastWriteTicks = info.LastWriteTimeUtc.Ticks;
            return true;
        }
        catch (Exception)
        {
            length = -1;
            lastWriteTicks = -1;
            return false;
        }
    }

    /// <summary>Reuses a preheated document: the same file and suite, still Ready with its show
    /// deferred, started the same way (direct or captured), and the file on disk unchanged since
    /// it was preheated. Ownership moves from the hold list to the caller without changing
    /// References; the caller starts the deferred show. A same-file hold that fails any check is
    /// released here, so two sessions never hold the file; holds for other files are untouched.</summary>
    private SlideShowSession? TryAdoptPrewarmedDocument(string path, OfficeSuite suite, bool directToScreen, bool visiblePresenterDocument)
    {
        int index = _prewarmedDocuments.FindIndex(held =>
            string.Equals(held.Session.SourcePath, path, StringComparison.OrdinalIgnoreCase));
        if (index < 0) return null;
        var held = _prewarmedDocuments[index];
        _prewarmedDocuments.RemoveAt(index);
        bool matches = held.Session.Suite == suite
            && held.Session.Status == OfficeSessionStatus.Ready
            && held.Session.ShowDeferred
            && held.Session.DirectToScreen == directToScreen
            && held.Session.VisiblePresenterDocument == visiblePresenterDocument
            && FileIdentityMatches(path, held.Length, held.LastWriteTicks);
        if (!matches)
        {
            _ = ReleaseAsync(held.Session);
            return null;
        }
        _log.LogEvent("show_adopted_preheated_document", held.Session.SourcePath, held.Session.SuiteName, held.Session.Version);
        return held.Session;
    }

    /// <summary>Holds a preheated document: its single reference stays with this list until a play
    /// adopts it or the activity changes. A session that is not Ready with a deferred show, or
    /// whose file cannot be snapshotted, is released instead. Holds for other files are kept.</summary>
    public void HoldPrewarmedDocument(SlideShowSession session, bool nextOnly = false)
    {
        if (_prewarmedDocuments.Any(held => ReferenceEquals(held.Session, session))) return;
        if (session.References != 1 || session.Status != OfficeSessionStatus.Ready || !session.ShowDeferred
            || !TrySnapshotFile(session.SourcePath, out long length, out long ticks))
        {
            _ = ReleaseAsync(session);
            return;
        }
        _prewarmedDocuments.Add((session, length, ticks, nextOnly));
        _log.LogEvent("document_preheated", session.SourcePath, session.SuiteName, session.Version);
    }

    /// <summary>Closes every preheated document — the activity changed or output stopped.
    /// Idempotent; never blocks.</summary>
    public void ReleasePrewarmedDocuments(bool? nextOnly = null, OfficeSuite? suite = null)
    {
        var held = _prewarmedDocuments.Where(entry => (nextOnly == null || entry.NextOnly == nextOnly)
            && (suite == null || entry.Session.Suite == suite)).ToArray();
        foreach (var entry in held)
        {
            _prewarmedDocuments.Remove(entry);
            _ = ReleaseAsync(entry.Session);
        }
    }

    /// <summary>Parks a live slide show instead of closing it: the slot takes over its last reference
    /// and the show window moves behind the operator's windows (the existing parking placement). A
    /// session that is not the last reference, not Ready, not running, or whose file cannot be
    /// snapshotted is released as before. At most one session is parked: parking another closes the
    /// old one first. Writer sessions are never parked (callers only pass slide shows).</summary>
    public void ParkSession(SlideShowSession session)
    {
        if (ReferenceEquals(session, _parked)) return;
        // Moving a direct show behind another window does not stop its embedded sound
        // or timeline. Only captured shows can use the old warm re-Take slot.
        if (session.DirectToScreen)
        {
            UnbindProgram(session);
            _ = ReleaseAsync(session);
            return;
        }
        if (session.References != 1 || session.Status != OfficeSessionStatus.Ready || !session.ShowRunning)
        {
            _ = ReleaseAsync(session);
            return;
        }
        long length, ticks;
        try
        {
            var info = new FileInfo(session.SourcePath);
            length = info.Length;
            ticks = info.LastWriteTimeUtc.Ticks;
        }
        catch (Exception)
        {
            _ = ReleaseAsync(session);
            return;
        }
        ReleaseParkedSession();
        _parked = session;
        _parkedLength = length;
        _parkedLastWriteTicks = ticks;
        UnbindProgram(session);
        _log.LogEvent("show_parked", session.SourcePath, session.SuiteName, session.Version);
    }

    /// <summary>Closes the parked slide show, if any — the activity changed or the application exits.
    /// Idempotent; never blocks (the close runs as <see cref="ReleaseAsync"/> always does).</summary>
    public void ReleaseParkedSession()
    {
        var parked = _parked;
        _parked = null;
        _parkedLength = _parkedLastWriteTicks = -1;
        if (parked != null) _ = ReleaseAsync(parked);
    }

    private T Acquire<T>(string path, DocumentFormat format, Func<T> create, Func<T, bool>? compatible = null) where T : OfficeSession
    {
        var existing = _sessions.OfType<T>().FirstOrDefault(s => s.Format == format
            && (compatible == null || compatible(s))
            && !ReferenceEquals(s, _parked)
            && !_prewarmedDocuments.Any(held => ReferenceEquals(held.Session, s))
            && string.Equals(s.SourcePath, path, StringComparison.OrdinalIgnoreCase)
            && s.Status is not (OfficeSessionStatus.Closed or OfficeSessionStatus.Failed));
        if (existing != null)
        {
            if (existing.RetainedAfterClose) existing.RetainedAfterClose = false;
            else existing.References++;
            return existing;
        }
        var session = create();
        session.References = 1;
        _sessions.Add(session);
        return session;
    }

    /// <summary>Program now shows this slide show: move it onto the Program display (behind the output,
    /// or topmost there when the show is direct).</summary>
    public void BindProgram(SlideShowSession session, Rectangle programBounds)
    {
        _programBounds = programBounds;
        session.OnProgramDisplay = true;
        session.PlaceShow(programBounds);
    }

    /// <summary>Program no longer shows it: park it behind the operator's windows.</summary>
    public void UnbindProgram(SlideShowSession session)
    {
        session.OnProgramDisplay = false;
        session.PlaceShow(ParkingBounds);
    }

    /// <summary>Drops one channel's use of <paramref name="session"/>; the last one closes it.</summary>
    public Task ReleaseAsync(OfficeSession session)
    {
        // A released session is no longer parked, whoever held the slot's reference: the slot only
        // ever holds unreferenced sessions, so releasing one ends the park either way. The park
        // snapshot is kept so an aborted close (DEV-06: the operator dismissed the save decision)
        // can put the park back exactly as it was.
        if (session.References <= 0) return Task.CompletedTask;
        bool wasParked = ReferenceEquals(session, _parked);
        long parkedLength = _parkedLength, parkedTicks = _parkedLastWriteTicks;
        if (wasParked)
        {
            _parked = null;
            _parkedLength = _parkedLastWriteTicks = -1;
        }
        if (--session.References > 0) return Task.CompletedTask;
        _sessions.Remove(session);
        if (session.Status == OfficeSessionStatus.Closed) return Task.CompletedTask;
        var closing = CloseAsync(session, wasParked, parkedLength, parkedTicks);
        lock (_closing) _closing.Add(closing);
        _ = closing.ContinueWith(t => { lock (_closing) _closing.Remove(t); }, TaskScheduler.Default);
        return closing;
    }

    private readonly List<Task> _closing = new();

    private async Task<bool> CloseAsync(OfficeSession session, bool wasParked, long parkedLength, long parkedTicks)
    {
        // All manager bookkeeping stays on the caller's UI context. Only the COM
        // operations switch to the session dispatcher.
        bool KeepOpen(string? reason)
        {
            if (!_sessions.Contains(session)) _sessions.Add(session);
            session.References = 1;
            session.RetainedAfterClose = true;
            if (wasParked && _parked == null && session is SlideShowSession parked)
            {
                _parked = parked;
                session.RetainedAfterClose = false;
                _parkedLength = parkedLength;
                _parkedLastWriteTicks = parkedTicks;
            }
            if (reason != null)
            {
                _log.LogEvent("close_blocked", session.SourcePath, session.SuiteName, session.Version, reason);
                try { CloseBlocked?.Invoke($"“{Path.GetFileName(session.SourcePath)}”未关闭。{reason}"); }
                catch (Exception ex) { _log.LogFailure("关闭提示", session.SourcePath, session.SuiteName, session.Version, ex); }
            }
            return false;
        }

        try
        {
            bool? dirty = await session.ReadDirtyAsync();
            if (dirty == null) return KeepOpen("无法确认保存状态，请在编辑器中保存后重试。");
            bool? decision = null;
            if (dirty.Value)
            {
                if (ConfirmSaveOnClose == null) return KeepOpen("请先保存修改。");
                decision = await ConfirmSaveOnClose(session);
                if (decision == null)
                {
                    // Dismissing the prompt vetoes the close without a toast (the
                    // operator just chose that), but leave a log line: an exit
                    // cancelled this way used to be indistinguishable from a hang.
                    _log.LogEvent("close_blocked", session.SourcePath, session.SuiteName, session.Version,
                        "保存确认被关闭，未选择保存或丢弃。");
                    return KeepOpen(null);
                }
            }
            await session.CloseAsync(saveChanges: decision == true, discardChanges: decision == false);
        }
        catch (Exception ex)
        {
            return KeepOpen($"请检查编辑器并重试。{ex.Message}");
        }
        if (session is SlideShowSession show) show.DeleteImages();
        return true;
    }

    // Wait for releases already in progress, even if they removed the last session
    // from the active list. A deferred close is a veto, not a reason to prompt in a loop.
    public async Task<bool> CloseAllAsync()
    {
        var sessions = _sessions.ToArray();
        Task[] pending;
        lock (_closing) pending = _closing.ToArray();
        var releases = new List<Task>(pending);
        foreach (var session in sessions)
        {
            _prewarmedDocuments.RemoveAll(held => ReferenceEquals(held.Session, session));
            session.References = 1;
            releases.Add(ReleaseAsync(session));
        }
        await Task.WhenAll(releases);
        lock (_closing) return _sessions.Count == 0 && _closing.All(task => task.IsCompleted);
    }

    /// <summary>Waits on the UI thread (pumping messages, so save prompts still work) until every
    /// session has closed or <paramref name="timeout"/> passes.</summary>
    public bool CloseAllAndWait(TimeSpan timeout)
    {
        var all = CloseAllAsync();
        var deadline = System.Diagnostics.Stopwatch.StartNew();
        while (!all.IsCompleted && deadline.Elapsed < timeout)
        {
            Application.DoEvents();
            Thread.Sleep(15);
        }
        return all.IsCompletedSuccessfully && all.Result;
    }
}

/// <summary>Frame checks for captured windows.</summary>
public static class CaptureFrames
{
    /// <summary>True when every sampled pixel is (nearly) black — a window whose content the capture API
    /// cannot see (some GPU-rendered slide shows) rather than a black slide, when it stays so for seconds.</summary>
    public static bool IsBlank(System.Drawing.Bitmap bitmap)
    {
        int stepX = Math.Max(1, bitmap.Width / 24), stepY = Math.Max(1, bitmap.Height / 24);
        for (int y = stepY / 2; y < bitmap.Height; y += stepY)
            for (int x = stepX / 2; x < bitmap.Width; x += stepX)
            {
                var c = bitmap.GetPixel(x, y);
                if (c.R + c.G + c.B > 24) return false;
            }
        return true;
    }
}
