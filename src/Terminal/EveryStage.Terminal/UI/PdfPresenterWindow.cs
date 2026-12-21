using System.Diagnostics;
using System.Drawing.Drawing2D;
using EveryStage.Terminal.Data;
using EveryStage.Terminal.Documents;

namespace EveryStage.Terminal.UI;

/// <summary>What the PDF 演讲者视图 shows right now, read fresh on every refresh tick by the dock:
/// the control-bar target's page view (Preview when it shows the same document, else Program),
/// its 1-based page, and whether the big screen is frozen (then this window shows the preview
/// page the operator is preparing, exactly like the document control bar).</summary>
internal sealed record PdfPresenterState(PdfDocumentView View, string SourcePath, bool Frozen);

/// <summary>
/// 演讲者视图 for a PDF (or Word 只读预览） on the big screen: current page large, next page beside
/// it, page x/y, elapsed timer and clock, previous/next buttons. The PPT sibling is
/// <see cref="PresenterWindow"/> (notes, thumbnail strip, animation steps — none of which a PDF
/// has); this window deliberately shares only its palette and layout ideas.
///
/// Page turns go through the dock's step callback, which drives
/// <see cref="Playback.DocumentProgramSync.Target"/> — the same target as the document control
/// bar, so live-sync/freeze semantics stay identical and the two never fight over the page.
/// The dock owns the lifecycle: it closes this window when the on-air document stops being a
/// PDF-pages document, and re-focuses it instead of opening a second one.
/// </summary>
internal sealed class PdfPresenterWindow : Form
{
    // Same fixed palette as PresenterWindow: read from a distance in a dark room, not themed.
    private static readonly Color Back = Color.FromArgb(11, 16, 23);
    private static readonly Color Card = Color.FromArgb(20, 28, 38);
    private static readonly Color Line = Color.FromArgb(34, 48, 63);
    private static readonly Color Ink = Color.FromArgb(236, 241, 247);
    private static readonly Color Muted = Color.FromArgb(143, 163, 184);
    private static readonly Color Live = Color.FromArgb(229, 72, 77);
    private static readonly Color Accent = Color.FromArgb(47, 124, 246);

    private const int Pad = 20, Gap = 16, HeaderHeight = 72, FooterHeight = 76, CaptionHeight = 30;
    private const int CurrentRenderWidth = 1280, NextRenderWidth = 640;

    private readonly Func<PdfPresenterState?> _state;
    private readonly Action<int> _step;

    private readonly Label _elapsedCaption = MakeLabel("已用时间", 9.5F, Muted);
    private readonly Label _elapsed = new() { ForeColor = Ink, BackColor = Color.Transparent, Font = new Font("Consolas", 26F, FontStyle.Bold), TextAlign = ContentAlignment.MiddleLeft, Text = "00:00:00" };
    private readonly Button _pause;
    private readonly Button _reset;
    private readonly Label _page = MakeLabel("", 20F, Ink, semibold: true, ContentAlignment.MiddleCenter);
    private readonly Label _file = MakeLabel("", 10F, Muted, align: ContentAlignment.MiddleCenter);
    private readonly Label _clockCaption = MakeLabel("现在", 9.5F, Muted, align: ContentAlignment.TopRight);
    private readonly Label _clock = new() { ForeColor = Muted, BackColor = Color.Transparent, Font = new Font("Consolas", 22F, FontStyle.Bold), TextAlign = ContentAlignment.MiddleRight };

    private readonly Label _currentCaption = MakeLabel("", 10.5F, Ink, semibold: true);
    private readonly Panel _currentFrame = new() { BackColor = Line, Padding = new Padding(3) };
    private readonly PictureBox _current = new() { Dock = DockStyle.Fill, SizeMode = PictureBoxSizeMode.Zoom, BackColor = Color.Black };
    private readonly Label _nextCaption = MakeLabel("下一页", 10.5F, Ink, semibold: true);
    private readonly Panel _nextFrame = new() { BackColor = Line, Padding = new Padding(1) };
    private readonly PictureBox _next = new() { Dock = DockStyle.Fill, SizeMode = PictureBoxSizeMode.Zoom, BackColor = Color.Black };
    private readonly Label _nextEmpty = MakeLabel("", 11F, Muted, align: ContentAlignment.MiddleCenter);

    private readonly Label _keys = MakeLabel("← →  翻页　·　P  计时暂停　·　R  计时归零　·　F11  最大化　·　Esc  关闭本窗", 9.5F, Muted, align: ContentAlignment.MiddleLeft);
    private readonly Button _previousButton;
    private readonly Button _nextButton;
    private readonly Button _fullScreen;

    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 250 };
    private readonly Stopwatch _stopwatch = new();
    private PdfDocumentView? _shownView;
    private string? _shownPath;
    private int _shownPage = -1;
    private int _version;

    public PdfPresenterWindow(Func<PdfPresenterState?> state, Action<int> step)
    {
        _state = state;
        _step = step;
        Text = "演讲者视图 · PDF";
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.Sizable;
        MaximizeBox = true;
        MinimizeBox = true;
        ShowInTaskbar = true;
        MinimumSize = new Size(860, 540);
        Size = new Size(1180, 720);
        BackColor = Back;
        ForeColor = Ink;
        Font = new Font(ModernUi.UiFont, 10F);
        KeyPreview = true;
        DoubleBuffered = true;

        _currentFrame.Controls.Add(_current);
        _nextFrame.Controls.Add(_next);
        _next.Controls.Add(_nextEmpty);
        _nextEmpty.Dock = DockStyle.Fill;

        _pause = SmallButton("暂停", "暂停 / 继续计时（P）", TogglePause);
        _reset = SmallButton("归零", "计时从 0 重新开始（R）", ResetTimer);
        _previousButton = BigButton("◀  上一页", "上一页（←）", () => Step(-1), primary: false);
        _nextButton = BigButton("下一页  ▶", "下一页（→）", () => Step(1), primary: true);
        _fullScreen = SmallButton("⤢ 最大化", "最大化 / 还原（F11）", ToggleMaximize);

        Controls.AddRange(new Control[]
        {
            _elapsedCaption, _elapsed, _pause, _reset, _page, _file, _clockCaption, _clock,
            _currentCaption, _currentFrame, _nextCaption, _nextFrame,
            _keys, _previousButton, _nextButton, _fullScreen,
        });

        _timer.Tick += (_, _) => RefreshState();
        _timer.Start();
        RefreshState();
    }

    private static Label MakeLabel(string text, float size, Color color, bool semibold = false, ContentAlignment align = ContentAlignment.MiddleLeft) => new()
    {
        Text = text,
        ForeColor = color,
        BackColor = Color.Transparent,
        Font = new Font(semibold ? ModernUi.UiFontSemibold : ModernUi.UiFont, size),
        TextAlign = align,
        AutoEllipsis = true,
        UseMnemonic = false,
    };

    private PresenterButton SmallButton(string text, string tip, Action onClick)
    {
        var button = new PresenterButton { Text = text, Font = new Font(ModernUi.UiFont, 9.5F) };
        button.Click += (_, _) => onClick();
        new ToolTip().SetToolTip(button, tip);
        return button;
    }

    private PresenterButton BigButton(string text, string tip, Action onClick, bool primary)
    {
        var button = new PresenterButton { Text = text, Primary = primary, Font = new Font(ModernUi.UiFontSemibold, 12F) };
        button.Click += (_, _) => onClick();
        new ToolTip().SetToolTip(button, tip);
        return button;
    }

    private int S(int value) => LogicalToDeviceUnits(value);

    protected override void OnLayout(LayoutEventArgs levent)
    {
        base.OnLayout(levent);
        if (_pause == null) return; // base constructor lays out before the fields exist
        int pad = S(Pad), gap = S(Gap), width = ClientSize.Width, height = ClientSize.Height;
        int inner = width - pad * 2;

        int header = S(HeaderHeight), top = S(10);
        int centre = Math.Min(inner / 3, S(300)), side = (inner - centre) / 2;
        _elapsedCaption.Bounds = new Rectangle(pad, top, side, S(20));
        _elapsed.Bounds = new Rectangle(pad, top + S(20), S(172), S(40));
        _pause.Bounds = new Rectangle(_elapsed.Right + S(8), top + S(26), S(56), S(30));
        _reset.Bounds = new Rectangle(_pause.Right + S(6), top + S(26), S(56), S(30));
        _page.Bounds = new Rectangle(pad + side, top + S(4), centre, S(36));
        _file.Bounds = new Rectangle(pad + side, top + S(40), centre, S(22));
        _clockCaption.Bounds = new Rectangle(pad + side + centre, top, inner - side - centre, S(20));
        _clock.Bounds = new Rectangle(pad + side + centre, top + S(20), inner - side - centre, S(40));

        int footerTop = height - S(FooterHeight);
        int bigW = S(190), bigH = S(50), bigTop = footerTop + (S(FooterHeight) - bigH) / 2;
        _previousButton.Bounds = new Rectangle(width / 2 - gap / 2 - bigW, bigTop, bigW, bigH);
        _nextButton.Bounds = new Rectangle(width / 2 + gap / 2, bigTop, bigW, bigH);
        _fullScreen.Bounds = new Rectangle(width - pad - S(96), bigTop + (bigH - S(34)) / 2, S(96), S(34));
        _keys.Bounds = new Rectangle(pad, bigTop, Math.Max(0, _previousButton.Left - pad - gap), bigH);

        // Body: current page ~62 %, next page the rest, both top-aligned under their captions.
        int bodyTop = header + S(6), bodyBottom = footerTop - S(8);
        int leftW = (inner - gap) * 62 / 100, rightW = inner - gap - leftW, rightX = pad + leftW + gap;
        _currentCaption.Bounds = new Rectangle(pad, bodyTop, leftW, S(CaptionHeight));
        _nextCaption.Bounds = new Rectangle(rightX, bodyTop, rightW, S(CaptionHeight));
        int frameTop = bodyTop + S(CaptionHeight);
        int availableH = Math.Max(S(60), bodyBottom - frameTop);
        _currentFrame.Bounds = new Rectangle(pad, frameTop, leftW, availableH);
        _currentFrame.Padding = new Padding(S(3));
        _nextFrame.Bounds = new Rectangle(rightX, frameTop, rightW, availableH);
        _nextFrame.Padding = new Padding(S(1));
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        using var pen = new Pen(Line);
        int y1 = S(HeaderHeight) - S(2), y2 = ClientSize.Height - S(FooterHeight);
        e.Graphics.DrawLine(pen, S(Pad), y1, ClientSize.Width - S(Pad), y1);
        e.Graphics.DrawLine(pen, S(Pad), y2, ClientSize.Width - S(Pad), y2);
    }

    private void TogglePause()
    {
        if (_stopwatch.IsRunning) _stopwatch.Stop(); else _stopwatch.Start();
        UpdatePauseText();
    }

    private void ResetTimer()
    {
        _stopwatch.Reset();
        if (_shownPath != null) _stopwatch.Start();
        UpdatePauseText();
        RefreshClock();
    }

    private void UpdatePauseText() => _pause.Text = _stopwatch.IsRunning || _stopwatch.Elapsed == TimeSpan.Zero ? "暂停" : "继续";

    private void ToggleMaximize() => WindowState = WindowState == FormWindowState.Maximized ? FormWindowState.Normal : FormWindowState.Maximized;

    private void Step(int direction)
    {
        _step(direction);
        RefreshState(); // don't wait for the tick: the page label moves with the click
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData == Keys.Space && ActiveControl is Button) return base.ProcessCmdKey(ref msg, keyData);
        switch (keyData)
        {
            case Keys.Right or Keys.PageDown or Keys.Space: Step(1); return true;
            case Keys.Left or Keys.PageUp: Step(-1); return true;
            case Keys.Escape: Close(); return true;
            case Keys.F11: ToggleMaximize(); return true;
            case Keys.P: TogglePause(); return true;
            case Keys.R: ResetTimer(); return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    private void RefreshClock()
    {
        var elapsed = _stopwatch.Elapsed;
        _elapsed.Text = $"{(int)elapsed.TotalHours:D2}:{elapsed.Minutes:D2}:{elapsed.Seconds:D2}";
        _clock.Text = DateTime.Now.ToString("HH:mm");
    }

    private void RefreshState()
    {
        if (IsDisposed) return;
        RefreshClock();
        var state = _state();
        if (state == null)
        {
            // The dock closes this window when the document leaves the air; until it does,
            // say so plainly instead of showing a stale page.
            _currentCaption.Text = "大屏没有在放映 PDF";
            _currentCaption.ForeColor = Muted;
            _currentFrame.BackColor = Line;
            _page.Text = "—";
            _file.Text = "";
            _previousButton.Enabled = _nextButton.Enabled = false;
            return;
        }
        var view = state.View;
        int pageCount = view.PageCount;
        int page = PdfPresenter.ClampPage(view.CurrentPage, pageCount);
        if (!string.Equals(state.SourcePath, _shownPath, StringComparison.OrdinalIgnoreCase))
        {
            _shownPath = state.SourcePath;
            _stopwatch.Restart();
            UpdatePauseText();
            _shownPage = -1; // force a re-render even if the page number matches
        }
        _file.Text = Path.GetFileName(state.SourcePath);
        _page.Text = $"第 {page} / {pageCount} 页";
        _currentCaption.Text = state.Frozen ? "❄  大屏冻结中 · 显示预览页" : "●  大屏正在显示";
        _currentCaption.ForeColor = state.Frozen ? Accent : Live;
        _currentFrame.BackColor = state.Frozen ? Accent : Live;
        _previousButton.Enabled = page > 1;
        _nextButton.Enabled = PdfPresenter.NextPage(page, pageCount) != null;
        if (ReferenceEquals(view, _shownView) && page == _shownPage) return;
        _shownView = view;
        _shownPage = page;
        _ = LoadPagesAsync(view, page, pageCount, ++_version);
    }

    private async Task LoadPagesAsync(PdfDocumentView view, int page, int pageCount, int version)
    {
        bool Current() => !IsDisposed && version == _version && ReferenceEquals(_shownView, view) && _shownPage == page;
        var current = await view.RenderPageCopyAsync(page, CurrentRenderWidth);
        if (!Current()) { current?.Dispose(); return; }
        SetImage(_current, current);
        int? next = PdfPresenter.NextPage(page, pageCount);
        _nextCaption.Text = next is { } n ? $"下一页 · 第 {n} 页" : "下一页";
        if (next == null)
        {
            SetImage(_next, null);
            _nextEmpty.Text = "已是最后一页";
            _nextEmpty.Visible = true;
            return;
        }
        _nextEmpty.Visible = false;
        var nextImage = await view.RenderPageCopyAsync(next.Value, NextRenderWidth);
        if (!Current()) { nextImage?.Dispose(); return; }
        SetImage(_next, nextImage);
    }

    private static void SetImage(PictureBox box, Bitmap? image)
    {
        var old = box.Image;
        box.Image = image;
        old?.Dispose();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _timer.Dispose();
            _current.Image?.Dispose();
            _current.Image = null;
            _next.Image?.Dispose();
            _next.Image = null;
        }
        base.Dispose(disposing);
    }

    /// <summary>Flat rounded button in the window's fixed palette; the primary one is filled blue.
    /// (Same shape as PresenterWindow's private button; kept local so neither window's styling
    /// can drift the other.)</summary>
    private sealed class PresenterButton : Button
    {
        public bool Primary { get; set; }
        private bool _hot;

        public PresenterButton()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            FlatStyle = FlatStyle.Flat;
            FlatAppearance.BorderSize = 0;
            Cursor = Cursors.Hand;
            UseMnemonic = false;
            TabStop = true;
        }

        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); _hot = true; Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); _hot = false; Invalidate(); }
        protected override void OnEnabledChanged(EventArgs e) { base.OnEnabledChanged(e); Invalidate(); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var back = new SolidBrush(Back)) g.FillRectangle(back, ClientRectangle);
            Color fill = !Enabled ? Card : Primary ? (_hot ? Color.FromArgb(76, 145, 255) : Accent) : (_hot ? Color.FromArgb(30, 41, 55) : Card);
            Color ink = !Enabled ? Color.FromArgb(90, 104, 120) : Primary ? Color.White : Ink;
            float r = LogicalToDeviceUnits(8);
            using var path = new GraphicsPath();
            var rect = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
            path.AddArc(rect.Left, rect.Top, r * 2, r * 2, 180, 90);
            path.AddArc(rect.Right - r * 2, rect.Top, r * 2, r * 2, 270, 90);
            path.AddArc(rect.Right - r * 2, rect.Bottom - r * 2, r * 2, r * 2, 0, 90);
            path.AddArc(rect.Left, rect.Bottom - r * 2, r * 2, r * 2, 90, 90);
            path.CloseFigure();
            using (var brush = new SolidBrush(fill)) g.FillPath(brush, path);
            if (!Primary) using (var pen = new Pen(Line)) g.DrawPath(pen, path);
            TextRenderer.DrawText(g, Text, Font, ClientRectangle, ink,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
            if (Focused && ShowFocusCues)
            {
                using var focus = new Pen(Accent, 2) { DashStyle = DashStyle.Dot };
                g.DrawRectangle(focus, Rectangle.Inflate(ClientRectangle, -3, -3));
            }
        }
    }
}
