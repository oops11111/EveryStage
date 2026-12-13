using EveryStage.Terminal.Data;
using EveryStage.Terminal.Documents;

namespace EveryStage.Terminal.Playback;

/// <summary>
/// Keeps the Program channel's document in step with the Preview channel when both show the same document:
/// <list type="bullet">
/// <item>PDF / static slides: Preview's view position (page, offset inside the page, zoom, mode) is copied to
///   Program as the operator moves — when Program is live-synced and not frozen — or on "更新大屏".</item>
/// <item>Native slide show: Preview browses a static copy. Only an explicit selection may seek the
/// Office show when the operator updates a held picture.</item>
/// <item>Word: both channels already show one shared editor capture; Program
///   either follows it live or holds its frame until "更新大屏" (see <see cref="PlaybackEngine.UpdateDocumentOutput"/>).</item>
/// </list>
/// "同一文档" is the same source path. The control bar targets <see cref="Target"/>: the Preview document when
/// Preview shows one, otherwise the Program document (so the operator can still drive what is on air).
/// </summary>
public sealed class DocumentProgramSync
{
    // Not readonly: the two monitor windows are the same, and the "Preview" channel is whichever
    // window the operator is driving — the document bar follows it (see SetPreview).
    private PlaybackEngine _preview;
    private readonly Func<PlaybackEngine?> _program;

    private sealed record SlideSelection(PdfDocumentView View, SlideShowSession Show, int Page);
    private SlideSelection? _selection;
    private int _request;
    private bool _updating;

    private void SelectSlide(SlideSelection? selection)
    {
        _selection = selection;
        _request++;
        _updating = false;
    }

    public DocumentProgramSync(PlaybackEngine preview, Func<PlaybackEngine?> program)
    {
        _preview = preview;
        _program = program;
        _preview.PdfViewMovedByUser += OnPreviewMoved;
    }

    public PlaybackEngine Preview => _preview;

    /// <summary>Re-points the "Preview" channel at another window's engine. Moves the
    /// <see cref="PlaybackEngine.PdfViewMovedByUser"/> subscription so page turns keep syncing
    /// from the new engine; everything else reads <see cref="Preview"/>, so it follows.</summary>
    public void SetPreview(PlaybackEngine preview)
    {
        if (ReferenceEquals(_preview, preview)) return;
        SelectSlide(null);
        _preview.PdfViewMovedByUser -= OnPreviewMoved;
        _preview = preview;
        _preview.PdfViewMovedByUser += OnPreviewMoved;
    }

    public PlaybackEngine? Program => _program();

    /// <summary>The engine the document control bar acts on: Program while it runs the native slide show of
    /// the previewed presentation (the show exists only there), else the Preview document when Preview
    /// shows one, otherwise the Program document (so the operator can still drive what is on air).</summary>
    public PlaybackEngine? Target => ProgramRunsShowOfPreview ? Program
        : _preview.Document != null ? _preview : Program?.Document != null ? Program : null;

    /// <summary>Program runs the native show of the presentation Preview browses as static slides.</summary>
    public bool ProgramRunsShowOfPreview => ProgramShowsSameDocument && Program?.DocumentMode == DocumentPlaybackMode.NativeShow;

    /// <summary>Presenter follow: while Program runs the show of the previewed presentation, Preview's
    /// static slide follows the show's slide, so the operator screen shows where the big screen is.
    /// Called on the UI refresh tick.</summary>
    public void FollowProgramShow()
    {
        if (!ProgramRunsShowOfPreview || Program?.OfficeSession is not SlideShowSession show || _preview.PdfView is not { } view)
        {
            if (_selection != null) SelectSlide(null);
            return;
        }
        if (_selection is { } pending && (pending.Show != show || pending.View != view)) SelectSlide(null);
        if (Frozen || !LiveSync || _selection != null) return;
        int slide = show.Position.Slide;
        if (slide >= 1 && slide <= view.PageCount && view.CurrentPage != slide) view.GoToPage(slide, user: false);
    }

    /// <summary>Program is on air with the same document as Preview.</summary>
    public bool ProgramShowsSameDocument =>
        Program is { Document: { } programDoc } program
        && program.State is PlaybackChannelState.Playing or PlaybackChannelState.Paused
        && _preview.Document is { } previewDoc
        && string.Equals(programDoc.File.SourcePath, previewDoc.File.SourcePath, StringComparison.OrdinalIgnoreCase);

    /// <summary>Program follows (true) or waits for "更新大屏" (false).</summary>
    public bool LiveSync => Program?.DocumentLiveSync ?? true;

    // A passthrough show paints the external screen itself. Holding or updating
    // the captured frame in Terminal cannot change what the audience sees.
    public bool CanControlOutput => ProgramShowsSameDocument
        && Program?.DocumentMode != DocumentPlaybackMode.PassthroughShow;
    public bool Frozen => Program?.DocumentFrozen ?? false;

    private void OnPreviewMoved(PdfViewportState state)
    {
        if (!ProgramShowsSameDocument || Program is not { } program) return;
        if (ProgramRunsShowOfPreview)
        {
            if (_preview.PdfView is not { } view || program.OfficeSession is not SlideShowSession show) return;
            var selection = new SlideSelection(view, show, state.PageIndex + 1);
            SelectSlide(selection);
            if (program.DocumentLiveSync && !program.DocumentFrozen)
                _ = MoveLiveAsync(program, selection);
            return;
        }
        if (program.DocumentLiveSync && !program.DocumentFrozen) program.ApplyPdfState(state);
    }

    private async Task MoveLiveAsync(PlaybackEngine program, SlideSelection selection)
    {
        try
        {
            if (selection.Page <= selection.Show.SlideCount)
                await program.SlideCommandAsync(s => s.GoToSlideAsync(selection.Page), "跳转", SlideMove.Jump);
        }
        finally
        {
            if (ReferenceEquals(_selection, selection)) SelectSlide(null);
        }
    }

    // A held preview can differ from the show because the operator browsed it, or
    // simply because Office moved on. Only the former should seek the native show.
    private bool ApplySelection(PlaybackEngine program, bool enableLive)
    {
        if (_selection is not { } selection) return false;
        if (!ProgramRunsShowOfPreview || program.OfficeSession != selection.Show
            || _preview.PdfView != selection.View || selection.View.CurrentPage != selection.Page)
        {
            SelectSlide(null);
            return false;
        }
        if (_updating) return true;
        _updating = true;
        int request = ++_request;
        bool Current() => _request == request && ReferenceEquals(Program, program)
            && ProgramRunsShowOfPreview && program.OfficeSession == selection.Show
            && _preview.PdfView == selection.View && selection.View.CurrentPage == selection.Page;
        _ = ApplyAsync();
        return true;

        async Task ApplyAsync()
        {
            try
            {
                bool ready = await program.PreparePreviewSlideAsync(selection.Show, selection.Page, Current);
                if (!ready || !Current() || selection.Show.Position.Slide != selection.Page
                    || selection.Show.Status != OfficeSessionStatus.Ready) return;
                SelectSlide(null);
                if (enableLive) program.SetDocumentLiveSync(true);
                else program.UpdateDocumentOutput();
            }
            finally { if (request == _request) _updating = false; }
        }
    }

    public void SetLiveSync(bool live)
    {
        if (Program is not { } program || program.DocumentMode == DocumentPlaybackMode.PassthroughShow) return;
        if (live && ApplySelection(program, enableLive: true)) return;
        if (!live) { _request++; _updating = false; }
        program.SetDocumentLiveSync(live);
        if (live && ProgramShowsSameDocument && _preview.PdfView is { } view) program.ApplyPdfState(view.State);
    }

    public void ToggleFreeze()
    {
        if (Program is not { } program || program.DocumentMode == DocumentPlaybackMode.PassthroughShow) return;
        if (program.DocumentFrozen) UpdateProgram();
        else
        {
            _request++;
            _updating = false;
            program.FreezeDocumentOutput();
        }
    }

    /// <summary>"更新大屏": Program takes Preview's position (PDF) or the newest editor / show picture.</summary>
    public void UpdateProgram()
    {
        if (Program is not { } program || program.DocumentMode == DocumentPlaybackMode.PassthroughShow) return;
        if (ApplySelection(program, enableLive: false)) return;
        if (ProgramShowsSameDocument && _preview.PdfView is { } view) program.ApplyPdfState(view.State);
        program.UpdateDocumentOutput();
    }
}
