using EveryStage.Discovery;
using EveryStage.Rendering.Audio;
using EveryStage.Terminal.Data;
using EveryStage.Terminal.Display;
using EveryStage.Terminal.Logging;
using System.Diagnostics;
using System.Drawing.Drawing2D;

namespace EveryStage.Terminal.UI.Panels;

/// <summary>
/// PLANNING.md §8.2's 设置面板: "二级分类：通用 / 显示 / 播放行为 / 网络与设备 / 关于". PLANNING.md
/// names only these five category labels — the specific fields inside each are this repository's
/// own choices (see <see cref="AppSettings"/>'s doc comment for where they came from), not a
/// PLANNING.md spec. Replaces the honest <c>NotImplementedPanel</c> placeholder this used to be.
///
/// Every change is written at once (no 「保存设置」): a control's change saves <see cref="AppSettings"/>
/// through <see cref="SettingsStore"/>; a failed save is reported and the page shows the stored value
/// again. Risky items (扩展屏, 音频输出设备, the global 急停 key) ask first and then offer 撤销 for 10 s.
/// 设备名称 is saved on leaving the box or Enter through <see cref="DeviceIdentity.Save"/> — a different
/// store. 「恢复默认」 resets AppSettings and the hotkeys (not the device name or pairings); settings can be
/// exported to / imported from a file (设置 + 热键; no media, pairings or scenarios).
/// </summary>
public sealed class SettingsPanel : UserControl
{
    private readonly SettingsStore _settingsStore;
    private readonly DeviceIdentity _identity;

    private readonly CheckBox _castSwitchDefaultCheckbox;
    private readonly ComboBox _monitorComboBox;
    private readonly ComboBox _programVideoMode;
    private readonly NumericUpDown _programVideoPercent;
    private readonly ComboBox _audioOutputComboBox;
    private bool _refreshingAudioOutputs;
    private readonly CheckBox _defaultStayDurationEnabledCheckbox;
    private readonly NumericUpDown _defaultStayDurationSeconds;
    private readonly TextBox _deviceNameTextBox;
    private readonly Label _savedLabel;
    private readonly ComboBox _themeComboBox;
    private readonly Label _diagnosticsLabel;
    private readonly ComboBox _transitionComboBox;
    private readonly NumericUpDown _transitionMilliseconds;
    /// <summary>DEV-23: clears a copied token from the clipboard ~30 s after copying (only
    /// if the clipboard still holds it). A WinForms timer, so the tick runs on the UI thread.</summary>
    private System.Windows.Forms.Timer? _tokenClearTimer;
    private string? _copiedToken;

    private readonly ComboBox _slideTransitionSource;
    private readonly SlideTransitionPicker _slideTransitionPicker;
    /// <summary>DEV-05: the section-selection delegate captured at build time, and the index
    /// of the PPT 翻页过场 section — so the 详情面板's entry can jump straight to the
    /// existing global setting.</summary>
    private Action<int>? _selectSettingsSection;
    private int _slideTransitionSectionIndex = -1;
    private readonly CheckBox _keepMorph;
    private readonly CheckBox _keepAutoAdvance;
    private readonly CheckBox _transitionOnBlack;
    private readonly CheckBox _keepOriginalByDefault;
    private readonly CheckBox _passthroughEnabled;
    private readonly ComboBox _passthroughSuite;
    private readonly CheckBox _wpsPresenterCompatibility;
    private readonly CheckBox _passthroughPreheatDocuments;
    private readonly CheckBox _passthroughPreheatNextShow;
    private readonly ComboBox _completionComboBox;
    private readonly CheckBox _httpControlCheckbox;
    private readonly ComboBox _castClick;
    private readonly NumericUpDown _goLiveFade;
    private readonly NumericUpDown _ftbDuration;
    private readonly CheckBox _autoAdvanceCheck;
    private readonly CheckBox _autoPreviewNextCheck;
    private readonly Label _keyVisualLabel;

    private void UpdateKeyVisualLabel(string? path)
    {
        _keyVisualLabel.Text = string.IsNullOrWhiteSpace(path) ? "未设置（黑场）" : Path.GetFileName(path);
        new ToolTip().SetToolTip(_keyVisualLabel, path ?? "");
    }
    private static readonly (CompletionAction Action, string Label)[] CompletionChoices =
    {
        (CompletionAction.HoldOnLastFrame, "停在最后画面（定格）"),
        (CompletionAction.Loop, "循环播放"),
        (CompletionAction.NextItem, "自动下一项"),
        (CompletionAction.BlackScreen, "切黑场"),
        (CompletionAction.MainKeyVisual, "回主 KV"),
        (CompletionAction.Stop, "播放完后停止"),
    };
    private readonly Dictionary<HotkeyAction, HotkeyCaptureButton> _hotkeyButtons = new();
    private CheckBox? _globalEmergency;
    private CheckBox? _globalFadeToBlack;
    private CheckBox? _globalToggleEditor;
    private bool _loading;
    private Action? _refreshSection;
    private Action? _refreshNavigation;
    private Task? _deviceRefresh;
    internal Func<IReadOnlyList<AudioOutputDevice>> ReadAudioOutputs { get; init; } = AudioOutputDevices.Enumerate;
    private IReadOnlyList<AudioOutputDevice>? _devices;

    internal void RefreshTheme() => _refreshNavigation?.Invoke();

    /// <summary>Shows a toast in the main window (the 10 s 撤销 offer after a risky change).</summary>
    public Func<string, ToastSeverity, ToastAction[], ToastNotification?>? ShowToast { get; set; }

    // Sentinel for the ComboBox's "自动选择" item — no real MonitorInfo.DeviceName is ever an empty
    // string, so this can't collide with an actual monitor.
    private const string AutoSelectMonitor = "";

    public SettingsPanel(SettingsStore settingsStore, DeviceIdentity identity)
    {
        DoubleBuffered = true;
        _settingsStore = settingsStore;
        _identity = identity;
        Dock = DockStyle.Fill;

        var settings = _settingsStore.Current;
        // The last save result, beside the page title (there is no 「保存设置」: every change saves at once).
        _savedLabel = ModernUi.SetForegroundRole(new Label { AutoSize = true, Location = new Point(84, 18), BackColor = Color.Transparent }, UiForegroundRole.Success);

        // Sections are paged, not one long scroll (D-03): a left nav picks one section at a time.
        // Each section: title + description on the left, its control(s) on the right, an effect tag
        // (即时生效 / 保存后生效 / 重启后生效) beside the title.
        var page = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill, AutoScroll = true, FlowDirection = FlowDirection.TopDown, WrapContents = false,
            BackColor = Color.Transparent, Padding = new Padding(0, 0, 0, 16),
        };
        var sections = new List<SettingsSection>();
        var sectionTitles = new List<string>();
        SettingsSection Section(string title, string? effect = null, UiForegroundRole effectRole = UiForegroundRole.Muted)
        {
            var section = new SettingsSection(title, effect, effectRole);
            sections.Add(section);
            sectionTitles.Add(title);
            page.Controls.Add(section);
            return section;
        }
        // Only reserve the scrollbar if it is not already deducted from ClientSize.
        // Appearance and slide transitions can wrap; fixed-width editors keep their fallback.
        int SectionWidth(SettingsSection section)
        {
            int reserve = page.VerticalScroll.Visible ? 0 : SystemInformation.VerticalScrollBarWidth;
            return Math.Max(LogicalToDeviceUnits(section.MinimumLogicalWidth), page.ClientSize.Width - reserve - 4);
        }
        page.Resize += (_, _) =>
        {
            page.SuspendLayout();
            // P-07: hidden sections (all but the selected one, since D-03 paging) are skipped —
            // SelectSection fits a section at the current width when it becomes visible.
            foreach (var section in sections) if (section.Visible) section.FitToWidth(SectionWidth(section));
            page.ResumeLayout();
            page.PerformLayout();
        };

        // --- 外观 ---
        _themeComboBox = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Visible = false };
        _themeComboBox.Items.AddRange(new object[] { "冰川白", "石墨黑", "舞台蓝", "跟随系统" });
        _themeComboBox.SelectedIndex = Math.Clamp((int)settings.Theme, 0, _themeComboBox.Items.Count - 1);
        var themeCards = new FlowLayoutPanel { Height = 112, WrapContents = true, BackColor = Color.Transparent, Margin = Padding.Empty };
        foreach (var (name, theme) in new[] { ("跟随系统", AppTheme.System), ("冰川白", AppTheme.Light), ("石墨黑", AppTheme.Dark), ("舞台蓝", AppTheme.Tech) })
        {
            var card = new ThemePreviewCard(name, (int)theme, () => _themeComboBox.SelectedIndex, index =>
            {
                SelectTheme(index);
                foreach (Control control in themeCards.Controls) control.Invalidate();
            })
            {
                Size = new Size(148, 104),
                Margin = new Padding(0, 0, 10, 10),
            };
            themeCards.Controls.Add(card);
        }
        var appearance = Section("主题", "即时生效", UiForegroundRole.Accent);
        sectionTitles[^1] = "外观";
        appearance.MinimumLogicalWidth = 280;
        appearance.AddBlock(themeCards);
        appearance.AddNote("「跟随系统」跟随 Windows 应用的浅色或深色模式，切换时即时生效；不跟随系统强调色。");
        appearance.Controls.Add(_themeComboBox);

        // --- 通用 ---
        _castSwitchDefaultCheckbox = new CheckBox { Text = "开启", AutoSize = true, Checked = settings.CastSwitchDefaultOn };
        Section("通用").AddRow("启动时投屏开关默认开启", "只设置终端机启动时的默认值，不改变当前开关（当前开关在「设备」页和托盘菜单）",
            "重启后生效", UiForegroundRole.Muted, _castSwitchDefaultCheckbox);
        BuildHotkeySection(Section, settings);

        // --- 输出与播放 ---
        _monitorComboBox = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 300 };
        ModernUi.StyleComboBox(_monitorComboBox);
        PopulateMonitorComboBox(settings.PreferredMonitorDeviceName);
        _defaultStayDurationEnabledCheckbox = new CheckBox { Text = "启用", AutoSize = true, Checked = settings.DefaultStayDurationSeconds.HasValue };
        _defaultStayDurationSeconds = new NumericUpDown
        {
            Minimum = 1, Maximum = 3600, Width = 70,
            Value = Math.Clamp(settings.DefaultStayDurationSeconds ?? 10, 1, 3600),
            Enabled = settings.DefaultStayDurationSeconds.HasValue,
        };
        var secondsLabel = ModernUi.SetForegroundRole(new Label { Text = "秒", AutoSize = true }, UiForegroundRole.Muted);
        _defaultStayDurationEnabledCheckbox.CheckedChanged += (_, _) =>
            _defaultStayDurationSeconds.Enabled = _defaultStayDurationEnabledCheckbox.Checked;
        var output = Section("输出与播放");
        output.MinimumLogicalWidth = 280;
        var extendWizard = new RoundedActionButton { Text = "扩展屏向导...", Width = 112, Height = 30 };
        ModernUi.StyleButton(extendWizard);
        extendWizard.Click += (_, _) => ExtendDisplayWizard.Show(this);
        output.AddRow("扩展屏", "终端机输出到哪个显示器；列表每次打开本页时重新枚举。更改前会确认，10 秒内可撤销。" +
            "电脑只复制了屏幕或没认出第二块屏时，用「扩展屏向导」（等同 Win+P → 扩展）", "重启后生效", UiForegroundRole.Muted, _monitorComboBox, extendWizard);
        _programVideoMode = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 150, AccessibleName = "大屏画面缩放模式" };
        _programVideoMode.Items.AddRange(new object[] { "适应 (Fit)", "填充 (Fill)", "拉伸 (Stretch)" });
        _programVideoMode.SelectedIndex = (int)settings.ProgramVideoScaleMode;
        ModernUi.StyleComboBox(_programVideoMode);
        _programVideoPercent = new NumericUpDown
        {
            Minimum = 50, Maximum = 100, Width = 70, Value = settings.ProgramVideoScalePercent, AccessibleName = "大屏画面缩放百分比"
        };
        output.AddRow("大屏画面尺寸", "大屏本地视频与图片的全局尺寸；文件右键可给单个文件单独设置，文件级优先。适应保留完整画面，填充会裁剪，拉伸会改变宽高比。画面居中显示，缩小后四周留黑。播出窗右键也可实时切换。",
            "下一帧生效", UiForegroundRole.Accent, _programVideoMode, _programVideoPercent,
            ModernUi.SetForegroundRole(new Label { Text = "%", AutoSize = true }, UiForegroundRole.Muted));
        _castClick = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 150, AccessibleName = "投屏键" };
        _castClick.Items.AddRange(new object[] { "双击（默认）", "单击" });
        _castClick.SelectedIndex = settings.ClickTakesToAir ? 1 : 0;
        ModernUi.StyleComboBox(_castClick);
        _castClick.SelectedIndexChanged += (_, _) =>
        {
            if (_loading) return;
            if (_castClick.SelectedIndex == 1)
                CommitDangerous(s => s.ClickTakesToAir = true, s => s.ClickTakesToAir = false, "投屏键",
                    "把投屏键改为「单击」？\n之后在文件库或活动里单击一个文件就会直接投到大屏。演出中请小心误点。");
            else Commit(s => s.ClickTakesToAir = false, "投屏键");
        };
        output.AddRow("投屏键", "用哪种点击把文件直接投到大屏：大屏待机时直接上屏，并在空闲的窗口里同步显示、控制；两个窗口都在用时用上面的窗口；" +
            "只有一块屏时直接在窗口里播放。另一种点击（以及把文件拖到窗口上）只在预览窗里播放。改为单击前会确认",
            "即时生效", UiForegroundRole.Accent, _castClick);
        _goLiveFade = new NumericUpDown { Minimum = 0, Maximum = 2000, Increment = 100, Width = 70, Value = Math.Clamp(settings.GoLiveFadeMilliseconds, 0, 2000) };
        _goLiveFade.ValueChanged += (_, _) => Commit(s => s.GoLiveFadeMilliseconds = (int)_goLiveFade.Value, "上屏淡入");
        output.AddRow("上屏淡入", "大屏从未输出变为输出时，从黑场淡入的时长；0 为直接出画面（默认），最长 2 秒。项目之间的切换用下面的「大屏过场」",
            "下次上屏生效", UiForegroundRole.Accent, _goLiveFade, ModernUi.SetForegroundRole(new Label { Text = "毫秒", AutoSize = true }, UiForegroundRole.Muted));
        // DEV-18: FTB 时长 — its own setting, next to 上屏淡入 but explicitly not it.
        _ftbDuration = new NumericUpDown { Minimum = 0, Maximum = 2000, Increment = 100, Width = 70, Value = Math.Clamp(settings.FadeToBlackMilliseconds, 0, 2000) };
        _ftbDuration.ValueChanged += (_, _) => Commit(s => s.FadeToBlackMilliseconds = (int)_ftbDuration.Value, "黑场时长");
        output.AddRow("黑场（FTB）时长", "黑场（FTB）时画面与节目声音一起淡出 / 恢复的时长；0 为直接切黑，最长 2 秒。与「上屏淡入」和项目过场无关",
            "下次黑场生效", UiForegroundRole.Accent, _ftbDuration, ModernUi.SetForegroundRole(new Label { Text = "毫秒", AutoSize = true }, UiForegroundRole.Muted));
        // DEV-24(a): cross-activity auto-advance switch (default off since 2026-12-16).
        _autoAdvanceCheck = new CheckBox { Text = "启用", AutoSize = true, Checked = settings.AutoAdvanceToNextActivity };
        _autoAdvanceCheck.CheckedChanged += (_, _) => Commit(s => s.AutoAdvanceToNextActivity = _autoAdvanceCheck.Checked, "顺序播完后进入下一环节");
        output.AddRow("顺序播完后进入下一环节", "默认关闭：环节结束时停住等操作员。开启后环节播完（最后一项的播完后为下一项）时自动进入下一环节",
            "即时生效", UiForegroundRole.Accent, _autoAdvanceCheck);
        // DEV-24(b): GO loads the next item into PVW first (default off).
        _autoPreviewNextCheck = new CheckBox { Text = "启用", AutoSize = true, Checked = settings.AutoPreviewNext };
        _autoPreviewNextCheck.CheckedChanged += (_, _) => Commit(s => s.AutoPreviewNext = _autoPreviewNextCheck.Checked, "自动预览下一项");
        output.AddRow("自动预览下一项", "活动播出时，空闲预览窗自动载入下一项，不覆盖手动预览。无论是否启用，「下一项」都从头投放。",
            "即时生效", UiForegroundRole.Accent, _autoPreviewNextCheck);
        _keyVisualLabel = ModernUi.SetForegroundRole(new Label { AutoSize = false, Width = 180, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft, Height = 30 }, UiForegroundRole.Muted);
        UpdateKeyVisualLabel(settings.MainKeyVisualPath);
        var chooseKeyVisual = new RoundedActionButton { Text = "选择...", Width = 72, Height = 30 };
        ModernUi.StyleButton(chooseKeyVisual);
        chooseKeyVisual.Click += (_, _) =>
        {
            using var dialog = new OpenFileDialog { Filter = "图片|*.jpg;*.jpeg;*.png;*.bmp;*.gif|所有文件|*.*", Title = "选择主 KV 图片" };
            if (dialog.ShowDialog(this) != DialogResult.OK) return;
            if (Commit(s => s.MainKeyVisualPath = dialog.FileName, "主 KV")) UpdateKeyVisualLabel(dialog.FileName);
        };
        var clearKeyVisual = new RoundedActionButton { Text = "清除", Width = 60, Height = 30 };
        ModernUi.StyleButton(clearKeyVisual);
        clearKeyVisual.Click += (_, _) => { if (Commit(s => s.MainKeyVisualPath = null, "主 KV")) UpdateKeyVisualLabel(null); };
        output.AddRow("主 KV", "「播完回主 KV」时大屏显示的图片（活动主视觉）；未设置时为黑场。文件库和活动都可以把文件的「播完后」设为回主 KV",
            "即时生效", UiForegroundRole.Accent, _keyVisualLabel, chooseKeyVisual, clearKeyVisual);
        _audioOutputComboBox = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 260, AccessibleName = "音频输出设备" };
        ModernUi.StyleComboBox(_audioOutputComboBox);
        PopulateAudioOutputs(settings.AudioOutputDeviceId);
        _audioOutputComboBox.SelectedIndexChanged += OnAudioOutputChanged;
        output.AddRow("音频输出设备", "视频声音和背景音乐共用设备；新播放生效，当前播放不会切换。设备不可用时，新播放回退系统默认设备。更改前会确认，10 秒内可撤销。",
            "新播放生效", UiForegroundRole.Warning, _audioOutputComboBox);
        output.AddRow("图片 / 文档默认停留时长", "关闭时通常等待手动切换。文件库和播放组中的图片若需自动切换、循环或停止，未指定时长时使用 5 秒。",
            "下一项生效", UiForegroundRole.Accent, _defaultStayDurationEnabledCheckbox, _defaultStayDurationSeconds, secondsLabel);
        _completionComboBox = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 150, AccessibleName = "播完后（默认）" };
        _completionComboBox.Items.AddRange(CompletionChoices.Select(c => (object)c.Label).ToArray());
        _completionComboBox.SelectedIndex = Math.Max(0, Array.FindIndex(CompletionChoices, c => c.Action == settings.DefaultCompletionAction));
        ModernUi.StyleComboBox(_completionComboBox);
        output.AddRow("播完后（默认）", "新导入的文件播完后可定格、循环、自动下一项、切黑场、回主 KV 或停止。切黑场时大屏仍在输出。" +
            "已有文件和活动保持原来的设置；每个文件仍可在属性里单独设置",
            "新导入生效", UiForegroundRole.Accent, _completionComboBox);
        _transitionComboBox = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 110 };
        _transitionComboBox.Items.AddRange(new object[] { "直切", "叠化", "经黑场" });
        _transitionComboBox.SelectedIndex = (int)settings.Transition;
        ModernUi.StyleComboBox(_transitionComboBox);
        _transitionMilliseconds = new NumericUpDown { Minimum = 100, Maximum = 3000, Increment = 100, Width = 70, Value = Math.Clamp(settings.TransitionMilliseconds, 100, 3000) };
        output.AddRow("大屏过场", "大屏从一项切到下一项时的过渡；PPT 放映启动较慢时，过场会等到放映第一帧出现再显示。活动里每一项可以单独设置",
            "下次切换生效", UiForegroundRole.Accent, _transitionComboBox, _transitionMilliseconds, ModernUi.SetForegroundRole(new Label { Text = "毫秒", AutoSize = true }, UiForegroundRole.Muted));
        output.AddRow("PPT 没有扩展屏时", "直通放映需要扩展屏。静态模式可在本机翻页，直通预览只显示封面", null, null,
            ModernUi.SetForegroundRole(new Label { Text = "静态幻灯片", AutoSize = true }, UiForegroundRole.Text));

        // --- PPT 翻页过场 ---
        _slideTransitionSource = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 170 };
        _slideTransitionSource.Items.AddRange(new object[] { "统一过场（推荐）", "保留 PPT 原转场" });
        _slideTransitionSource.SelectedIndex = settings.UnifySlideTransitions ? 0 : 1;
        ModernUi.StyleComboBox(_slideTransitionSource);
        _slideTransitionPicker = new SlideTransitionPicker(settings.SlideTransition, settings.SlideTransitionDirection, settings.SlideTransitionMilliseconds);
        _slideTransitionSource.SelectedIndexChanged += (_, _) => _slideTransitionPicker.Enabled = _slideTransitionSource.SelectedIndex == 0;
        _slideTransitionPicker.Enabled = settings.UnifySlideTransitions;
        _keepMorph = new CheckBox { Text = "保留", AutoSize = true, Checked = settings.KeepMorphTransitions };
        _keepAutoAdvance = new CheckBox { Text = "保留", AutoSize = true, Checked = settings.KeepAutoAdvanceTransitions };
        _transitionOnBlack = new CheckBox { Text = "使用", AutoSize = true, Checked = settings.TransitionOnBlackScreen };
        _keepOriginalByDefault = new CheckBox { Text = "保留", AutoSize = true, Checked = settings.KeepOriginalTransitionsByDefault };
        var slides = Section("PPT 翻页过场", "下次翻页生效", UiForegroundRole.Accent);
        slides.AddRow("转场来源", "统一过场只用于静态幻灯片。直通使用文稿自带的转场",
            null, null, _slideTransitionSource);
        slides.MinimumLogicalWidth = 280;
        slides.AddBlock(_slideTransitionPicker);
        slides.AddRow("「平滑（Morph）」转场的页面", "平滑转场让同一物体在两页之间移动，属于内容本身，替换后画面会跳变", null, null, _keepMorph);
        slides.AddRow("自动换片的页面", "PPT 里设置了「N 秒后自动换片」的页，换页时机无法提前得知，保留原转场更自然", null, null, _keepAutoAdvance);
        slides.AddRow("黑屏 / 白屏切换", "按黑屏、白屏和恢复时，也用所选动画过渡", null, null, _transitionOnBlack);
        slides.AddRow("新文件默认保留原转场", "没有在「文档播放设置」里单独改过的文件，默认保留 PPT 自带的翻页转场；已单独设置过的文件按自己的设置来", null, null, _keepOriginalByDefault);
        slides.AddNote("页内动画（逐条出现的文字、图表）不受影响，仍按原 PPT 播放。");
        _slideTransitionSectionIndex = sections.IndexOf(slides); // DEV-05 jump target

        // --- PPT 直通模式 ---
        // The suite combo's item order is pinned to PassthroughSuitePreference's values (Auto,
        // Wps, MicrosoftOffice): the selection is cast to the enum by index, like the per-item
        // presentation combo in DocumentSettingsDialog.
        _passthroughEnabled = new CheckBox { Text = "启用", AutoSize = true, Checked = settings.PassthroughEnabled };
        _passthroughSuite = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 170 };
        _passthroughSuite.Items.AddRange(new object[] { "自动（优先 WPS）", "WPS", "Microsoft Office" });
        _passthroughSuite.SelectedIndex = (int)settings.PassthroughSuite;
        ModernUi.StyleComboBox(_passthroughSuite);
        _wpsPresenterCompatibility = new CheckBox { Text = "启用", AutoSize = true,
            AccessibleName = "WPS 演讲者兼容模式", Checked = settings.WpsPresenterCompatibility };
        _passthroughPreheatDocuments = new CheckBox { Text = "预热", AutoSize = true, Checked = settings.PassthroughPreheatDocuments };
        _passthroughPreheatNextShow = new CheckBox { Text = "预热", AutoSize = true, Checked = settings.PassthroughPreheatNextShow };
        var passthrough = Section("PPT 直通模式", "下次播放生效", UiForegroundRole.Accent);
        passthrough.AddRow("启用直通模式", "启用后，本地直通和自动识别到动画、转场或媒体的文稿由 WPS 或 PowerPoint 直接在扩展屏放映。关闭后统一使用静态幻灯片。", null, null, _passthroughEnabled);
        passthrough.AddRow("直通套件首选", "直通以演讲者视图为中心：优先用所选套件打开并放映；所选套件不可用时用另一套件", null, null, _passthroughSuite);
        passthrough.AddRow("WPS 演讲者兼容模式", "默认开启：WPS 演讲者视图靠它拉起。跳过 WPS 预热，上屏时以可见的 WPS 窗口打开文稿，可能短暂显示编辑界面。关闭后直通仍可用，但没有演讲者视图。", null, null, _wpsPresenterCompatibility);
        passthrough.AddRow("预热：打开全部文档", "活动切换后，后台打开本活动里所有直通条目的文档（只打开、不放映），Take 时直接起映；打开失败不影响播出，Take 时现开", null, null, _passthroughPreheatDocuments);
        passthrough.AddRow("预热：下一份文稿", "顺序播放时优先打开下一份直通文稿。上屏时才启动放映，避免提前播放声音或自动翻页", null, null, _passthroughPreheatNextShow);
        passthrough.AddNote("直通失败时改用静态幻灯片。上屏后点「演讲者视图」可重新唤起套件窗口。直通时黑场只遮盖画面，声音继续播放。");

        // --- 网络与设备 ---
        _deviceNameTextBox = ModernUi.SetBackgroundRole(ModernUi.SetForegroundRole(
            new TextBox { Text = _identity.DeviceName, Width = 220 }, UiForegroundRole.Text), UiBackgroundRole.Surface);
        _deviceNameTextBox.Leave += (_, _) => SaveDeviceName();
        _deviceNameTextBox.KeyDown += (_, e) =>
        {
            if (e.KeyCode != Keys.Enter) return;
            e.SuppressKeyPress = true;
            SaveDeviceName();
        };
        // 设置 · 网络 = configuration; the 设备 page shows what is happening now (paired devices, casts).
        var network = Section("网络");
        network.AddRow("设备名称", "投屏机列表中显示的名字；离开输入框或按 Enter 即保存，下一次广播就会带上新名字", "即时生效", UiForegroundRole.Accent,
            _deviceNameTextBox);
        network.AddRow("投屏端口", $"UDP {EveryStage.Discovery.DiscoveryProtocol.Port}（发现与控制）、{EveryStage.Discovery.DiscoveryProtocol.VideoRtpPort}（视频）、" +
            $"{EveryStage.Discovery.DiscoveryProtocol.AudioRtpPort}（音频）。固定不可修改；安装程序已添加防火墙规则", null, null,
            ModernUi.SetForegroundRole(new Label { Text = "只读", AutoSize = true }, UiForegroundRole.Muted));
        _httpControlCheckbox = new CheckBox { Text = "启用", AutoSize = true, Checked = settings.HttpControlEnabled, AccessibleName = "HTTP 外控" };
        _httpControlCheckbox.CheckedChanged += (_, _) => Commit(s => s.HttpControlEnabled = _httpControlCheckbox.Checked, "HTTP 外控");
        network.AddRow("HTTP 外控（仅本机）", $"供本机的中控软件使用：http://127.0.0.1:{EveryStage.Terminal.Remote.HttpControlServer.DefaultPort}，" +
            "GET /status 查询状态，POST /emergency-stop 急停＝全停：先断大屏，再停本地窗与背景音乐，没有撤销。每个请求都要带令牌（Authorization: Bearer）；只监听本机，局域网无法访问",
            "即时生效", UiForegroundRole.Accent, _httpControlCheckbox);
        var copyToken = new RoundedActionButton { Text = "复制令牌", Width = 92, Height = 30 };
        ModernUi.StyleButton(copyToken);
        copyToken.Click += (_, _) =>
        {
            try
            {
                // DEV-23: remember exactly what was copied, so the ~30 s clear can compare
                // content and never touch anything the operator copied afterwards. The token
                // itself is never logged.
                string token = EveryStage.Terminal.Remote.HttpControlToken.Current();
                Clipboard.SetText(token);
                _copiedToken = token;
                _savedLabel.Text = "令牌已复制，约 30 秒后自动从剪贴板清除";
                _tokenClearTimer ??= CreateTokenClearTimer();
                _tokenClearTimer.Stop();
                _tokenClearTimer.Start();
            }
            catch (System.Runtime.InteropServices.ExternalException) { _savedLabel.Text = "剪贴板被占用，请重试"; }
        };
        var resetToken = new RoundedActionButton { Text = "重置令牌", Width = 92, Height = 30 };
        ModernUi.StyleButton(resetToken);
        resetToken.Click += (_, _) =>
        {
            if (MessageBox.Show(this, "重置后旧令牌立即失效，正在使用它的中控需要换成新令牌。继续？", "重置令牌",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            EveryStage.Terminal.Remote.HttpControlToken.Reset();
            _savedLabel.Text = "令牌已重置";
        };
        network.AddRow("访问令牌", "令牌保存在受限的数据目录中，只显示不保存在设置文件里；泄露时请重置。复制后约 30 秒自动从剪贴板清除（仅当剪贴板仍是该令牌时）", null, null, copyToken, resetToken);
        // DEV-07: the token file could not be moved into the restricted folder — the token works
        // for this run only and is never written to the old location. Say so here, where the token
        // lives, instead of failing silently.
        if (EveryStage.Terminal.Remote.HttpControlToken.StorageMigrationFailed)
            network.AddNote("⚠ 令牌文件未能迁入受限目录：当前令牌仅在本次运行内有效，重启后会变化；请检查数据目录的权限后重启终端机。");
        network.AddNote("投屏的媒体内容经过设备认证，但没有加密：局域网内的其他人可能截获画面和声音。请只在受信任的局域网中使用。");

        // --- 诊断 ---
        _diagnosticsLabel = ModernUi.SetForegroundRole(new Label { AutoSize = true, BackColor = Color.Transparent }, UiForegroundRole.Muted);
        var refreshDiagnosticsButton = new RoundedActionButton { Text = "刷新诊断", Width = 96, Height = 30 };
        ModernUi.StyleButton(refreshDiagnosticsButton);
        refreshDiagnosticsButton.Click += (_, _) => RefreshDiagnostics();
        var exportLogsButton = new RoundedActionButton { Text = "导出日志...", Width = 104, Height = 30 };
        ModernUi.StyleButton(exportLogsButton);
        exportLogsButton.Click += OnExportLogsClick;
        var diagnostics = Section("诊断");
        diagnostics.AddBlock(_diagnosticsLabel);
        diagnostics.AddButtons(refreshDiagnosticsButton, exportLogsButton);

        // --- 备份与恢复 ---
        var restoreDefaults = new RoundedActionButton { Text = "恢复默认", Width = 96, Height = 30 };
        ModernUi.StyleButton(restoreDefaults);
        restoreDefaults.Click += (_, _) => RestoreDefaults();
        var exportSettings = new RoundedActionButton { Text = "导出设置...", Width = 104, Height = 30 };
        ModernUi.StyleButton(exportSettings);
        exportSettings.Click += (_, _) => ExportSettings();
        var importSettings = new RoundedActionButton { Text = "导入设置...", Width = 104, Height = 30 };
        ModernUi.StyleButton(importSettings);
        importSettings.Click += (_, _) => ImportSettings();
        var backup = Section("备份与恢复");
        backup.AddNote("所有设置改动都会立即保存。「恢复默认」把设置和热键恢复为出厂值（设备名称、配对设备不变）。" +
            "「导出设置」只包含设置和热键，不含媒体文件、配对和方案；导入时保留本机的扩展屏和音频设备选择。");
        backup.AddButtons(restoreDefaults, exportSettings, importSettings);

        // --- 关于 ---
        var openDataButton = new RoundedActionButton { Text = "打开数据目录", Width = 116, Height = 30 };
        ModernUi.StyleButton(openDataButton);
        openDataButton.Click += (_, _) =>
        {
            try { Process.Start(new ProcessStartInfo("explorer.exe", $"\"{DataDirectory.Root}\"") { UseShellExecute = true }); }
            catch (Exception ex) { MessageBox.Show(this, $"无法打开数据目录：{ex.Message}", "打开失败", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        };
        var about = Section("关于");
        about.AddBlock(ModernUi.SetForegroundRole(new Label
        {
            AutoSize = true, BackColor = Color.Transparent,
            Text = $"EveryStage 终端机 {Application.ProductVersion}\n设备 ID：{_identity.DeviceId}\n数据目录：{DataDirectory.Root}\n" +
                   "所有发现 / 配对 / 投屏数据只在局域网内传输，不上传任何遥测或使用数据。\n\n" +
                   "安全说明：配对后，投屏控制消息和媒体数据都用设备密钥认证（防伪造、防重放），但媒体内容本身没有加密，" +
                   "同一局域网内能抓包的人可以看到画面、听到声音。请只在受信任的局域网中使用。",
        }, UiForegroundRole.Muted));
        about.AddButtons(openDataButton);

        var heading = new Panel { Dock = DockStyle.Top, Height = 48, BackColor = Color.Transparent };
        heading.Controls.Add(ModernUi.SetForegroundRole(new Label
        {
            Text = "设置", AutoSize = true, Location = new Point(0, 8),
            Font = new Font(ModernUi.UiFontSemibold, 15F), BackColor = Color.Transparent,
        }, UiForegroundRole.Text));
        heading.Controls.Add(_savedLabel);

        // --- 分区分页导航 (D-03) ---
        // Keep the selected section highlighted across live palette changes.
        var navButtons = new List<Button>();
        var nav = new FlowLayoutPanel
        {
            Dock = DockStyle.Left, Width = LogicalToDeviceUnits(148), FlowDirection = FlowDirection.TopDown,
            WrapContents = false, BackColor = Color.Transparent, Padding = new Padding(0, 8, 8, 0),
        };

        int selected = -1;
        _refreshNavigation = () =>
        {
            var palette = ModernUi.PaletteFor(this);
            for (int i = 0; i < navButtons.Count; i++)
            {
                var button = navButtons[i];
                bool active = i == selected;
                button.BackColor = active ? palette.AccentFill : palette.Surface;
                button.ForeColor = active ? palette.AccentFillForeground : palette.Text;
                button.FlatAppearance.BorderColor = active ? palette.AccentFill : palette.Border;
            }
        };
        _refreshSection = () =>
        {
            if (sections[selected] == output)
            {
                _loading = true;
                try { PopulateMonitorComboBox(_settingsStore.Current.PreferredMonitorDeviceName); }
                finally { _loading = false; }
                _ = RefreshAudioOutputsAsync();
            }
            else if (sections[selected] == diagnostics) RefreshDiagnostics();
        };

        void SelectSection(int index)
        {
            if (selected == index) return;
            page.SuspendLayout();
            try
            {
                if (selected < 0)
                {
                    foreach (var section in sections) section.Visible = false;
                }
                else sections[selected].Visible = false;
                selected = index;
                sections[index].FitToWidth(SectionWidth(sections[index]));
                sections[index].Visible = true;
                _refreshNavigation();
            }
            finally { page.ResumeLayout(true); }
            page.PerformLayout();
            page.AutoScrollPosition = Point.Empty;
            _refreshSection();
        }

        for (int i = 0; i < sections.Count; i++)
        {
            int index = i;
            var navButton = new RoundedActionButton
            {
                Text = sectionTitles[i], TextAlign = ContentAlignment.MiddleLeft,
                Width = LogicalToDeviceUnits(132), Height = LogicalToDeviceUnits(36),
                Margin = new Padding(0, 0, 0, 4),
            };
            ModernUi.StyleButton(navButton);
            navButton.Click += (_, _) => SelectSection(index);
            navButtons.Add(navButton);
            nav.Controls.Add(navButton);
        }
        _selectSettingsSection = SelectSection;
        SelectSection(0); // 外观 first, as before (it headed the old single scroll page)

        // Dock order: within body the nav must claim the left edge first, so page is added before
        // the nav (later additions dock first). At this level heading (Top) still goes in last.
        var body = new Panel { Dock = DockStyle.Fill, BackColor = Color.Transparent };
        body.Controls.Add(page);
        body.Controls.Add(nav);
        Controls.Add(body);
        Controls.Add(heading);
        WireInstantSave();
    }

    /// <summary>Every control saves its own field at once.</summary>
    private void WireInstantSave()
    {
        _castSwitchDefaultCheckbox.CheckedChanged += (_, _) =>
            Commit(s => s.CastSwitchDefaultOn = _castSwitchDefaultCheckbox.Checked, "启动时投屏开关默认值");
        _monitorComboBox.SelectedIndexChanged += (_, _) =>
        {
            var selected = _monitorComboBox.SelectedItem as MonitorComboItem;
            string? name = selected is { DeviceName: AutoSelectMonitor } or null ? null : selected.DeviceName;
            string? previous = _settingsStore.Current.PreferredMonitorDeviceName;
            if (name == previous) return;
            CommitDangerous(s => s.PreferredMonitorDeviceName = name, s => s.PreferredMonitorDeviceName = previous, "扩展屏",
                $"把扩展屏改为「{selected?.ToString() ?? "自动选择"}」？\n大屏会在显示设置变化或重启后绑定到新的显示器。");
        };
        _programVideoMode.SelectedIndexChanged += (_, _) =>
            Commit(s => s.ProgramVideoScaleMode = (ProgramVideoMode)_programVideoMode.SelectedIndex, "大屏画面缩放模式");
        _programVideoPercent.ValueChanged += (_, _) =>
            Commit(s => s.ProgramVideoScalePercent = (int)_programVideoPercent.Value, "大屏画面尺寸");
        _defaultStayDurationEnabledCheckbox.CheckedChanged += (_, _) => CommitStayDuration();
        _defaultStayDurationSeconds.ValueChanged += (_, _) => CommitStayDuration();
        _completionComboBox.SelectedIndexChanged += (_, _) =>
            Commit(s => s.DefaultCompletionAction = CompletionChoices[Math.Max(0, _completionComboBox.SelectedIndex)].Action, "默认「播完后」");
        _transitionComboBox.SelectedIndexChanged += (_, _) =>
            Commit(s => s.Transition = (TransitionStyle)Math.Max(0, _transitionComboBox.SelectedIndex), "大屏过场");
        _transitionMilliseconds.ValueChanged += (_, _) =>
            Commit(s => s.TransitionMilliseconds = (int)_transitionMilliseconds.Value, "大屏过场时长");
        _slideTransitionSource.SelectedIndexChanged += (_, _) =>
            Commit(s => s.UnifySlideTransitions = _slideTransitionSource.SelectedIndex == 0, "PPT 转场来源");
        _slideTransitionPicker.SelectionChanged += () => Commit(s =>
        {
            s.SlideTransition = _slideTransitionPicker.Effect;
            s.SlideTransitionDirection = _slideTransitionPicker.Direction;
            s.SlideTransitionMilliseconds = _slideTransitionPicker.Milliseconds;
        }, "PPT 翻页过场");
        _keepMorph.CheckedChanged += (_, _) => Commit(s => s.KeepMorphTransitions = _keepMorph.Checked, "平滑转场设置");
        _keepAutoAdvance.CheckedChanged += (_, _) => Commit(s => s.KeepAutoAdvanceTransitions = _keepAutoAdvance.Checked, "自动换片设置");
        _transitionOnBlack.CheckedChanged += (_, _) => Commit(s => s.TransitionOnBlackScreen = _transitionOnBlack.Checked, "黑屏 / 白屏过场");
        _keepOriginalByDefault.CheckedChanged += (_, _) => Commit(s => s.KeepOriginalTransitionsByDefault = _keepOriginalByDefault.Checked, "新文件默认保留原转场");
        _passthroughEnabled.CheckedChanged += (_, _) => Commit(s => s.PassthroughEnabled = _passthroughEnabled.Checked, "直通模式");
        _passthroughSuite.SelectedIndexChanged += (_, _) => Commit(s => s.PassthroughSuite = (PassthroughSuitePreference)_passthroughSuite.SelectedIndex, "直通套件首选");
        _wpsPresenterCompatibility.CheckedChanged += (_, _) => Commit(s => s.WpsPresenterCompatibility = _wpsPresenterCompatibility.Checked, "WPS 演讲者兼容模式");
        _passthroughPreheatDocuments.CheckedChanged += (_, _) => Commit(s => s.PassthroughPreheatDocuments = _passthroughPreheatDocuments.Checked, "直通预热文档");
        _passthroughPreheatNextShow.CheckedChanged += (_, _) => Commit(s => s.PassthroughPreheatNextShow = _passthroughPreheatNextShow.Checked, "直通预热下一份文稿");
    }

    private void CommitStayDuration()
    {
        _defaultStayDurationSeconds.Enabled = _defaultStayDurationEnabledCheckbox.Checked;
        Commit(s => s.DefaultStayDurationSeconds = _defaultStayDurationEnabledCheckbox.Checked ? (int)_defaultStayDurationSeconds.Value : null, "默认停留时长");
    }

    /// <summary>Saves one change at once. On failure the operator is told and the page shows the stored
    /// values again. No-op while the page itself is loading values.</summary>
    private bool Commit(Action<AppSettings> change, string what)
    {
        if (_loading) return true;
        var updated = _settingsStore.Current.Clone();
        change(updated);
        try { _settingsStore.Save(updated); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, $"{what}未保存：{DataDirectory.Describe(ex)}", "保存失败", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            ReloadFromSettings();
            return false;
        }
        _savedLabel.Text = $"{what}已保存";
        return true;
    }

    /// <summary>A risky change (扩展屏, 音频输出设备, the global 急停 key): ask first, save, then offer 撤销
    /// for 10 seconds (<paramref name="undo"/> puts back only this field).</summary>
    private bool CommitDangerous(Action<AppSettings> change, Action<AppSettings> undo, string what, string question)
    {
        if (_loading) return true;
        if (MessageBox.Show(this, question, what, MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes
            || !Commit(change, what))
        {
            ReloadFromSettings();
            return false;
        }
        if (ShowToast is { } show)
        {
            var toast = show($"{what}已更改。10 秒内可撤销。", ToastSeverity.Info, new[]
            {
                new ToastAction("撤销", () =>
                {
                    if (Commit(undo, what)) _savedLabel.Text = $"{what}已撤销";
                    ReloadFromSettings();
                }),
            });
            var expiry = new System.Windows.Forms.Timer { Interval = 10_000 };
            expiry.Tick += (_, _) => { expiry.Dispose(); toast?.Dismiss(); }; // toast is null while queued (DEV-10)
            expiry.Start();
        }
        return true;
    }

    /// <summary>Puts the stored settings back into every control (after a failed save, 撤销, 恢复默认 or 导入)
    /// without saving anything.</summary>
    public void ReloadFromSettings()
    {
        var settings = _settingsStore.Current;
        _loading = true;
        try
        {
            _themeComboBox.SelectedIndex = Math.Clamp((int)settings.Theme, 0, _themeComboBox.Items.Count - 1);
            _castSwitchDefaultCheckbox.Checked = settings.CastSwitchDefaultOn;
            PopulateMonitorComboBox(settings.PreferredMonitorDeviceName);
            _programVideoMode.SelectedIndex = (int)settings.ProgramVideoScaleMode;
            _programVideoPercent.Value = settings.ProgramVideoScalePercent;
            PopulateAudioOutputs(settings.AudioOutputDeviceId);
            _defaultStayDurationEnabledCheckbox.Checked = settings.DefaultStayDurationSeconds.HasValue;
            _defaultStayDurationSeconds.Value = Math.Clamp(settings.DefaultStayDurationSeconds ?? 10, 1, 3600);
            _defaultStayDurationSeconds.Enabled = settings.DefaultStayDurationSeconds.HasValue;
            _completionComboBox.SelectedIndex = Math.Max(0, Array.FindIndex(CompletionChoices, c => c.Action == settings.DefaultCompletionAction));
            _transitionComboBox.SelectedIndex = (int)settings.Transition;
            _transitionMilliseconds.Value = Math.Clamp(settings.TransitionMilliseconds, 100, 3000);
            _slideTransitionSource.SelectedIndex = settings.UnifySlideTransitions ? 0 : 1;
            _slideTransitionPicker.SetValues(settings.SlideTransition, settings.SlideTransitionDirection, settings.SlideTransitionMilliseconds);
            _slideTransitionPicker.Enabled = settings.UnifySlideTransitions;
            _keepMorph.Checked = settings.KeepMorphTransitions;
            _keepAutoAdvance.Checked = settings.KeepAutoAdvanceTransitions;
            _transitionOnBlack.Checked = settings.TransitionOnBlackScreen;
            _keepOriginalByDefault.Checked = settings.KeepOriginalTransitionsByDefault;
            _passthroughEnabled.Checked = settings.PassthroughEnabled;
            _passthroughSuite.SelectedIndex = (int)settings.PassthroughSuite;
            _passthroughPreheatDocuments.Checked = settings.PassthroughPreheatDocuments;
            _passthroughPreheatNextShow.Checked = settings.PassthroughPreheatNextShow;
            _httpControlCheckbox.Checked = settings.HttpControlEnabled;
            _castClick.SelectedIndex = settings.ClickTakesToAir ? 1 : 0;
            _goLiveFade.Value = Math.Clamp(settings.GoLiveFadeMilliseconds, 0, 2000);
            _ftbDuration.Value = Math.Clamp(settings.FadeToBlackMilliseconds, 0, 2000);
            _autoAdvanceCheck.Checked = settings.AutoAdvanceToNextActivity;
            _autoPreviewNextCheck.Checked = settings.AutoPreviewNext;
            UpdateKeyVisualLabel(settings.MainKeyVisualPath);
            foreach (var (action, button) in _hotkeyButtons) button.Keys = settings.HotkeyFor(action);
            if (_globalEmergency != null) _globalEmergency.Checked = settings.GlobalEmergencyStopEnabled;
            if (_globalFadeToBlack != null) _globalFadeToBlack.Checked = settings.GlobalFadeToBlackEnabled;
            if (_globalToggleEditor != null) _globalToggleEditor.Checked = settings.GlobalToggleEditorEnabled;
        }
        finally { _loading = false; }
        Invalidate(true);
    }

    /// <summary>「恢复默认」: product defaults for every setting and hotkey; the device name, pairings and
    /// this machine's 扩展屏 / 音频设备 choice are kept.</summary>
    private void RestoreDefaults()
    {
        if (MessageBox.Show(this, "把所有设置和热键恢复为默认值？\n设备名称、配对设备、扩展屏和音频设备的选择不变。", "恢复默认",
                MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
        var current = _settingsStore.Current;
        var defaults = new AppSettings
        {
            PreferredMonitorDeviceName = current.PreferredMonitorDeviceName,
            AudioOutputDeviceId = current.AudioOutputDeviceId,
        };
        try { _settingsStore.Save(defaults); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, $"未能恢复默认：{DataDirectory.Describe(ex)}", "保存失败", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        ReloadFromSettings();
        _savedLabel.Text = "已恢复默认设置";
    }

    private const string SettingsFileFormat = "EveryStage.Settings";

    private sealed class SettingsFile
    {
        public string Format { get; set; } = SettingsFileFormat;
        public string AppVersion { get; set; } = Application.ProductVersion;
        public DateTimeOffset ExportedAt { get; set; } = DateTimeOffset.Now;
        public AppSettings? Settings { get; set; }
    }

    private static readonly System.Text.Json.JsonSerializerOptions SettingsFileJson = new() { WriteIndented = true };

    private void ExportSettings()
    {
        using var dialog = new SaveFileDialog
        {
            Filter = "EveryStage 设置 (*.json)|*.json",
            FileName = $"EveryStage-设置-{DateTime.Now:yyyyMMdd-HHmm}.json",
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            File.WriteAllText(dialog.FileName, System.Text.Json.JsonSerializer.Serialize(new SettingsFile { Settings = _settingsStore.Current }, SettingsFileJson));
            _savedLabel.Text = "设置已导出";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, $"导出失败：{ex.Message}", "导出设置", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private void ImportSettings()
    {
        using var dialog = new OpenFileDialog { Filter = "EveryStage 设置 (*.json)|*.json|所有文件|*.*" };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        AppSettings? imported;
        try
        {
            var file = System.Text.Json.JsonSerializer.Deserialize<SettingsFile>(File.ReadAllText(dialog.FileName));
            imported = file is { Format: SettingsFileFormat } ? file.Settings : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            MessageBox.Show(this, $"无法读取设置文件：{ex.Message}", "导入设置", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        if (imported == null)
        {
            MessageBox.Show(this, "这不是 EveryStage 导出的设置文件。", "导入设置", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        if (imported.SchemaVersion > AppSettings.CurrentSchemaVersion)
        {
            MessageBox.Show(this, "这个设置文件来自更新版本的 EveryStage，本版本无法正确读取。请先升级。", "导入设置", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        if (MessageBox.Show(this, "用这个文件替换当前的设置和热键？\n本机的扩展屏和音频设备选择保持不变。", "导入设置",
                MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
        var current = _settingsStore.Current;
        imported.SchemaVersion = AppSettings.CurrentSchemaVersion;
        imported.PreferredMonitorDeviceName = current.PreferredMonitorDeviceName;
        imported.AudioOutputDeviceId = current.AudioOutputDeviceId;
        imported.Hotkeys ??= new(HotkeyDefaults.Codes);
        try { _settingsStore.Save(imported); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, $"导入未保存：{DataDirectory.Describe(ex)}", "保存失败", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        ReloadFromSettings();
        _savedLabel.Text = "设置已导入";
    }

    /// <summary>One settings section: a rounded surface card with a title (and optional effect tag),
    /// then rows / blocks stacked top to bottom. Laid out by hand in <see cref="FitToWidth"/>.</summary>
    /// <summary>设置 · 热键: the minimum show set, each recorded by pressing it; conflicts are refused,
    /// every change is saved at once.</summary>
    private void BuildHotkeySection(Func<string, string?, UiForegroundRole, SettingsSection> section, AppSettings settings)
    {
        var hotkeys = section("热键", "即时生效", UiForegroundRole.Accent);
        var globalEmergency = new CheckBox { Text = "全局注册", AutoSize = true, Checked = settings.GlobalEmergencyStopEnabled, AccessibleName = "全局急停热键" };
        _globalEmergency = globalEmergency;
        var globalFadeToBlack = new CheckBox { Text = "全局注册", AutoSize = true, Checked = settings.GlobalFadeToBlackEnabled, AccessibleName = "全局黑场热键" };
        _globalFadeToBlack = globalFadeToBlack;
        var globalToggleEditor = new CheckBox { Text = "全局注册", AutoSize = true, Checked = settings.GlobalToggleEditorEnabled, AccessibleName = "全局切换编辑器热键" };
        _globalToggleEditor = globalToggleEditor;
        var buttons = _hotkeyButtons;
        bool reverting = false;

        bool SaveWith(Action<AppSettings> change, string what)
        {
            var updated = _settingsStore.Current.Clone();
            change(updated);
            try { _settingsStore.Save(updated); return true; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                MessageBox.Show(this, $"{what}未保存：{DataDirectory.Describe(ex)}", "保存失败", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return false;
            }
        }

        // L-03: the two Assign rejections below are pure feedback (nothing to decide, no detail to
        // read back), so they go to the toast stack like other result notices; the modal stays as
        // the fallback when no toast host is wired. Confirmations and failed-save reports elsewhere
        // in this section keep their modals — those need a decision or must not be missed.
        void NotifyHotkeyProblem(string message, string title, MessageBoxIcon icon)
        {
            if (ShowToast is { } show) show(message, ToastSeverity.Warning, Array.Empty<ToastAction>());
            else MessageBox.Show(this, message, title, MessageBoxButtons.OK, icon);
        }

        void Assign(HotkeyAction action, Keys keys)
        {
            var button = buttons[action];
            if (!Hotkeys.IsAssignable(keys))
            {
                // OP-21: this list must stay exactly IsAssignable's exclusion set — Space is
                // NOT in it (Space is the default pause key; binding it hits the conflict
                // branch below, which names the occupant). The old copy listed Space here.
                NotifyHotkeyProblem($"{Hotkeys.Format(keys)} 不能用作热键（Tab、Delete、退格、菜单键和单独的修饰键保留给系统与编辑）。", "热键", MessageBoxIcon.Information);
                return;
            }
            var current = _settingsStore.Current;
            var map = Enum.GetValues<HotkeyAction>().ToDictionary(a => a, current.HotkeyFor);
            if (Hotkeys.ConflictWith(map, action, keys) is { } other)
            {
                NotifyHotkeyProblem($"{Hotkeys.Format(keys)} 已被「{Hotkeys.Label(other)}」使用，未修改。请先给那一项换一个键。", "热键冲突", MessageBoxIcon.Warning);
                return;
            }
            if (action == HotkeyAction.EmergencyStopGlobal)
            {
                int previous = current.HotkeyCode(action);
                if (CommitDangerous(s => s.Hotkeys[action] = (int)keys, s => s.Hotkeys[action] = previous, "全局急停键",
                        $"把全局急停键改为 {Hotkeys.Format(keys)}？\n演出中请确认新键不会被误按，也没有被其他程序占用。"))
                    button.Keys = keys;
                return;
            }
            if (SaveWith(s => s.Hotkeys[action] = (int)keys, "热键")) button.Keys = keys;
        }

        foreach (var action in Enum.GetValues<HotkeyAction>())
        {
            var button = new HotkeyCaptureButton(settings.HotkeyFor(action)) { AccessibleName = Hotkeys.Label(action) };
            buttons[action] = button;
            button.KeyCaptured += keys => Assign(action, keys);
            var reset = new RoundedActionButton { Text = "恢复默认", Width = 84, Height = 30 };
            ModernUi.StyleButton(reset);
            // An action whose default is unbound cannot go through Assign: IsAssignable
            // rejects Keys.None. Resetting such an action clears the binding instead. (No
            // current action has an unbound default; the guard stays for future ones.)
            reset.Click += (_, _) =>
            {
                if (Hotkeys.Defaults[action] == Keys.None)
                {
                    if (SaveWith(s => s.Hotkeys[action] = (int)Keys.None, "热键")) button.Keys = Keys.None;
                    return;
                }
                Assign(action, Hotkeys.Defaults[action]);
            };
            string description = action switch
            {
                HotkeyAction.EmergencyStopGlobal => "停止输出：大屏断开、预览与背景音乐停止，没有撤销。勾选「全局注册」后，其他程序在前台时也有效：Windows 不允许注册时（F12 常被系统保留给调试器）自动改用只识别这一个键的键盘监听，不记录任何按键。以管理员身份运行的程序在前台时可能收不到。",
                HotkeyAction.EmergencyStopLocal => "EveryStage 窗口在前台时停止输出；歌单面板展开时先收起面板；光标在输入框里时先由输入框处理（文件搜索框按 Esc 清除搜索，不停止输出）。",
                HotkeyAction.Take => "把活动窗口的内容从头投到大屏（位置归零，演示文稿从起始页开始）。",
                HotkeyAction.PauseProgram => "大屏有本地媒体在播时暂停 / 继续大屏，否则暂停 / 继续预览。在输入框里打字时不生效。",
                HotkeyAction.PreviousItem => "活动：回到当前环节的上一项。",
                HotkeyAction.NextItem => "活动：当前环节的下一项；环节结束后需要先选中下一个环节。",
                HotkeyAction.FadeToBlack => "大屏渐黑 / 恢复：画面与节目声音一起淡出、一起恢复，输出不断开。勾选「全局注册」后，其他程序在前台时也有效（直通放映时也能黑场）；在输入框里打字或正在编辑 Office 文档时不生效。时长在「输出与播放」里设置。",
                HotkeyAction.ToggleEditor => "Word 实时编辑上屏（或预览）时，把 WPS/Word 编辑窗口切到前台滚动、编辑；再按一次切回 EveryStage 主窗口。勾选「全局注册」后，在编辑器或其他程序里按也有效。没有打开的 Word 编辑窗口时，把 EveryStage 主窗口切到前台。",
                _ => "",
            };
            if (action == HotkeyAction.EmergencyStopGlobal)
                hotkeys.AddRow(Hotkeys.Label(action), description, null, null, button, globalEmergency, reset);
            else if (action == HotkeyAction.FadeToBlack)
                hotkeys.AddRow(Hotkeys.Label(action), description, null, null, button, globalFadeToBlack, reset);
            else if (action == HotkeyAction.ToggleEditor)
                hotkeys.AddRow(Hotkeys.Label(action), description, null, null, button, globalToggleEditor, reset);
            else
                hotkeys.AddRow(Hotkeys.Label(action), description, null, null, button, reset);
        }
        globalEmergency.CheckedChanged += (_, _) =>
        {
            if (reverting || _loading) return;
            bool on = globalEmergency.Checked;
            bool saved = on
                ? SaveWith(s => s.GlobalEmergencyStopEnabled = true, "急停设置")
                : CommitDangerous(s => s.GlobalEmergencyStopEnabled = false, s => s.GlobalEmergencyStopEnabled = true, "全局急停",
                    "关闭全局急停？\n关闭后，只有 EveryStage 窗口在前台时急停键才有效。");
            if (saved) return;
            reverting = true;
            try { globalEmergency.Checked = _settingsStore.Current.GlobalEmergencyStopEnabled; }
            finally { reverting = false; }
        };
        globalFadeToBlack.CheckedChanged += (_, _) =>
        {
            if (reverting || _loading) return;
            // Disabling is not dangerous (only convenience is lost), so no confirmation — unlike
            // the emergency stop above. A failed save reverts the box to the stored value.
            bool saved = SaveWith(s => s.GlobalFadeToBlackEnabled = globalFadeToBlack.Checked, "黑场设置");
            if (saved) return;
            reverting = true;
            try { globalFadeToBlack.Checked = _settingsStore.Current.GlobalFadeToBlackEnabled; }
            finally { reverting = false; }
        };
        globalToggleEditor.CheckedChanged += (_, _) =>
        {
            if (reverting || _loading) return;
            // Disabling is not dangerous (only convenience is lost), so no confirmation — same as 黑场.
            bool saved = SaveWith(s => s.GlobalToggleEditorEnabled = globalToggleEditor.Checked, "切换编辑器设置");
            if (saved) return;
            reverting = true;
            try { globalToggleEditor.Checked = _settingsStore.Current.GlobalToggleEditorEnabled; }
            finally { reverting = false; }
        };
        var resetAll = new RoundedActionButton { Text = "全部恢复默认", Width = 120, Height = 30 };
        ModernUi.StyleButton(resetAll);
        resetAll.Click += (_, _) =>
        {
            if (!SaveWith(s => { s.Hotkeys = new(HotkeyDefaults.Codes); s.GlobalEmergencyStopEnabled = true; s.GlobalFadeToBlackEnabled = true; s.GlobalToggleEditorEnabled = true; }, "热键")) return;
            foreach (var (action, button) in buttons) button.Keys = Hotkeys.Defaults[action];
            globalEmergency.Checked = true;
            globalFadeToBlack.Checked = true;
            globalToggleEditor.Checked = true;
        };
        hotkeys.AddNote("Space（空格）默认是全局播放 / 暂停（大屏有本地媒体在播时控制大屏，否则控制预览）；下一项只用按钮或 Ctrl+→。在输入框里打字时这些键不生效。PDF 翻页和音频播放条自己的按键固定，不在此列。");
        hotkeys.AddButtons(resetAll);
    }

    private sealed class SettingsSection : Panel
    {
        // P-06: header fonts created once for the app's lifetime instead of on every
        // OnPaintBackground of every section. Never disposed — process-lifetime by design.
        private static readonly Font TitleFont = new(ModernUi.UiFontSemibold, 11.5F);
        private static readonly Font EffectFont = new(ModernUi.UiFont, 8.5F);

        private readonly string _title;
        private readonly string? _effect;
        private readonly UiForegroundRole _effectRole;
        private readonly List<(Control Item, int Kind)> _items = new(); // 0 block, 1 row, 2 note, 3 buttons
        private readonly List<int> _dividers = new();

        public int MinimumLogicalWidth { get; set; } = 420;

        public SettingsSection(string title, string? effect, UiForegroundRole effectRole)
        {
            _title = title;
            _effect = effect;
            _effectRole = effectRole;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw
                | ControlStyles.SupportsTransparentBackColor | ControlStyles.UserPaint, true);
            BackColor = Color.Transparent;
            Margin = new Padding(0, 0, 0, 12);
        }

        private int S(int v) => LogicalToDeviceUnits(v);

        public void AddBlock(Control control)
        {
            Controls.Add(control);
            _items.Add((control, 0));
        }

        public void AddNote(string text) => AddBlockOf(ModernUi.SetForegroundRole(new Label { Text = text, AutoSize = false, BackColor = Color.Transparent }, UiForegroundRole.Muted), 2);

        public void AddButtons(params Control[] buttons)
        {
            var row = new FlowLayoutPanel { WrapContents = false, BackColor = Color.Transparent, Height = 36, Margin = Padding.Empty };
            foreach (var button in buttons) { button.Margin = new Padding(0, 0, 8, 0); row.Controls.Add(button); }
            AddBlockOf(row, 3);
        }

        public void AddRow(string title, string description, string? effect, UiForegroundRole? effectRole, params Control[] controls) =>
            AddBlockOf(new SettingRow(title, description, effect, effectRole ?? UiForegroundRole.Muted, controls), 1);

        private void AddBlockOf(Control control, int kind)
        {
            Controls.Add(control);
            _items.Add((control, kind));
        }

        public void FitToWidth(int width)
        {
            Width = width;
            int x = S(18), inner = width - S(36), y = S(48);
            _dividers.Clear();
            foreach (var (item, kind) in _items)
            {
                switch (kind)
                {
                    case 1:
                        if (y > S(48)) _dividers.Add(y);
                        item.Bounds = new Rectangle(x, y, inner, item.Height);
                        ((SettingRow)item).FitToWidth(inner);
                        y += item.Height;
                        break;
                    case 2:
                        item.Bounds = new Rectangle(x, y + S(4), inner, TextRenderer.MeasureText(item.Text, item.Font, new Size(inner, 0), TextFormatFlags.WordBreak).Height + S(4));
                        y += item.Height + S(8);
                        break;
                    default:
                        item.Location = new Point(x, y + S(4));
                        if (kind == 3) item.Width = inner;
                        if (item is SlideTransitionPicker picker) picker.FitToWidth(inner);
                        if (item is FlowLayoutPanel { WrapContents: true } wrapping)
                            wrapping.Size = new Size(inner, wrapping.GetPreferredSize(new Size(inner, 0)).Height);
                        y += item.Height + S(12);
                        break;
                }
            }
            Height = y + S(8);
            Invalidate();
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            base.OnPaintBackground(e);
            var g = e.Graphics;
            var palette = ModernUi.PaletteFor(this);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var path = ActivityRowView.RoundedBox(new Rectangle(0, 0, Width - 1, Height - 1), S(10)))
            using (var fill = new SolidBrush(palette.Surface))
            using (var border = new Pen(palette.IsHighContrast ? palette.Border : ModernUi.Mix(palette.Surface, palette.Border, 0.45f)))
            {
                g.FillPath(fill, path);
                g.DrawPath(border, path);
            }
            var titleSize = TextRenderer.MeasureText(_title, TitleFont);
            TextRenderer.DrawText(g, _title, TitleFont, new Point(S(18), S(14)), palette.Text);
            if (_effect != null)
                TextRenderer.DrawText(g, "● " + _effect, EffectFont, new Point(S(18) + titleSize.Width + S(6), S(18)), ModernUi.Foreground(_effectRole, palette));
            using var divider = new Pen(palette.IsHighContrast ? palette.Border : ModernUi.Mix(palette.Surface, palette.Border, 0.35f));
            foreach (int y in _dividers) g.DrawLine(divider, S(18), y, Width - S(18), y);
        }
    }

    /// <summary>A settings row: title (+ effect tag) and a muted description on the left, controls
    /// right-aligned on the right. Taller when the description wraps.</summary>
    private sealed class SettingRow : Panel
    {
        private readonly Label _title;
        private readonly Label _description;
        private readonly Control[] _controls;
        private readonly int[] _naturalWidths;

        public SettingRow(string title, string description, string? effect, UiForegroundRole effectRole, Control[] controls)
        {
            BackColor = Color.Transparent;
            _title = ModernUi.SetForegroundRole(new Label { Text = title, AutoSize = true, BackColor = Color.Transparent, Font = new Font(ModernUi.UiFont, 10F) }, UiForegroundRole.Text);
            _description = ModernUi.SetForegroundRole(new Label { Text = description, AutoSize = false, BackColor = Color.Transparent, Font = new Font(ModernUi.UiFont, 8.5F) }, UiForegroundRole.Muted);
            Controls.Add(_title);
            Controls.Add(_description);
            if (effect != null)
                Controls.Add(ModernUi.SetForegroundRole(new Label { Text = "● " + effect, AutoSize = true, BackColor = Color.Transparent, Font = new Font(ModernUi.UiFont, 8F), Tag = "effect" }, effectRole));
            _controls = controls;
            _naturalWidths = controls.Select(c => c.Width).ToArray();
            Controls.AddRange(controls);
            Height = 64;
        }

        private int S(int v) => LogicalToDeviceUnits(v);

        public void FitToWidth(int width)
        {
            int gap = S(8);
            // Restore the natural widths first: a previous stacked pass may have shrunk a
            // combo, and the decision below must measure the unshrunk row.
            for (int i = 0; i < _controls.Length; i++)
                if (_controls[i].Width != _naturalWidths[i]) _controls[i].Width = _naturalWidths[i];
            int controlsWidth = _controls.Sum(c => c.Width + gap);
            // U1-10: when the controls don't leave room for the minimum description text, the
            // row stacks — description full-width on top, controls on their own line under it
            // (combos shrink to fit) — instead of the controls covering the description.
            bool stacked = controlsWidth + S(24) + S(160) > width;
            int textWidth = stacked ? width : Math.Max(S(160), width - controlsWidth - S(24));
            _title.Location = new Point(0, S(12));
            if (Controls.Cast<Control>().FirstOrDefault(c => Equals(c.Tag, "effect")) is { } tag)
                tag.Location = new Point(_title.Right + S(8), S(14));
            int descriptionHeight = TextRenderer.MeasureText(_description.Text, _description.Font, new Size(textWidth, 0), TextFormatFlags.WordBreak).Height;
            _description.Bounds = new Rectangle(0, _title.Bottom + S(2), textWidth, descriptionHeight);
            if (stacked)
            {
                int y = _description.Bottom + S(8);
                int fixedWidth = 0;
                foreach (var control in _controls) if (control is not ComboBox) fixedWidth += control.Width + gap;
                int combos = _controls.Count(c => c is ComboBox);
                int comboWidth = combos > 0 ? Math.Max(S(80), (width - fixedWidth) / combos) : 0;
                int x = 0, rowHeight = _controls.Length == 0 ? 0 : _controls.Max(c => c.Height);
                foreach (var control in _controls)
                {
                    if (control is ComboBox) control.Width = comboWidth;
                    if (control is Label { AutoEllipsis: true, AutoSize: false } && controlsWidth > width)
                        control.Width = Math.Max(S(40), control.Width - (controlsWidth - width));
                    if (x > 0 && x + control.Width > width)
                    {
                        x = 0;
                        y += rowHeight + gap;
                    }
                    control.Location = new Point(x, y + (rowHeight - control.Height) / 2);
                    x += control.Width + gap;
                }
                Height = y + rowHeight + S(12);
                return;
            }
            Height = Math.Max(S(64), _description.Bottom + S(12));
            int right = width, cy = Height / 2;
            for (int i = _controls.Length - 1; i >= 0; i--)
            {
                var control = _controls[i];
                right -= control.Width;
                control.Location = new Point(right, cy - control.Height / 2);
                right -= gap;
            }
        }
    }

    /// <summary>DEV-23: the ~30 s clipboard-clear timer (created once, restarted on every
    /// successful copy). A WinForms timer ticks on the UI thread, which clipboard access
    /// requires; the tick guards against a disposed panel, since the timer is not owned by
    /// any component container.</summary>
    private System.Windows.Forms.Timer CreateTokenClearTimer()
    {
        var timer = new System.Windows.Forms.Timer { Interval = 30_000 };
        timer.Tick += (_, _) => ClearCopiedTokenFromClipboard();
        return timer;
    }

    private void ClearCopiedTokenFromClipboard()
    {
        _tokenClearTimer?.Stop();
        if (IsDisposed || Disposing || _copiedToken == null) return;
        string copied = _copiedToken;
        _copiedToken = null;
        try
        {
            // Clear ONLY if the clipboard still holds this token: the operator may have
            // copied something else meanwhile, and that content is never touched. When the
            // token is already gone (empty or replaced), there is nothing to do.
            if (Clipboard.GetText() == copied)
            {
                Clipboard.Clear();
                _savedLabel.Text = "剪贴板中的令牌已清除";
            }
            else _savedLabel.Text = "令牌已不在剪贴板中";
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            _savedLabel.Text = "剪贴板被占用，未能清除令牌，请手动清除";
        }
    }

    /// <summary>DEV-05: shows the PPT 翻页过场 section and puts keyboard focus on its
    /// duration slider, for the 详情面板's "统一翻页过场设置..." entry. No-op before the
    /// panel is built; never opens a dialog or changes a value.</summary>
    public void RevealSlideTransition()
    {
        if (_slideTransitionSectionIndex < 0 || _selectSettingsSection == null) return;
        _selectSettingsSection(_slideTransitionSectionIndex);
        _slideTransitionPicker.FocusDuration();
    }

    // Do not scan audio endpoints or the log directory when opening Appearance.
    public void Refresh_() => _refreshSection?.Invoke();

    internal Task RefreshAudioOutputsAsync()
    {
        if (_deviceRefresh is { IsCompleted: false }) return _deviceRefresh;
        return _deviceRefresh = LoadDevicesAsync();
    }

    private async Task LoadDevicesAsync()
    {
        string? error = null;
        try { _devices = await Task.Run(ReadAudioOutputs); }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException
            or UnauthorizedAccessException)
        {
            _devices = Array.Empty<AudioOutputDevice>();
            error = "设备列表暂不可用，请稍后重新打开输出与播放";
        }
        if (IsDisposed || Disposing || _audioOutputComboBox.IsDisposed) return;
        _audioOutputComboBox.AccessibleDescription = error;
        // Use the current choice, even if it changed during the scan.
        PopulateAudioOutputs(_settingsStore.Current.AudioOutputDeviceId);
    }

    private void PopulateAudioOutputs(string? preferredId)
    {
        _refreshingAudioOutputs = true;
        _audioOutputComboBox.BeginUpdate();
        try
        {
            _audioOutputComboBox.Items.Clear();
            _audioOutputComboBox.Items.Add(new AudioOutputItem(null, "跟随系统默认设备"));
            if (_devices != null)
                foreach (var device in _devices)
                    _audioOutputComboBox.Items.Add(new AudioOutputItem(device.Id, device.Name));
            int index = 0;
            if (!string.IsNullOrEmpty(preferredId))
            {
                index = _audioOutputComboBox.Items.Cast<AudioOutputItem>().ToList().FindIndex(item => item.Id == preferredId);
                if (index < 0)
                {
                    index = _audioOutputComboBox.Items.Add(new AudioOutputItem(preferredId, _devices == null ? "已选设备（等待读取）" : "已选择的设备不可用（将使用系统默认）"));
                }
            }
            _audioOutputComboBox.SelectedIndex = index;
        }
        finally
        {
            _audioOutputComboBox.EndUpdate();
            _refreshingAudioOutputs = false;
        }
    }

    private void OnAudioOutputChanged(object? sender, EventArgs e)
    {
        if (_loading || _refreshingAudioOutputs || _audioOutputComboBox.SelectedItem is not AudioOutputItem item) return;
        string? previous = _settingsStore.Current.AudioOutputDeviceId;
        if (item.Id == previous) return;
        CommitDangerous(s => s.AudioOutputDeviceId = item.Id, s => s.AudioOutputDeviceId = previous, "音频输出设备",
            $"把音频输出改为「{item}」？\n之后开始的播放（视频声音和背景音乐）从新设备发声，当前播放不切换。");
    }

    private void PopulateMonitorComboBox(string? preferredDeviceName)
    {
        _monitorComboBox.Items.Clear();
        _monitorComboBox.Items.Add(new MonitorComboItem(AutoSelectMonitor, "自动选择（第一个非主屏）"));

        foreach (var monitor in MonitorService.GetAll().Where(m => !m.IsPrimary))
        {
            string label = $"{monitor.DeviceName} ({monitor.Bounds.Width}x{monitor.Bounds.Height} @ {monitor.Bounds.X},{monitor.Bounds.Y})";
            _monitorComboBox.Items.Add(new MonitorComboItem(monitor.DeviceName, label));
        }

        int selectedIndex = 0;
        for (int i = 0; i < _monitorComboBox.Items.Count; i++)
        {
            if (((MonitorComboItem)_monitorComboBox.Items[i]!).DeviceName == (preferredDeviceName ?? AutoSelectMonitor))
            {
                selectedIndex = i;
                break;
            }
        }
        _monitorComboBox.SelectedIndex = selectedIndex;
    }

    private void SelectTheme(int index)
    {
        if (index == _themeComboBox.SelectedIndex) return;
        var updated = _settingsStore.Current.Clone();
        updated.Theme = (AppTheme)index;
        try { _settingsStore.Save(updated); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, $"主题未保存：{DataDirectory.Describe(ex)}", "保存失败", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        _themeComboBox.SelectedIndex = index;
        _savedLabel.Text = "主题已保存，即时生效。";
    }

    private void RefreshDiagnostics()
    {
        long? logBytes = TryGetLogBytes();
        using var process = Process.GetCurrentProcess();
        long failedLogWrites = DailyRollingLogWriter.FailedWriteCount;
        string logHealth = failedLogWrites == 0
            ? "正常"
            : $"⚠ {failedLogWrites} 条未能写入（最近：{DailyRollingLogWriter.LastFailure}）";
        _diagnosticsLabel.Text =
            $"应用版本：{Application.ProductVersion}\n" +
            $"运行时：{System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription}\n" +
            $"操作系统：{System.Runtime.InteropServices.RuntimeInformation.OSDescription}\n" +
            $"进程运行：{DateTime.Now - process.StartTime:g}\n" +
            $"显示器数量：{Screen.AllScreens.Length}\n" +
            $"日志占用：{(logBytes.HasValue ? $"{logBytes.Value / 1024d / 1024d:F2} MB" : "无法读取")}\n" +
            $"日志写入：{logHealth}\n" +
            $"日志目录：{LogPaths.DefaultRoot}";
    }

    private static long? TryGetLogBytes()
    {
        try
        {
            return Directory.Exists(LogPaths.DefaultRoot)
                ? Directory.EnumerateFiles(LogPaths.DefaultRoot, "*.log", SearchOption.AllDirectories).Sum(path => new FileInfo(path).Length)
                : 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private void OnExportLogsClick(object? sender, EventArgs e)
    {
        using var dialog = new SaveFileDialog
        {
            Filter = "ZIP 压缩包 (*.zip)|*.zip",
            FileName = $"EveryStage-logs-{DateTime.Now:yyyyMMdd-HHmmss}.zip",
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            int count = LogExporter.Export(dialog.FileName);
            _savedLabel.Text = $"已导出 {count} 个日志文件。";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, $"导出失败：{DataDirectory.Describe(ex)}", "日志导出", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    /// <summary>设备名称: saved on leaving the box or Enter (an unchanged or empty name is not saved; an
    /// empty box gets the stored name back).</summary>
    private void SaveDeviceName()
    {
        string name = _deviceNameTextBox.Text.Trim();
        if (name.Length == 0)
        {
            _deviceNameTextBox.Text = _identity.DeviceName;
            _savedLabel.Text = "设备名称不能为空，已恢复原名称";
            return;
        }
        if (name == _identity.DeviceName) return;

        // Mutate then persist, but roll the in-memory name back if the save fails, rather than leaving
        // the new name live (and broadcast in the next beacon) while disk still holds the old one and no
        // error is shown (audit C-25). With DeviceIdentity's degraded-load guard, Save() also throws
        // IOException when this identity was minted over a momentarily-locked file — caught here too.
        string previousName = _identity.DeviceName;
        _identity.DeviceName = name;
        try { _identity.Save(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _identity.DeviceName = previousName;
            MessageBox.Show(this, $"设备名称未保存：{DataDirectory.Describe(ex)}", "保存失败", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        _savedLabel.Text = "设备名称已保存。";
    }

    private sealed class ThemePreviewCard : Control
    {
        private readonly string _title;
        private readonly int _index;
        private readonly Func<int> _selectedIndex;
        private readonly Action<int> _select;

        public ThemePreviewCard(string title, int index, Func<int> selectedIndex, Action<int> select)
        {
            _title = title;
            _index = index;
            _selectedIndex = selectedIndex;
            _select = select;
            Cursor = Cursors.Hand;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                ControlStyles.OptimizedDoubleBuffer | ControlStyles.SupportsTransparentBackColor |
                ControlStyles.Selectable, true);
            BackColor = Color.Transparent;
            TabStop = true;
            AccessibleName = title;
            AccessibleRole = AccessibleRole.RadioButton;
        }

        protected override void OnClick(EventArgs e)
        {
            base.OnClick(e);
            _select(_index);
        }

        protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
        protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }

        protected override bool IsInputKey(Keys keyData) =>
            keyData is Keys.Left or Keys.Right or Keys.Up or Keys.Down or Keys.Space or Keys.Enter || base.IsInputKey(keyData);

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.KeyCode is Keys.Space or Keys.Enter)
            {
                _select(_index);
                e.Handled = true;
                e.SuppressKeyPress = true;
                return;
            }
            if (e.KeyCode is Keys.Left or Keys.Right or Keys.Up or Keys.Down)
            {
                var siblings = Parent?.Controls.OfType<ThemePreviewCard>().ToList();
                if (siblings != null)
                {
                    int i = siblings.IndexOf(this) + (e.KeyCode is Keys.Right or Keys.Down ? 1 : -1);
                    if (i >= 0 && i < siblings.Count) siblings[i].Focus();
                }
                e.Handled = true;
                return;
            }
            base.OnKeyDown(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            var g = e.Graphics;
            bool selected = _selectedIndex() == _index;
            var theme = UiPalette.For((AppTheme)_index);
            var bounds = Rectangle.Inflate(ClientRectangle, -1, -1);
            var palette = ModernUi.PaletteFor(this);
            using var cardFill = new SolidBrush(selected && !palette.IsHighContrast
                ? ModernUi.Mix(palette.Surface, palette.Accent, 0.10f) : palette.SurfaceRaised);
            using var border = new Pen(selected ? ModernUi.Accent : ModernUi.Border, selected ? 2F : 1F);
            using var cardPath = new GraphicsPath();
            int S(int v) => LogicalToDeviceUnits(v);
            int radius = S(12);
            int diameter = radius * 2;
            cardPath.AddArc(bounds.Left, bounds.Top, diameter, diameter, 180, 90);
            cardPath.AddArc(bounds.Right - diameter, bounds.Top, diameter, diameter, 270, 90);
            cardPath.AddArc(bounds.Right - diameter, bounds.Bottom - diameter, diameter, diameter, 0, 90);
            cardPath.AddArc(bounds.Left, bounds.Bottom - diameter, diameter, diameter, 90, 90);
            cardPath.CloseFigure();
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.FillPath(cardFill, cardPath);
            g.DrawPath(border, cardPath);

            // Scaled with the card: at 125–150 % fixed pixels left the title row too short for its font.
            int titleHeight = TextRenderer.MeasureText("跟随系统", Font).Height + S(4);
            var preview = new Rectangle(S(10), S(10), Width - S(20), Math.Max(S(30), Height - S(10) - S(6) - titleHeight - S(10)));
            if ((AppTheme)_index == AppTheme.System)
            {
                // 跟随系统: the light preview with its right half in dark, split on the diagonal.
                DrawThemePreview(g, preview, UiPalette.For(AppTheme.Light));
                using var darkHalf = new GraphicsPath();
                darkHalf.AddPolygon(new[] { new Point(preview.Right, preview.Top), new Point(preview.Right, preview.Bottom),
                    new Point(preview.Left + preview.Width / 3, preview.Bottom), new Point(preview.Left + preview.Width * 2 / 3, preview.Top) });
                using var clip = g.Clip;
                g.SetClip(darkHalf, CombineMode.Intersect);
                DrawThemePreview(g, preview, UiPalette.For(AppTheme.Dark));
                g.Clip = clip;
            }
            else DrawThemePreview(g, preview, theme);

            TextRenderer.DrawText(g, _title, Font, new Rectangle(S(10), preview.Bottom + S(6), Width - S(20), titleHeight),
                ModernUi.Text, TextFormatFlags.Left | TextFormatFlags.VerticalCenter);
            if (selected)
            {
                int r = S(8), x = Width - S(21), y = preview.Bottom + S(6) + titleHeight / 2;
                using var dot = new SolidBrush(palette.AccentFill);
                using var tick = new Pen(palette.AccentFillForeground, S(2));
                g.FillEllipse(dot, x - r, y - r, 2 * r, 2 * r);
                g.DrawLines(tick, new[] { new Point(x - S(4), y), new Point(x - S(1), y + S(3)), new Point(x + S(4), y - S(3)) });
            }
            AccessibleName = selected ? _title + "，已选中" : _title;
            if (Focused && ShowFocusCues)
            {
                using var focus = new Pen(palette.IsHighContrast ? ForeColor : palette.Focus, 2) { DashStyle = DashStyle.Dot };
                g.DrawRectangle(focus, Rectangle.Inflate(ClientRectangle, -S(4), -S(4)));
            }
        }

        private static void DrawThemePreview(Graphics g, Rectangle preview, UiPalette theme)
        {
            // Miniature of the actual rail, media grid, music strip and two monitors.
            void Fill(Color color, int x, int y, int w, int h)
            {
                using var brush = new SolidBrush(color);
                g.FillRectangle(brush, preview.X + x * preview.Width / 100, preview.Y + y * preview.Height / 100,
                    Math.Max(1, w * preview.Width / 100), Math.Max(1, h * preview.Height / 100));
            }
            Fill(theme.Background, 0, 0, 100, 100);
            Fill(theme.Rail, 0, 0, 13, 100);
            Fill(theme.Accent, 3, 10, 7, 15);
            Fill(theme.Muted, 4, 39, 5, 8);
            Fill(theme.Muted, 4, 58, 5, 8);
            Fill(theme.Text, 17, 10, 19, 6);
            Fill(theme.Accent, 47, 7, 16, 13);
            for (int i = 0; i < 6; i++)
            {
                int x = 17 + i % 3 * 16, y = 27 + i / 3 * 27;
                Fill(theme.SurfaceRaised, x, y, 14, 23);
                Fill(ModernUi.Mix(theme.Surface, theme.Accent, i == 0 ? 0.95f : 0.32f), x + 1, y + 2, 12, 12);
                Fill(theme.Muted, x + 2, y + 17, 8, 3);
            }
            Fill(theme.Accent, 17, 86, 46, 5);
            Fill(Color.FromArgb(15, 19, 26), 67, 0, 33, 100);
            for (int i = 0; i < 2; i++)
            {
                int y = 6 + 46 * i;
                Fill(ModernUi.Mix(theme.Accent, Color.Black, 0.66f), 70, y, 27, 32);
                Fill(i == 0 ? theme.Preview : theme.ProgramBorder, 70, y + 35, 14, 4);
            }
        }
    }

    private sealed record AudioOutputItem(string? Id, string Label)
    {
        public override string ToString() => Label;
    }

    private sealed record MonitorComboItem(string DeviceName, string Label)
    {
        public override string ToString() => Label; // what the ComboBox actually renders.
    }
}
