using EveryStage.Terminal.ContentEngine;
using EveryStage.Terminal.Data;
using EveryStage.Terminal.Logging;
using EveryStage.Terminal.Playback;
using EveryStage.Terminal.StateMachine;

namespace EveryStage.Terminal.UI.Panels;

/// <summary>
/// PLANNING.md §8.2's 活动面板: "方案选择器（切换/另存为/新建）+ 活动列表（可折叠、拖拽排序、滚动）+
/// 输出状态条". Uses a <see cref="TreeView"/> for the activity/file hierarchy — collapse/expand and
/// scrolling come for free from the control; drag-to-reorder is NOT implemented (see this project's
/// README), only explicit 上移/下移 (move up/down) buttons, which get the same end result with far
/// less WinForms drag-and-drop-over-a-TreeView complexity to get wrong on a first, uncompiled pass.
///
/// "添加文件到活动" doesn't work by dragging from the 文件 panel (§11's "拖拽添加") because
/// <see cref="MainWindow"/> only shows one panel at a time — there's no moment where both panels are
/// visible to drag between. Instead this has its own "添加文件..." button that opens a picker over
/// the same <see cref="FileLibraryStore"/> the 文件 panel reads from.
///
/// Tracks playback as it advances (PLANNING.md §16第5项 "联动"): <see cref="OnFileStarted"/>
/// selects whichever tree node corresponds to the file <see cref="PlaybackEngine"/> just started
/// playing, so switching "下一项"/"上一项" from the floating preview window (or anything else that
/// advances playback) visibly moves the selection here too, instead of this panel silently staying
/// wherever it was last clicked — see <see cref="TryHighlightPlayingFile"/> for what this does and
/// doesn't cover.
///
/// The visible surface follows the reference mockup (页头 · 方案工具栏 · 活动节目单 · 播控条): each
/// activity is an <see cref="ActivityRowView"/>, the TreeView stays hidden as the selection/model
/// adapter, and the selection-dependent edits live in one menu (<see cref="_editMenu"/>) shown from
/// 「编辑 ▾」 and on right-click, instead of two rows of always-visible buttons.
/// </summary>
public sealed partial class ActivitiesPanel : UserControl, IActivityRowHost
{
    private readonly ScenarioStore _store;
    private readonly ScenarioRepository _repository;
    private readonly FileLibraryStore _library;
    // Not readonly — see AttachPlaybackEngine's own doc comment: PLANNING.md §5's runtime
    // monitor-hot-plug binding needs to replace this from null to a real PlaybackEngine well after
    // this panel is already constructed.
    private PlaybackEngine? _playback;
    private readonly FileOperationLogger _fileOpLog;
    private readonly OutputStateMachine _stateMachine;

    private readonly ComboBox _scenarioCombo;
    private readonly TreeView _tree;

    /// <summary>AP-06's header search box text — a pure presentation filter: <see cref="RefreshTree"/>
    /// builds the tree/rows from only the files whose names match, and clearing the text rebuilds
    /// the full list from the untouched scenario data. Never saved, never logged.</summary>
    private readonly TextBox _searchBox;
    private string _filterText = "";
    private bool IsFiltering => _filterText.Trim().Length > 0;

    /// <summary>Set only around the <see cref="RefreshTree"/> call a search keystroke makes, so
    /// that call skips the thumbnail-cache reset (see RefreshTree's own comment there).</summary>
    private bool _refreshForFilterChange;

    /// <summary>The file a Shift+Click range starts from (AP-07): the last file plain- or
    /// Ctrl+clicked. Stored as the <see cref="MediaFile"/> (data), not a TreeNode —
    /// <see cref="RefreshTree"/> rebuilds the nodes constantly and the anchor must survive that;
    /// it is resolved back to a node, in the current tree, when a range is made.</summary>
    private MediaFile? _multiSelectAnchorFile;

    /// <summary>The visible 活动节目单: one <see cref="ActivityRowView"/> per activity. <see cref="_tree"/>
    /// stays hidden as the selection/model adapter every editing handler reads via <see cref="GetSelection"/>.</summary>
    private readonly FlowLayoutPanel _activityRows;
    /// <summary>The row width <see cref="LayoutRows"/> last fitted, so a drag-resize that fires
    /// Resize repeatedly at the same width doesn't refit every row each time (P-07). Reset by
    /// <see cref="RefreshTree"/> whenever the rows themselves are rebuilt.</summary>
    private int _lastRowsLayoutWidth = -1;
    private readonly Label _activityCount;
    private readonly Label _emptyState;
    private readonly System.Windows.Forms.Timer _saveFeedbackTimer;

    /// <summary>Every selection-dependent edit, opened from the list header's「编辑 ▾」and as the
    /// right-click menu of a row or file. The *Button field names below predate this: they were
    /// always-visible buttons until the reference-design rework, and kept their names so the comments
    /// and handlers that refer to them stay valid.</summary>
    private readonly ContextMenuStrip _editMenu;
    private readonly ContextMenuStrip _scenarioMenu;
    private readonly ToolStripMenuItem _playSelectedItem;
    private readonly ToolStripMenuItem _renameActivityItem;
    private readonly ToolStripMenuItem _deleteActivityItem;
    private readonly ToolStripMenuItem _addFileButton;
    private readonly ToolStripMenuItem _documentSettingsButton;
    private readonly ToolStripMenuItem _batchPropertiesButton;
    private readonly ToolStripMenuItem _batchRemoveButton;
    private readonly ToolStripMenuItem _removeButton;
    private readonly ToolStripMenuItem _moveUpButton;
    private readonly ToolStripMenuItem _moveDownButton;
    private readonly ToolStripMenuItem _moveActivityUpItem;
    private readonly ToolStripMenuItem _moveActivityDownItem;
    private readonly ToolStripMenuItem _duplicateActivityItem;
    private readonly ToolStripMenuItem _moveFileToActivityItem;
    private readonly ToolStripMenuItem _musicCueItem;
    private readonly ToolStripMenuItem _transitionItem;
    private readonly ToolStripMenuItem _scaleModeItem;
    private readonly ToolStripMenuItem _audioOnlyItem;

    /// <summary>The background-music playlists, for the per-section music cue.</summary>
    public Func<IReadOnlyList<Playlist>>? Playlists { get; set; }

    // 「下一项」 run controls (FL-03): docked at the bottom of this page's list area — they used
    // to be borrowed by MainWindow into the 监看 column, which also stole ~130 px from the two
    // monitor windows there. They hide with this page now, no separate plug/unplug.
    private readonly Panel _runControls;
    private bool _editing;
    private readonly Label _nextName;
    private readonly RoundedActionButton _runNextButton;
    private readonly RoundedActionButton _runPreviousButton;
    private readonly RoundedActionButton _runPreviewButton;
    private readonly System.Windows.Forms.Timer _liveTimer;
    private (MediaFile? Live, PlaybackChannelState? State, bool Completed,
        MediaFile? Preview, PlaybackChannelState? PreviewState) _lastMonitorState;
    private readonly ToolTip _toolTip = new();

    /// <summary>The engine that drives the big screen (null while no extended display is bound). The
    /// run sheet's 「大屏播放中 / 下一项 / 已播」 follow it, or the Preview engine when it is null.</summary>
    public Func<PlaybackEngine?>? ProgramEngine { get; set; }
    internal Func<PlaybackEngine?>? PreviewMonitor { get; set; }

    /// <summary>Shows a toast in the main window (wired by MainWindow to its ToastStack; same pattern as
    /// SettingsPanel's). The delete flows in ActivitiesPanel.Scenarios.cs use it for the 10 s 撤销 offer
    /// after a scenario/activity is deleted. Null when not wired — deletions then behave exactly as
    /// before, just without the undo offer.</summary>
    public Func<string, ToastSeverity, ToastAction[], ToastNotification?>? ShowToast { get; set; }

    /// <summary>Run this item now: MainWindow puts it on the big screen (or in Preview without one).</summary>
    public event Action<Activity, int>? RunRequested;

    /// <summary>A file's 画面尺寸 override was edited and saved — MainWindow re-applies it
    /// live when that file (same Id) is on the big screen.</summary>
    public event Action<MediaFile>? FileScaleOverrideChanged;

    /// <summary>「仅播放音频」on a video file: MainWindow plays its audio track on the
    /// background-music channel, leaving the big screen and the queue untouched.</summary>
    public event Action<MediaFile>? AudioOnlyPlayRequested;

    /// <summary>Row thumbnails, keyed by kind + source path, built off the UI thread by
    /// <see cref="FilesPanel.BuildThumbnail"/> (the same readers and fallback tiles the 文件 page uses).</summary>
    private readonly Dictionary<string, Image> _thumbnails = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _thumbnailsRequested = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, bool> _thumbnailUnavailable = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string?> _thumbnailSourceKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly System.Windows.Forms.Timer _visibleFileCheckTimer = new() { Interval = 3000 };
    private bool _visibleFileCheckRunning;
    private int _thumbnailGeneration;

    /// <summary>File nodes Ctrl+Clicked into a multi-selection for "统一设置属性..." — see
    /// <see cref="OnTreeNodeMouseClick"/>. Deliberately separate from <see cref="TreeView.SelectedNode"/>
    /// (which every single-select-driven button above still reads via <see cref="GetSelection"/>,
    /// completely unaffected by this set): WinForms' <see cref="TreeView"/> has no built-in
    /// multi-select, and full owner-draw was rejected as more new/unverified surface than this
    /// project needs — same "reuse an established, simple control pattern over an unverified one"
    /// reasoning the former floating preview window's own doc comment on its step buttons (instead of
    /// a <see cref="TrackBar"/>) already used. Highlighted manually via each node's own
    /// <see cref="TreeNode.BackColor"/>/<see cref="TreeNode.ForeColor"/> rather than owner-draw.
    /// Only ever holds file nodes (<c>Tag is MediaFile</c>) — activity nodes can't be batch-edited.
    /// Cleared by <see cref="RefreshTree"/> (old <see cref="TreeNode"/> references go stale once the
    /// tree is rebuilt) and by any plain, non-Ctrl click anywhere in the tree. Shift+Click selects
    /// the range from <see cref="_multiSelectAnchorFile"/> to the clicked file instead (AP-07) —
    /// the set then drives 统一设置属性... / 批量移除 / 批量「移动到环节」 alike.</summary>
    private readonly HashSet<TreeNode> _multiSelectedFileNodes = new();

    public ActivitiesPanel(
        ScenarioStore store, ScenarioRepository repository, FileLibraryStore library,
        PlaybackEngine? playback, FileOperationLogger fileOpLog, OutputStateMachine stateMachine)
    {
        _store = store;
        _repository = repository;
        _library = library;
        _playback = playback;
        _fileOpLog = fileOpLog;
        _stateMachine = stateMachine;

        Dock = DockStyle.Fill;
        EnsureAtLeastOneScenario();

        // --- 页头：活动 · 方案 [▾] · N 个环节 …… ＋ 环节 · ＋ 添加文件 · ⋯ ---
        var header = new Panel { Dock = DockStyle.Top, Height = 48, BackColor = Color.Transparent };
        var title = ModernUi.SetForegroundRole(new Label { Text = "活动", AutoSize = true, Font = new Font(ModernUi.UiFontSemibold, 15F), BackColor = Color.Transparent }, UiForegroundRole.Text);
        var scenarioLabel = ModernUi.SetForegroundRole(new Label { Text = "方案", AutoSize = true, BackColor = Color.Transparent }, UiForegroundRole.Muted);
        _scenarioCombo = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 200 };
        ModernUi.StyleComboBox(_scenarioCombo);
        _scenarioCombo.SelectedIndexChanged += OnScenarioComboChanged;
        _activityCount = ModernUi.SetForegroundRole(new Label { AutoSize = true, BackColor = Color.Transparent }, UiForegroundRole.Muted);
        _saveFeedbackTimer = new System.Windows.Forms.Timer { Interval = 2500 };
        _saveFeedbackTimer.Tick += (_, _) => { _saveFeedbackTimer.Stop(); UpdateCountLabel(); };
        var addSectionButton = ActionButton("＋ 环节", OnNewActivity, width: 84);
        var addFileButton = ActionButton("＋ 添加文件", OnAddFile, width: 104);
        var checkButton = ActionButton("开演前检查", () => RunPreShowCheck(requestedByOperator: true), width: 100);

        // AP-06's filter box and AP-08's visible edit entry, both part of the header's right
        // cluster. Typing filters immediately (TextChanged → RefreshTree, presentation only);
        // Esc while the box has focus clears it — claimed in ProcessCmdKey, one level before
        // MainWindow's Esc handling would see the key. The edit button shows the SAME
        // _editMenu a row right-click shows (built further down; the click only ever runs
        // after this constructor has finished), through the shared ShowEditMenu path.
        _searchBox = ModernUi.SetBackgroundRole(ModernUi.SetForegroundRole(new TextBox
        {
            Width = 140,
            BorderStyle = BorderStyle.FixedSingle,
            Font = new Font(ModernUi.UiFont, 10F),
            PlaceholderText = "搜索文件",
            AccessibleName = "搜索文件",
        }, UiForegroundRole.Text), UiBackgroundRole.SurfaceRaised);
        _searchBox.TextChanged += (_, _) => OnSearchTextChanged();
        RoundedActionButton? editMenuButton = null;
        editMenuButton = ActionButton("编辑 ▾", () => ShowEditMenu(editMenuButton!, new Point(0, editMenuButton!.Height)), width: 80);
        var scenarioMenu = _scenarioMenu = ModernUi.CreateThemedMenu(this);
        scenarioMenu.Items.Add("新建方案...", null, (_, _) => OnNewScenario());
        scenarioMenu.Items.Add("保存方案", null, (_, _) => OnSaveScenario());
        scenarioMenu.Items.Add("方案另存为...", null, (_, _) => OnSaveAsScenario());
        scenarioMenu.Items.Add("删除方案", null, (_, _) => OnDeleteScenario());
        scenarioMenu.Items.Add(new ToolStripSeparator());
        var expandAllItem = new ToolStripMenuItem("全部展开 / 收起", null, (_, _) => OnToggleExpandAll());
        scenarioMenu.Items.Add(expandAllItem);
        scenarioMenu.Opening += (_, _) =>
        {
            scenarioMenu.BackColor = ModernUi.Surface;
            foreach (ToolStripItem item in scenarioMenu.Items) item.ForeColor = ModernUi.Text;
            expandAllItem.Text = CurrentScenario?.Activities.Any(a => !a.IsCollapsed) == true ? "全部收起" : "全部展开";
        };
        RoundedActionButton? moreButton = null;
        moreButton = ActionButton("⋯", () => scenarioMenu.Show(moreButton!, new Point(0, moreButton!.Height)), width: 40);
        _toolTip.SetToolTip(moreButton, "方案：新建 / 保存 / 另存为 / 删除；全部展开或收起");
        _toolTip.SetToolTip(addFileButton, "从文件库添加到所选环节");
        _toolTip.SetToolTip(checkButton, "检查方案里每个文件是否存在、能否读取、格式是否支持（打开方案时也会自动检查）");
        _toolTip.SetToolTip(_searchBox, "按文件名过滤活动，只显示命中的文件（Esc 清除；过滤不改数据）");
        _toolTip.SetToolTip(editMenuButton, "编辑选中的环节 / 文件（也可以右键点行，或按菜单键）");
        header.Controls.AddRange(new Control[] { title, scenarioLabel, _scenarioCombo, _activityCount, checkButton, addSectionButton, addFileButton, editMenuButton, moreButton, _searchBox });

        // AP-12: the header's tab order — search → scenario → check → + section → + file →
        // edit → scenario menu — and the containers carry the sequence on below (rows, then
        // the detail panel). Only this top level is pinned here; each container's internals
        // keep an order of their own.
        header.TabIndex = 0;
        _searchBox.TabIndex = 0;
        _scenarioCombo.TabIndex = 1;
        checkButton.TabIndex = 2;
        addSectionButton.TabIndex = 3;
        addFileButton.TabIndex = 4;
        editMenuButton!.TabIndex = 5;
        moreButton.TabIndex = 6;
        _detailPanel.TabIndex = 2; // _activityRows gets its 1 where it is built, further down
        var editMode = new RoundedActionButton { Text = "编排", Width = 60, Height = 34 };
        var runMode = new RoundedActionButton { Text = "播控", Width = 60, Height = 34 };
        ModernUi.StyleButton(editMode);
        ModernUi.StyleButton(runMode, primary: true);
        header.Controls.AddRange(new Control[] { editMode, runMode });
        void SetMode(bool editing)
        {
            _editing = editing;
            ModernUi.StyleButton(editMode, primary: editing);
            ModernUi.StyleButton(runMode, primary: !editing);
            _playSelectedItem.Text = editing ? "预览所选" : "▶ 从这里开始播";
            _activityRows.SuspendLayout();
            try
            {
                _runControls.Visible = !editing;
                LayoutHeader();
                UpdateDetailPanelVisibility();
            }
            finally { _activityRows.ResumeLayout(true); }
            _activityRows.PerformLayout();
            RefreshCardStyles();
        }

        void LayoutHeader()
        {
            int S(int x) => LogicalToDeviceUnits(x);
            int gap = S(6), cy = S(21), w = header.ClientSize.Width;
            header.Height = S(_editing ? 86 : 48);
            title.Location = new Point(0, cy - title.Height / 2);
            scenarioLabel.Location = new Point(title.Right + gap * 2, cy - scenarioLabel.Height / 2);
            int right = w;
            void Right(Control c, int center)
            {
                right -= c.Width;
                c.Location = new Point(right, center - c.Height / 2);
                right -= gap;
            }
            Right(runMode, cy);
            Right(editMode, cy);
            Right(moreButton, cy);
            int left = scenarioLabel.Right + gap;
            int room = Math.Max(1, right - left);
            _scenarioCombo.SetBounds(left, cy - _scenarioCombo.Height / 2, Math.Min(S(220), room), _scenarioCombo.Height);
            _activityCount.Location = new Point(_scenarioCombo.Right + gap, cy - _activityCount.Height / 2);
            _activityCount.Visible = _activityCount.Right <= right - S(136);
            int searchLeft = _activityCount.Visible ? _activityCount.Right + gap : _scenarioCombo.Right + gap;
            _searchBox.Visible = right - searchLeft >= S(90) || _editing;
            if (_editing)
            {
                right = w;
                cy = S(63);
                Right(editMenuButton, cy);
                Right(addFileButton, cy);
                Right(addSectionButton, cy);
                Right(checkButton, cy);
                searchLeft = 0;
            }
            _searchBox.SetBounds(searchLeft, cy - _searchBox.Height / 2, Math.Max(1, right - searchLeft), _searchBox.Height);
            checkButton.Visible = addSectionButton.Visible = addFileButton.Visible = editMenuButton.Visible = _editing;
        }
        header.Resize += (_, _) => LayoutHeader();

        // --- 编辑菜单：「编辑 ▾」按钮与行/文件的右键菜单共用同一个菜单 ---
        // These used to be two always-visible rows of 14 buttons above the list, which the reference
        // design doesn't have. Each item's enabled state still comes from UpdateButtonStates, and each
        // still calls the exact same handler it did as a button.
        _playSelectedItem = new ToolStripMenuItem("▶ 从这里开始播") { Enabled = false };
        _playSelectedItem.Click += (_, _) => PlaySelectedActivity();
        _renameActivityItem = new ToolStripMenuItem("重命名环节...") { Enabled = false };
        _renameActivityItem.Click += (_, _) => OnRenameActivity();
        _deleteActivityItem = new ToolStripMenuItem("删除环节") { Enabled = false };
        _deleteActivityItem.Click += (_, _) => OnDeleteActivity();
        _addFileButton = new ToolStripMenuItem("添加文件...") { Enabled = false };
        _addFileButton.Click += (_, _) => OnAddFile();
        // AP-10 （属性双轨收敛）: the per-file 属性 dialogs that used to hang off this menu —
        // 播放方式... / 音频属性... / 淡入淡出... / 停留时长... / 完成后动作... — are retired.
        // The 详情面板 (ActivitiesPanel.Details.cs) edits every one of those in place through
        // the same Apply* tails in ActivitiesPanel.Editing.cs, so the menu copies were a
        // second, divergent track for the same properties. What stays, and why: 进入这一项的
        // 过场 (DEV-04(2) added an in-place editor to the panel too — the menu entry stays
        // as the second path to the same value, like the panel's other duplicated edits)
        // and 文档播放设置... (the panel only offers a button that opens this very dialog
        // — it is not an in-place editor, so by the "只读/间接展示不算覆盖" rule the menu
        // entry is the real one and stays).
        // PDF / Word / presentation playback settings (reading mode, page range, editor, native/static…).
        _documentSettingsButton = new ToolStripMenuItem("文档播放设置...") { Enabled = false };
        _documentSettingsButton.Click += (_, _) => OnEditDocumentSettings();
        // Enabled once 2+ file nodes are Ctrl+Click multi-selected — see _multiSelectedFileNodes'
        // own doc comment. Unlike every other button in this bar, this one is NOT driven by
        // GetSelection()/_tree.SelectedNode at all.
        _batchPropertiesButton = new ToolStripMenuItem("统一设置属性...") { Enabled = false };
        _batchPropertiesButton.Click += (_, _) => OnEditBatchProperties();
        // AP-07's batch twin of 移除文件, right beside 统一设置属性...: same multi-selection,
        // same "no confirmation, one undo toast" rule as the single remove (AP-02) — the item's
        // text carries the live count, set in UpdateButtonStates.
        _batchRemoveButton = new ToolStripMenuItem("批量移除") { Enabled = false };
        _batchRemoveButton.Click += (_, _) => OnRemoveFilesBatch();
        _removeButton = new ToolStripMenuItem("移除文件") { Enabled = false };
        _removeButton.Click += (_, _) => OnRemoveFile();
        _moveUpButton = new ToolStripMenuItem("上移") { Enabled = false };
        _moveUpButton.Click += (_, _) => MoveSelectedFile(-1);
        _moveDownButton = new ToolStripMenuItem("下移") { Enabled = false };
        _moveDownButton.Click += (_, _) => MoveSelectedFile(1);
        // Activity-level twins of 上移/下移 (AP-03a): activity order IS the running order, and
        // before these the only fix for a wrong section order was delete-and-rebuild.
        _moveActivityUpItem = new ToolStripMenuItem("上移环节") { Enabled = false };
        _moveActivityUpItem.Click += (_, _) => MoveSelectedActivity(-1);
        _moveActivityDownItem = new ToolStripMenuItem("下移环节") { Enabled = false };
        _moveActivityDownItem.Click += (_, _) => MoveSelectedActivity(1);
        // Deep-copies the selected activity right after itself (AP-04) — CloneActivity, shared
        // with 另存为, see OnDuplicateActivity.
        _duplicateActivityItem = new ToolStripMenuItem("复制环节") { Enabled = false };
        _duplicateActivityItem.Click += (_, _) => OnDuplicateActivity();
        // 「移动到环节」: moves the selected file to another activity of this scenario, object
        // and properties intact (AP-03b; filled when the submenu opens, like 背景音乐/过场 below).
        _moveFileToActivityItem = new ToolStripMenuItem("移动到环节") { Enabled = false };
        _moveFileToActivityItem.DropDownItems.Add(new ToolStripMenuItem("(placeholder)"));
        _moveFileToActivityItem.DropDownOpening += (_, _) => FillMoveFileToActivityMenu();
        _editMenu = ModernUi.CreateThemedMenu(this);
        // 「进入本环节时的背景音乐」: keep / fade out / switch to a playlist (filled when the menu opens).
        _musicCueItem = new ToolStripMenuItem("进入本环节时的背景音乐") { Enabled = false };
        _musicCueItem.DropDownItems.Add(new ToolStripMenuItem("(placeholder)"));
        _musicCueItem.DropDownOpening += (_, _) => FillMusicCueMenu();
        // 「进入这一项的过场」: 默认 / 直切 / 叠化 / 经黑场 for the selected item.
        _transitionItem = new ToolStripMenuItem("进入这一项的过场") { Enabled = false };
        _transitionItem.DropDownItems.Add(new ToolStripMenuItem("(placeholder)"));
        _transitionItem.DropDownOpening += (_, _) => FillTransitionMenu();
        // 「画面尺寸」: per-file override for video/image, null follows the global setting;
        // filled when the submenu opens, like 过场 above.
        _scaleModeItem = new ToolStripMenuItem("画面尺寸") { Enabled = false };
        _scaleModeItem.DropDownItems.Add(new ToolStripMenuItem("(placeholder)"));
        _scaleModeItem.DropDownOpening += (_, _) => FillScaleMenu(_scaleModeItem);
        // 「仅播放音频」: video only; an action — plays the audio track as background music.
        _audioOnlyItem = new ToolStripMenuItem("仅播放音频") { Enabled = false };
        _audioOnlyItem.Click += (_, _) => PlayAudioOnly();
        // Grouped by kind (AP-10's regrouping): run / section structure / per-item settings
        // the panel doesn't edit in place / file order & placement / batch.
        _editMenu.Items.AddRange(new ToolStripItem[]
        {
            _playSelectedItem, new ToolStripSeparator(),
            _addFileButton, _renameActivityItem, _duplicateActivityItem,
            _moveActivityUpItem, _moveActivityDownItem, _deleteActivityItem, new ToolStripSeparator(),
            _musicCueItem, _transitionItem, _scaleModeItem, _audioOnlyItem, _documentSettingsButton, new ToolStripSeparator(),
            _moveUpButton, _moveDownButton, _moveFileToActivityItem, _removeButton, new ToolStripSeparator(),
            _batchPropertiesButton, _batchRemoveButton,
        });
        _editMenu.Opening += (_, _) => UpdateButtonStates();

        _tree = new TreeView
        {
            Dock = DockStyle.Fill,
            BackColor = ModernUi.Background,
            ForeColor = ModernUi.Text,
            BorderStyle = BorderStyle.None,
            LineColor = ModernUi.Border,
            ItemHeight = 62,
            Indent = 0,
            DrawMode = TreeViewDrawMode.OwnerDrawText,
            ShowLines = false,
            ShowRootLines = false,
            HideSelection = false,
        };
        _tree.DrawNode += DrawActivityNode;
        _tree.AfterSelect += (_, _) => { UpdateButtonStates(); RefreshCardStyles(); RefreshFileDetails(); };
        _tree.NodeMouseDoubleClick += OnNodeDoubleClick;
        _tree.NodeMouseClick += OnTreeNodeMouseClick;
        // Activity.IsCollapsed (PLANNING.md §6/§11's "可折叠") until now was collected (cloned by
        // OnSaveAsScenario) but never actually driven the tree either way: RefreshTree unconditionally
        // expanded every activity node regardless of this field, and nothing ever wrote a user's
        // manual collapse/expand back into it — so it silently reverted on the very next RefreshTree
        // call, which happens after nearly every edit in this panel (add/remove/move file, edit
        // play mode, etc.). AfterCollapse/AfterExpand only ever fire for a real toggle on a node
        // that's already part of this TreeView — RefreshTree's own Collapse()/Expand() calls happen
        // on a freshly-constructed, not-yet-added TreeNode, so they don't loop back into this handler.
        _tree.AfterCollapse += (_, e) => OnActivityCollapseStateChanged(e.Node, collapsed: true);
        _tree.AfterExpand += (_, e) => OnActivityCollapseStateChanged(e.Node, collapsed: false);
        // Never shown: it is only the selection/model adapter behind the ActivityRowView list below.
        _tree.Visible = false;

        // --- 列标题 + 节目单 ---
        var columnHeader = new Panel { Dock = DockStyle.Top, Height = 26, BackColor = Color.Transparent };
        columnHeader.Paint += (_, e) =>
        {
            var c = ActivityRowView.ColumnsFor(RowWidth(), LogicalToDeviceUnits);
            using var font = new Font(ModernUi.UiFont, 8.5F);
            void Draw(string text, int x) => TextRenderer.DrawText(e.Graphics, text, font, new Point(x, (columnHeader.Height - font.Height) / 2), ModernUi.Muted);
            Draw("序号", c.Number);
            Draw("画面", c.Thumb);
            Draw("名称", c.Name);
            if (c.Wide) { Draw("时长", c.Duration); Draw("结束后", c.After); }
            Draw("状态", c.Status);
        };
        columnHeader.Resize += (_, _) => columnHeader.Invalidate();

        _activityRows = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoScroll = true,
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            Padding = new Padding(0, 0, 0, 12),
            BackColor = Color.Transparent,
        };
        _activityRows.TabIndex = 1; // AP-12: after the header (0), before the detail panel (2)
        _activityRows.Resize += (_, _) =>
        {
            LayoutRows();
            columnHeader.Invalidate();
        };
        _emptyState = ModernUi.SetForegroundRole(new Label
        {
            Text = "这个方案还没有环节\r\n点右上角「＋ 环节」开始编排活动",
            Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter,
            BackColor = Color.Transparent, Visible = false,
        }, UiForegroundRole.Muted);

        // --- 下一项 run controls (FL-03: docked at the bottom of this page, list width only).
        // The strip is monitor chrome, so it keeps the monitor's dark palette in every theme
        // (see MonitorChromePanel): its text is light, and a light page background behind it
        // would make the next-item name unreadable. ---
        _runControls = new MonitorChromePanel { Height = 128, Dock = DockStyle.Bottom };
        ModernUi.SetBackgroundRole(_runControls, UiBackgroundRole.Background);
        var nextCaption = new Badge("下一项");
        _nextName = ModernUi.SetForegroundRole(new Label { AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft, BackColor = Color.Transparent, Font = new Font(ModernUi.UiFont, 9.5F) }, UiForegroundRole.Text);
        _runNextButton = ActionButton("下一项 · 从头投放", GoNext, primary: true, height: 38);
        _runNextButton.AccessibleName = "下一项，从头投放";
        _runPreviousButton = ActionButton("◀ 上一项", GoPrevious, height: 34);
        _runPreviewButton = ActionButton("预览下一项", PreviewNext, height: 34);
        _toolTip.SetToolTip(_runNextButton, "从头投放标明的下一项，不沿用预览进度或暂停状态");
        _toolTip.SetToolTip(_runPreviousButton, "回到上一项");
        _toolTip.SetToolTip(_runPreviewButton, "先在预览里看下一项，不上大屏");
        _runControls.Controls.AddRange(new Control[] { nextCaption, _nextName, _runNextButton, _runPreviousButton, _runPreviewButton });
        // Size the strip in the page's Layout event, before WinForms docks it. Changing
        // Height in the strip's own Layout leaves its Top based on the previous height
        // for one layout pass, so the list can cover the buttons after a width change.
        Layout += (_, _) =>
        {
            if (_editing) return;
            int S(int value) => LogicalToDeviceUnits(value);
            int w = DisplayRectangle.Width, gap = S(6), line = S(24);
            int badge = nextCaption.PreferredWidth;
            bool wrap = w < S(510);
            int y = wrap ? line + gap : gap;
            int nextWidth = Math.Min(S(140), w * 42 / 100);
            int previewWidth = Math.Min(S(104), w * 30 / 100);
            _runNextButton.SetBounds(w - nextWidth, y, nextWidth, S(38));
            _runPreviewButton.SetBounds(_runNextButton.Left - gap - previewWidth, y, previewWidth, S(38));
            int prevWidth = Math.Min(S(88), Math.Max(1, _runPreviewButton.Left - gap));
            _runPreviousButton.SetBounds(_runPreviewButton.Left - gap - prevWidth, y, prevWidth, S(38));
            int textY = wrap ? 0 : y + S(7);
            nextCaption.SetBounds(0, textY + S(3), badge, S(18));
            _nextName.SetBounds(badge + gap, textY, Math.Max(1, (wrap ? w : _runPreviousButton.Left - gap) - badge - gap), line);
            int height = _runNextButton.Bottom + gap;
            if (_runControls.Height != height) _runControls.Height = height;
        };

        // Repaint when what is live changes (Program advances on its own, or output stops).
        _liveTimer = new System.Windows.Forms.Timer { Interval = 400 };
        _liveTimer.Tick += (_, _) =>
        {
            if (Parent == null || !Visible) return;
            // A Take can swap window roles even when automatic cueing is off.
            if (PreviewMonitor?.Invoke() is { } monitor) AttachPlaybackEngine(monitor);
            var engine = LiveEngine;
            var live = engine?.CurrentFile;
            var preview = _playback?.CurrentFile;
            var monitors = (live, engine?.State, engine?.IsCompleted == true, preview, _playback?.State);
            if (monitors != _lastMonitorState)
            {
                _lastMonitorState = monitors;
                RefreshCardStyles();
            }
            else if (live != null || preview != null)
            {
                // Progress can move in two different sections. Leave all unrelated rows alone.
                foreach (var row in _activityRows.Controls.OfType<ActivityRowView>())
                    if ((live != null && row.Activity.Files.Contains(live)) ||
                        (preview != null && row.Activity.Files.Contains(preview))) row.Invalidate();
            }
            if (!_editing) CheckNextPreview?.Invoke();
        };
        _liveTimer.Start();
        _visibleFileCheckTimer.Tick += (_, _) => _ = RefreshVisibleFileStatesAsync();
        _visibleFileCheckTimer.Start();

        BuildDetailPanel();

        // Dock order: the last Top control added sits highest, so the header goes in last.
        // Both Fill controls must leave space for the bottom run bar in playback mode
        // or the right-hand details pane in edit mode. Docking runs in reverse order.
        Controls.Add(_activityRows);
        Controls.Add(_emptyState);
        Controls.Add(_runControls);
        Controls.Add(_detailPanel);
        Controls.Add(_tree);
        Controls.Add(columnHeader);
        Controls.Add(header);
        editMode.Click += (_, _) => SetMode(true);
        runMode.Click += (_, _) => SetMode(false);
        LayoutHeader();

        if (_playback != null) _playback.FileStarted += OnFileStarted;
        _stateMachine.StateChanged += OnStateChanged;

        RefreshScenarioCombo();
        RefreshTree();

        RoundedActionButton ActionButton(string text, Action onClick, bool primary = false, int width = 84, int height = 34)
        {
            var button = new RoundedActionButton { Text = text, Width = width, Height = height, Margin = new Padding(3, 2, 3, 0) };
            ModernUi.StyleButton(button, primary: primary);
            button.Click += (_, _) => onClick();
            return button;
        }
    }

    /// <summary>PLANNING.md §5's runtime monitor-hot-plug binding — called (at most once) from
    /// <c>MainWindow.AttachPlaybackEngine</c>, itself called from
    /// <c>TerminalApplicationContext.HandleDisplaySettingsChanged</c> when a display shows up after
    /// this Terminal already started with none bound. Sets the now-mutable <see cref="_playback"/>
    /// field and subscribes <see cref="PlaybackEngine.FileStarted"/> — the same conditional
    /// subscription this constructor already performs, now unconditional since
    /// <paramref name="playback"/> is guaranteed non-null here. Every other <see cref="_playback"/>
    /// usage in this class (<see cref="OnNodeDoubleClick"/>, this class's own <see cref="Dispose"/>)
    /// already reads the field itself rather than a value captured once at construction, so nothing
    /// else needs updating for the field to start actually working.</summary>
    /// <summary>Idempotent, and unsubscribes the previous engine first. Today Program.cs only
    /// ever reaches this once (OnDisplaySettingsChanged re-binds only while _overlay is still
    /// null, and _overlay stays non-null once bound), so a second call is currently unreachable
    /// - but FilesPanel.AttachPlaybackEngine already guards the same way, and the moment that
    /// binding guard is relaxed for monitor hot-swap this panel would silently double-subscribe
    /// while FilesPanel stayed correct. Two of three implementations diverging is exactly the
    /// shape that makes "every file plays twice" hard to track down.</summary>
    public void AttachPlaybackEngine(PlaybackEngine playback)
    {
        if (ReferenceEquals(_playback, playback)) return;
        if (_playback != null) _playback.FileStarted -= OnFileStarted;
        _playback = playback;
        _playback.FileStarted += OnFileStarted;
    }

    /// <summary>Double-click: run from this item (an activity node runs from its first item).</summary>
    private void OnNodeDoubleClick(object? sender, TreeNodeMouseClickEventArgs e)
    {
        void Play(Activity group, int index)
        {
            if (_editing) PreviewRequested?.Invoke(group, index);
            else RunRequested?.Invoke(group, index);
        }
        if (e.Node.Tag is Activity activity)
        {
            if (FirstRunnable(activity, 0) is int first) Play(activity, first);
        }
        else if (e.Node.Tag is MediaFile file && e.Node.Parent?.Tag is Activity owningActivity)
        {
            int index = owningActivity.Files.IndexOf(file);
            if (index >= 0) Play(owningActivity, index);
        }
    }

    /// <summary>Ctrl+Click toggles a FILE node in/out of <see cref="_multiSelectedFileNodes"/>; any
    /// other click (no Ctrl, or on an activity node) clears the whole set — same "plain click starts a
    /// fresh selection" behavior most multi-select UIs use. Runs independently of the TreeView's own
    /// built-in single-selection handling (which still changes <see cref="TreeView.SelectedNode"/> on
    /// every click, Ctrl or not — <see cref="GetSelection"/> and every single-select-driven button
    /// keep reading that as before, unaffected by this method).</summary>
    private void OnTreeNodeMouseClick(object? sender, TreeNodeMouseClickEventArgs e)
    {
        if (e.Node.Tag is MediaFile file && Control.ModifierKeys.HasFlag(Keys.Control))
        {
            _multiSelectAnchorFile = file;
            SetMultiNodeSelected(e.Node, !_multiSelectedFileNodes.Contains(e.Node));
        }
        else
        {
            if (e.Node.Tag is MediaFile plainFile) _multiSelectAnchorFile = plainFile;
            ClearMultiSelection();
        }
        UpdateButtonStates();
        RefreshCardStyles();
    }

    /// <summary>Adds/removes one node to/from the multi-selection, keeping the node's own
    /// highlight colors in step (the rows paint their ✓ marker off the set itself; the colors
    /// are for the hidden tree's own bookkeeping, same as before AP-07 factored this out).</summary>
    private void SetMultiNodeSelected(TreeNode node, bool selected)
    {
        if (selected)
        {
            _multiSelectedFileNodes.Add(node);
            node.BackColor = SystemColors.Highlight;
            node.ForeColor = SystemColors.HighlightText;
        }
        else
        {
            _multiSelectedFileNodes.Remove(node);
            node.BackColor = _tree.BackColor;
            node.ForeColor = _tree.ForeColor;
        }
    }

    /// <summary>Shift+Click range selection (AP-07): the multi-selection becomes every file
    /// from <see cref="_multiSelectAnchorFile"/> to <paramref name="target"/> in the tree's
    /// flat order (across activities — the same order the rows present), replacing the
    /// previous set, Explorer-anchor style. The anchor itself does not move on a Shift+Click,
    /// so repeated Shift+Clicks re-range from the same start. With no live anchor — never
    /// set, or its file has since left the tree — the "range" is just the clicked file.</summary>
    private void SelectFileRange(MediaFile target)
    {
        var flat = new List<TreeNode>();
        foreach (TreeNode activityNode in _tree.Nodes)
            foreach (TreeNode fileNode in activityNode.Nodes)
                flat.Add(fileNode);
        int to = flat.FindIndex(node => ReferenceEquals(node.Tag, target));
        if (to < 0) return;
        int from = _multiSelectAnchorFile is { } anchor
            ? flat.FindIndex(node => ReferenceEquals(node.Tag, anchor))
            : -1;
        if (from < 0) from = to;
        ClearMultiSelection();
        for (int i = Math.Min(from, to); i <= Math.Max(from, to); i++)
            SetMultiNodeSelected(flat[i], true);
    }

    /// <summary>设置 「单击即上屏」: a plain click on an item runs it (as a double-click does otherwise).</summary>
    public Func<bool>? ClickTakesToAir { get; set; }

    internal Action<Activity, int>? PreviewRequested { get; set; }
    internal Action? CheckNextPreview { get; set; }
    internal (MediaFile Live, Activity Activity, MediaFile Next)? NextCue { get; private set; }

    /// <summary>DEV-15: the scenario's activities changed (add / remove / clear) — the host
    /// window re-checks the first-run empty state. Wired by MainWindow; null in standalone use.</summary>
    public Action? ContentChanged { get; set; }

    /// <summary>Selects the node (and drives the Shift/Ctrl multi-selection) without running it —
    /// the right-click menu path and the drag-grip press use this (FL-06): opening a menu or
    /// starting a drag must not put the item on air in 「单击即上屏」 mode.</summary>
    private void SelectCardNode(TreeNode node)
    {
        _tree.SelectedNode = node;
        var modifiers = Control.ModifierKeys;
        if (node.Tag is MediaFile file && modifiers.HasFlag(Keys.Shift) && !modifiers.HasFlag(Keys.Control))
        {
            SelectFileRange(file);
            UpdateButtonStates();
        }
        else if (node.Tag is MediaFile && modifiers.HasFlag(Keys.Control))
        {
            _multiSelectAnchorFile = (MediaFile)node.Tag;
            SetMultiNodeSelected(node, !_multiSelectedFileNodes.Contains(node));
            UpdateButtonStates();
        }
        else
        {
            if (node.Tag is MediaFile clickedFile) _multiSelectAnchorFile = clickedFile;
            ClearMultiSelection();
            UpdateButtonStates();
        }
        RefreshCardStyles();
    }

    private void OnCardNodeClick(TreeNode node)
    {
        SelectCardNode(node);
        if (!_editing && node.Tag is MediaFile && Control.ModifierKeys == Keys.None && ClickTakesToAir?.Invoke() == true)
            OnNodeDoubleClick(this, new TreeNodeMouseClickEventArgs(node, MouseButtons.Left, 1, 0, 0));
    }

    private void OnCardNodeDoubleClick(TreeNode node)
    {
        if (!_editing && ClickTakesToAir?.Invoke() == true) return; // the first click already put it on air
        OnNodeDoubleClick(this, new TreeNodeMouseClickEventArgs(node, MouseButtons.Left, 2, 0, 0));
    }

    /// <summary>Repaints the rows (selection, multi-selection and playing state are read at paint time)
    /// and refreshes the 播控条, which follows the current activity.</summary>
    private void RefreshCardStyles()
    {
        foreach (Control row in _activityRows.Controls) row.Invalidate();
        UpdateRunControls();
    }

    private void PlaySelectedActivity()
    {
        if (_tree.SelectedNode is { } node) OnNodeDoubleClick(this, new TreeNodeMouseClickEventArgs(node, MouseButtons.Left, 2, 0, 0));
    }

    internal void RefreshTheme() => RefreshTree();

    /// <summary>Gives every row the list's width and the height that width needs. The scrollbar's width
    /// is always reserved, so a scrollbar appearing can't change the width and re-trigger layout.</summary>
    private int RowWidth() => Math.Max(LogicalToDeviceUnits(320),
        _activityRows.Width - SystemInformation.VerticalScrollBarWidth - _activityRows.Padding.Horizontal - 2);

    private void LayoutRows()
    {
        int width = RowWidth();
        if (width == _lastRowsLayoutWidth) return; // same width as last fit — nothing to redo (P-07)
        _lastRowsLayoutWidth = width;
        _activityRows.SuspendLayout();
        foreach (var row in _activityRows.Controls.OfType<ActivityRowView>()) row.FitToWidth(width);
        _activityRows.ResumeLayout();
        // The rows were resized while layout was suspended, and ResumeLayout alone left AutoScroll with
        // a stale range (no scrollbar although the rows overflowed) — lay out once more to recompute it.
        _activityRows.PerformLayout();
    }

    PreShowProblem? IActivityRowHost.PreShowProblemOf(MediaFile file) =>
        _preShowProblems.TryGetValue(file, out var problem) ? problem : null;

    private void BeginInvokeWhenReady(Action action)
    {
        if (IsHandleCreated) { BeginInvoke(action); return; }
        void OnCreated(object? sender, EventArgs e)
        {
            HandleCreated -= OnCreated;
            BeginInvoke(action);
        }
        HandleCreated += OnCreated;
    }

    bool? IActivityRowHost.IsUnavailable(MediaFile file) =>
        _thumbnailUnavailable.TryGetValue($"{file.Kind}|{file.SourcePath}", out bool unavailable) ? unavailable : null;

    /// <summary>「保存」: every edit here already saves immediately, so this is an explicit, visible
    /// confirmation — and a way to retry after an earlier save failed — not the only way to save.</summary>
    private void OnSaveScenario()
    {
        try
        {
            _repository.Save(_store); // explicit retry: report, keep the edits in memory
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, $"方案未保存：{DataDirectory.Describe(ex)}", "方案保存失败", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        _activityCount.Text = "✓ 已保存";
        _saveFeedbackTimer.Stop();
        _saveFeedbackTimer.Start();
    }

    /// <summary>「展开全部 / 收起全部」: collapses everything if any activity is expanded, else expands all.</summary>
    private void OnToggleExpandAll()
    {
        // Frozen while a filter is up (AP-06): folding is presentation-frozen there, and this
        // one persists IsCollapsed — exactly what the filter must never do.
        if (IsFiltering) return;
        var scenario = CurrentScenario;
        if (scenario == null || scenario.Activities.Count == 0) return;
        bool collapse = scenario.Activities.Any(a => !a.IsCollapsed);
        foreach (var activity in scenario.Activities) activity.IsCollapsed = collapse;
        if (!TrySave()) return;
        RefreshTree();
    }

    private void ClearMultiSelection()
    {
        foreach (var node in _multiSelectedFileNodes)
        {
            node.BackColor = _tree.BackColor;
            node.ForeColor = _tree.ForeColor;
        }
        _multiSelectedFileNodes.Clear();
    }

    private void SelectFileNode(Activity activity, MediaFile file)
    {
        foreach (TreeNode activityNode in _tree.Nodes)
        {
            if (activityNode.Tag != activity) continue;
            foreach (TreeNode fileNode in activityNode.Nodes)
            {
                if (fileNode.Tag == file) { _tree.SelectedNode = fileNode; return; }
            }
        }
    }

    private void UpdateCountLabel()
    {
        var scenario = CurrentScenario;
        int sections = scenario?.Activities.Count ?? 0, items = scenario?.Activities.Sum(a => a.Files.Count) ?? 0;
        _activityCount.Text = $"{sections} 个环节 · {items} 项";
    }

    /// <summary>AP-06: a search keystroke re-presents the list, filtered. The flag keeps this
    /// one refresh from resetting the thumbnail cache (below) — the cache is keyed by file,
    /// not by row, so filtered-out files' thumbnails are still valid when the filter clears.</summary>
    private void OnSearchTextChanged()
    {
        _filterText = _searchBox.Text;
        _refreshForFilterChange = true;
        try { RefreshTree(); }
        finally { _refreshForFilterChange = false; }
    }

    /// <summary>Call after the scenario store changes from outside this control.</summary>
    public void RefreshTree()
    {
        // 开演前检查 runs by itself whenever a (different) scenario is opened.
        if (CurrentScenario is { } opened && opened.Id != _preShowCheckedScenario)
        {
            _preShowProblems.Clear();
            BeginInvokeWhenReady(() => RunPreShowCheck(requestedByOperator: false));
        }
        if (!_refreshForFilterChange)
        {
            _thumbnailGeneration++;
            foreach (var image in _thumbnails.Values) image.Dispose();
            _thumbnails.Clear();
            _thumbnailsRequested.Clear();
            _thumbnailUnavailable.Clear();
            _thumbnailSourceKeys.Clear();
        }
        // Old TreeNode references go stale the moment the tree they belonged to is torn down below —
        // see _multiSelectedFileNodes' own doc comment. No need to reset their BackColor/ForeColor
        // first (they're being discarded, not reused). The selection is carried over by Tag (the
        // Activity/MediaFile object itself) so an edit or a collapse toggle doesn't drop it.
        object? selectedTag = _tree.SelectedNode?.Tag;
        _multiSelectedFileNodes.Clear();
        _tree.Nodes.Clear();
        _activityRows.SuspendLayout();
        var oldRows = _activityRows.Controls.Cast<Control>().ToList();
        _activityRows.Controls.Clear();
        foreach (var row in oldRows) row.Dispose();

        var scenario = CurrentScenario;
        string filter = _filterText.Trim();
        bool filtering = filter.Length > 0;
        int displayed = 0;
        if (scenario != null)
        {
            for (int i = 0; i < scenario.Activities.Count; i++)
            {
                var activity = scenario.Activities[i];
                var activityNode = new TreeNode(activity.Name) { Tag = activity };
                foreach (var file in activity.Files)
                {
                    // AP-06: while filtering, only name-matching files enter the tree/rows at
                    // all — presentation only, the scenario data is never touched, so clearing
                    // the filter rebuilds the full list from this same data.
                    if (filtering && !Path.GetFileName(file.SourcePath).Contains(filter, StringComparison.OrdinalIgnoreCase)) continue;
                    activityNode.Nodes.Add(new TreeNode(BuildFileNodeText(file)) { Tag = file });
                }
                if (filtering && activityNode.Nodes.Count == 0) continue; // no match in this section — no row either
                // While filtering, sections present EXPANDED (a match must never sit hidden
                // inside a collapsed section) — by expanding the fresh node only, never by
                // writing Activity.IsCollapsed: the stored fold state stays exactly what
                // clearing the filter restores. Folding itself is frozen meanwhile
                // (ToggleCollapsed / OnToggleExpandAll both refuse while filtering).
                if (filtering || !activity.IsCollapsed) activityNode.Expand(); else activityNode.Collapse();
                _tree.Nodes.Add(activityNode);
                _activityRows.Controls.Add(new ActivityRowView(this, activity, activityNode, i + 1));
                displayed++;
            }
        }
        _activityRows.ResumeLayout(true);
        _lastRowsLayoutWidth = -1; // rows were just rebuilt — they must be fitted even at the same width
        LayoutRows();

        UpdateCountLabel();
        _emptyState.Text = filtering && displayed == 0 && (scenario?.Activities.Count ?? 0) > 0
            ? $"没有匹配“{filter}”的文件"
            : "这个方案还没有环节\r\n点右上角「＋ 环节」开始编排活动";
        _emptyState.Visible = displayed == 0;
        _activityRows.Visible = displayed > 0;
        if (selectedTag != null && FindNode(selectedTag) is { } reselect) _tree.SelectedNode = reselect;
        RefreshCardStyles();
        UpdateButtonStates();
        ContentChanged?.Invoke(); // DEV-15: the scenario's activities may have changed.
    }

    /// <summary>Flags a background-audio file right in the tree, rather than requiring the operator
    /// to open the 详情面板's 音频属性 section on every audio file just to find out — previously the only place this
    /// state was visible at all (besides that dialog's own checkbox) was
    /// <c>AudioPropertiesDialog</c>'s red caveat label, shown only while that dialog is actually open.
    /// The label itself used to say "尚未实现，会被跳过" (see this project's README "已知风险" #84
    /// for the real `PlayMode.SequentialAuto`-stalls-forever bug that phrasing was explaining at the
    /// time) — `PlaybackEngine` now gives these files real overlay-playback behavior (README #61's
    /// remaining gap, closed in a later round), so this label was updated to describe what actually
    /// happens now: the file is skipped for DISPLAY purposes only, not left completely unplayed.</summary>
    private static string BuildFileNodeText(MediaFile file) =>
        file.IsBackgroundAudio
            ? $"{Path.GetFileName(file.SourcePath)} [背景音频叠加播放，不在此列表中显示为当前项]"
            : Path.GetFileName(file.SourcePath);

    /// <summary>Persists a real, user-initiated collapse/expand of an activity node back into
    /// <see cref="Activity.IsCollapsed"/> — see the comment on this class's AfterCollapse/AfterExpand
    /// subscriptions for why this doesn't also fire (and doesn't need to guard against) RefreshTree's
    /// own Collapse()/Expand() calls. Ignored for a file leaf node (its <c>Tag</c> is a
    /// <see cref="MediaFile"/>, not an <see cref="Activity"/>) — file nodes have no children of their
    /// own to collapse/expand in the first place, so <c>node?.Tag is not Activity</c> is defensive
    /// rather than something this method expects to actually hit.</summary>
    private void OnActivityCollapseStateChanged(TreeNode? node, bool collapsed)
    {
        if (node?.Tag is not Activity activity || activity.IsCollapsed == collapsed) return;

        activity.IsCollapsed = collapsed;
        if (!TrySave()) return;
    }

    private void OnFileStarted(MediaFile file)
    {
        if (InvokeRequired) { BeginInvoke(() => OnFileStarted(file)); return; }
        // A background cue must not change selection, especially across a section boundary.
        if (_playback?.IsActivityCue == true) RefreshCardStyles();
        else TryHighlightPlayingFile(file);
        // DEV-03: the preview engine advanced — an unlocked NEXT item may just have gone
        // on air in the preview, or stopped being next; re-evaluate the panel lock.
        RefreshDetailProtection();
    }

    /// <summary>PLANNING.md §16第5项's "悬浮预览窗/文件面板/活动面板联动" (previously listed in this
    /// project's README as entirely unimplemented) — the activity-panel half of it: whenever
    /// playback advances to a new file, by any route (floating preview window's 上一项/下一项,
    /// double-clicking a file/activity node here, `CompletionAction.NextItem` auto-advancing), select
    /// that file's tree node so this panel visibly tracks what's actually playing rather than staying
    /// wherever the user last clicked. All of those routes funnel through
    /// <c>PlaybackEngine.PlayFile</c>, which raises <see cref="PlaybackEngine.FileStarted"/> with the
    /// SAME <see cref="MediaFile"/> instance stored in <c>Activity.Files</c> (never a clone) — the
    /// reference-equality check below relies on that.
    ///
    /// Clears the selection instead when the playing file isn't a node in the tree this panel
    /// currently shows: either it was started via
    /// <c>PlaybackEngine.RequestPlay(MediaFile)</c> with no activity context at all (e.g. a direct
    /// double-click from <c>FilesPanel</c> — see that overload's own doc comment), or it belongs to a
    /// scenario other than the one currently selected in <see cref="_scenarioCombo"/>. Clearing the
    /// selection in that case (rather than leaving a stale one) avoids the tree appearing to still
    /// point at whatever the user clicked before playback moved on to something this tree can't
    /// represent.
    ///
    /// Deliberately doesn't also try to highlight anything in <c>FilesPanel</c> (the other half
    /// PLANNING.md's §16第5项 gestures at) — an activity's files are deep copies of library entries
    /// (see risk #22), not the same object nor even the same <c>MediaFile.Id</c>, so there is no
    /// reference-equality check available there the way there is here; the only available signal
    /// would be matching by <c>SourcePath</c>, which is a weaker, more ambiguous link (the same
    /// source file could appear in the library once but be added to several activities, or removed
    /// from the library entirely while still playing from an activity) than this method's exact
    /// object-identity match. Left as a known, explicitly-scoped-out gap rather than built on that
    /// weaker foundation this round.</summary>
    private void TryHighlightPlayingFile(MediaFile? file)
    {
        if (file != null)
        {
            foreach (TreeNode activityNode in _tree.Nodes)
            {
                foreach (TreeNode fileNode in activityNode.Nodes)
                {
                    if (fileNode.Tag != file) continue;
                    _tree.SelectedNode = fileNode;
                    RefreshCardStyles();
                    return;
                }
            }
        }

        _tree.SelectedNode = null;
        RefreshCardStyles();
    }

    /// <summary>Output starting/stopping changes the rows' 播放中 state and the 播控条's 当前 line.</summary>
    private void OnStateChanged(OutputState state)
    {
        if (InvokeRequired) { BeginInvoke(() => OnStateChanged(state)); return; }
        RefreshCardStyles();
        // DEV-03: output starting/stopping changes which items are protected (on-air/next)
        // even when the selection never moves.
        RefreshDetailProtection();
    }

    /// <summary>L-05: keyboard selection navigation. The visible list is
    /// <see cref="ActivityRowView"/>s driven by the hidden <see cref="_tree"/>, which never has
    /// focus — so without this, moving the selection was mouse-only even though everything the
    /// selection drives (「编辑 ▾」 menu, detail panel) is keyboard-reachable. Plain Up/Down —
    /// when focus is NOT in a control that uses those keys itself (a combo picking a value, a
    /// text box, a seconds spinner, a list, the tree) — moves <see cref="_tree"/>'s selection
    /// one step through the flat activity-then-its-files order, stopping at both ends. A target
    /// file inside a collapsed activity expands that activity first (through the same
    /// AfterExpand path a manual toggle takes, so the collapse state persists the same way),
    /// and the owning activity's row is scrolled into view. This deliberately only fills the
    /// "selection" gap: 上屏 / 下一项 / 上一项 / 急停 already have configurable global hotkeys
    /// handled by MainWindow.ProcessCmdKey, and this panel's own command surface is real buttons
    /// and menus (Tab-reachable, keyboard-operable) — with selection movable, the whole panel is
    /// walkable by keyboard end to end.</summary>
    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData is Keys.Up or Keys.Down
            && FocusedLeafControl() is not (ComboBox or TextBoxBase or NumericUpDown or ListBox or TreeView)
            && MoveSelectionByKey(keyData == Keys.Down ? 1 : -1))
            return true;

        // AP-06: Esc while typing in the search box clears the filter. Claimed here, one
        // level before MainWindow.ProcessCmdKey (where Esc is the in-window emergency stop)
        // would take it — scoped to the search box only, every other Esc keeps its meaning.
        if (keyData == Keys.Escape && ReferenceEquals(FocusedLeafControl(), _searchBox))
        {
            _searchBox.Clear(); // TextChanged exits the filter and rebuilds the full list
            return true;
        }

        // AP-08: the selection's keyboard commands — same input-control exemption as Up/Down
        // above, so a key an editor control uses itself is never stolen from it.
        if (FocusedLeafControl() is not (ComboBox or TextBoxBase or NumericUpDown or ListBox or TreeView))
        {
            // The menu key / Shift+F10 opens the same edit menu as a right-click, at the
            // selected row (ShowEditMenuForSelection); with no selection it stays unhandled.
            if ((keyData == Keys.Apps || keyData == (Keys.F10 | Keys.Shift)) && _tree.SelectedNode != null)
            {
                ShowEditMenuForSelection();
                return true;
            }
            // Delete removes a selected FILE — the AP-02 undoable remove, never a silent
            // data loss. On a selected ACTIVITY it deliberately does nothing: deleting a
            // section keeps its own confirmed menu path rather than a bare keystroke.
            if (keyData == Keys.Delete && GetSelection().file != null)
            {
                OnRemoveFile();
                return true;
            }
            if (keyData == Keys.F2 && _tree.SelectedNode?.Tag is Activity)
            {
                OnRenameActivity();
                return true;
            }
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    /// <summary>The control that actually has keyboard focus inside this panel, walking down
    /// nested containers the same way MainWindow.ProcessCmdKey's own helper does.</summary>
    private Control? FocusedLeafControl()
    {
        Control? active = ActiveControl;
        while (active is ContainerControl { ActiveControl: { } inner }) active = inner;
        return active;
    }

    /// <summary>Moves the tree selection <paramref name="delta"/> steps (±1) in the flat
    /// activity-then-its-files order. Returns false only when there is nothing to select;
    /// at either end the selection stays put but the key still counts as handled, so the list
    /// doesn't scroll out from under a selection the operator is stepping through.</summary>
    private bool MoveSelectionByKey(int delta)
    {
        var flat = new List<TreeNode>();
        foreach (TreeNode activityNode in _tree.Nodes)
        {
            flat.Add(activityNode);
            foreach (TreeNode fileNode in activityNode.Nodes) flat.Add(fileNode);
        }
        if (flat.Count == 0) return false;

        int index = _tree.SelectedNode is { } selected ? flat.IndexOf(selected) : -1;
        int target = index < 0
            ? (delta > 0 ? 0 : flat.Count - 1)
            : Math.Clamp(index + delta, 0, flat.Count - 1);
        var node = flat[target];
        if (node.Parent is { } parent && !parent.IsExpanded) parent.Expand();
        _tree.SelectedNode = node;
        if (node.Tag is Activity activity) ScrollActivityRowIntoView(activity);
        else if (node.Parent?.Tag is Activity owner) ScrollActivityRowIntoView(owner);
        return true;
    }

    private void ScrollActivityRowIntoView(Activity activity)
    {
        foreach (var row in _activityRows.Controls.OfType<ActivityRowView>())
            if (row.Activity == activity) { _activityRows.ScrollControlIntoView(row); return; }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _thumbnailGeneration++;
            if (_playback != null) _playback.FileStarted -= OnFileStarted;
            _stateMachine.StateChanged -= OnStateChanged;
            _saveFeedbackTimer.Dispose();
            _liveTimer.Dispose();
            _visibleFileCheckTimer.Dispose();
            _editMenu.Dispose();
            _scenarioMenu.Dispose();
            _toolTip.Dispose();
            foreach (var image in _thumbnails.Values) image.Dispose();
            _thumbnails.Clear();
        }
        base.Dispose(disposing);
    }
}
