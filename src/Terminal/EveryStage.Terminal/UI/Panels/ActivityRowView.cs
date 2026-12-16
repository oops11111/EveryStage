using System.Drawing.Drawing2D;
using EveryStage.Terminal.ContentEngine;
using EveryStage.Terminal.Data;
using EveryStage.Terminal.Playback;

namespace EveryStage.Terminal.UI.Panels;

/// <summary>Where a run-sheet row stands in the show.</summary>
internal enum RunRowState { Pending, Done, Next, Live, Paused, Completed, Loading, Failed }

/// <summary>What an <see cref="ActivityRowView"/> needs from the panel that owns it. The row is a pure
/// view: selection, playback and every edit stay in <see cref="ActivitiesPanel"/> (and the hidden
/// TreeView it keeps as its selection model) — the row only reports which node was clicked.</summary>
internal interface IActivityRowHost
{
    bool IsSelected(TreeNode node);
    bool IsMultiSelected(TreeNode node);
    RunRowState StateOf(MediaFile file);
    /// <summary>The file shown in the 预览 monitor (a 「预览」 tag on its row), if any.</summary>
    MediaFile? PreviewFile { get; }
    PlaybackChannelState PreviewState => PlaybackChannelState.Playing;
    MediaFile? ProgramFile => null;
    MediaFile? NextFile => null;
    /// <summary>「♪ 开场歌单」 / 「♪ 音乐淡出」 for a section with a music cue, else null.</summary>
    string? MusicCueText(Activity activity);
    Image? ThumbnailFor(MediaFile file);
    bool? IsUnavailable(MediaFile file);
    /// <summary>What 开演前检查 found for this file (null: nothing, or not checked yet).</summary>
    PreShowProblem? PreShowProblemOf(MediaFile file);
    (FilesPanel.CardProgress Progress, bool OnProgram)? ProgressFor(MediaFile file);
    void RowNodeClicked(TreeNode node);
    /// <summary>Selects the node without running it — the ⋮⋮ drag-grip press uses this: grabbing
    /// a row must not put the item on air in 「单击即上屏」 mode. Default is a no-op so hosts
    /// that only paint (the self-test stub) need no implementation.</summary>
    void RowNodeSelected(TreeNode node) { }
    void RowNodeDoubleClicked(TreeNode node);
    void RowContextMenu(TreeNode node, Control source, Point location);
    void ToggleCollapsed(Activity activity);
    /// <summary>Drag ⋮⋮: move item <paramref name="from"/> so it lands before position <paramref name="insertAt"/>.</summary>
    void MoveFile(Activity activity, int from, int insertAt);
}

/// <summary>
/// One section (环节) of the 流程 run sheet, drawn after the design: a header line「1  开场  3 项 ·
/// 顺序自动 ───── ⌃」 and, unless collapsed, one row per item: ⋮⋮ · 序号 (1.1) · thumbnail with a type
/// badge · name / kind · 时长 · 结束后 · 状态. Role colour and selection outline are independent.
///
/// Click selects, Ctrl+click multi-selects, double-click runs the item, right-click opens the panel's
/// edit menu. Owner-drawn as a single control; colours are read from <see cref="ModernUi"/> at paint
/// time, so every theme applies without rebuilding.
/// </summary>
internal sealed class ActivityRowView : Control
{
    private static readonly Font SectionFont = new(ModernUi.UiFontSemibold, 11.5F);
    private static readonly Font SectionNumberFont = new(ModernUi.UiFontSemibold, 10F);
    private static readonly Font NameFont = new(ModernUi.UiFont, 10F);
    private static readonly Font BodyFont = new(ModernUi.UiFont, 9F);
    private static readonly Font SmallFont = new(ModernUi.UiFont, 8.5F);
    private static readonly Font StatusFont = new(ModernUi.UiFontSemibold, 8.5F);
    private static readonly Font BadgeFont = new(ModernUi.UiFont, 7F, FontStyle.Bold);

    private readonly IActivityRowHost _host;
    private readonly Activity _activity;
    private readonly TreeNode _activityNode;
    private readonly int _number;

    private readonly List<(Rectangle Bounds, TreeNode Node, int Index)> _rows = new();
    private Rectangle _headerRect, _chevronRect, _emptyRect;
    private Point _hover = new(-1, -1);

    // ⋮⋮ drag: the row picked up, where it would land (insertion index), and whether the mouse has
    // moved far enough to count as a drag rather than a click.
    private int _dragFrom = -1;
    private int _dragTo = -1;
    private Point _dragStart;
    private bool _dragging;

    public ActivityRowView(IActivityRowHost host, Activity activity, TreeNode activityNode, int number)
    {
        _host = host;
        _activity = activity;
        _activityNode = activityNode;
        _number = number;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer
            | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor | ControlStyles.Selectable, true);
        BackColor = Color.Transparent;
        Cursor = Cursors.Hand;
        Margin = new Padding(0, 0, 0, 4);
        AccessibleName = $"环节 {number}. {activity.Name}";
    }

    public Activity Activity => _activity;

    internal IEnumerable<MediaFile> VisibleFiles(Rectangle parentViewport)
    {
        var localViewport = parentViewport;
        localViewport.Offset(-Left, -Top);
        return _rows.Where(row => row.Bounds.IntersectsWith(localViewport))
            .Select(row => row.Node.Tag).OfType<MediaFile>();
    }

    private int S(int value) => LogicalToDeviceUnits(value);
    private IEnumerable<TreeNode> FileNodes => _activityNode.Nodes.Cast<TreeNode>();

    /// <summary>Column layout shared with the panel's column-heading row, so both line up.</summary>
    internal readonly record struct Columns(int Handle, int Number, int Thumb, int Name, int NameRight, int Duration, int After, int Status, bool Wide);

    internal static Columns ColumnsFor(int width, Func<int, int> s)
    {
        bool wide = width >= s(700);
        int x = s(12);
        int handle = x; x += s(22) + s(8);
        int number = x; x += s(40) + s(8);
        int thumb = x; x += s(76) + s(12);
        int name = x;
        int right = width - s(12);
        int status = right - s(104);
        int after = wide ? status - s(12) - s(84) : status;
        int duration = wide ? after - s(12) - s(96) : status;
        return new Columns(handle, number, thumb, name, duration - s(12), duration, after, status, wide);
    }

    /// <summary>Sets the width and grows/shrinks to the height the section needs.</summary>
    public void FitToWidth(int width)
    {
        Width = width;
        Height = ComputeLayout(width);
    }

    private int ComputeLayout(int w)
    {
        _rows.Clear();
        _emptyRect = Rectangle.Empty;
        _headerRect = new Rectangle(0, 0, w, S(44));
        _chevronRect = new Rectangle(w - S(12) - S(24), S(14), S(24), S(24));
        int y = _headerRect.Bottom;
        if (_activity.IsCollapsed) return y + S(2);

        var nodes = FileNodes.ToList();
        if (nodes.Count == 0)
        {
            _emptyRect = new Rectangle(S(12), y, Math.Max(S(40), w - S(24)), S(40));
            return _emptyRect.Bottom + S(6);
        }
        int rowHeight = S(56), gap = S(4);
        for (int i = 0; i < nodes.Count; i++)
        {
            _rows.Add((new Rectangle(0, y, w - 1, rowHeight), nodes[i], i));
            y += rowHeight + gap;
        }
        return y + S(2);
    }

    private TreeNode HitNode(Point p)
    {
        foreach (var (bounds, node, _) in _rows)
            if (bounds.Contains(p)) return node;
        return _activityNode;
    }


    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        Focus();
        if (_chevronRect.Contains(e.Location))
        {
            // Rebuilds the list (the host disposes this control) — nothing else may touch it afterwards.
            if (e.Button == MouseButtons.Left) _host.ToggleCollapsed(_activity);
            return;
        }
        var node = HitNode(e.Location);
        if (e.Button == MouseButtons.Left && IsGripHit(e.Location, out int index))
        {
            _dragFrom = index;
            _dragStart = e.Location;
            // FL-06: a press on the ⋮⋮ grip only selects — starting a drag (or just clicking
            // the grip) must not put the item on air in 「单击即上屏」 mode. A plain left press
            // elsewhere still airs on press, so the click-to-air feel is unchanged there.
            _host.RowNodeSelected(node);
        }
        else if (e.Button == MouseButtons.Left) _host.RowNodeClicked(node);
        else if (e.Button == MouseButtons.Right) _host.RowContextMenu(node, this, e.Location);
    }

    protected override void OnMouseDoubleClick(MouseEventArgs e)
    {
        base.OnMouseDoubleClick(e);
        if (e.Button != MouseButtons.Left || _chevronRect.Contains(e.Location)) return;
        if (_headerRect.Contains(e.Location))
        {
            _host.ToggleCollapsed(_activity);
            return;
        }
        _host.RowNodeDoubleClicked(HitNode(e.Location));
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        _hover = e.Location;
        if (_dragFrom >= 0 && e.Button == MouseButtons.Left)
        {
            if (!_dragging && Math.Abs(e.Y - _dragStart.Y) > S(4)) _dragging = true;
            if (_dragging) _dragTo = InsertionIndex(e.Y);
        }
        Cursor = _dragging ? Cursors.SizeNS : IsGripHit(e.Location, out _) ? Cursors.SizeAll : Cursors.Hand;
        Invalidate();
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        int from = _dragFrom, to = _dragTo;
        bool dragged = _dragging;
        _dragFrom = _dragTo = -1;
        _dragging = false;
        Invalidate();
        // Deferred: the host rebuilds the list, which disposes this control.
        if (dragged && to >= 0 && to != from && to != from + 1 && Parent is { } owner)
            owner.BeginInvoke(() => _host.MoveFile(_activity, from, to));
    }

    /// <summary>The ⋮⋮ column of an item row.</summary>
    private bool IsGripHit(Point p, out int index)
    {
        index = -1;
        if (p.X > ColumnsFor(Width, S).Number) return false;
        foreach (var (bounds, _, i) in _rows)
            if (bounds.Contains(p)) { index = i; return true; }
        return false;
    }

    /// <summary>Insertion index (0..count) for a drag at height <paramref name="y"/>.</summary>
    private int InsertionIndex(int y)
    {
        if (_rows.Count == 0) return -1;
        for (int i = 0; i < _rows.Count; i++)
            if (y < _rows[i].Bounds.Top + _rows[i].Bounds.Height / 2) return i;
        return _rows.Count;
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        _hover = new Point(-1, -1);
        Invalidate();
    }

    protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
    protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        bool sectionSelected = _host.IsSelected(_activityNode);

        // Section header: number · name · meta ───── chevron.
        int cy = _headerRect.Top + S(26);
        var numberRect = new Rectangle(S(12), cy - S(11), S(28), S(22));
        TextRenderer.DrawText(g, _number.ToString(), SectionNumberFont, numberRect, ModernUi.AccentText,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
        int nameWidth = Math.Min(TextRenderer.MeasureText(_activity.Name, SectionFont).Width, Math.Max(S(40), Width / 2));
        var nameRect = new Rectangle(numberRect.Left + S(22), cy - S(12), nameWidth, S(24));
        TextRenderer.DrawText(g, _activity.Name, SectionFont, nameRect, sectionSelected ? ModernUi.AccentText : ModernUi.Text,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        int limit = _chevronRect.Left - S(8);
        if (_activity.IsCollapsed)
        {
            // Preserve the most important signal when the section is folded. The underlying
            // list can be filtered, so check the full activity, not just visible tree nodes.
            var previewFile = _host.PreviewFile;
            MediaFile? InSection(MediaFile? file) => file != null && _activity.Files.Contains(file) ? file : null;
            var current = InSection(_host.ProgramFile) ?? InSection(_host.NextFile) ?? InSection(previewFile);
            if (current != null)
            {
                var status = ResolveStatus(_host.StateOf(current), current == previewFile ? _host.PreviewState : null);
                DrawStatus(g, new Rectangle(limit - S(78), cy - S(11), S(78), S(22)), status);
                limit -= S(86);
            }
        }
        string meta = $"{_activityNode.Nodes.Count} 项 · {_activity.DefaultPlayMode.Label()}"
            + (_host.MusicCueText(_activity) is { } cue ? " · " + cue : "")
            + (_activity.IsCollapsed ? " · 已收起" : "");
        int metaWidth = TextRenderer.MeasureText(meta, BodyFont).Width;
        var metaRect = new Rectangle(nameRect.Right + S(10), cy - S(10), Math.Min(metaWidth, Math.Max(0, limit - nameRect.Right - S(10))), S(20));
        if (metaRect.Width > S(16))
            TextRenderer.DrawText(g, meta, BodyFont, metaRect, ModernUi.Muted, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        using (var line = new Pen(ModernUi.Palette.IsHighContrast ? ModernUi.Border : ModernUi.Mix(ModernUi.Background, ModernUi.Border, 0.5f)))
            if (limit > metaRect.Right + S(10))
                g.DrawLine(line, metaRect.Right + S(10), cy, limit, cy);
        DrawChevron(g, _chevronRect, up: !_activity.IsCollapsed, hot: _chevronRect.Contains(_hover));
        if (sectionSelected && Focused && ShowFocusCues)
            ControlPaint.DrawFocusRectangle(g, Rectangle.Inflate(_headerRect, -3, -3), ModernUi.Text, ModernUi.Background);

        var columns = ColumnsFor(Width, S);
        var preview = _host.PreviewFile;
        foreach (var (bounds, node, index) in _rows)
            if (bounds.IntersectsWith(e.ClipRectangle)) DrawItemRow(g, bounds, node, index, columns, preview);

        if (_dragging && _dragTo >= 0 && _rows.Count > 0)
        {
            // Insertion line where the dragged row would land.
            int y = _dragTo < _rows.Count ? _rows[_dragTo].Bounds.Top - S(2) : _rows[^1].Bounds.Bottom + S(2);
            using var pen = new Pen(ModernUi.Accent, S(3)) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            g.DrawLine(pen, S(8), y, Width - S(8), y);
        }

        if (!_emptyRect.IsEmpty)
        {
            using var path = RoundedBox(_emptyRect, S(8));
            using var pen = new Pen(ModernUi.Border) { DashStyle = DashStyle.Dash };
            g.DrawPath(pen, path);
            TextRenderer.DrawText(g, "这个环节还没有文件 · 右键或「＋ 添加文件」", SmallFont, _emptyRect, ModernUi.Muted,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        }
    }

    internal enum Role { Neutral, Program, Next, Preview, Warning }
    internal readonly record struct Status(string Text, Role Role);

    // Selection is independent. Program and the next target take precedence in this column,
    // while the thumbnail still shows Preview when the same file has both roles.
    internal static Status ResolveStatus(RunRowState state, PlaybackChannelState? preview) => state switch
    {
        RunRowState.Live => new("播出中", Role.Program),
        RunRowState.Paused => new("播出暂停", Role.Program),
        RunRowState.Completed => new("播出完成", Role.Program),
        RunRowState.Loading => new("播出载入中", Role.Warning),
        RunRowState.Failed => new("播出失败", Role.Warning),
        RunRowState.Next => new("下一项", Role.Next),
        _ when preview == PlaybackChannelState.Failed => new("预览失败", Role.Warning),
        _ when preview == PlaybackChannelState.Loading => new("预览载入中", Role.Warning),
        _ when preview == PlaybackChannelState.Paused => new("预览暂停", Role.Preview),
        _ when preview == PlaybackChannelState.Playing => new("预览中", Role.Preview),
        RunRowState.Done => new("已播", Role.Neutral),
        _ => new("待播", Role.Neutral),
    };

    private void DrawStatus(Graphics g, Rectangle rect, Status status)
    {
        var palette = ModernUi.Palette;
        var (fill, ink) = status.Role switch
        {
            Role.Program => (palette.DangerFill, palette.DangerFillForeground),
            Role.Next => (palette.Preview, palette.PreviewForeground),
            Role.Preview => (palette.IsHighContrast ? palette.Surface : palette.SurfaceRaised, palette.Success),
            Role.Warning => (palette.IsHighContrast ? palette.Surface : palette.SurfaceRaised, palette.Warning),
            _ => (palette.Surface, palette.Muted),
        };
        if (status.Role != Role.Neutral)
        {
            using var shape = RoundedBox(rect, S(6));
            using var brush = new SolidBrush(fill);
            g.FillPath(brush, shape);
            if (status.Role is Role.Warning or Role.Preview)
            {
                using var pen = new Pen(ink);
                g.DrawPath(pen, shape);
            }
        }
        TextRenderer.DrawText(g, status.Text, StatusFont, rect, ink,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis);
    }

    private void DrawItemRow(Graphics g, Rectangle bounds, TreeNode node, int index, Columns c, MediaFile? preview)
    {
        var file = (MediaFile)node.Tag!;
        var state = _host.StateOf(file);
        bool selected = _host.IsSelected(node), multi = _host.IsMultiSelected(node);
        bool hot = bounds.Contains(_hover);
        PlaybackChannelState? previewState = ReferenceEquals(preview, file) ? _host.PreviewState : null;
        var status = ResolveStatus(state, previewState);

        bool highContrast = ModernUi.Palette.IsHighContrast;
        Color fill = highContrast ? ModernUi.Surface : status.Role switch
        {
            Role.Program => ModernUi.Mix(ModernUi.Surface, ModernUi.Danger, 0.10f),
            Role.Next => ModernUi.Mix(ModernUi.Surface, ModernUi.Success, 0.08f),
            _ when selected || multi => ModernUi.Mix(ModernUi.Surface, ModernUi.Palette.Focus, 0.10f),
            _ => hot ? ModernUi.Mix(ModernUi.Surface, ModernUi.Text, 0.04f) : ModernUi.Surface,
        };
        Color border = highContrast ? (state == RunRowState.Next || selected || multi ? SystemColors.Highlight : SystemColors.WindowText) : status.Role switch
        {
            _ when selected || multi => ModernUi.Palette.Focus,
            Role.Program => ModernUi.Palette.ProgramBorder,
            Role.Next => ModernUi.Success,
            _ => ModernUi.Mix(ModernUi.Surface, ModernUi.Border, 0.45f),
        };
        using (var path = RoundedBox(bounds, S(8)))
        {
            using var brush = new SolidBrush(fill);
            g.FillPath(brush, path);
            using var pen = new Pen(border, selected || multi ? 1.8F : 1F);
            if (highContrast && state == RunRowState.Next) pen.DashStyle = DashStyle.Dash;
            g.DrawPath(pen, path);
            if (highContrast && (selected || multi))
            {
                var innerBounds = Rectangle.Inflate(bounds, -4, -4);
                using var inner = RoundedBox(innerBounds, S(5));
                using var selection = new Pen(SystemColors.Highlight, 1.5F) { DashStyle = DashStyle.Dot };
                g.DrawPath(selection, inner);
            }
        }

        bool done = state == RunRowState.Done;
        Color text = done && status.Role == Role.Neutral ? ModernUi.Muted : ModernUi.Text;
        int cy = bounds.Top + bounds.Height / 2;
        if (status.Role is Role.Program or Role.Next)
        {
            using var marker = new Pen(highContrast ? SystemColors.WindowText :
                status.Role == Role.Program ? ModernUi.Danger : ModernUi.Success, S(4))
                { StartCap = LineCap.Round, EndCap = LineCap.Round };
            g.DrawLine(marker, S(7), cy - S(14), S(7), cy + S(14));
        }

        // ⋮⋮ grip: drag to reorder within the section (or 上移 / 下移 in the menu).
        using (var dots = new SolidBrush(highContrast ? ModernUi.Text : ModernUi.Mix(ModernUi.Surface, ModernUi.Muted, 0.7f)))
            for (int col = 0; col < 2; col++)
                for (int r = -1; r <= 1; r++)
                    g.FillEllipse(dots, c.Handle + S(7) + col * S(6), cy + r * S(5) - S(1), S(3), S(3));

        TextRenderer.DrawText(g, $"{_number}.{index + 1}", BodyFont, new Rectangle(c.Number, bounds.Top, S(40), bounds.Height),
            ModernUi.Muted, TextFormatFlags.Left | TextFormatFlags.VerticalCenter);

        var thumb = new Rectangle(c.Thumb, cy - S(22), S(76), S(43));
        DrawThumbnail(g, thumb, file);
        var preShowProblem = _host.PreShowProblemOf(file);
        bool unavailable = preShowProblem != null || _host.IsUnavailable(file) == true;
        if (previewState is not (null or PlaybackChannelState.Idle))
        {
            bool failed = previewState == PlaybackChannelState.Failed;
            var tag = new Rectangle(thumb.Left + S(3), thumb.Top + S(3), S(failed ? 48 : 30), S(15));
            string marker = previewState switch
            {
                PlaybackChannelState.Failed => "预览失败",
                PlaybackChannelState.Loading => "载入",
                _ => "预览",
            };
            using (var path = RoundedBox(tag, S(3)))
            using (var brush = new SolidBrush(failed ? ModernUi.Palette.DangerFill : ModernUi.Palette.Preview))
                g.FillPath(brush, path);
            TextRenderer.DrawText(g, marker, BadgeFont, tag, failed ? ModernUi.Palette.DangerFillForeground : ModernUi.Palette.PreviewForeground,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
        }

        int nameRight = c.Wide ? c.NameRight : c.Status - S(12);
        TextRenderer.DrawText(g, Path.GetFileName(file.SourcePath), NameFont,
            Rectangle.FromLTRB(c.Name, bounds.Top + S(8), nameRight, cy + S(2)), text,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        // A pre-show problem (or plain unavailability) owns the second line outright; only the
        // normal kind line differs by width — see NarrowSecondLine for the narrow form (AP-09).
        string secondLine = preShowProblem is { } problem ? PreShowCheck.Describe(problem)
            : unavailable ? "文件不可用"
            : c.Wide ? KindLine(file) : NarrowSecondLine(file);
        TextRenderer.DrawText(g, secondLine, SmallFont,
            Rectangle.FromLTRB(c.Name, cy + S(2), nameRight, bounds.Bottom - S(8)),
            unavailable && !highContrast ? ModernUi.Danger : ModernUi.Muted,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);

        if (unavailable)
        {
            var warning = new Rectangle(thumb.Right - S(19), thumb.Top + S(3), S(16), S(16));
            using (var path = RoundedBox(warning, S(3)))
            using (var brush = new SolidBrush(highContrast ? SystemColors.Highlight : ModernUi.Palette.DangerFill))
                g.FillPath(brush, path);
            TextRenderer.DrawText(g, "!", BadgeFont, warning,
                highContrast ? SystemColors.HighlightText : ModernUi.Palette.DangerFillForeground,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
        }

        if (!unavailable && _host.ProgressFor(file) is { } progress)
        {
            Color fillColor = highContrast ? SystemColors.Highlight : progress.OnProgram ? ModernUi.Palette.DangerFill : ModernUi.Palette.Preview;
            Color textColor = highContrast ? SystemColors.HighlightText : progress.OnProgram ? ModernUi.Palette.DangerFillForeground : ModernUi.Palette.PreviewForeground;
            if (progress.Progress.PageLabel is { } page)
            {
                var measured = TextRenderer.MeasureText(page, BadgeFont, Size.Empty, TextFormatFlags.NoPadding);
                var label = new Rectangle(thumb.Right - measured.Width - S(9), thumb.Top + S(3), measured.Width + S(6), S(15));
                using (var path = RoundedBox(label, S(3)))
                using (var brush = new SolidBrush(fillColor)) g.FillPath(brush, path);
                TextRenderer.DrawText(g, page, BadgeFont, label, textColor,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
            }
            if (progress.Progress.Fraction is { } fraction)
            {
                var bar = new Rectangle(thumb.Left + S(2), thumb.Bottom - S(3), Math.Max(1, thumb.Width - S(4)), Math.Max(1, S(2)));
                using (var background = new SolidBrush(highContrast ? SystemColors.Window : Color.FromArgb(160, 0, 0, 0))) g.FillRectangle(background, bar);
                using var progressBrush = new SolidBrush(fillColor);
                g.FillRectangle(progressBrush, bar.Left, bar.Top, (int)Math.Round(bar.Width * fraction), bar.Height);
            }
        }

        if (c.Wide)
        {
            TextRenderer.DrawText(g, DurationText(file), BodyFont, Rectangle.FromLTRB(c.Duration, bounds.Top, c.After - S(12), bounds.Bottom),
                ModernUi.Muted, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            TextRenderer.DrawText(g, AfterText(file), BodyFont, Rectangle.FromLTRB(c.After, bounds.Top, c.Status - S(12), bounds.Bottom),
                ModernUi.Muted, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        }

        DrawStatus(g, new Rectangle(c.Status, cy - S(11), S(78), S(22)), status);

        if (multi)
        {
            // Ctrl+click multi-selection (for 统一设置属性…) gets a check mark, distinct from plain selection.
            var check = new Rectangle(bounds.Right - S(24), cy - S(8), S(16), S(16));
            using (var brush = new SolidBrush(ModernUi.Accent)) g.FillEllipse(brush, check);
            using var pen = new Pen(highContrast ? SystemColors.HighlightText : ModernUi.AccentForeground, 1.8F) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
            g.DrawLines(pen, new[]
            {
                new PointF(check.Left + check.Width * 0.27f, check.Top + check.Height * 0.52f),
                new PointF(check.Left + check.Width * 0.44f, check.Top + check.Height * 0.68f),
                new PointF(check.Left + check.Width * 0.74f, check.Top + check.Height * 0.34f),
            });
        }
    }

    private void DrawThumbnail(Graphics g, Rectangle rect, MediaFile file)
    {
        using var clip = RoundedBox(rect, S(5));
        var image = _host.ThumbnailFor(file);
        var state = g.Save();
        g.SetClip(clip);
        if (image != null)
        {
            using var background = new SolidBrush(ModernUi.Palette.IsHighContrast ? SystemColors.Window : Color.FromArgb(20, 37, 58));
            g.FillRectangle(background, rect);
            ThumbnailDrawing.DrawContained(g, image, rect);
        }
        else
        {
            using Brush fill = ModernUi.Palette.IsHighContrast ? new SolidBrush(SystemColors.Window)
                : new LinearGradientBrush(rect, Blend(ModernUi.Background, ModernUi.Accent, 0.35f),
                    Blend(ModernUi.Background, ModernUi.Accent, 0.08f), 45F);
            g.FillRectangle(fill, rect);
            if (file.Kind == MediaKind.Audio) DrawKindIcon(g, new Rectangle(rect.Left + (rect.Width - S(18)) / 2, rect.Top + (rect.Height - S(18)) / 2, S(18), S(18)), file);
        }
        g.Restore(state);

        var (label, color) = FileTypeBadge.For(file);
        if (ModernUi.Palette.IsHighContrast) color = SystemColors.WindowText;
        var size = TextRenderer.MeasureText(label, BadgeFont, Size.Empty, TextFormatFlags.NoPadding);
        var badge = new Rectangle(rect.Left + S(3), rect.Bottom - S(3) - S(14), size.Width + S(8), S(14));
        using (var path = RoundedBox(badge, S(3)))
        using (var fill = new SolidBrush(color))
            g.FillPath(fill, path);
        TextRenderer.DrawText(g, label, BadgeFont, badge, ModernUi.Palette.IsHighContrast ? SystemColors.Window : Color.White,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
    }

    /// <summary>The muted second line under the name: what kind of item this is.</summary>
    private static string KindLine(MediaFile file) => KindOnly(file) + TransitionSuffix(file);

    private static string TransitionSuffix(MediaFile file) => file.TransitionOverride switch
    {
        TransitionStyle.Cut => " · 直切进入",
        TransitionStyle.Dissolve => " · 叠化进入",
        TransitionStyle.DipToBlack => " · 经黑场进入",
        _ => "",
    };

    /// <summary>AP-09: on narrow rows the wide layout's 「时长」 column does not exist at all
    /// (see <see cref="ColumnsFor"/>), so the duration fact would vanish with it. The narrow
    /// second line therefore folds the SAME <see cref="DurationText"/> in — kind · duration ·
    /// transition — instead of inventing a second wording for the same fact. Background audio
    /// is the one exception: its kind line already says it plays under the whole section, and
    /// its DurationText （贯穿本环节） would only repeat that.</summary>
    private string NarrowSecondLine(MediaFile file)
    {
        string line = KindOnly(file);
        if (!file.IsBackgroundAudio) line += " · " + DurationText(file);
        return line + TransitionSuffix(file);
    }

    private static string KindOnly(MediaFile file)
    {
        if (file.IsBackgroundAudio) return "背景音乐 · 叠加播放，不占顺序";
        if (file.Kind == MediaKind.Document && (file.Document != null || EveryStage.Terminal.Documents.DocumentFormats.IsOffice(file.SourcePath)))
            return DocumentSettingsDialog.Summarize(file);
        return file.Kind switch
        {
            MediaKind.Image => "图片",
            MediaKind.Video => "视频",
            MediaKind.Audio => "音频",
            MediaKind.Document => "文档",
            _ => "文件",
        };
    }

    /// <summary>「时长」: how long the item holds the screen. Media length is not stored, so video and
    /// audio read 「播完」.</summary>
    private string DurationText(MediaFile file)
    {
        if (file.IsBackgroundAudio) return "贯穿本环节";
        if (file.Kind is MediaKind.Image or MediaKind.Document)
            return file.StayDuration is { } stay ? $"停留 {stay.TotalSeconds:0} 秒"
                : _activity.UsesImageTimer(file) || _activity.UsesSequentialStayFallback(file) ? "默认计时" : file.Kind == MediaKind.Image ? "默认停留" : "手动翻页";
        return "播完";
    }

    /// <summary>「结束后」: what happens when the item finishes.</summary>
    private string AfterText(MediaFile file)
    {
        if (file.IsBackgroundAudio) return "继续播放";
        if (file.Kind is MediaKind.Image or MediaKind.Document && file.StayDuration == null
            && !_activity.UsesImageTimer(file) && !_activity.UsesSequentialStayFallback(file)) return "停留";
        return file.OnCompletion switch
        {
            CompletionAction.Loop => "循环",
            CompletionAction.Stop => "停止",
            CompletionAction.HoldOnLastFrame => "停留",
            CompletionAction.BlackScreen => "切黑",
            CompletionAction.MainKeyVisual => "回主 KV",
            _ => "下一项",
        };
    }

    /// <summary>Small coloured file-type glyphs, following the prototype's fileTypeIcon().</summary>
    private void DrawKindIcon(Graphics g, Rectangle r, MediaFile file)
    {
        var (_, color) = FileTypeBadge.For(file);
        if (file.Kind == MediaKind.Audio)
        {
            using (var fill = new SolidBrush(ModernUi.Palette.IsHighContrast ? SystemColors.WindowText : Color.FromArgb(107, 75, 208))) g.FillEllipse(fill, r);
            var audioInk = ModernUi.Palette.IsHighContrast ? SystemColors.Window : Color.White;
            using var note = new SolidBrush(audioInk);
            using var pen = new Pen(audioInk, Math.Max(1.2F, r.Width / 14f));
            float stemX = r.Left + r.Width * 0.60f;
            g.DrawLine(pen, stemX, r.Top + r.Height * 0.26f, stemX, r.Top + r.Height * 0.66f);
            g.DrawLine(pen, stemX, r.Top + r.Height * 0.26f, r.Left + r.Width * 0.74f, r.Top + r.Height * 0.34f);
            g.FillEllipse(note, r.Left + r.Width * 0.34f, r.Top + r.Height * 0.56f, r.Width * 0.30f, r.Height * 0.24f);
            return;
        }
        Color tile = file.Kind switch
        {
            MediaKind.Video => Color.FromArgb(28, 43, 70),
            MediaKind.Image => Color.FromArgb(28, 53, 96),
            _ => color,
        };
        using (var path = RoundedBox(r, Math.Max(2, r.Width / 6)))
        using (var fill = new SolidBrush(tile))
            g.FillPath(fill, path);
        Color ink = file.Kind is MediaKind.Video or MediaKind.Image ? Color.FromArgb(127, 208, 255) : Color.White;
        using var glyphPen = new Pen(ink, Math.Max(1.2F, r.Width / 14f)) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        if (file.Kind == MediaKind.Video)
        {
            using var tri = new SolidBrush(ink);
            g.FillPolygon(tri, new[]
            {
                new PointF(r.Left + r.Width * 0.40f, r.Top + r.Height * 0.30f),
                new PointF(r.Left + r.Width * 0.40f, r.Top + r.Height * 0.70f),
                new PointF(r.Left + r.Width * 0.70f, r.Top + r.Height * 0.50f),
            });
        }
        else if (file.Kind == MediaKind.Image)
        {
            g.DrawLines(glyphPen, new[]
            {
                new PointF(r.Left + r.Width * 0.18f, r.Top + r.Height * 0.76f),
                new PointF(r.Left + r.Width * 0.42f, r.Top + r.Height * 0.50f),
                new PointF(r.Left + r.Width * 0.58f, r.Top + r.Height * 0.64f),
                new PointF(r.Left + r.Width * 0.82f, r.Top + r.Height * 0.40f),
            });
        }
        else
        {
            for (int i = 0; i < 3; i++)
            {
                float y = r.Top + r.Height * (0.34f + i * 0.17f);
                g.DrawLine(glyphPen, r.Left + r.Width * 0.26f, y, r.Left + r.Width * (i == 2 ? 0.56f : 0.74f), y);
            }
        }
    }

    private void DrawChevron(Graphics g, Rectangle r, bool up, bool hot)
    {
        if (hot)
        {
            using var fill = new SolidBrush(ModernUi.Palette.IsHighContrast ? SystemColors.Highlight : Blend(ModernUi.Background, ModernUi.Text, 0.08f));
            g.FillEllipse(fill, r);
        }
        using var pen = new Pen(hot && ModernUi.Palette.IsHighContrast ? SystemColors.HighlightText : hot ? ModernUi.Text : ModernUi.Muted, 1.8F) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        float cx = r.Left + r.Width / 2f, cy = r.Top + r.Height / 2f, dx = S(5), dy = S(3);
        g.DrawLines(pen, up
            ? new[] { new PointF(cx - dx, cy + dy), new PointF(cx, cy - dy), new PointF(cx + dx, cy + dy) }
            : new[] { new PointF(cx - dx, cy - dy), new PointF(cx, cy + dy), new PointF(cx + dx, cy - dy) });
    }

    internal static Color Blend(Color baseColor, Color overlay, float amount) => Color.FromArgb(
        (int)(baseColor.R + (overlay.R - baseColor.R) * amount),
        (int)(baseColor.G + (overlay.G - baseColor.G) * amount),
        (int)(baseColor.B + (overlay.B - baseColor.B) * amount));

    internal static GraphicsPath RoundedBox(Rectangle r, int radius)
    {
        int d = Math.Min(Math.Max(2, radius * 2), Math.Max(2, Math.Min(r.Width, r.Height)));
        var path = new GraphicsPath();
        path.AddArc(r.Left, r.Top, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Top, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.Left, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }
}
