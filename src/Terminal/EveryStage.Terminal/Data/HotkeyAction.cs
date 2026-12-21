namespace EveryStage.Terminal.Data;

/// <summary>The operator shortcuts that can be changed in 设置 · 热键 (the minimum show set). PDF page keys
/// and the audio player's own keys stay fixed and are not listed here. Space is the global 播放 / 暂停
/// (the big screen while local media is on air, otherwise 预览) and is only explained, not editable —
/// DEV-24(c): the old "per page (流程 = 下一项)" wording contradicted the wired global play/pause.
///
/// Values are explicit and pinned: a renumbering would silently rebind any key saved by
/// number, so values stay fixed. Value 3 belonged to the retired
/// 从当前位置播放 hotkey (removed with the per-window cast buttons) and stays retired.</summary>
public enum HotkeyAction
{
    /// <summary>急停 from any application (RegisterHotKey); default F12.</summary>
    EmergencyStopGlobal = 0,
    /// <summary>急停 while EveryStage has focus (after the 歌单 drawer is closed); default Esc.</summary>
    EmergencyStopLocal = 1,
    /// <summary>投到大屏 (Take): the active window's content from its head; default Ctrl+Enter.</summary>
    Take = 2,
    /// <summary>播放 / 暂停 (Space by default, 第二十一轮): the big screen while local media is on air,
    /// otherwise 预览.</summary>
    PauseProgram = 4,
    /// <summary>流程 上一项 (within the current section); default Ctrl+←.</summary>
    PreviousItem = 5,
    /// <summary>流程 下一项 (within the current section); default Ctrl+→.</summary>
    NextItem = 6,
    /// <summary>黑场 (FTB, DEV-18): fade the big screen to black with the program audio, keeping the
    /// output connected; pressing again (or ending the show) restores the picture. Global when
    /// the "全局注册" box is ticked in 设置 · 热键 (RegisterHotKey, like the global 急停 key),
    /// app-only otherwise; default Ctrl+B, rebindable like the others.</summary>
    FadeToBlack = 7,
    /// <summary>切换 Word 编辑器 / 主窗口：Word 实时编辑上屏（或预览）时一键把 WPS/Word 编辑窗口切到
    /// 前台滚动、编辑，再按一次切回 EveryStage 主窗口。Global when the "全局注册" box is ticked in
    /// 设置 · 热键 (RegisterHotKey, like the 黑场 key), app-only otherwise; default Ctrl+Shift+W
    /// (Ctrl+W alone is 关闭文档 in WPS/Word, so it must never be the default), rebindable.</summary>
    ToggleEditor = 8,
}

/// <summary>Default key codes (System.Windows.Forms.Keys values, kept as numbers so the settings model
/// has no WinForms dependency): F12, Esc, Ctrl+Enter, Space, Ctrl+←, Ctrl+→, Ctrl+B, Ctrl+Shift+W.</summary>
public static class HotkeyDefaults
{
    private const int Control = 0x20000;
    private const int Shift = 0x10000;

    public static readonly IReadOnlyDictionary<HotkeyAction, int> Codes = new Dictionary<HotkeyAction, int>
    {
        [HotkeyAction.EmergencyStopGlobal] = 123,     // F12
        [HotkeyAction.EmergencyStopLocal] = 27,       // Esc
        [HotkeyAction.Take] = Control | 13,           // Ctrl+Enter
        [HotkeyAction.PauseProgram] = 32,             // Space
        [HotkeyAction.PreviousItem] = Control | 37,   // Ctrl+←
        [HotkeyAction.NextItem] = Control | 39,       // Ctrl+→
        [HotkeyAction.FadeToBlack] = Control | 66,    // Ctrl+B (DEV-18; global when enabled, rebindable)
        [HotkeyAction.ToggleEditor] = Control | Shift | 87, // Ctrl+Shift+W (global when enabled, rebindable)
    };
}
