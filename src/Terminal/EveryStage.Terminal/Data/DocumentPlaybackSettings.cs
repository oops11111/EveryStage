using EveryStage.Terminal.Documents;

namespace EveryStage.Terminal.Data;

/// <summary>Which application opens a Word document.</summary>
public enum OfficeOpenMode
{
    /// <summary>WPS if installed, otherwise Microsoft Word.</summary>
    Auto,
    Wps,
    MicrosoftOffice,
    /// <summary>No editor: a converted, read-only page view (works where the editor is unavailable).</summary>
    ReadOnlyPreview,
}

/// <summary>How a presentation plays.</summary>
public enum PresentationMode
{
    Auto = 0,
    // Persisted by older releases. Keep the name and number for JSON compatibility only.
    Native = 1,
    Static = 2,
    Passthrough = 3,
}

/// <summary>
/// Per-item document playback settings (activities and the file library). Null on a <see cref="MediaFile"/>
/// means defaults. Page and slide numbers are 1-based as operators see them. The completion action is the
/// file's own <see cref="MediaFile.OnCompletion"/>.
/// </summary>
public sealed class DocumentPlaybackSettings
{
    // ── PDF ──
    public PdfDisplayMode ReadingMode { get; set; } = PdfDisplayMode.Continuous;
    /// <summary>First page (PDF) or first slide (presentation).</summary>
    public int StartPage { get; set; } = 1;
    /// <summary>Position inside the start page, 0..1 (PDF).</summary>
    public double StartOffset { get; set; }
    /// <summary>Last page/slide to play before the completion action (null = the end of the document).</summary>
    public int? EndPage { get; set; }
    public PdfZoomMode ZoomMode { get; set; } = PdfZoomMode.FitWidth;
    public double CustomZoom { get; set; } = 1.0;
    /// <summary>Program follows Preview immediately (true) or only when "更新大屏" is pressed (false).</summary>
    public bool LiveSync { get; set; } = true;
    /// <summary>Automatic progress: seconds per page (PDF: continuous scroll speed or page interval;
    /// presentation: seconds per slide). Null = manual.</summary>
    public double? SecondsPerPage { get; set; }

    // ── Word ──
    public OfficeOpenMode OpenMode { get; set; } = OfficeOpenMode.Auto;
    public bool AllowEdit { get; set; } = true;
    /// <summary>Initial vertical scroll position, 0..100 (%).</summary>
    public double InitialScrollPercent { get; set; }

    // ── Presentation ──
    private PresentationMode _presentationMode;
    public PresentationMode PresentationMode
    {
        get => _presentationMode;
        set => _presentationMode = value == PresentationMode.Native ? PresentationMode.Passthrough : value;
    }
    public bool Loop { get; set; }

    /// <summary>Presentation: keep this deck's own page transitions even when 设置 unifies them.</summary>
    public bool KeepOriginalTransitions { get; set; }

    /// <summary>The effective keep-original-transitions value for <paramref name="file"/>: its
    /// saved value when it has saved settings, otherwise <paramref name="app"/>'s default for
    /// files with none. Reading the property directly on a fresh
    /// <see cref="DocumentPlaybackSettings"/> would ignore the default.</summary>
    public static bool EffectiveKeepOriginalTransitions(MediaFile? file, AppSettings app) =>
        file?.Document?.KeepOriginalTransitions ?? app.KeepOriginalTransitionsByDefault;

    // Resolve Auto before announcing the switch to the transition curtain. The same
    // decision must drive the actual playback, including the master switch and suite gate.
    public static PresentationMode EffectivePresentationMode(PresentationMode mode, AppSettings app,
        bool suiteAvailable, bool needsShow = false) =>
        app.PassthroughEnabled && suiteAvailable &&
        (mode is PresentationMode.Passthrough or PresentationMode.Native || mode == PresentationMode.Auto && needsShow)
            ? PresentationMode.Passthrough
            : PresentationMode.Static;

    public DocumentPlaybackSettings Clone() => (DocumentPlaybackSettings)MemberwiseClone();

    public PdfViewportState InitialPdfState() => new(
        Math.Max(0, StartPage - 1), Math.Clamp(StartOffset, 0, 0.999), ReadingMode, ZoomMode, CustomZoom);
}
