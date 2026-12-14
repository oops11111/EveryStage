using EveryStage.Terminal.Data;

namespace EveryStage.Terminal.UI.Panels;

/// <summary>
/// The 文件库 card grid, laid out and drawn here rather than by a WinForms ListView (whose tile view did not
/// re-flow when the card size changed — cards overlapped or left wide gaps — and cannot reorder by drag).
///
/// Columns: as many cards of exactly <see cref="CardWidth"/> as fit, a fixed <see cref="Gap"/> between them
/// (cards keep their size; spare width stays at the right); the card height comes from <see cref="TileHeightFor"/>. Vertical scrolling
/// (wheel, scroll bar, keyboard). Selection: click, Ctrl+click, Shift+click, Ctrl+A, arrow keys. Dragging a
/// card shows an insertion bar and raises <see cref="ReorderRequested"/>; files dragged in from Explorer
/// still reach the owner's DragEnter/DragDrop. Cards are painted by the owner (<see cref="DrawCard"/>).
/// </summary>
internal sealed class MediaGrid : Control
{
    internal enum CardPart { Body, Completion, More }
    internal Func<Rectangle, Point, CardPart>? PartAt { get; set; }
    internal Func<MediaFile, string>? CompletionHint { get; set; }
    internal event Action<MediaFile>? CompletionRequested;

    public sealed class Item
    {
        public required MediaFile File { get; init; }
        public string Meta { get; set; } = "";
        public string ToolTip { get; set; } = "";
        public bool Unavailable { get; set; }
        public bool Selected { get; set; }
    }

    // FP-08: the item list is REPLACED, never mutated in place. Thumbnail passes run
    // continuations on pool threads (ConfigureAwait(false) upstream) that call VisibleItems()
    // while the UI thread rebuilds the list on search/filter/import — mutating one shared List
    // from both threads raced (torn reads / ArgumentOutOfRange mid-iteration, swallowed by the
    // pass's catch, leaving blank thumbnails until the next pass). A swap is atomic and every
    // reader works on the reference it first read, so any thread always sees one complete list.
    // Selection flags on the Item objects themselves are still only touched on the UI thread.
    private volatile List<Item> _items = new();
    private readonly VScrollBar _scrollBar = new() { Visible = false };
    private readonly ToolTip _toolTip = new() { InitialDelay = 600 };
    private readonly System.Windows.Forms.Timer _autoScroll = new() { Interval = 30 };
    private int _columns = 1;
    private int _cardWidth;
    private int _tileHeight;
    private int _scroll;
    private int _anchor = -1;          // Shift+click range start
    private int _focus = -1;           // keyboard position
    private Item? _hoverItem;
    private CardPart _hoverPart;
    private CardPart _pressedPart;
    private Point _mouseDown;
    private Item? _pressed;
    private bool _dragging;
    private int _insertAt = -1;        // drag insertion index (0..count)
    private Point _dragPoint;

    /// <summary>Gap between cards and around the grid, in logical pixels.</summary>
    public int Gap { get; set; } = 12;

    /// <summary>Card width (logical pixels) — the 小 / 中 / 大 setting.</summary>
    public int CardWidth
    {
        get => _cardWidthSetting;
        set { if (_cardWidthSetting != value) { _cardWidthSetting = value; Relayout(); } }
    }
    private int _cardWidthSetting = 180;

    /// <summary>Card height for a card width (both device pixels).</summary>
    public Func<int, int> TileHeightFor { get; set; } = width => width * 3 / 4;

    /// <summary>Paints one card into its rectangle.</summary>
    public event Action<Graphics, Item, Rectangle>? DrawCard;
    public event Action? ViewportChanged;
    public event Action? SelectionChanged;
    /// <summary>A plain left click on a card (not a Ctrl/Shift selection click, not the end of a drag).</summary>
    public event Action<Item, MouseEventArgs>? ItemClicked;
    public event Action<Item, MouseEventArgs>? ItemDoubleClicked;
    /// <summary>Enter on the focused card: preview it — the same action as a plain click, i.e.
    /// the owner decides preview vs. take-to-air. Deliberately NOT a double-click (FP-03): the
    /// keyboard must not inherit the mouse double-click's take-to-air meaning.</summary>
    public event Action<Item>? ItemPreviewRequested;
    /// <summary>Delete on the grid: remove the selection through the owner's usual confirm path.</summary>
    public event Action? DeleteRequested;
    /// <summary>Right click: the card under the pointer (null on empty space) and the point.</summary>
    public event Action<Item?, Point>? ContextMenuRequested;
    /// <summary>Drag to reorder: the cards being moved, and the card they go before (null: the end).</summary>
    public event Action<IReadOnlyList<Item>, Item?>? ReorderRequested;
    /// <summary>Whether dragging to reorder is allowed right now (e.g. not while a filter hides cards).</summary>
    public Func<bool>? CanReorder { get; set; }

    /// <summary>Drag-and-drop format of a card dragged out of the grid (the in-process <see cref="MediaFile"/>),
    /// e.g. onto a 监看 window.</summary>
    public const string DragFormat = "EveryStage.MediaFile";

    /// <summary>A drag was started while <see cref="CanReorder"/> said no (the owner explains why).</summary>
    public event Action<Point>? ReorderBlocked;

    public MediaGrid()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer
            | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
        TabStop = true;
        BackColor = ModernUi.Background;
        _scrollBar.Dock = DockStyle.Right;
        _scrollBar.ValueChanged += (_, _) =>
        {
            if (_scroll == _scrollBar.Value) return;
            _scroll = _scrollBar.Value;
            RefreshHover();
            Invalidate();
            ViewportChanged?.Invoke();
        };
        Controls.Add(_scrollBar);
        _autoScroll.Tick += (_, _) => AutoScrollStep();
        AccessibleName = "文件库";
        AccessibleRole = AccessibleRole.List;
    }

    public IReadOnlyList<Item> Items => _items;
    public IReadOnlyList<Item> SelectedItems
    {
        get
        {
            var items = _items;
            return items.Where(i => i.Selected).ToList();
        }
    }

    public IReadOnlyList<Item> VisibleItems()
    {
        // Read the list reference once: SetItems may swap it mid-call on the UI thread while
        // this runs on a pool-thread thumbnail continuation (FP-08) — the snapshot stays valid.
        var items = _items;
        var visible = new List<Item>();
        if (!Visible || ClientSize.Width <= 0 || ClientSize.Height <= 0) return visible;
        var viewport = new Rectangle(0, 0, ViewWidth, ClientSize.Height);
        for (int i = FirstVisible(); i < items.Count; i++)
        {
            var bounds = CardBounds(i);
            if (bounds.Top >= viewport.Bottom) break;
            if (bounds.IntersectsWith(viewport)) visible.Add(items[i]);
        }
        return visible;
    }

    public void SetItems(IEnumerable<Item> items)
    {
        // Keep the selection of files that are still listed. Build the new list first, then
        // swap the reference: readers on other threads keep seeing the old complete list
        // until the swap, never a half-cleared one (FP-08).
        var selected = _items.Where(i => i.Selected).Select(i => i.File.Id).ToHashSet();
        var list = new List<Item>();
        foreach (var item in items)
        {
            item.Selected = selected.Contains(item.File.Id);
            list.Add(item);
        }
        var focusedId = _focus >= 0 ? _items[_focus].File.Id : (Guid?)null;
        _items = list;
        _pressed = null;
        _anchor = _focus = focusedId.HasValue ? list.FindIndex(i => i.File.Id == focusedId) : -1;
        DescribeFocus();
        Relayout();
    }

    public void SelectOnly(Item? item)
    {
        foreach (var i in _items) i.Selected = ReferenceEquals(i, item);
        _anchor = _focus = item == null ? -1 : _items.IndexOf(item);
        DescribeFocus();
        Invalidate();
        SelectionChanged?.Invoke();
    }

    private int S(int v) => LogicalToDeviceUnits(v);
    private int ViewWidth => Math.Max(1, ClientSize.Width - (_scrollBar.Visible ? _scrollBar.Width : 0));
    private int ContentHeight
    {
        get
        {
            int count = _items.Count;
            return count == 0 ? 0 : S(Gap) + (count + _columns - 1) / _columns * (_tileHeight + S(Gap));
        }
    }

    private void Relayout()
    {
        if (IsDisposed) return;
        // Decide the scroll bar first (with it, the width shrinks): lay out without it, then with it if needed.
        _scrollBar.Visible = false;
        Measure();
        if (ContentHeight > ClientSize.Height)
        {
            _scrollBar.Visible = true;
            Measure();
        }
        int max = Math.Max(0, ContentHeight - ClientSize.Height);
        _scroll = Math.Clamp(_scroll, 0, max);
        _scrollBar.Minimum = 0;
        _scrollBar.LargeChange = Math.Max(1, ClientSize.Height);
        _scrollBar.SmallChange = Math.Max(1, _tileHeight / 3);
        _scrollBar.Maximum = Math.Max(0, ContentHeight - 1);
        _scrollBar.Value = Math.Min(_scroll, Math.Max(0, _scrollBar.Maximum - _scrollBar.LargeChange + 1));
        RefreshHover();
        Invalidate();
        ViewportChanged?.Invoke();

        void Measure()
        {
            int gap = S(Gap), width = ViewWidth - gap;
            _cardWidth = S(CardWidth);
            _columns = Math.Max(1, width / (_cardWidth + gap));
            // Too narrow for even one card: shrink it to fit rather than run past the edge.
            _cardWidth = Math.Max(S(60), Math.Min(_cardWidth, width - gap));
            _tileHeight = TileHeightFor(_cardWidth);
        }
    }

    /// <summary>The card rectangle of item <paramref name="index"/> in client coordinates.</summary>
    public Rectangle CardBounds(int index)
    {
        int gap = S(Gap), row = index / _columns, column = index % _columns;
        int x = gap + column * (_cardWidth + gap);
        return new Rectangle(x, gap + row * (_tileHeight + gap) - _scroll, _cardWidth, _tileHeight);
    }

    public Item? ItemAt(Point p) => HitTest(p).Item;

    private (Item? Item, int Index, CardPart Part) HitTest(Point p)
    {
        if (!ClientRectangle.Contains(p) || p.X >= ViewWidth) return (null, -1, CardPart.Body);
        var items = _items;
        for (int i = FirstVisible(); i < items.Count; i++)
        {
            var bounds = CardBounds(i);
            if (bounds.Top > ClientSize.Height) break;
            if (bounds.Contains(p)) return (items[i], i, PartAt?.Invoke(bounds, p) ?? CardPart.Body);
        }
        return (null, -1, CardPart.Body);
    }

    private int FirstVisible() => Math.Max(0, (_scroll - S(Gap)) / Math.Max(1, _tileHeight + S(Gap)) * _columns);

    public void EnsureVisible(Item item)
    {
        int index = _items.IndexOf(item);
        if (index < 0) return;
        var bounds = CardBounds(index);
        if (bounds.Top < 0) ScrollTo(_scroll + bounds.Top - S(Gap));
        else if (bounds.Bottom > ClientSize.Height) ScrollTo(_scroll + bounds.Bottom - ClientSize.Height + S(Gap));
    }

    private void ScrollTo(int value)
    {
        int max = Math.Max(0, ContentHeight - ClientSize.Height);
        value = Math.Clamp(value, 0, max);
        if (value == _scroll) return;
        _scroll = value;
        if (_scrollBar.Visible) _scrollBar.Value = Math.Min(_scroll, Math.Max(0, _scrollBar.Maximum - _scrollBar.LargeChange + 1));
        RefreshHover();
        Invalidate();
        ViewportChanged?.Invoke();
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        ViewportChanged?.Invoke();
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        Relayout();
    }

    protected override void OnDpiChangedAfterParent(EventArgs e)
    {
        base.OnDpiChangedAfterParent(e);
        Relayout();
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        ScrollTo(_scroll - e.Delta * Math.Max(S(40), _tileHeight / 2) / 120);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        // Snapshot the list: paint runs on the UI thread, but a thumbnail pass may be reading
        // VisibleItems on a pool thread at the same time — both must see one stable list (FP-08).
        var items = _items;
        var g = e.Graphics;
        g.Clear(BackColor == Color.Transparent ? ModernUi.Background : BackColor);
        for (int i = FirstVisible(); i < items.Count; i++)
        {
            var bounds = CardBounds(i);
            if (bounds.Top > ClientSize.Height) break;
            if (bounds.Bottom < 0 || !bounds.IntersectsWith(e.ClipRectangle)) continue;
            DrawCard?.Invoke(g, items[i], bounds);
            if (_dragging && items[i].Selected)
            {
                using var veil = new SolidBrush(Color.FromArgb(120, ModernUi.Background));
                g.FillRectangle(veil, bounds);
            }
        }
        if (Focused && ShowFocusCues && _focus >= 0 && _focus < items.Count)
            ControlPaint.DrawFocusRectangle(g, Rectangle.Inflate(CardBounds(_focus), 3, 3), ModernUi.Text, ModernUi.Background);
        if (_dragging && _insertAt >= 0) DrawInsertionBar(g);
    }

    private void DrawInsertionBar(Graphics g)
    {
        Rectangle anchor;
        int x;
        if (_insertAt < _items.Count)
        {
            anchor = CardBounds(_insertAt);
            x = anchor.Left - S(Gap) / 2;
        }
        else
        {
            anchor = CardBounds(_items.Count - 1);
            x = anchor.Right + S(Gap) / 2;
        }
        using var pen = new Pen(ModernUi.Accent, S(4)) { StartCap = System.Drawing.Drawing2D.LineCap.Round, EndCap = System.Drawing.Drawing2D.LineCap.Round };
        g.DrawLine(pen, x, anchor.Top + S(4), x, anchor.Bottom - S(4));
    }

    // ── Mouse ────────────────────────────────────────────────────────────────────────────────────

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        Focus();
        var (item, index, part) = HitTest(e.Location);
        if (e.Button == MouseButtons.Right)
        {
            if (item != null && !item.Selected) SelectOnly(item);
            ContextMenuRequested?.Invoke(item, e.Location);
            return;
        }
        if (e.Button != MouseButtons.Left) return;
        _pressed = null;
        if (item == null)
        {
            if ((ModifierKeys & (Keys.Control | Keys.Shift)) == 0) SelectOnly(null);
            return;
        }
        if ((ModifierKeys & Keys.Control) != 0)
        {
            item.Selected = !item.Selected;
            _anchor = _focus = index;
            DescribeFocus();
            Invalidate();
            SelectionChanged?.Invoke();
            return;
        }
        if ((ModifierKeys & Keys.Shift) != 0 && _anchor >= 0)
        {
            int from = Math.Min(_anchor, index), to = Math.Max(_anchor, index);
            for (int i = 0; i < _items.Count; i++) _items[i].Selected = i >= from && i <= to;
            _focus = index;
            DescribeFocus();
            Invalidate();
            SelectionChanged?.Invoke();
            return;
        }
        // A completion button edits just its own file, even during a multi-selection.
        _pressedPart = part;
        if (part == CardPart.Completion)
        {
            _pressed = item;
            return;
        }
        // A press on an already selected card keeps the multi-selection (it may be dragged as a group).
        if (!item.Selected) SelectOnly(item);
        else { _anchor = _focus = index; DescribeFocus(); }
        _pressed = item;
        _mouseDown = e.Location;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (!_dragging) UpdateHover(e.Location);
        if (_pressed == null || _pressedPart != CardPart.Body || e.Button != MouseButtons.Left) return;
        if (!_dragging)
        {
            var size = SystemInformation.DragSize;
            if (Math.Abs(e.X - _mouseDown.X) < size.Width && Math.Abs(e.Y - _mouseDown.Y) < size.Height) return;
            if (CanReorder?.Invoke() == false)
            {
                // No reordering now (filtered): the drag can only go somewhere else, e.g. a 监看 window.
                var file = _pressed.File;
                _pressed = null;
                var result = DoDragDrop(new DataObject(DragFormat, file), DragDropEffects.Copy);
                if (result == DragDropEffects.None && ClientRectangle.Contains(PointToClient(MousePosition))) ReorderBlocked?.Invoke(e.Location);
                return;
            }
            _dragging = true;
            Cursor = Cursors.SizeAll;
        }
        // Leaving the grid sideways turns the reorder drag into a drag to another control (a 监看 window).
        if (e.X < 0 || e.X > ClientSize.Width)
        {
            var file = _pressed.File;
            _pressed = null;
            _dragging = false;
            _insertAt = -1;
            _autoScroll.Stop();
            Cursor = Cursors.Default;
            Invalidate();
            DoDragDrop(new DataObject(DragFormat, file), DragDropEffects.Copy);
            return;
        }
        _dragPoint = e.Location;
        UpdateInsertion(e.Location);
        _autoScroll.Enabled = e.Y < S(40) || e.Y > ClientSize.Height - S(40);
    }

    private void UpdateInsertion(Point p)
    {
        int insert = _items.Count;
        for (int i = FirstVisible(); i < _items.Count; i++)
        {
            var bounds = CardBounds(i);
            if (bounds.Top > ClientSize.Height) break;
            // The row the pointer is in, then the card whose middle is to the right of it.
            if (p.Y > bounds.Bottom + S(Gap) / 2) continue;
            if (p.X < bounds.Left + bounds.Width / 2) { insert = i; break; }
            if (i % _columns == _columns - 1 || i == _items.Count - 1) { insert = i + 1; break; }
        }
        if (insert != _insertAt) { _insertAt = insert; Invalidate(); }
    }

    private void AutoScrollStep()
    {
        if (!_dragging) { _autoScroll.Stop(); return; }
        int step = S(18);
        if (_dragPoint.Y < S(40)) ScrollTo(_scroll - step);
        else if (_dragPoint.Y > ClientSize.Height - S(40)) ScrollTo(_scroll + step);
        UpdateInsertion(_dragPoint);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        var pressed = _pressed;
        bool dragged = _dragging;
        _pressed = null;
        _autoScroll.Stop();
        if (dragged)
        {
            _dragging = false;
            Cursor = Cursors.Default;
            int insert = _insertAt;
            _insertAt = -1;
            Invalidate();
            var moving = SelectedItems;
            // Insert before the first card at or after the insertion point that is not itself moving.
            Item? before = null;
            for (int i = Math.Max(0, insert); i < _items.Count; i++)
                if (!_items[i].Selected) { before = _items[i]; break; }
            if (moving.Count > 0 && insert >= 0) ReorderRequested?.Invoke(moving, before);
            return;
        }
        if (pressed == null || e.Button != MouseButtons.Left || (ModifierKeys & (Keys.Control | Keys.Shift)) != 0) return;
        var (item, index, part) = HitTest(e.Location);
        if (!ReferenceEquals(pressed, item) || part != _pressedPart) return;
        if (part == CardPart.Completion)
        {
            _focus = index;
            RequestCompletion(pressed);
            return;
        }
        if (part == CardPart.Body && pressed.Selected && SelectedItems.Count > 1) SelectOnly(pressed);
        if (part == CardPart.More) ContextMenuRequested?.Invoke(pressed, e.Location);
        else ItemClicked?.Invoke(pressed, e);
    }

    protected override void OnMouseDoubleClick(MouseEventArgs e)
    {
        base.OnMouseDoubleClick(e);
        var (item, _, part) = HitTest(e.Location);
        if (e.Button == MouseButtons.Left && item != null && part == CardPart.Body && _pressedPart == part
            && (ModifierKeys & (Keys.Control | Keys.Shift)) == 0) ItemDoubleClicked?.Invoke(item, e);
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        UpdateHover(new Point(-1, -1));
    }

    public bool IsHovered(Item item) => ReferenceEquals(item, _hoverItem);
    internal bool IsHovered(Item item, CardPart part) => IsHovered(item) && _hoverPart == part;

    private void RefreshHover()
    {
        if (_hoverItem != null && IsHandleCreated && !_dragging) UpdateHover(PointToClient(MousePosition), true);
    }

    private void UpdateHover(Point point, bool refresh = false)
    {
        var (item, _, part) = HitTest(point);
        if (!refresh && ReferenceEquals(item, _hoverItem) && _hoverPart == part) return;
        _hoverItem = item;
        _hoverPart = part;
        if (!_dragging) Cursor = part == CardPart.Body ? Cursors.Default : Cursors.Hand;
        _toolTip.SetToolTip(this, item == null ? "" : part switch
        {
            CardPart.Completion => CompletionHint?.Invoke(item.File) ?? "",
            CardPart.More => "更多操作 (Shift+F10)",
            _ => item.ToolTip,
        });
        Invalidate();
    }

    private void DescribeFocus()
    {
        if (CompletionHint == null) return;
        AccessibleDescription = _focus < 0 ? "方向键选择文件，Ctrl+L 切换播完后动作" :
            $"{Path.GetFileName(_items[_focus].File.SourcePath)}，{CompletionHint(_items[_focus].File)}";
        if (IsHandleCreated) AccessibilityNotifyClients(AccessibleEvents.DescriptionChange, -1);
    }

    private void RequestCompletion(Item item)
    {
        CompletionRequested?.Invoke(item.File);
        if (IsDisposed) return;
        DescribeFocus();
        RefreshHover();
        Invalidate();
    }

    // ── Keyboard ─────────────────────────────────────────────────────────────────────────────────

    protected override bool IsInputKey(Keys keyData) =>
        (keyData & Keys.KeyCode) is Keys.Left or Keys.Right or Keys.Up or Keys.Down or Keys.Home or Keys.End or Keys.PageUp or Keys.PageDown
        or Keys.Enter or Keys.Delete or Keys.Apps or Keys.F10
        || base.IsInputKey(keyData);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (_items.Count == 0) return;
        if (e.KeyData == (Keys.Control | Keys.L) && _focus >= 0 && CompletionRequested != null)
        {
            RequestCompletion(_items[_focus]);
            e.SuppressKeyPress = true;
            return;
        }
        if (e.KeyCode == Keys.A && e.Control)
        {
            foreach (var item in _items) item.Selected = true;
            Invalidate();
            SelectionChanged?.Invoke();
            e.Handled = true;
            return;
        }
        int rowsPerPage = Math.Max(1, ClientSize.Height / Math.Max(1, _tileHeight + S(Gap)));
        int current = Math.Max(0, _focus);
        int next = e.KeyCode switch
        {
            Keys.Left => current - 1,
            Keys.Right => current + 1,
            Keys.Up => current - _columns,
            Keys.Down => current + _columns,
            Keys.Home => 0,
            Keys.End => _items.Count - 1,
            Keys.PageUp => current - _columns * rowsPerPage,
            Keys.PageDown => current + _columns * rowsPerPage,
            _ => int.MinValue,
        };
        if (e.KeyCode == Keys.Enter && _focus >= 0)
        {
            ItemPreviewRequested?.Invoke(_items[_focus]);
            e.Handled = true;
            return;
        }
        if (e.KeyCode == Keys.Delete)
        {
            DeleteRequested?.Invoke();
            e.Handled = true;
            return;
        }
        if (e.KeyCode == Keys.Apps || (e.KeyCode == Keys.F10 && e.Shift))
        {
            // Keyboard equivalent of right-click: same menu, at the focused card, with the
            // card first selected exactly as a right-click selects it (FP-03). The ⋯ glyph is
            // painted, not a control, so there is no control to focus for this.
            int index = _focus >= 0 ? _focus : _items.FindIndex(item => item.Selected);
            if (index >= 0)
            {
                var item = _items[index];
                if (!item.Selected) SelectOnly(item);
                var bounds = CardBounds(index);
                ContextMenuRequested?.Invoke(item, new Point(bounds.Left + bounds.Width / 2, bounds.Top + bounds.Height / 2));
            }
            e.Handled = true;
            return;
        }
        if (next == int.MinValue) return;
        next = Math.Clamp(next, 0, _items.Count - 1);
        if (e.Shift && _anchor >= 0)
        {
            int from = Math.Min(_anchor, next), to = Math.Max(_anchor, next);
            for (int i = 0; i < _items.Count; i++) _items[i].Selected = i >= from && i <= to;
            _focus = next;
            DescribeFocus();
            Invalidate();
            SelectionChanged?.Invoke();
        }
        else SelectOnly(_items[next]);
        EnsureVisible(_items[next]);
        e.Handled = true;
    }

    protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
    protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _toolTip.Dispose();
            _autoScroll.Dispose();
        }
        base.Dispose(disposing);
    }
}
