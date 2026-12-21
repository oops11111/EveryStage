using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace EveryStage.Terminal.ContentEngine;

/// <summary>
/// Draws whichever image/document renderer's <see cref="IContentRenderer.CurrentFrame"/> is
/// active, letterboxed (contain-fit, black bars) to fill the extended display without distorting
/// the source aspect ratio — the expected look for LED/projector output per PLANNING.md's overall
/// framing of the Terminal as a dedicated display surface.
///
/// Owns none of the renderers or their bitmaps; callers (the future file-switching logic in
/// Program.cs / a Phase-4 UI) are responsible for renderer lifetime and calling
/// <see cref="SetFrame"/> after each page turn or file change.
/// </summary>
public sealed class ContentSurface : Control
{
    private Bitmap? _frame;
    private bool _liveFrames;
    private IContentPainter? _painter;
    private EveryStage.Rendering.VideoScaleMode _scaleMode = EveryStage.Rendering.VideoScaleMode.Fit;
    private int _scalePercent = 100;
    private static Cursor? s_hiddenCursor;

    /// <summary>How the frame maps onto this surface. Fit (default, the extended display) shows the whole
    /// frame; FitWidth (the Preview monitor) always fills the width and crops top/bottom as needed.</summary>
    public EveryStage.Rendering.VideoScaleMode ScaleMode
    {
        get => _scaleMode;
        set { _scaleMode = value; _transitionToDirty = true; Invalidate(); }
    }

    /// <summary>Picture size percent (50–100) on top of <see cref="ScaleMode"/>: the mapped
    /// picture shrinks toward the centre, black around it — the still-image twin of the video
    /// presenter's ScalePercent. The Preview monitor never sets it (stays 100).</summary>
    public int ScalePercent
    {
        get => _scalePercent;
        set
        {
            int clamped = Math.Clamp(value, 50, 100);
            if (clamped == _scalePercent) return;
            _scalePercent = clamped;
            ReleaseScaled(); // the cached still was scaled for the old destination size
            _transitionToDirty = true;
            Invalidate();
        }
    }

    /// <summary>The painter currently drawing this surface (null when a plain frame is shown).</summary>
    public IContentPainter? Painter => _painter;

    /// <summary>The plain frame currently shown (null while a painter draws the surface).</summary>
    public Bitmap? CurrentFrame => _frame;

    /// <summary>Program output: no mouse pointer over the extended display.</summary>
    public bool HideCursor
    {
        get => Cursor == s_hiddenCursor;
        set => Cursor = value ? (s_hiddenCursor ??= CreateHiddenCursor()) : Cursors.Default;
    }

    public ContentSurface()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer
            | ControlStyles.Selectable, true);
        BackColor = Color.Black;
        Dock = DockStyle.Fill;
        TabStop = false;
        // Content painters (the PDF view) and frame producers signal "new content" by invalidating
        // this surface — there is no other channel (IContentPainter has no changed event). The
        // transition timer invalidates too, but only to advance the blend; InvalidateTransitionTick
        // flags its own calls so they don't count as content changes (see PaintTransitionFrame).
        Invalidated += (_, _) => { if (!_transitionTickInvalidating) _transitionToDirty = true; };
    }

    /// <summary>Shows one bitmap (not owned). Replaces any painter. <paramref name="live"/> marks frames
    /// that change many times a second (window capture), which are scaled with a cheaper filter.</summary>
    public void SetFrame(Bitmap? frame, bool live = false)
    {
        SwapPainter(null);
        if (!ReferenceEquals(frame, _frame)) ReleaseScaled();
        _frame = frame;
        _liveFrames = live;
        _transitionToDirty = true;
        Invalidate();
    }

    /// <summary>Hands the whole surface to <paramref name="painter"/> (null clears it).</summary>
    public void SetPainter(IContentPainter? painter)
    {
        _frame = null;
        ReleaseScaled();
        SwapPainter(painter);
        _transitionToDirty = true;
        Invalidate();
    }

    private void SwapPainter(IContentPainter? painter)
    {
        if (ReferenceEquals(painter, _painter)) return;
        var previous = _painter;
        _painter = painter;
        previous?.Detach();
        painter?.Attach(this);
    }

    protected override void OnMouseWheel(MouseEventArgs e) { base.OnMouseWheel(e); _painter?.OnMouseWheel(e); }
    protected override void OnMouseMove(MouseEventArgs e) { base.OnMouseMove(e); _painter?.OnMouseMove(e); }
    protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); _painter?.OnMouseUp(e); }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (_painter == null) return;
        if (!Focused && !HideCursor) Focus(); // keyboard scrolling (PageUp/PageDown/Home/End) follows a click
        _painter.OnMouseDown(e);
    }

    protected override bool IsInputKey(Keys keyData) =>
        _painter != null && (keyData & Keys.KeyCode) is Keys.Up or Keys.Down or Keys.PageUp or Keys.PageDown or Keys.Home or Keys.End
        || base.IsInputKey(keyData);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (_painter?.OnKeyDown(e.KeyData) == true) e.Handled = true;
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        _painter?.OnResize();
        Invalidate();
    }

    private static Cursor CreateHiddenCursor()
    {
        using var blank = new Bitmap(16, 16, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        return new Cursor(blank.GetHicon());
    }

    // ── Page transitions ─────────────────────────────────────────────────────────────────────────
    // BeginTransition freezes what the surface shows now; until the transition ends every paint
    // renders the live content offscreen and draws the step between the two (SlideTransitions).

    private Bitmap? _transitionFrom;
    private Bitmap? _transitionTo;
    // The "to" picture only needs re-rendering when the underlying content actually changed
    // (audit P-11): for a still image / PDF / PPT page it is identical for the transition's whole
    // life, yet the old code re-painted it in full on every 15 ms frame — a full-screen GDI render
    // per frame at 4K. Live frames (_liveFrames) still re-render every frame, as before.
    private bool _transitionToDirty = true;
    private bool _transitionTickInvalidating;
    private SlideTransitionSpec _transition;
    private readonly System.Diagnostics.Stopwatch _transitionClock = new();
    private System.Windows.Forms.Timer? _transitionTimer;

    /// <summary>True while a page transition is being drawn.</summary>
    public bool InTransition => _transitionFrom != null;

    /// <summary>Freezes the current picture; the content changed after this call is revealed with
    /// <paramref name="spec"/>. Starting again mid-transition continues from what is on screen.
    /// A spec of 0 ms or less (DEV-05 直切) is a real cut: any in-flight transition is
    /// ended and the new content shows at once — no still is captured, no timer runs, and
    /// the surface is not left showing a stale frozen frame.</summary>
    public void BeginTransition(SlideTransitionSpec spec)
    {
        if (Width < 2 || Height < 2 || IsDisposed) return;
        if (spec.Milliseconds <= 0)
        {
            EndTransition();
            Invalidate();
            return;
        }
        var still = new Bitmap(Width, Height);
        using (var g = Graphics.FromImage(still))
        {
            if (_transitionFrom != null) PaintTransitionFrame(g);
            else PaintContent(g);
        }
        _transitionFrom?.Dispose();
        _transitionFrom = still;
        _transition = spec;
        _transitionClock.Restart();
        _transitionTimer ??= CreateTransitionTimer();
        _transitionTimer.Start();
        Invalidate();
    }

    private System.Windows.Forms.Timer CreateTransitionTimer()
    {
        var timer = new System.Windows.Forms.Timer { Interval = 15 };
        // Ends on time even when nothing paints (window minimized, covered or off-screen).
        timer.Tick += (_, _) =>
        {
            if (TransitionProgress >= 1f) EndTransition();
            // Flagged so the constructor's Invalidated hook doesn't mistake a pure blend-advance
            // tick for a content change.
            _transitionTickInvalidating = true;
            try { Invalidate(); }
            finally { _transitionTickInvalidating = false; }
        };
        return timer;
    }

    private void EndTransition()
    {
        _transitionTimer?.Stop();
        _transitionFrom?.Dispose();
        _transitionFrom = null;
        _transitionTo?.Dispose();
        _transitionTo = null;
        _transitionToDirty = true;
    }

    private float TransitionProgress => (float)(_transitionClock.Elapsed.TotalMilliseconds / Math.Max(1, _transition.Milliseconds));

    private void PaintTransitionFrame(Graphics g)
    {
        if (_transitionTo == null || _transitionTo.Size != ClientSize)
        {
            _transitionTo?.Dispose();
            _transitionTo = new Bitmap(Math.Max(1, Width), Math.Max(1, Height));
            _transitionToDirty = true;
        }
        if (_transitionToDirty || _liveFrames)
        {
            using (var live = Graphics.FromImage(_transitionTo)) PaintContent(live);
            _transitionToDirty = false;
        }
        SlideTransitions.Draw(g, ClientRectangle, _transitionFrom!, _transitionTo,
            SlideTransitions.Ease(TransitionProgress), _transition.Effect, _transition.Direction);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        if (_transitionFrom != null)
        {
            if (TransitionProgress < 1f && _transitionFrom.Size == ClientSize)
            {
                PaintTransitionFrame(e.Graphics);
                return;
            }
            EndTransition();
        }
        PaintContent(e.Graphics);
    }

    private void PaintContent(Graphics graphics)
    {
        if (_painter != null)
        {
            _painter.Paint(graphics, ClientRectangle);
            return;
        }
        graphics.Clear(Color.Black);
        if (_frame == null) return;
        graphics.InterpolationMode = _liveFrames ? InterpolationMode.HighQualityBilinear : InterpolationMode.HighQualityBicubic;

        float percent = _scalePercent / 100f;
        float scale = _scaleMode switch
        {
            EveryStage.Rendering.VideoScaleMode.FitWidth => (float)Width / _frame.Width,
            EveryStage.Rendering.VideoScaleMode.Fill => Math.Max((float)Width / _frame.Width, (float)Height / _frame.Height),
            EveryStage.Rendering.VideoScaleMode.Stretch => 0f, // handled below
            _ => Math.Min((float)Width / _frame.Width, (float)Height / _frame.Height),
        } * percent;
        if (_scaleMode == EveryStage.Rendering.VideoScaleMode.Stretch)
        {
            int stretchWidth = Math.Max(1, (int)(Width * percent));
            int stretchHeight = Math.Max(1, (int)(Height * percent));
            DrawNoEdgeBleed(graphics, new Rectangle(
                (Width - stretchWidth) / 2, (Height - stretchHeight) / 2, stretchWidth, stretchHeight));
            return;
        }
        int drawWidth = (int)(_frame.Width * scale);
        int drawHeight = (int)(_frame.Height * scale);
        int x = (Width - drawWidth) / 2;
        int y = (Height - drawHeight) / 2;
        if (Math.Abs(scale - 1f) < 0.004f)
        {
            // 1:1 (a slide show captured at the output's own resolution): no filtering at all.
            graphics.InterpolationMode = InterpolationMode.NearestNeighbor;
            graphics.DrawImage(_frame, new Rectangle(x, y, _frame.Width, _frame.Height), 0, 0, _frame.Width, _frame.Height, GraphicsUnit.Pixel);
            return;
        }

        DrawNoEdgeBleed(graphics, new Rectangle(x, y, drawWidth, drawHeight));
    }

    /// <summary>Scaled draw without the dark 1px seam GDI+'s bicubic filter otherwise blends into every
    /// edge (it samples past the bitmap and mixes in transparent black); mirroring the edge pixels
    /// (TileFlipXY) keeps the border the image's own colour — most visible when the Preview enlarges.
    ///
    /// A still frame is scaled once and the result reused: high-quality bicubic from a 48 MP photo took
    /// ~0.5 s per repaint on the UI thread, on every invalidation of every surface showing it (audit
    /// C-29). Live frames (window capture) change every time and are drawn directly.</summary>
    private void DrawNoEdgeBleed(Graphics g, Rectangle destination)
    {
        bool cacheable = !_liveFrames && destination.Width > 0 && destination.Height > 0
            && (long)destination.Width * destination.Height <= 4L * Math.Max(1, Width) * Math.Max(1, Height);
        if (cacheable)
        {
            if (_scaled == null || !ReferenceEquals(_scaledSource, _frame) || _scaled.Size != destination.Size)
            {
                ReleaseScaled();
                var scaled = new Bitmap(destination.Width, destination.Height);
                using (var sg = Graphics.FromImage(scaled))
                {
                    sg.InterpolationMode = g.InterpolationMode;
                    DrawScaled(sg, new Rectangle(Point.Empty, destination.Size));
                }
                _scaled = scaled;
                _scaledSource = _frame;
            }
            g.InterpolationMode = InterpolationMode.NearestNeighbor; // 1:1 copy of the cached result
            g.DrawImage(_scaled, destination.X, destination.Y, destination.Width, destination.Height);
            return;
        }
        DrawScaled(g, destination);
    }

    private void DrawScaled(Graphics g, Rectangle destination)
    {
        using var attributes = new System.Drawing.Imaging.ImageAttributes();
        attributes.SetWrapMode(WrapMode.TileFlipXY);
        g.DrawImage(_frame!, destination, 0, 0, _frame!.Width, _frame.Height, GraphicsUnit.Pixel, attributes);
    }

    private Bitmap? _scaled;
    private Bitmap? _scaledSource;

    private void ReleaseScaled()
    {
        _scaled?.Dispose();
        _scaled = null;
        _scaledSource = null;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            ReleaseScaled();
            EndTransition();
            _transitionTimer?.Dispose();
        }
        base.Dispose(disposing);
    }
}
