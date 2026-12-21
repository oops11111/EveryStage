namespace EveryStage.Terminal.Data;

/// <summary>
/// The Terminal's own configuration (PLANNING.md §8.2's 设置 panel: 通用/显示/播放行为/网络与设备/
/// 关于). PLANNING.md names only the five category labels, not any specific field within either —
/// the fields here are this repository's own choices, picked from real "...随手定的，没有依据"
/// values already flagged in other files' README risk lists, rather than invented from nothing.
/// See <see cref="SettingsStore"/> for persistence and <c>UI/Panels/SettingsPanel</c> for the UI.
/// </summary>
public sealed class AppSettings
{
    public const int CurrentSchemaVersion = 5;

    /// <summary>Persisted configuration schema. A missing value denotes the original unversioned
    /// format and is migrated by <see cref="SettingsStore"/> when loaded.</summary>
    public int SchemaVersion { get; set; } = CurrentSchemaVersion;

    public AppTheme Theme { get; set; } = AppTheme.Dark;

    // --- 通用 ---

    /// <summary><c>OutputStateMachine.CastSwitchOn</c>'s value when the Terminal starts up.
    /// PLANNING.md doesn't specify a default (see this project's README "已知风险") — exposing it
    /// here beats permanently baking in a guess. Only applied at startup: changing this setting
    /// while running does not retroactively flip the switch that's already on screen, since
    /// "default" and "current" are different things.</summary>
    public bool CastSwitchDefaultOn { get; set; } = true;
    /// <summary>Register the global 急停 key (<see cref="HotkeyAction.EmergencyStopGlobal"/>, F12 by default)
    /// across applications. On by default (schema 4 turns it on for older settings); when Windows refuses
    /// the key it still works inside EveryStage.</summary>
    public bool GlobalEmergencyStopEnabled { get; set; } = true;

    /// <summary>Operator shortcuts (设置 · 热键) as System.Windows.Forms.Keys values. Missing entries fall
    /// back to <see cref="HotkeyDefaults.Codes"/>; the UI reads them through <c>Hotkeys.HotkeyFor</c>.</summary>
    public Dictionary<HotkeyAction, int> Hotkeys { get; set; } = new(HotkeyDefaults.Codes);

    public int HotkeyCode(HotkeyAction action) =>
        Hotkeys != null && Hotkeys.TryGetValue(action, out var code) ? code : HotkeyDefaults.Codes[action];

    // --- 网络 ---

    /// <summary>HTTP 外控 on 127.0.0.1:18790 with a Bearer token (设置 · 网络). Off until turned on explicitly.</summary>
    public bool HttpControlEnabled { get; set; }

    // --- 显示 ---

    /// <summary><see cref="Display.MonitorInfo.DeviceName"/> of the monitor to bind as the
    /// extended display, e.g. <c>"\\.\DISPLAY2"</c> — null means "first non-primary monitor found"
    /// (<c>MonitorService</c>'s original, still-the-fallback behavior).
    ///
    /// This comment used to claim this "only takes effect on the next Terminal start" because
    /// "this repo has no live display-hotplug re-binding yet" — that stopped being accurate once
    /// <c>Program.HandleDisplaySettingsChanged</c> was added: it re-reads this setting's CURRENT
    /// value (not a value cached at startup) every time <c>SystemEvents.DisplaySettingsChanged</c>
    /// fires, and rebinds live if the freshly-preferred monitor differs from whatever is currently
    /// bound. So a change here CAN take effect without a restart — but only opportunistically,
    /// triggered by some actual display reconfiguration event happening to fire afterward (a
    /// monitor being plugged/unplugged, resolution changing, etc.), not immediately the moment this
    /// setting is saved. There is still no way to force an immediate re-bind on save alone.</summary>
    public string? PreferredMonitorDeviceName { get; set; }

    // --- 播放行为 ---

    private int _masterVolumePercent = 100;
    public int MasterVolumePercent
    {
        get => _masterVolumePercent;
        set => _masterVolumePercent = Math.Clamp(value, 0, 100);
    }

    private ProgramVideoMode _programVideoScaleMode = ProgramVideoMode.Fit;
    private int _programVideoScalePercent = 100;

    /// <summary>Global big-screen picture size （大屏画面尺寸） for local video and image. A file's
    /// own override wins (see <see cref="ProgramSize"/>); Preview and device casts have their own
    /// sizing. Key name kept from when this was video-only, so old settings.json loads unchanged.</summary>
    public ProgramVideoMode ProgramVideoScaleMode
    {
        get => _programVideoScaleMode;
        set => _programVideoScaleMode = Enum.IsDefined(value) ? value : ProgramVideoMode.Fit;
    }

    public int ProgramVideoScalePercent
    {
        get => _programVideoScalePercent;
        set => _programVideoScalePercent = Math.Clamp(value, 50, 100);
    }

    /// <summary>Windows render endpoint ID; null follows the system default for newly opened audio.</summary>
    public string? AudioOutputDeviceId { get; set; }

    /// <summary>Fallback stay duration, in seconds, for a file whose own
    /// <c>MediaFile.StayDuration</c> isn't set — null (the default) preserves the existing
    /// behavior of holding indefinitely. A per-file value, when configured, always wins over this.
    /// Applied immediately: the next file played picks it up, no restart needed.</summary>
    public int? DefaultStayDurationSeconds { get; set; }

    /// <summary>「播完后」 for newly imported files (定格 by default). Existing files and scenarios keep their
    /// own value (migration C); each file can still be changed in its properties.</summary>
    public CompletionAction DefaultCompletionAction { get; set; } = CompletionAction.HoldOnLastFrame;

    /// <summary>主 KV (key visual): the image 「播完回主 KV」 shows on the big screen. Null: black.</summary>
    public string? MainKeyVisualPath { get; set; }

    /// <summary>上屏淡入: when the big screen goes on air, fade it in from black over this long
    /// (0 = cut, the default; at most 2000 ms). Item transitions are separate (过场).</summary>
    public int GoLiveFadeMilliseconds { get; set; }

    /// <summary>单击即上屏: a single click on a file (文件库) or item (流程) puts it on the big screen
    /// instead of in 预览 (PVW). Off by default; turning it on asks first.</summary>
    public bool ClickTakesToAir { get; set; }

    /// <summary>DEV-24(a): 顺序播完后进入下一环节 — when an activity's last item completes with
    /// 播完后 = 下一项, the show advances into the next activity instead of stopping. Off by
    /// default since 2026-12-16: a live show must not cross an activity boundary unnoticed;
    /// turning it on restores the unattended flow. A saved value always wins.</summary>
    public bool AutoAdvanceToNextActivity { get; set; }

    /// <summary>Cue the next activity item in a free preview while Program is live.</summary>
    public bool AutoPreviewNext { get; set; } = true;

    /// <summary>DEV-18: FTB 时长 — how long the fade-to-black takes (0 = cut to black at once,
    /// at most 2000 ms). Separate from 上屏淡入 and from every item/PPT transition; the FTB
    /// fades picture and program audio together and restores both.</summary>
    public int FadeToBlackMilliseconds { get; set; } = 800;

    // --- 过场 ---

    /// <summary>How the big screen changes from one item to the next (an item can override it).</summary>
    public TransitionStyle Transition { get; set; } = TransitionStyle.DipToBlack;

    /// <summary>Length of the 叠化 / 经黑场 transition.</summary>
    public int TransitionMilliseconds { get; set; } = 800;

    // --- PPT 翻页过场 ---

    /// <summary>True: every presentation page turn uses <see cref="SlideTransition"/> instead of the
    /// deck's own transitions (static slides and the native show alike).</summary>
    public bool UnifySlideTransitions { get; set; } = true;
    public SlideTransitionEffect SlideTransition { get; set; } = SlideTransitionEffect.Fade;
    public SlideTransitionDirection SlideTransitionDirection { get; set; } = SlideTransitionDirection.LeftToRight;
    public int SlideTransitionMilliseconds { get; set; } = 800;

    /// <summary>Slides whose own transition is 平滑 (Morph) keep it: it moves objects between slides.</summary>
    public bool KeepMorphTransitions { get; set; } = true;

    /// <summary>Slides that advance on a timer keep their own transition (the change cannot be anticipated).</summary>
    public bool KeepAutoAdvanceTransitions { get; set; } = true;

    /// <summary>Files with no saved <see cref="DocumentPlaybackSettings"/> keep their own page
    /// transitions instead of the unified one (see
    /// <see cref="DocumentPlaybackSettings.EffectiveKeepOriginalTransitions"/>). Off by default:
    /// flipping the look of every untouched deck is an explicit opt-in; a file with a saved
    /// value always keeps that value.</summary>
    public bool KeepOriginalTransitionsByDefault { get; set; }

    // --- PPT 直通模式 ---

    /// <summary>Master switch for local passthrough: a presentation whose item mode is 直通
    /// runs on the extended display. Disabled by default. When off, all decks use static slides.</summary>
    public bool PassthroughEnabled { get; set; }

    /// <summary>Which slide-show engine a passthrough show prefers. Auto prefers WPS (passthrough
    /// is built around WPS's presenter view); the other engine is used when the preferred one is
    /// not installed.</summary>
    public PassthroughSuitePreference PassthroughSuite { get; set; } = PassthroughSuitePreference.Auto;

    /// <summary>WPS presenter recipe: visible application, writable document with a
    /// window opened only at Take, ShowPresenterView set to boolean true. Field-verified
    /// 2026-12-16 (WPS 12.8): without it WPS never creates the presenter window, even
    /// with its own presenter mode checked. On by default; a saved value always wins.</summary>
    public bool WpsPresenterCompatibility { get; set; } = true;

    /// <summary>Preheat: open every passthrough presentation in the activity in the background
    /// (document-level, all of them). A failed file never blocks the others or playback.</summary>
    public bool PassthroughPreheatDocuments { get; set; } = true;

    /// <summary>Prioritise opening the next direct deck without starting playback.
    /// Keep the persisted key for compatibility with existing settings.</summary>
    public bool PassthroughPreheatNextShow { get; set; } = true;

    /// <summary>The 黑场 (FTB) key works globally (like the global 急停 key), so it still blacks
    /// the big screen while WPS's presenter view has the focus. On by default.</summary>
    public bool GlobalFadeToBlackEnabled { get; set; } = true;

    /// <summary>The 切换编辑器 key (<see cref="HotkeyAction.ToggleEditor"/>, Ctrl+Shift+W by default)
    /// works globally (like the 黑场 key), so it still reaches the Word editor while another program
    /// is in front — and back. On by default.</summary>
    public bool GlobalToggleEditorEnabled { get; set; } = true;

    /// <summary>Black / white screen and back also use the slide transition.</summary>
    public bool TransitionOnBlackScreen { get; set; }

    /// <summary>A copy to change and save (every field, so a new setting can never be dropped on save).</summary>
    public AppSettings Clone()
    {
        var copy = (AppSettings)MemberwiseClone();
        copy.Hotkeys = new Dictionary<HotkeyAction, int>(Hotkeys ?? new Dictionary<HotkeyAction, int>());
        return copy;
    }
}

/// <summary>Stored as the settings combo index. Preview-only FitWidth is excluded.</summary>
public enum ProgramVideoMode { Fit = 0, Fill = 1, Stretch = 2 }

/// <summary>PPT 翻页过场: 渐隐渐显 / 翻页效果 / 雨点浸润.</summary>
public enum SlideTransitionEffect { Fade, PageTurn, RainSoak }

/// <summary>Which slide-show engine a passthrough show prefers. Pinned order (Auto = 0):
/// the settings panel casts the combo's selected index to this enum.</summary>
public enum PassthroughSuitePreference { Auto, Wps, MicrosoftOffice }

/// <summary>Which way a slide transition travels.</summary>
public enum SlideTransitionDirection { TopToBottom, BottomToTop, LeftToRight, RightToLeft }

/// <summary>Big-screen transition between items: 直切 / 叠化 / 经黑场.</summary>
public enum TransitionStyle { Cut, Dissolve, DipToBlack }

/// <summary>Stored as its number. <see cref="System"/> (appended, so existing files keep their meaning)
/// follows Windows' app mode and is resolved to Light or Dark by <c>ThemeManager.Resolve</c>.</summary>
public enum AppTheme { Light, Dark, Tech, System }
