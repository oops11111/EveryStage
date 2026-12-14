using System.Drawing;
using EveryStage.Terminal.ContentEngine;
using EveryStage.Terminal.Data;
using EveryStage.Terminal.Documents;
using EveryStage.Terminal.Logging;

namespace EveryStage.Terminal.Playback;

/// <summary>How the current document is being played.</summary>
public enum DocumentPlaybackMode
{
    None,
    /// <summary>A PDF in the internal continuous / single-page viewer.</summary>
    Pdf,
    /// <summary>A presentation converted to page images (no animations, transitions or media).</summary>
    StaticSlides,
    /// <summary>A Word document converted to a read-only page view (no editor available or allowed).</summary>
    ReadOnlyPages,
    /// <summary>A Word document live in a WPS/Word editor, captured.</summary>
    WriterLive,
    /// <summary>A presentation as a native PowerPoint/WPS slide show, captured.</summary>
    NativeShow,
    /// <summary>A presentation as a native PowerPoint/WPS slide show running directly on the
    /// extended display (no capture): the Terminal handed the screen over and only watches the
    /// show through COM polling. The Preview channel shows the deck's cover instead of slides.</summary>
    PassthroughShow,
    /// <summary>Only the embedded cover (spreadsheets).</summary>
    Cover,
}

/// <summary>What a slide-show command does to the picture (decides whether a page transition runs).</summary>
public enum SlideMove { None, NextStep, PreviousStep, NextSlide, PreviousSlide, Jump, Screen }

/// <summary>Snapshot of one channel's document state for the control bar and status line.</summary>
public sealed record DocumentStatus(
    MediaFile File,
    DocumentFormat Format,
    DocumentPlaybackMode Mode,
    int Page,
    int PageCount,
    PdfViewportState? PdfState,
    SlideShowPosition? Slide,
    bool LiveSync,
    bool Frozen,
    OfficeSessionStatus? SessionStatus,
    string? Notice,
    bool DialogPending,
    bool ReadOnly,
    string? SuiteName);

/// <summary>
/// Document playback for one channel (Preview or Program): PDF (continuous or single-page viewer), Word (live
/// editor capture or read-only conversion), presentations (native slide show or static slides) and the
/// Program-side sync flags. Office documents are shared sessions (<see cref="OfficeSessionManager"/>): the
/// Preview and Program channels show the same editor / slide show, and Program can follow it live or be
/// frozen.
/// </summary>
public sealed partial class PlaybackEngine
{
    private readonly PlaybackOutputSynchronizationContext _documentUiContext;
    private bool _documentOutputDisposed;
    internal Func<string, bool, PdfViewportState, Task<PdfDocumentView>> OpenPdfView { get; set; } = PdfDocumentView.OpenAsync;

    private void OnDocumentOutputDisposed(object? sender, EventArgs e)
    {
        _documentOutputDisposed = true;
        CancelActivityPrewarm();
        ++_contentLoadVersion;
        ReleaseDocumentNow();
    }

    private T WithDocumentUiContext<T>(Func<T> start)
    {
        var previous = SynchronizationContext.Current;
        try { SynchronizationContext.SetSynchronizationContext(_documentUiContext); return start(); }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
    }

    private void WithDocumentUiContext(Action start) => WithDocumentUiContext(() => { start(); return true; });

    private PdfDocumentView? _pdfView;
    private OfficeSession? _officeSession;
    private SharedFrame? _officeFrame;
    private int _officeFramePosted;
    private PresenterView? _presenter;
    private readonly PresenterContentLoader _presenterContent = new();
    private int _presenterBrowseSlide;
    private DocumentPlaybackMode _documentMode;
    private string? _documentNotice;
    /// <summary>DEV-20: the current document is showing static slides because a native show
    /// failed or was replaced — not because the operator chose static, and not because the
    /// per-file mode is static. Reset on every new document load; the saved
    /// <see cref="DocumentPlaybackSettings.PresentationMode"/> is never rewritten by a
    /// downgrade, and the item is never recorded as natively played.</summary>
    private bool _documentDowngraded;
    /// <summary>DEV-20: downgrade events this engine has produced. Monotonic (never reset) so
    /// a notice acknowledgement keyed by file + count cannot be reused by a later downgrade
    /// of the same file.</summary>
    private int _documentDowngradeCount;
    /// <summary>The session this play is still opening (DEV-02): only its progress posts may change
    /// the notice — a post queued before the open finished is ignored once this is cleared.</summary>
    private OfficeSession? _openingSession;
    private int _openingVersion;
    private System.Windows.Forms.Timer? _documentAutoTimer;
    private DateTime _documentAutoLastTick;
    private bool _documentAutoPaused;
    private bool _userEndedShow;
    private readonly List<Action> _retiring = new();
    private PdfViewportState? _pendingPdfState;
    private int? _pendingSlide;
    // Keep a page number, never a playing presentation, after switching sources.
    private (string Path, int Slide, long Length, long Modified)? _lastDirectPage;
    private bool _pendingFromStart = true;
    private volatile int _prewarmVersion;
    private Activity? _prewarmActivity;

    /// <summary>Office sessions shared with the other channel (tests use their own manager).</summary>
    public OfficeSessionManager OfficeSessions { get; set; } = OfficeSessionManager.Shared;

    /// <summary>Converted PDFs for static slides / read-only Word pages.</summary>
    public DocumentConversionCache ConversionCache { get; set; } = DocumentConversionCache.Shared;

    /// <summary>Program: follow Preview's document position / the live editor (true), or change only on
    /// "更新大屏" (false). Starts from the item's <see cref="DocumentPlaybackSettings.LiveSync"/>.</summary>
    public bool DocumentLiveSync { get; set; } = true;

    /// <summary>Program: hold the current picture whatever happens in Preview or the editor.</summary>
    public bool DocumentFrozen { get; private set; }

    /// <summary>Raised on the UI thread when the document position, session state or sync flags change.</summary>
    public event Action? DocumentChanged;

    /// <summary>Raised on the UI thread when the operator moved the PDF view (Preview → Program sync).</summary>
    public event Action<PdfViewportState>? PdfViewMovedByUser;

    public PdfDocumentView? PdfView => _pdfView;
    public OfficeSession? OfficeSession => _officeSession;

    /// <summary>Sequence number of the captured frame this output shows (-1: none) — self-tests use it to
    /// see whether a frozen Program really kept its picture.</summary>
    internal long OfficeFrameSequence => _officeFrame?.Sequence ?? -1;
    public DocumentPlaybackMode DocumentMode => _currentFile?.Kind == MediaKind.Document ? _documentMode : DocumentPlaybackMode.None;

    /// <summary>DEV-20: the current document was downgraded to static slides by a native-show
    /// failure. The dock bar notice and the caption's "静态（已降级）" key off this; it is
    /// runtime state only, never written to the saved settings.</summary>
    public bool DocumentDowngraded => _currentFile?.Kind == MediaKind.Document && _documentDowngraded;
    /// <summary>DEV-20: downgrade events this engine has produced (monotonic, never reset).</summary>
    public int DocumentDowngradeCount => _documentDowngradeCount;

    /// <summary>True while this (Program) engine has handed the extended display to a passthrough
    /// show: the output window is hidden and the show window is on the screen itself. The host
    /// hides/shows the output window on <see cref="PassthroughHandoffChanged"/>. Only ever true
    /// on the Program channel, only while a passthrough show is attached and on air.</summary>
    public bool IsPassthroughHandoff { get; private set; }

    /// <summary>Raised on the UI thread when <see cref="IsPassthroughHandoff"/> changes.</summary>
    public event Action? PassthroughHandoffChanged;

    /// <summary>True while the play now loading on this channel is a passthrough Take: the
    /// transition layer must not cover the screen with a curtain for it (the output window stays
    /// up, black, until the show is ready and the handoff hides it). Set by PlayFile before the
    /// switch event fires, cleared by Stop; a later PlayFile overwrites it.</summary>
    internal bool PassthroughTakePending { get; private set; }

    private void SetPassthroughHandoff(bool active)
    {
        if (IsPassthroughHandoff == active) return;
        IsPassthroughHandoff = active;
        // The subscribers touch WinForms controls (the output window): deliver on the output's
        // UI thread — this runs after awaits that hop threads, like the native path's verify.
        // The flag itself flips synchronously, so any thread reading it sees the handoff at once.
        try { _output.Post(() => PassthroughHandoffChanged?.Invoke()); }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException) { } // the output was closed mid-handoff: nothing left to hide or show
    }

    public DocumentStatus? Document
    {
        get
        {
            if (_currentFile is not { Kind: MediaKind.Document } file) return null;
            var slide = (_officeSession as SlideShowSession)?.Position;
            int page = _pdfView?.CurrentPage ?? slide?.Slide ?? 0;
            int count = _pdfView?.PageCount ?? (_officeSession as SlideShowSession)?.SlideCount ?? 0;
            var writer = _officeSession as WriterSession;
            string? notice = _documentNotice;
            if (_officeSession is { } session)
            {
                if (session.Status == OfficeSessionStatus.Disconnected) notice = session.StatusMessage ?? "文档窗口已断开";
                else if (session.DialogPending) notice = $"{session.SuiteName} 弹出了对话框，请在编辑窗口中处理（大屏不受影响）";
                else if (session.Status is OfficeSessionStatus.Editing or OfficeSessionStatus.Ended or OfficeSessionStatus.Opening) notice = session.StatusMessage ?? notice;
                else if (writer?.ReadOnlyReason is { } reason) notice = "只读：" + reason;
            }
            return new DocumentStatus(file, DocumentFormats.Of(file.SourcePath), _documentMode, page, count, _pdfView?.State, slide,
                DocumentLiveSync, DocumentFrozen, _officeSession?.Status, notice, _officeSession?.DialogPending == true,
                writer?.ReadOnly == true, _officeSession?.SuiteName);
        }
    }

    private void RaiseDocumentChanged()
    {
        foreach (var handler in DocumentChanged?.GetInvocationList() ?? Array.Empty<Delegate>())
        {
            try { ((Action)handler)(); } catch (Exception) { }
        }
    }

    private DocumentLogger DocLog => OfficeSessions.Log;

    // ── Start ────────────────────────────────────────────────────────────────────────────────────

    /// <summary>PlayFile's Document branch. The previous document keeps showing until the new one has
    /// its first picture (pre-roll), then it is released.</summary>
    private void PlayDocument(MediaFile file)
    {
        var settings = file.Document ?? new DocumentPlaybackSettings();
        var format = DocumentFormats.Of(file.SourcePath);
        _documentNotice = null;
        _documentDowngraded = false; // DEV-20: a fresh load starts undowngraded.
        _userEndedShow = false;
        DocumentLiveSync = !IsActivityCue && settings.LiveSync;
        DocumentFrozen = false;
        if (IsActivityCue && format != DocumentFormat.Pdf)
        {
            _documentMode = DocumentPlaybackMode.Cover;
            _documentNotice = "下一项 · 文档封面，点「预览下一项」可打开完整预览";
            ShowOfficeDocumentPreview(file);
            return;
        }
        var pdfState = _pendingPdfState;
        int? slide = _pendingSlide;
        switch (format)
        {
            case DocumentFormat.Pdf:
                _documentMode = DocumentPlaybackMode.Pdf;
                _ = PlayPdfAsync(file, file.SourcePath, pdfState ?? settings.InitialPdfState(), settings);
                break;
            case DocumentFormat.Word:
                if (settings.OpenMode != OfficeOpenMode.ReadOnlyPreview && OfficeInstallation.PickWriter(settings.OpenMode) is { } suite)
                {
                    _documentMode = DocumentPlaybackMode.WriterLive;
                    _ = PlayWriterAsync(file, suite, settings);
                }
                else
                {
                    _documentMode = DocumentPlaybackMode.ReadOnlyPages;
                    _documentNotice = settings.OpenMode == OfficeOpenMode.ReadOnlyPreview ? "只读预览（按活动设置）"
                        : OfficeInstallation.WpsInstalledWithoutAutomation ? "只读预览。" + OfficeInstallation.WpsAutomationDisabledHint
                        : "未安装 WPS/Word 编辑组件：只读预览";
                    _ = PlayConvertedAsync(file, settings, pdfState ?? new PdfViewportState(0, 0, PdfDisplayMode.Continuous, PdfZoomMode.FitWidth));
                }
                break;
            case DocumentFormat.Presentation:
                var mode = settings.PresentationMode;
                if (mode == PresentationMode.Auto)
                    mode = PresentationInspector.Inspect(file.SourcePath).NeedsNativeShow ? PresentationMode.Native : PresentationMode.Static;
                int startSlide = slide ?? Math.Max(1, settings.StartPage);
                var app = _settingsStore.Current;
                OfficeSuite? passthroughSuite = mode == PresentationMode.Passthrough
                    ? OfficeInstallation.PickPassthroughSuite(app.PassthroughSuite) : null;
                mode = DocumentPlaybackSettings.EffectivePresentationMode(mode, app, passthroughSuite != null);
                // The native show runs only for Program, i.e. on the extended display: the Preview channel
                // always browses static slides, so a full-screen show window never covers the operator's
                // screen. Taking the item starts the show on the big screen at the previewed slide.
                // Passthrough is the same shape, except the show window itself is the picture: Preview
                // shows the deck's cover and the show runs only on Program.
                bool showOnProgram = mode is PresentationMode.Native or PresentationMode.Passthrough && Channel == PlaybackChannel.Program;
                if (mode == PresentationMode.Passthrough && Channel == PlaybackChannel.Preview)
                {
                    _documentMode = DocumentPlaybackMode.PassthroughShow;
                    _documentNotice = "直通模式：放映由 WPS/PowerPoint 直接上扩展屏，终端机不采集画面；翻页在演讲者视图里，内嵌音频淡出做不到。";
                    CompleteDocumentRetirement();
                    _output.ShowImageSurface();
                    ShowOfficeDocumentPreview(file);
                }
                else if (showOnProgram && mode == PresentationMode.Passthrough && passthroughSuite is { } directSuite)
                {
                    _documentMode = DocumentPlaybackMode.PassthroughShow;
                    _ = PlayPassthroughAsync(file, directSuite, settings, startSlide);
                }
                else if (showOnProgram && OfficeInstallation.PickPresentation() is { } showSuite)
                {
                    _documentMode = DocumentPlaybackMode.NativeShow;
                    if (settings.PresentationMode == PresentationMode.Passthrough)
                        _documentNotice = !app.PassthroughEnabled
                            ? "直通模式已关闭，已用原生放映（画面经终端机采集）。"
                            : "没有可用的直通套件，已用原生放映（画面经终端机采集）。";
                    _ = PlayNativeShowAsync(file, showSuite, settings, startSlide);
                }
                else
                {
                    _documentMode = DocumentPlaybackMode.StaticSlides;
                    _documentNotice = mode == PresentationMode.Native && Channel == PlaybackChannel.Preview && OfficeInstallation.PickPresentation() != null
                            ? "预览为静态幻灯片；投到大屏后原生放映（含动画、转场和嵌入媒体），放映窗口只在扩展屏上"
                        : mode != PresentationMode.Native ? "静态幻灯片：不含动画、转场和嵌入媒体"
                        : OfficeInstallation.WpsInstalledWithoutAutomation
                            ? "以静态幻灯片播放（不含动画、转场和嵌入媒体）。" + OfficeInstallation.WpsAutomationDisabledHint
                            : "未安装 PowerPoint/WPS 演示：以静态幻灯片播放（不含动画、转场和嵌入媒体）";
                    _ = PlayConvertedAsync(file, settings, new PdfViewportState(startSlide - 1, 0, PdfDisplayMode.SinglePage, PdfZoomMode.FitPage));
                }
                break;
            default:
                _documentMode = DocumentPlaybackMode.Cover;
                CompleteDocumentRetirement();
                _output.ShowImageSurface();
                ShowOfficeDocumentPreview(file);
                break;
        }
        RaiseDocumentChanged();
    }

    private async Task PlayPdfAsync(MediaFile file, string pdfPath, PdfViewportState initial, DocumentPlaybackSettings settings)
    {
        int version = _contentLoadVersion;
        PdfDocumentView view;
        try
        {
            view = await OpenPdfView(pdfPath, Channel == PlaybackChannel.Preview, initial);
        }
        catch (Exception ex)
        {
            if (version == _contentLoadVersion && ReferenceEquals(file, _currentFile))
            {
                DocLog.LogFailure("打开文件", file.SourcePath, "PDFium", null, ex);
                CompleteDocumentRetirement();
                OnImageOrDocumentFailed(file, ex);
            }
            return;
        }
        if (version != _contentLoadVersion || !ReferenceEquals(file, _currentFile))
        {
            view.Dispose();
            return;
        }
        if (settings.SecondsPerPage is > 0) view.SetAutomaticEndPage(settings.EndPage);
        _pdfView = view;
        if (_documentMode == DocumentPlaybackMode.StaticSlides)
            view.PageTurning += (_, _) =>
            {
                if (ReferenceEquals(view, _pdfView) && SlideTransitionFor(file) is { } spec) _output.ContentSurface.BeginTransition(spec);
            };
        view.StateChanged += (state, user) =>
        {
            if (!ReferenceEquals(view, _pdfView)) return;
            if (user) PdfViewMovedByUser?.Invoke(state);
            CheckPdfEndPage(file, settings);
            RaiseDocumentChanged();
        };
        view.PageRenderFailed += (page, ex) =>
        {
            if (!ReferenceEquals(view, _pdfView)) return;
            DocLog.LogFailure("渲染页面", file.SourcePath, "PDFium", null, ex);
            _documentNotice = $"第 {page + 1} 页渲染失败";
            RaiseDocumentChanged();
        };
        _output.ShowImageSurface();
        _output.ContentSurface.SetPainter(view);
        CompleteDocumentRetirement();
        SetState(IsPaused ? PlaybackChannelState.Paused : PlaybackChannelState.Playing);
        if (settings.SecondsPerPage is > 0) ArmDocumentAutoTimer(file, settings);
        else ArmStayDurationTimer(file);
        RaiseDocumentChanged();
    }

    /// <summary>P-22 prefetch for documents: warm the next item's conversion cache in the
    /// background once the current item has started, so its first real play hits
    /// <see cref="DocumentConversionCache.TryGet"/> instead of paying the Office/WPS cold start
    /// (P-17) at switch time. Fire-and-forget: a failed warm-up is only logged — the real play
    /// will retry the conversion itself and surface any failure through the normal path.</summary>
    private async Task WarmNextConversionAsync(MediaFile file)
    {
        try
        {
            await ConversionCache.GetOrConvertAsync(file.SourcePath, DocumentFormats.Of(file.SourcePath)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            DocLog.LogEvent("conversion_prefetch_failed", file.SourcePath, detail: ex.Message);
        }
    }

    internal static bool ShouldPrewarmDocuments(AppSettings app) =>
        app.PassthroughEnabled && app.PassthroughPreheatDocuments;

    internal static bool ShouldPrewarmNextShow(AppSettings app) =>
        app.PassthroughEnabled && app.PassthroughPreheatNextShow;

    private void OnPrewarmSettingsChanged(AppSettings app)
    {
        if (Channel != PlaybackChannel.Program) return;
        if (!ShouldPrewarmNextShow(app)) OfficeSessions.ReleasePrewarmedDocuments(nextOnly: true);
        if (!ShouldPrewarmDocuments(app)) OfficeSessions.ReleasePrewarmedDocuments(nextOnly: false);
    }

    private void CancelActivityPrewarm()
    {
        ++_prewarmVersion;
        _prewarmActivity = null;
        PassthroughTakePending = false;
        if (Channel != PlaybackChannel.Program) return;
        OfficeSessions.ReleasePrewarmedDocuments();
    }

    private void BeginActivityPrewarm(Activity activity)
    {
        CancelActivityPrewarm();
        _prewarmActivity = activity;
        // Both sweeps belong to the same activity. Starting one must not invalidate the other.
        PrewarmActivityConversions(activity);
        if (Channel != PlaybackChannel.Program) return;
        OfficeSessions.ReleaseParkedSession();
        PrewarmActivityPassthroughDocuments(activity);
    }

    /// <summary>Background pre-conversion of every still-unconverted Office document in the
    /// activity that just became current: the first file of an activity converts on demand
    /// when played, but the rest convert here, in the background, while it plays — so taking
    /// a later document is a cache hit. Callers fire this only when the activity reference
    /// actually changes; re-entering the same activity re-scans cheaply because
    /// <see cref="DocumentConversionCache.TryGet"/> skips what is already cached. A superseded
    /// sweep stops before its next file and never converts for an activity that is no longer
    /// current; losing a race to the real play path is harmless because
    /// <see cref="DocumentConversionCache.GetOrConvertAsync"/> re-checks the cache under its
    /// gate. Never touches the UI and never throws: failures are logged like
    /// <see cref="WarmNextConversionAsync"/> and playback retries on demand.</summary>
    private void PrewarmActivityConversions(Activity activity)
    {
        int version = _prewarmVersion;
        string[] paths = activity.Files
            .Where(file => file.Kind == MediaKind.Document
                && DocumentFormats.Of(file.SourcePath) is DocumentFormat.Word or DocumentFormat.Presentation)
            .Select(file => file.SourcePath)
            .ToArray();
        _ = PrewarmActivityConversionsAsync(paths, version);
    }

    private async Task PrewarmActivityConversionsAsync(string[] paths, int version)
    {
        foreach (string path in paths)
        {
            if (version != _prewarmVersion) return;
            try
            {
                if (ConversionCache.TryGet(path) == null)
                    await ConversionCache.GetOrConvertAsync(path, DocumentFormats.Of(path)).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                DocLog.LogEvent("conversion_prefetch_failed", path, detail: ex.Message);
            }
        }
    }

    /// <summary>Background pre-open of every explicitly-passthrough presentation in the activity
    /// that just became current: each is opened (document only — the show stays deferred) and
    /// held in the manager, so taking it starts the show at once instead of cold-opening the
    /// deck. One bad file never blocks the rest; a superseded sweep stops before its next file
    /// and the activity change releases what it already held. A file whose show is already held
    /// (parked or preheated) is left exactly as held — the sweep never steals a warm show.
    /// Session ownership stays on the UI thread. A failed preheat only costs a cold open later.</summary>
    private void PrewarmActivityPassthroughDocuments(Activity activity)
    {
        if (!ShouldPrewarmDocuments(_settingsStore.Current)) return;
        int version = _prewarmVersion;
        var targets = activity.Files
            .Where(file => file.Kind == MediaKind.Document
                && DocumentFormats.Of(file.SourcePath) == DocumentFormat.Presentation
                && file.Document?.PresentationMode == PresentationMode.Passthrough)
            .ToArray();
        _ = WithDocumentUiContext(() => PrewarmActivityPassthroughDocumentsAsync(targets, version));
    }

    private async Task PrewarmActivityPassthroughDocumentsAsync(MediaFile[] targets, int version, int? nextLoad = null)
    {
        bool Current(MediaFile file) => version == _prewarmVersion && (nextLoad.HasValue
            ? nextLoad == _contentLoadVersion && ShouldPrewarmNextShow(_settingsStore.Current)
                && IsStillNextPassthrough(file)
            : ShouldPrewarmDocuments(_settingsStore.Current));
        foreach (var file in targets)
        {
            if (!Current(file)) return;
            try
            {
                var app = _settingsStore.Current;
                if (OfficeSessions.Sessions.OfType<SlideShowSession>().Any(show =>
                    string.Equals(show.SourcePath, file.SourcePath, StringComparison.OrdinalIgnoreCase))) continue;
                var suite = OfficeInstallation.PickPassthroughSuite(app.PassthroughSuite);
                if (suite == null) return;
                var settings = file.Document ?? new DocumentPlaybackSettings();
                var session = OfficeSessions.AcquireSlideShow(file.SourcePath, suite.Value, Math.Max(1, settings.StartPage),
                    settings.EndPage, settings.Loop, forProgram: false, programBounds: OfficeSessionManager.ParkingBounds, directToScreen: true);
                // A passthrough show keeps the deck's own transitions: nothing is stripped.
                session.TransitionPolicy = (false, true, true);
                try { await session.EnsureOpenAsync(settings); }
                catch (Exception ex)
                {
                    DocLog.LogEvent("passthrough_prewarm_failed", file.SourcePath, suite.Value == OfficeSuite.Wps ? "WPS" : "Microsoft Office", detail: ex.Message);
                    _ = OfficeSessions.ReleaseAsync(session);
                    continue;
                }
                if (!Current(file))
                {
                    _ = OfficeSessions.ReleaseAsync(session);
                    return;
                }
                OfficeSessions.HoldPrewarmedDocument(session, nextOnly: nextLoad.HasValue && !ShouldPrewarmDocuments(_settingsStore.Current));
            }
            catch (Exception ex)
            {
                DocLog.LogEvent("passthrough_prewarm_failed", file.SourcePath, detail: ex.Message);
            }
        }
    }

    // Priority pre-open only. SlideShowSettings.Run can start sound, timed slides
    // and a foreground presenter window before placement. Only a real Take calls it.
    private void PrewarmNextPassthroughDocument()
    {
        if (Channel != PlaybackChannel.Program) return;
        OfficeSessions.ReleasePrewarmedDocuments(nextOnly: true);
        if (_currentActivity == null || _currentFile == null
            || EffectivePlayMode(_currentFile) != PlayMode.SequentialAuto) return;
        var app = _settingsStore.Current;
        if (!ShouldPrewarmNextShow(app)) return;
        int origin = PlaybackQueueNavigator.ResolveScanOrigin(_currentActivity, _currentFile, _currentFileIndex, 1);
        int next = PlaybackQueueNavigator.FindNextPlayable(_currentActivity, origin, 1);
        if (next < 0) return;
        var nextFile = _currentActivity.Files[next];
        if (nextFile.Kind != MediaKind.Document || DocumentFormats.Of(nextFile.SourcePath) != DocumentFormat.Presentation
            || nextFile.Document?.PresentationMode != PresentationMode.Passthrough) return;
        if (string.Equals(nextFile.SourcePath, _currentFile.SourcePath, StringComparison.OrdinalIgnoreCase)) return;
        _ = WithDocumentUiContext(() => PrewarmActivityPassthroughDocumentsAsync([nextFile], _prewarmVersion, _contentLoadVersion));
    }

    private bool IsStillNextPassthrough(MediaFile nextFile)
    {
        if (_currentActivity == null || _currentFile == null) return false;
        int origin = PlaybackQueueNavigator.ResolveScanOrigin(_currentActivity, _currentFile, _currentFileIndex, 1);
        int next = PlaybackQueueNavigator.FindNextPlayable(_currentActivity, origin, 1);
        return next >= 0 && ReferenceEquals(_currentActivity.Files[next], nextFile);
    }

    private async Task PlayConvertedAsync(MediaFile file, DocumentPlaybackSettings settings, PdfViewportState initial)
    {
        int version = _contentLoadVersion;
        DocumentConversionCache.Entry entry;
        try
        {
            entry = ConversionCache.TryGet(file.SourcePath) ?? await ConversionCache.GetOrConvertAsync(file.SourcePath, DocumentFormats.Of(file.SourcePath));
        }
        catch (Exception ex)
        {
            if (version == _contentLoadVersion && ReferenceEquals(file, _currentFile))
            {
                CompleteDocumentRetirement();
                // Nothing can render it: fall back to the embedded cover, with the reason as the notice.
                _documentMode = DocumentPlaybackMode.Cover;
                _documentNotice = ex.Message;
                if (DocumentFormats.Of(file.SourcePath) == DocumentFormat.Presentation && OfficeThumbnailReader.Read(file.SourcePath, new Size(640, 360)) is { } cover)
                {
                    cover.Dispose();
                    ShowOfficeDocumentPreview(file);
                    RaiseDocumentChanged();
                }
                else OnImageOrDocumentFailed(file, ex);
            }
            return;
        }
        if (version != _contentLoadVersion || !ReferenceEquals(file, _currentFile)) return;
        await PlayPdfAsync(file, entry.PdfPath, initial, settings);
    }

    private async Task PlayWriterAsync(MediaFile file, OfficeSuite suite, DocumentPlaybackSettings settings)
    {
        int version = _contentLoadVersion;
        var session = OfficeSessions.AcquireWriter(file.SourcePath, suite);
        string? noticeBeforeOpen = BeginOpenProgress(session);
        try
        {
            await session.EnsureOpenAsync(settings);
        }
        catch (Exception ex)
        {
            EndOpenProgress(session, version);
            _ = OfficeSessions.ReleaseAsync(session);
            if (version == _contentLoadVersion && ReferenceEquals(file, _currentFile))
            {
                CompleteDocumentRetirement();
                OnImageOrDocumentFailed(file, ex);
            }
            return;
        }
        if (version != _contentLoadVersion || !ReferenceEquals(file, _currentFile))
        {
            EndOpenProgress(session, version);
            _ = OfficeSessions.ReleaseAsync(session);
            return;
        }
        EndOpenProgress(session, version);
        _documentNotice = noticeBeforeOpen;
        AttachOfficeSession(session);
        ShowLatestOfficeFrame(force: true);
    }

    private async Task PlayNativeShowAsync(MediaFile file, OfficeSuite suite, DocumentPlaybackSettings settings, int startSlide, bool triedOther = false)
    {
        int version = _contentLoadVersion;
        var bounds = _output.OutputScreenBounds;
        var session = OfficeSessions.AcquireSlideShow(file.SourcePath, suite, startSlide, settings.EndPage, settings.Loop,
            forProgram: bounds != null, programBounds: bounds ?? OfficeSessionManager.ParkingBounds);
        var app = _settingsStore.Current;
        session.TransitionPolicy = (SlideTransitionFor(file) != null, app.KeepMorphTransitions, app.KeepAutoAdvanceTransitions);
        string? noticeBeforeOpen = BeginOpenProgress(session);
        try
        {
            await session.EnsureOpenAsync(settings);
        }
        catch (Exception ex)
        {
            EndOpenProgress(session, version);
            _ = OfficeSessions.ReleaseAsync(session);
            if (version != _contentLoadVersion || !ReferenceEquals(file, _currentFile)) return;
            // PowerPoint refuses some files that WPS Presentation opens (and the other way round): try the
            // other installed engine once before giving up.
            var other = suite == OfficeSuite.MicrosoftOffice ? OfficeSuite.Wps : OfficeSuite.MicrosoftOffice;
            bool otherInstalled = OfficeInstallation.IsRegistered(other == OfficeSuite.Wps ? OfficeInstallation.WpsPresentation : OfficeInstallation.PowerPoint);
            if (!triedOther && otherInstalled && ex is OfficeOperationException { Stage: OfficeStage.OpenFile or OfficeStage.StartSlideShow or OfficeStage.GetWindow })
            {
                DocLog.LogEvent("show_engine_fallback", file.SourcePath, session.SuiteName, session.Version, ex.Message);
                await PlayNativeShowAsync(file, other, settings, startSlide, triedOther: true);
                return;
            }
            if (ex is OfficeOperationException office)
            {
                // No engine could run the show: play the slides statically instead of failing.
                // DEV-20: mark the downgrade (and count it) so the UI can say so plainly —
                // the saved PresentationMode is untouched, so the item is not recorded as
                // natively played.
                _documentMode = DocumentPlaybackMode.StaticSlides;
                _documentDowngraded = true;
                _documentDowngradeCount++;
                _documentNotice = $"原生放映失败（{OfficeOperationException.StageName(office.Stage)}：{office.Message}），已改为静态幻灯片（不含动画、转场和嵌入媒体）";
                RaiseDocumentChanged();
                await PlayConvertedAsync(file, settings, new PdfViewportState(startSlide - 1, 0, PdfDisplayMode.SinglePage, PdfZoomMode.FitPage));
                return;
            }
            CompleteDocumentRetirement();
            OnImageOrDocumentFailed(file, ex);
            return;
        }
        if (version != _contentLoadVersion || !ReferenceEquals(file, _currentFile))
        {
            EndOpenProgress(session, version);
            _ = OfficeSessions.ReleaseAsync(session);
            return;
        }
        // A session adopted from the park is already running: verify it is still alive (a dead one
        // is never resurrected — release it and cold-start once) and navigate it to the requested
        // slide instead of restarting the show.
        bool adopted = session.AdoptedFromPark;
        session.AdoptedFromPark = false;
        if (adopted && !await session.VerifyAliveForAdoptAsync())
        {
            EndOpenProgress(session, version);
            _ = OfficeSessions.ReleaseAsync(session);
            if (version == _contentLoadVersion && ReferenceEquals(file, _currentFile))
                await PlayNativeShowAsync(file, suite, settings, startSlide, triedOther);
            return;
        }
        // DEV-01: discard on arrival — the verify above is an await, so a stop (or a superseding
        // play) may have landed while it ran. Never attach or show this session afterwards.
        if (version != _contentLoadVersion || !ReferenceEquals(file, _currentFile))
        {
            EndOpenProgress(session, version);
            _ = OfficeSessions.ReleaseAsync(session);
            return;
        }
        EndOpenProgress(session, version);
        _documentNotice = noticeBeforeOpen;
        AttachOfficeSession(session);
        if (Channel == PlaybackChannel.Preview)
        {
            _presenter = new PresenterView();
            _presenterBrowseSlide = 0;
        }
        // An adopted show navigates before the first frame is posted: the Jump's transition hold
        // freezes the previous program picture, so the audience never sees the parked slide.
        if (adopted && session.Position.Slide != startSlide)
            await SlideCommandAsync(s => s.GoToSlideAsync(startSlide), "转到指定页", SlideMove.Jump);
        // Once attached, retirement owns the reference even if a stop lands during the jump.
        if (version != _contentLoadVersion || !ReferenceEquals(file, _currentFile)) return;
        ShowLatestOfficeFrame(force: true);
        if (settings.SecondsPerPage is > 0) ArmDocumentAutoTimer(file, settings);
        _ = WatchForBlankShowAsync(file, session, settings, startSlide, version);
    }

    /// <summary>Passthrough: the same deck as <see cref="PlayNativeShowAsync"/>, except the show
    /// window itself is the picture — no capture, no transition strip, no software transitions.
    /// The deck's own transitions render as authored; paging is driven in the presenter's own
    /// view, never by the Terminal. A current-position Take can resume a remembered
    /// page of an unchanged document. Any failure falls back to the
    /// captured native show (which itself falls back to static slides), with the reason on
    /// screen; the saved PresentationMode is never rewritten.</summary>
    private async Task PlayPassthroughAsync(MediaFile file, OfficeSuite suite, DocumentPlaybackSettings settings, int startSlide)
    {
        int version = _contentLoadVersion;
        var bounds = _output.OutputScreenBounds;
        if (bounds == null)
        {
            // No extended display: PlayDocument only routes passthrough shows to Program, whose
            // output always has bounds — reaching here means the display vanished mid-Take.
            await FallBackToStaticSlidesAsync(file, settings, startSlide,
                "直通需要扩展屏，已改为静态幻灯片（不含动画、转场和嵌入媒体）");
            return;
        }
        if (!_pendingFromStart && _pendingSlide == null && _lastDirectPage is { } last
            && string.Equals(last.Path, file.SourcePath, StringComparison.OrdinalIgnoreCase)
            && OfficeSessionManager.FileIdentityMatches(file.SourcePath, last.Length, last.Modified)
            && last.Slide >= startSlide && last.Slide <= (settings.EndPage ?? int.MaxValue))
            startSlide = last.Slide;
        var session = OfficeSessions.AcquireSlideShow(file.SourcePath, suite, startSlide, settings.EndPage, settings.Loop,
            forProgram: false, programBounds: bounds.Value, directToScreen: true);
        // A passthrough show keeps the deck's own transitions: nothing is stripped and no
        // software transition is added — the application's own rendering is the picture.
        session.TransitionPolicy = (false, true, true);
        bool fromStart = _pendingFromStart;
        bool Current() => version == _contentLoadVersion && ReferenceEquals(file, _currentFile);
        string? noticeBeforeOpen = BeginOpenProgress(session);
        session.AdoptedFromPark = false;
        string? fallback = null;
        bool attached = false;
        try
        {
            if (!await session.EnsureDirectShowAsync(settings, bounds.Value, Current)) return;
            bool alive = await session.VerifyAliveForAdoptAsync();
            if (!Current()) return;
            if (!alive || !session.HasLiveDirectWindow)
                throw new OfficeOperationException(OfficeStage.Control, session.SuiteName, session.Version, "直通放映窗口已断开");
            if (fromStart && session.Position.Slide != Math.Clamp(startSlide, 1, session.SlideCount))
                await session.GoToSlideAsync(startSlide);
            if (!Current()) return;
            if (!session.HasLiveDirectWindow || _output.OutputScreenBounds is not { } liveBounds)
                throw new OfficeOperationException(OfficeStage.Control, session.SuiteName, session.Version, "放映窗口或扩展屏已断开");

            OfficeSessions.BindProgram(session, liveBounds);
            AttachOfficeSession(session);
            attached = true;
        }
        catch (Exception ex)
        {
            if (!Current()) return;
            string reason = ex is OfficeOperationException office
                ? $"{OfficeOperationException.StageName(office.Stage)}：{office.Message}" : ex.Message;
            DocLog.LogEvent("passthrough_fallback_native", file.SourcePath, session.SuiteName, session.Version, reason);
            fallback = $"直通失败（{reason}），已回原生放映（画面经终端机采集）。";
        }
        finally
        {
            EndOpenProgress(session, version);
            if (!attached) await OfficeSessions.ReleaseAsync(session);
        }
        if (fallback != null)
        {
            if (Current()) FallBackToNativeShow(file, settings, suite, startSlide, fallback);
            return;
        }
        _documentNotice = noticeBeforeOpen;
        // No captured frame ever reaches the output: the show window is the picture. Hand the
        // screen over (the host hides the output window) and report Playing — the show's end is
        // watched through the session's status polling, like the native show's.
        SetPassthroughHandoff(true);
        if (State == PlaybackChannelState.Loading)
        {
            CompleteDocumentRetirement();
            SetState(IsPaused ? PlaybackChannelState.Paused : PlaybackChannelState.Playing);
            RaiseDocumentChanged();
        }
    }

    /// <summary>Passthrough failed: run the same deck as a captured native show, with the reason
    /// on screen. The native path falls back to static slides itself if no engine can run it.</summary>
    private void FallBackToNativeShow(MediaFile file, DocumentPlaybackSettings settings, OfficeSuite suite, int startSlide, string notice)
    {
        PassthroughTakePending = false;
        _documentMode = DocumentPlaybackMode.NativeShow;
        _documentNotice = notice;
        RaiseDocumentChanged();
        _ = PlayNativeShowAsync(file, suite, settings, startSlide);
    }

    /// <summary>Some slide-show engines (WPS Presentation's GPU-rendered show on this test machine) cannot
    /// be captured: every frame is black. If the show stays completely black for four seconds, switch the
    /// item to static slides instead of putting a black screen on Program.</summary>
    private async Task WatchForBlankShowAsync(MediaFile file, SlideShowSession session, DocumentPlaybackSettings settings, int startSlide, int version)
    {
        await Task.Delay(4000);
        if (version != _contentLoadVersion || !ReferenceEquals(session, _officeSession) || session.Status != OfficeSessionStatus.Ready) return;
        var frame = session.AcquireLatestFrame();
        bool blank;
        try { blank = frame == null || CaptureFrames.IsBlank(frame.Bitmap); }
        finally { frame?.Release(); }
        if (!blank) return;
        DocLog.LogEvent("show_capture_blank", file.SourcePath, session.SuiteName, session.Version, "falling back to static slides");
        await FallBackToStaticSlidesAsync(file, settings, Math.Max(startSlide, session.Position.Slide),
            $"{session.SuiteName} 的放映画面无法捕获，已改为静态幻灯片（不含动画、转场和嵌入媒体）");
    }

    /// <summary>The native show cannot continue (capture blank, application crashed): replace it with
    /// static slides at <paramref name="slide"/>, keeping the reason on screen.</summary>
    private async Task FallBackToStaticSlidesAsync(MediaFile file, DocumentPlaybackSettings settings, int slide, string notice)
    {
        RetireDocument();
        _documentMode = DocumentPlaybackMode.StaticSlides;
        // DEV-20: same downgrade mark as the open-failure path (the blank-capture and
        // crash paths both land here). Callers already word the notice with the
        // "不含动画、转场和嵌入媒体" clause.
        _documentDowngraded = true;
        _documentDowngradeCount++;
        _documentNotice = notice;
        await PlayConvertedAsync(file, settings, new PdfViewportState(Math.Max(1, slide) - 1, 0, PdfDisplayMode.SinglePage, PdfZoomMode.FitPage));
    }

    // ── Office frames and session state ──────────────────────────────────────────────────────────

    /// <summary>Starts open-progress reporting for <paramref name="session"/> (DEV-02): the session's
    /// "正在打开…" / "正在原生播放…" reports reach the Preview heading through the document notice.
    /// Returns the notice the open must restore when it finishes. Reports are marshaled to the UI
    /// thread and ignored once the open ends, so a report queued earlier never overwrites a newer
    /// notice. Never a modal, never blocking: F12/Esc keep working while the open runs.</summary>
    private string? BeginOpenProgress(OfficeSession session)
    {
        string? noticeBeforeOpen = _documentNotice;
        _openingSession = session;
        int version = _openingVersion = _contentLoadVersion;
        session.OpenProgress = progress => _output.Post(() =>
        {
            if (version != _contentLoadVersion || !ReferenceEquals(_openingSession, session)) return;
            _documentNotice = progress ?? noticeBeforeOpen;
            RaiseDocumentChanged();
        });
        return noticeBeforeOpen;
    }

    /// <summary>Ends open-progress reporting for <paramref name="session"/>: the session stops
    /// reporting, and any progress post still queued is ignored. Does not touch the notice — the
    /// caller owns it (restore on success, overwrite on failure, leave alone when superseded).</summary>
    private void EndOpenProgress(OfficeSession session, int version)
    {
        if (ReferenceEquals(_openingSession, session))
        {
            if (_openingVersion != version) return; // A newer Take shares this session.
            _openingSession = null;
        }
        session.OpenProgress = null;
    }

    private void AttachOfficeSession(OfficeSession session)
    {
        _officeSession = session;
        session.FrameAvailable += OnOfficeFrameAvailable;
        session.Changed += OnOfficeSessionChanged;
    }

    private void DetachOfficeSession(bool release)
    {
        var session = _officeSession;
        if (session == null) return;
        _showHold = _showHoldTransition = false;
        session.FrameAvailable -= OnOfficeFrameAvailable;
        session.Changed -= OnOfficeSessionChanged;
        _officeSession = null;
        if (release)
        {
            if (Channel == PlaybackChannel.Program && session is SlideShowSession show)
            {
                // The last reference parks the running show instead of closing it, so the next Take
                // reuses it; a shared show is only unbound (ParkSession releases instead when the
                // show is not parkable). Other channels and editors close as before.
                if (show.DirectToScreen && show.Position.Slide > 0
                    && OfficeSessionManager.TrySnapshotFile(show.SourcePath, out long size, out long modified))
                    _lastDirectPage = (show.SourcePath, show.Position.Slide, size, modified);
                if (session.References > 1) { OfficeSessions.UnbindProgram(show); _ = OfficeSessions.ReleaseAsync(session); }
                else OfficeSessions.ParkSession(show);
            }
            else _ = OfficeSessions.ReleaseAsync(session);
        }
    }

    private void OnOfficeFrameAvailable()
    {
        if (Interlocked.Exchange(ref _officeFramePosted, 1) == 1) return;
        _output.Post(() =>
        {
            Interlocked.Exchange(ref _officeFramePosted, 0);
            ShowLatestOfficeFrame(force: false);
        });
    }

    /// <summary>Puts the session's newest frame on this output — unless this is Program and it is frozen
    /// or not following live (it keeps its current frame until "更新大屏").</summary>
    private void ShowLatestOfficeFrame(bool force)
    {
        var session = _officeSession;
        if (session == null || _currentFile == null) return;
        bool hold = Channel == PlaybackChannel.Program && _officeFrame != null && (DocumentFrozen || !DocumentLiveSync);
        if (hold && !force) return;
        var frame = session.AcquireLatestFrame();
        if (frame == null) return;
        if (!PassShowTransitionHold(session, frame))
        {
            frame.Release();
            return;
        }
        var previous = _officeFrame;
        _officeFrame = frame;
        if (_presenter != null)
        {
            _presenter.SetCurrent(frame.Bitmap);
            if (!ReferenceEquals(_output.ContentSurface.Painter, _presenter))
            {
                _output.ShowImageSurface();
                _output.ContentSurface.SetPainter(_presenter);
                _ = RefreshPresenterAsync();
            }
            else _output.ContentSurface.Invalidate();
        }
        else
        {
            _output.ShowImageSurface();
            _output.ContentSurface.SetFrame(frame.Bitmap, live: true);
        }
        previous?.Release();
        if (State == PlaybackChannelState.Loading)
        {
            CompleteDocumentRetirement();
            SetState(IsPaused ? PlaybackChannelState.Paused : PlaybackChannelState.Playing);
            RaiseDocumentChanged();
        }
    }

    private int _lastPresenterSlide = -1;

    private void OnOfficeSessionChanged()
    {
        _output.Post(() =>
        {
            var session = _officeSession;
            if (session == null || _currentFile == null) return;
            if (session.Status == OfficeSessionStatus.Failed && session.Error is { } error)
            {
                if (session is SlideShowSession crashed && error.Stage == OfficeStage.Control
                    && _documentMode is DocumentPlaybackMode.NativeShow or DocumentPlaybackMode.PassthroughShow)
                {
                    // The presentation application died mid-show. A captured show falls back to
                    // static slides, as before; a direct show falls back one step only, to the
                    // captured show — the deck is still playable through the Terminal, and the
                    // captured path falls back to static itself if no engine can run it.
                    if (_documentMode == DocumentPlaybackMode.PassthroughShow)
                    {
                        DocLog.LogEvent("passthrough_fallback_native", _currentFile.SourcePath, crashed.SuiteName, crashed.Version, "application exited mid-show");
                        SetPassthroughHandoff(false);
                        DetachOfficeSession(release: true);
                        WithDocumentUiContext(() => FallBackToNativeShow(_currentFile, _currentFile.Document ?? new DocumentPlaybackSettings(),
                            crashed.Suite, crashed.Position.Slide, $"{error.Message}，已回原生放映（画面经终端机采集）。"));
                        return;
                    }
                    DocLog.LogEvent("show_application_exited", _currentFile.SourcePath, crashed.SuiteName, crashed.Version, "falling back to static slides");
                    _ = WithDocumentUiContext(() => FallBackToStaticSlidesAsync(_currentFile, _currentFile.Document ?? new DocumentPlaybackSettings(), crashed.Position.Slide,
                        $"{error.Message}，已改为静态幻灯片（不含动画、转场和嵌入媒体）"));
                    return;
                }
                OnImageOrDocumentFailed(_currentFile, error);
                return;
            }
            if (session is SlideShowSession show)
            {
                if (show.Status == OfficeSessionStatus.Ended && Channel == PlaybackChannel.Program)
                {
                    if (IsPassthroughHandoff)
                    {
                        // A direct show has no retained frame. Acquire the output with
                        // a black surface before applying the configured completion action.
                        _output.ShowImageSurface();
                        _output.ContentSurface.SetFrame(null);
                        SetPassthroughHandoff(false);
                        DetachOfficeSession(release: true);
                        if (_userEndedShow || State == PlaybackChannelState.Paused)
                        {
                            IsCompleted = IsPaused = true;
                            SetState(PlaybackChannelState.Paused);
                        }
                    }
                    if (!_userEndedShow && State == PlaybackChannelState.Playing) HandleCompletion(_currentFile);
                }
                if (_presenter != null && show.Position.Slide != _lastPresenterSlide) _ = RefreshPresenterAsync();
            }
            RaiseDocumentChanged();
        });
    }

    /// <summary>Updates the presenter view's next slide, notes and position lines.</summary>
    private Task RefreshPresenterAsync() => WithDocumentUiContext(RefreshPresenterCoreAsync);

    private async Task RefreshPresenterCoreAsync()
    {
        if (_presenter is not { } presenter || _officeSession is not SlideShowSession show) return;
        int browseSlide = _presenterBrowseSlide;
        int slide = browseSlide > 0 ? browseSlide : Math.Max(1, show.Position.Slide);
        _lastPresenterSlide = show.Position.Slide;
        PresenterContentLoader.Result? loaded;
        try { loaded = await _presenterContent.LoadAsync(slide, browseSlide, show.GetSlideImageAsync, show.NotesAsync); }
        catch (Exception ex) { System.Diagnostics.Trace.TraceError("Presenter data failed: {0}", ex); return; }
        if (loaded is not { } result) return;
        if (_documentOutputDisposed || !_presenterContent.IsCurrent(result) || !ReferenceEquals(presenter, _presenter) || !ReferenceEquals(show, _officeSession)
            || (browseSlide == 0 && Math.Max(1, show.Position.Slide) != slide)) { result.DisposeImages(); return; }
        presenter.SetNext(result.Next);
        presenter.SetBrowseImage(result.Browse);
        var p = show.Position;
        string header = browseSlide > 0
            ? $"浏览第 {browseSlide} / {show.SlideCount} 张（大屏：第 {p.Slide} 张）"
            : $"第 {p.Slide} / {show.SlideCount} 张" + (p.Clicks > 0 ? $" · 动画 {p.Click}/{p.Clicks}" : "");
        string state = show.Status switch
        {
            OfficeSessionStatus.Editing => "编辑中",
            OfficeSessionStatus.Ended => "放映已结束",
            OfficeSessionStatus.Disconnected => "放映窗口已断开",
            _ => p.Screen switch
            {
                SlideShowScreen.Black => "黑屏",
                SlideShowScreen.White => "白屏",
                SlideShowScreen.Paused => "已暂停",
                _ => $"放映中（{show.SuiteName}）",
            },
        };
        presenter.SetInfo(header, state, result.Notes);
    }

    // ── Program sync (called by the Preview→Program coordinator and the control bar) ─────────────

    /// <summary>Moves this channel's PDF view (Program following Preview).</summary>
    public void ApplyPdfState(PdfViewportState state)
    {
        if (_pdfView == null) return;
        _pdfView.ApplyState(state);
    }

    public void SetDocumentLiveSync(bool live)
    {
        DocumentLiveSync = live;
        if (live) ReleaseDocumentFreeze();
        if (live) ShowLatestOfficeFrame(force: true);
        RaiseDocumentChanged();
    }

    /// <summary>"冻结大屏": hold the current picture.</summary>
    public void FreezeDocumentOutput()
    {
        if (DocumentFrozen || DocumentMode == DocumentPlaybackMode.PassthroughShow) return;
        DocumentFrozen = true;
        _documentAutoTimer?.Stop();
        RaiseDocumentChanged();
    }

    // Freeze and transport pause are independent. Reset the continuous scroll clock
    // here so that time spent frozen cannot cause a jump on the first resumed tick.
    private void ReleaseDocumentFreeze()
    {
        if (!DocumentFrozen) return;
        DocumentFrozen = false;
        _documentAutoLastTick = DateTime.UtcNow;
        if (!_documentAutoPaused) _documentAutoTimer?.Start();
    }

    /// <summary>"更新大屏" for a live document: take the editor's / show's newest picture now and follow
    /// live again when live sync is on.</summary>
    public void UpdateDocumentOutput()
    {
        ReleaseDocumentFreeze();
        ShowLatestOfficeFrame(force: true);
        RaiseDocumentChanged();
    }

    /// <summary>Program adopting a shared Office session that Preview already opened (Take).</summary>
    internal bool SharesSessionWith(PlaybackEngine other) => _officeSession != null && ReferenceEquals(_officeSession, other._officeSession);

    // ── Operator commands ────────────────────────────────────────────────────────────────────────

    /// <summary>Runs a document command, turning failures into a status notice instead of an exception.</summary>
    private Task<bool> RunDocumentCommandAsync(Func<Task> command, string what, Func<bool>? current = null) =>
        WithDocumentUiContext(() => RunDocumentCommandCoreAsync(command, what, current));

    private async Task<bool> RunDocumentCommandCoreAsync(Func<Task> command, string what, Func<bool>? current)
    {
        int version = _contentLoadVersion;
        var session = _officeSession;
        bool StillCurrent() => !_documentOutputDisposed && version == _contentLoadVersion
            && session == _officeSession && (current?.Invoke() ?? true);
        try
        {
            await command();
            if (!StillCurrent()) return false;
            _documentNotice = null;
            RaiseDocumentChanged();
            return true;
        }
        catch (Exception ex)
        {
            if (!StillCurrent()) return false;
            if (_currentFile != null) DocLog.LogFailure(what, _currentFile.SourcePath, _officeSession?.SuiteName, _officeSession?.Version, ex);
            _documentNotice = ex is OfficeOperationException office ? $"{OfficeOperationException.StageName(office.Stage)}失败：{office.Message}" : $"{what}失败：{ex.Message}";
            RaiseDocumentChanged();
            return false;
        }
    }

    public Task<bool> SaveDocumentAsync() => _officeSession is WriterSession writer
        ? RunDocumentCommandAsync(writer.SaveAsync, "保存") : Task.FromResult(false);

    public Task<bool> SaveDocumentAsAsync(string path) => _officeSession is WriterSession writer
        ? RunDocumentCommandAsync(() => writer.SaveAsAsync(path), "另存为") : Task.FromResult(false);

    public void OpenDocumentEditor()
    {
        if (_officeSession is WriterSession writer) writer.BringEditorToFront();
    }

    /// <summary>"适应页面" / "适应宽度" for a live Word document (the editor's zoom).</summary>
    public Task<bool> SetWriterPageFitAsync(bool wholePage) => _officeSession is WriterSession writer
        ? RunDocumentCommandAsync(() => writer.SetPageFitAsync(wholePage), wholePage ? "适应页面" : "适应宽度") : Task.FromResult(false);

    /// <summary>"原生 / 静态": replays the current presentation in the other mode at the same slide. Changes
    /// this item's setting in memory (saved with the activity / library like any other setting).</summary>
    public void SwitchPresentationMode(PresentationMode mode)
    {
        if (_currentFile is not { Kind: MediaKind.Document } file || DocumentFormats.Of(file.SourcePath) != DocumentFormat.Presentation) return;
        int slide = Math.Max(1, Document?.Page ?? 1);
        file.Document ??= new DocumentPlaybackSettings();
        file.Document.PresentationMode = mode;
        _pendingSlide = slide;
        _pendingPdfState = null;
        try { RetryCurrentFile(); }
        finally { _pendingSlide = null; }
    }

    /// <summary>"开始放映" after the show ended: restarts it at the slide it ended on.</summary>
    public Task<bool> RestartShowAsync() => _officeSession is SlideShowSession show
        ? RunDocumentCommandAsync(() => { _userEndedShow = false; return show.ReloadAsync(saveEdits: false); }, "开始放映")
        : Task.FromResult(false);

    /// <summary>"编辑": ends the show (Program keeps its last frame) and opens the editor.</summary>
    public Task<bool> EditPresentationAsync()
    {
        if (_officeSession is not SlideShowSession show) return Task.FromResult(false);
        _userEndedShow = true;
        return RunDocumentCommandAsync(show.EnterEditAsync, "编辑");
    }

    /// <summary>"重新载入放映" after editing; <paramref name="save"/> saves the edits first.</summary>
    public Task<bool> ReloadPresentationAsync(bool save, bool discard = false) => _officeSession is SlideShowSession show
        ? RunDocumentCommandAsync(() => { _userEndedShow = false; return show.ReloadAsync(save, discard); }, "重新载入放映")
        : Task.FromResult(false);

    public Task<bool> ReconnectDocumentAsync() => _officeSession is WriterSession writer
        ? RunDocumentCommandAsync(writer.ReconnectAsync, "重新连接")
        : _officeSession is SlideShowSession show ? RunDocumentCommandAsync(() => show.ReloadAsync(saveEdits: false), "重新连接") : Task.FromResult(false);

    // The preview is a static PDF, the audience surface a capture of PowerPoint.
    // Do not unfreeze on command dispatch: the old frame may still be the latest.
    internal Task<bool> PreparePreviewSlideAsync(SlideShowSession show, int page, Func<bool> current) =>
        RunDocumentCommandAsync(async () =>
        {
            if (!current()) return;
            if (show.Status != OfficeSessionStatus.Ready || !show.ShowRunning || page < 1 || page > show.SlideCount)
                throw new InvalidOperationException("放映未就绪或所选页已不可用。");
            bool seek = show.Position.Slide != page;
            if (seek)
            {
                await show.GoToSlideAsync(page);
                if (!current()) return;
            }

            // On a jump, ignore any picture already queued when Office confirms the
            // page. On a retry a static slide may already have a fresh capture.
            long? confirmedSequence = seek ? null : OfficeFrameSequence;
            long deadline = Environment.TickCount64 + (long)ShowHoldLimit.TotalMilliseconds;
            while (current())
            {
                if (show.Status != OfficeSessionStatus.Ready || !show.ShowRunning)
                    throw new InvalidOperationException("放映已中断。");
                if (show.Position.Slide == page)
                {
                    var frame = show.AcquireLatestFrame();
                    confirmedSequence ??= frame?.Sequence ?? -1;
                    bool fresh = frame != null && frame.Sequence != confirmedSequence;
                    frame?.Release();
                    if (fresh)
                    {
                        _showHold = _showHoldTransition = false;
                        return;
                    }
                }
                if (Environment.TickCount64 >= deadline)
                    throw new TimeoutException($"尚未收到第 {page} 页的新画面，请重试。");
                await Task.Delay(25);
            }
        }, "更新大屏", current);

    public Task<bool> SlideCommandAsync(Func<SlideShowSession, Task> command, string what, SlideMove move = SlideMove.None)
    {
        if (_officeSession is not SlideShowSession show) return Task.FromResult(false);
        bool wasBrowsing = _presenterBrowseSlide > 0;
        _presenterBrowseSlide = 0;
        if (wasBrowsing) _ = RefreshPresenterAsync();
        bool transition = Channel == PlaybackChannel.Program && _documentMode == DocumentPlaybackMode.NativeShow
            && _currentFile != null && SlideTransitionFor(_currentFile) is not null && WillChangePicture(show, move);
        if (transition) BeginShowTransitionHold(show, move);
        var task = RunDocumentCommandAsync(() => command(show), what);
        if (transition) _ = task.ContinueWith(_ => _output.Post(() => CompleteShowTransitionHold(show)), TaskScheduler.Default);
        return task;
    }

    // ── Unified page transitions ─────────────────────────────────────────────────────────────────
    // Static slides: the PDF view's PageTurning freezes the old page on the surface (above).
    // Native show (Program): a command that will change the slide holds the output on the current
    // frame; once the show reports the new slide and a fresh frame was captured, the surface freezes
    // the old picture and reveals the new one with the transition. The deck's own transitions were
    // removed when the show started (SlideShowSession.TransitionPolicy).

    private static readonly TimeSpan ShowHoldLimit = TimeSpan.FromMilliseconds(1500);
    private bool _showHold;
    private int _showHoldFromSlide;
    private SlideMove _showHoldMove;
    private long _showHoldReleaseAfter = -1;   // release on the first frame newer than this
    private bool _showHoldTransition;
    private DateTime _showHoldDeadline;

    /// <summary>The unified page transition for <paramref name="file"/>, or null when its own (or none) applies.</summary>
    private SlideTransitionSpec? SlideTransitionFor(MediaFile file)
    {
        var settings = _settingsStore.Current;
        if (!settings.UnifySlideTransitions || DocumentPlaybackSettings.EffectiveKeepOriginalTransitions(file, settings)) return null;
        return SlideTransitionSpec.From(settings);
    }

    private bool WillChangePicture(SlideShowSession show, SlideMove move)
    {
        var p = show.Position;
        return move switch
        {
            SlideMove.NextStep => p.Click >= p.Clicks && p.Slide < show.SlideCount,
            SlideMove.PreviousStep => p.Click <= 0 && p.Slide > 1,
            SlideMove.NextSlide => p.Slide < show.SlideCount,
            SlideMove.PreviousSlide => p.Slide > 1,
            SlideMove.Jump => true,
            SlideMove.Screen => _settingsStore.Current.TransitionOnBlackScreen,
            _ => false,
        };
    }

    private void BeginShowTransitionHold(SlideShowSession show, SlideMove move)
    {
        _showHold = true;
        _showHoldMove = move;
        _showHoldFromSlide = show.Position.Slide;
        _showHoldReleaseAfter = -1;
        _showHoldTransition = false;
        _showHoldDeadline = DateTime.UtcNow + ShowHoldLimit;
        // Never stay frozen: re-check once the limit has passed even if no frame arrives.
        _ = Task.Delay(ShowHoldLimit + TimeSpan.FromMilliseconds(50)).ContinueWith(_ => _output.Post(() => ShowLatestOfficeFrame(force: false)), TaskScheduler.Default);
    }

    /// <summary>The command finished (position refreshed): transition if the picture really changes.</summary>
    private void CompleteShowTransitionHold(SlideShowSession show)
    {
        if (!_showHold || !ReferenceEquals(show, _officeSession)) return;
        int slide = show.Position.Slide;
        _showHoldTransition = _showHoldMove == SlideMove.Screen
            || slide != _showHoldFromSlide && !show.SlidesWithOwnTransition.Contains(slide);
        var latest = show.AcquireLatestFrame();
        // Two frames after the command: the first may still have been captured before the change.
        _showHoldReleaseAfter = (latest?.Sequence ?? 0) + 1;
        latest?.Release();
        if (!_showHoldTransition) _showHold = false;
        ShowLatestOfficeFrame(force: false);
    }

    /// <summary>False while the output must keep its current frame (a transition waits for the new slide).</summary>
    private bool PassShowTransitionHold(OfficeSession session, SharedFrame frame)
    {
        if (!_showHold) return true;
        bool expired = DateTime.UtcNow >= _showHoldDeadline;
        if (!expired && (_showHoldReleaseAfter < 0 || frame.Sequence <= _showHoldReleaseAfter)) return false;
        _showHold = false;
        if (_showHoldTransition && _currentFile != null && SlideTransitionFor(_currentFile) is { } spec && _officeFrame != null)
            _output.ContentSurface.BeginTransition(spec);
        _showHoldTransition = false;
        return true;
    }

    /// <summary>"结束放映": ends the show; Program holds its last frame (no auto-advance).</summary>
    public Task<bool> EndShowAsync()
    {
        _userEndedShow = true;
        return SlideCommandAsync(s => s.EndShowAsync(), "结束放映");
    }

    /// <summary>Preview browsing slides without moving the live show (frozen / not live).</summary>
    public void BrowseSlide(int slide)
    {
        if (_officeSession is not SlideShowSession show) return;
        _presenterBrowseSlide = Math.Clamp(slide, 1, show.SlideCount);
        _ = RefreshPresenterAsync();
        RaiseDocumentChanged();
    }

    public int BrowsedSlide => _presenterBrowseSlide > 0 ? _presenterBrowseSlide : (_officeSession as SlideShowSession)?.Position.Slide ?? 0;

    // ── Automatic progress ───────────────────────────────────────────────────────────────────────

    /// <summary>Automatic progress for a document: continuous PDF scrolls smoothly at one page per
    /// <see cref="DocumentPlaybackSettings.SecondsPerPage"/>; single pages / static slides / the native show
    /// advance one step per interval. Reaching the end runs the completion action.</summary>
    private void ArmDocumentAutoTimer(MediaFile file, DocumentPlaybackSettings settings)
    {
        StopDocumentAutoTimer();
        double seconds = settings.SecondsPerPage ?? 0;
        if (!double.IsFinite(seconds) || seconds <= 0) return;
        bool smooth = _pdfView?.State.DisplayMode == PdfDisplayMode.Continuous && _documentMode is DocumentPlaybackMode.Pdf or DocumentPlaybackMode.ReadOnlyPages;
        var timer = new System.Windows.Forms.Timer { Interval = smooth ? 40 : (int)Math.Clamp(seconds * 1000, 200, int.MaxValue) };
        double displayedSeconds = 0;
        _documentAutoLastTick = DateTime.UtcNow;
        timer.Tick += (_, _) =>
        {
            if (!ReferenceEquals(timer, _documentAutoTimer) || !ReferenceEquals(file, _currentFile) || _documentAutoPaused || DocumentFrozen) return;
            if (smooth && _pdfView is { } view)
            {
                var now = DateTime.UtcNow;
                double elapsed = (now - _documentAutoLastTick).TotalSeconds;
                _documentAutoLastTick = now;
                elapsed = Math.Max(0, elapsed);
                displayedSeconds += elapsed;
                if (view.AtEnd)
                {
                    // Even a fully visible one-page document deserves its interval.
                    if (displayedSeconds >= seconds) FinishDocument(file, settings);
                    return;
                }
                view.ScrollByPages(elapsed / seconds);
                return;
            }
            if (_pdfView is { } pages)
            {
                bool loop = settings.Loop && _documentMode == DocumentPlaybackMode.StaticSlides;
                if (!pages.AdvanceAutomaticPage(settings.StartPage, loop)) FinishDocument(file, settings);
                return;
            }
            if (_officeSession is SlideShowSession show && show.Status == OfficeSessionStatus.Ready) _ = show.NextStepAsync();
        };
        _documentAutoTimer = timer;
        _documentAutoPaused = IsPaused;
        if (!DocumentFrozen && !_documentAutoPaused) timer.Start();
    }

    private void FinishDocument(MediaFile file, DocumentPlaybackSettings settings)
    {
        StopDocumentAutoTimer();
        HandleCompletion(file);
    }

    private void CheckPdfEndPage(MediaFile file, DocumentPlaybackSettings settings)
    {
        if (settings.EndPage is not { } end || _pdfView is not { } view || _documentAutoTimer == null) return;
        if (view.State.PageIndex >= end) FinishDocument(file, settings); // moved past the last page of the range
    }

    private void StopDocumentAutoTimer()
    {
        _documentAutoTimer?.Stop();
        _documentAutoTimer?.Dispose();
        _documentAutoTimer = null;
        _documentAutoPaused = false;
    }

    private bool PauseDocumentAuto()
    {
        if (_documentAutoTimer == null) return false;
        _documentAutoPaused = true;
        _documentAutoTimer.Stop();
        return true;
    }

    private bool ResumeDocumentAuto()
    {
        if (_documentAutoTimer == null) return false;
        _documentAutoPaused = false;
        _documentAutoLastTick = DateTime.UtcNow;
        if (!DocumentFrozen) _documentAutoTimer.Start();
        return true;
    }

    // ── Navigation used by 上一项/下一项 ─────────────────────────────────────────────────────────

    /// <summary>Page / animation step inside the current document; false when there is nothing further
    /// (the caller then moves along the playlist).</summary>
    private bool TryStepDocument(int direction)
    {
        if (_currentFile?.Kind != MediaKind.Document) return false;
        // A direct show is paged only in the presenter view: the Terminal never remote-controls
        // its slides. Stepping to the next/previous item ends the show instead (TryAdvance).
        if (_documentMode == DocumentPlaybackMode.PassthroughShow) return false;
        if (_pdfView is { } view) return direction > 0 ? view.NextPage() : view.PreviousPage();
        if (_officeSession is SlideShowSession show && show.Status == OfficeSessionStatus.Ready)
        {
            var p = show.Position;
            if (direction > 0 && p.Slide >= show.SlideCount && p.Click >= p.Clicks) return false;
            if (direction < 0 && p.Slide <= 1 && p.Click <= 0) return false;
            _ = SlideCommandAsync(s => direction > 0 ? s.NextStepAsync() : s.PreviousStepAsync(), direction > 0 ? "下一步" : "上一步",
            direction > 0 ? SlideMove.NextStep : SlideMove.PreviousStep);
            return true;
        }
        return false;
    }

    // ── Release ──────────────────────────────────────────────────────────────────────────────────

    /// <summary>Moves the current document's resources aside: they keep drawing until the next picture is
    /// on screen (<see cref="CompleteDocumentRetirement"/>), which avoids a black gap between documents.</summary>
    private void RetireDocument()
    {
        // The handoff ends with the document: the host shows the output window again (the old
        // picture stays painted until the next play completes retirement), and a new passthrough
        // play hides it again once its show is ready.
        SetPassthroughHandoff(false);
        _presenterContent.Invalidate();
        StopDocumentAutoTimer();
        var view = _pdfView;
        var frame = _officeFrame;
        var presenter = _presenter;
        _pdfView = null;
        _officeFrame = null;
        _presenter = null;
        DetachOfficeSession(release: true);
        if (view == null && frame == null && presenter == null) return;
        _retiring.Add(() =>
        {
            var surface = _output.ContentSurface;
            if (!surface.IsDisposed)
            {
                if (view != null && ReferenceEquals(surface.Painter, view)) surface.SetFrame(null);
                if (presenter != null && ReferenceEquals(surface.Painter, presenter)) surface.SetFrame(null);
                if (frame != null && ReferenceEquals(surface.CurrentFrame, frame.Bitmap)) surface.SetFrame(null);
            }
            view?.Dispose();
            presenter?.Dispose();
            frame?.Release();
        });
    }

    private void CompleteDocumentRetirement()
    {
        var pending = _retiring.ToArray();
        _retiring.Clear();
        foreach (var release in pending)
        {
            try { release(); } catch (Exception) { }
        }
    }

    /// <summary>Stop / device cast / output off / dispose: release the document now.</summary>
    private void ReleaseDocumentNow()
    {
        RetireDocument();
        CompleteDocumentRetirement();
        _documentMode = DocumentPlaybackMode.None;
        _documentNotice = null;
        DocumentFrozen = false;
    }
}
