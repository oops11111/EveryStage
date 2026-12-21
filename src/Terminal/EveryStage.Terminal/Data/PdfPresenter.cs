namespace EveryStage.Terminal.Data;

/// <summary>
/// Pure page arithmetic for the in-app PDF 演讲者视图 (also used for Word 只读预览， which renders
/// through the same page view). Kept in Data so CoreSelfTests can pin it without WinForms.
/// </summary>
public static class PdfPresenter
{
    /// <summary>The presenter entry is live only while a PDF-pages document is actually on air
    /// (Program playing/paused in Pdf or ReadOnlyPages mode — the dock maps the mode to
    /// <paramref name="pdfPagesOnAir"/>).</summary>
    public static bool Available(bool programOnAir, bool pdfPagesOnAir) => programOnAir && pdfPagesOnAir;

    /// <summary>1-based page clamped into the document (an empty document still reports page 1).</summary>
    public static int ClampPage(int page, int pageCount) =>
        Math.Clamp(page, 1, Math.Max(1, pageCount));

    /// <summary>The 1-based next page, or null on the last page (the window shows 已是最后一页）.</summary>
    public static int? NextPage(int page, int pageCount) =>
        page >= 1 && page < pageCount ? page + 1 : null;
}
