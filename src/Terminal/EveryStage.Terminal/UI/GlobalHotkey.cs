using System.Runtime.InteropServices;

namespace EveryStage.Terminal.UI;

/// <summary>
/// One rebindable operator key that also works while another program is in front （黑场 Ctrl+B and
/// 切换编辑器 Ctrl+Shift+W by default, 设置 · 热键) — the same three routes as
/// <see cref="EmergencyStopHotkey"/>, with one addition: a suppress predicate (focus inside a text
/// box) that all three routes honour, so the key keeps editing text instead of firing. The routes:
/// <list type="number">
/// <item>RegisterHotKey on a message-only window (MOD_NOREPEAT) — the preferred route.</item>
/// <item>When Windows refuses it — another program owns the key — a low-level keyboard hook that
/// looks at nothing but that one key: no key is recorded or logged, every key (that one
/// included) is passed on unchanged, and the callback only posts the toggle to the UI thread.</item>
/// <item>Inside EveryStage the key also toggles through a message filter, including in this
/// application's own modal dialogs (and when neither global route is available).</item>
/// </list>
/// Windows does not deliver keys typed into a program running as administrator to a non-elevated hook, so
/// with an elevated program in front only route 1 works.
/// </summary>
internal sealed class GlobalHotkey : NativeWindow, IMessageFilter, IDisposable
{
    private const int HotkeyId = 0x4654; // distinct from EmergencyStopHotkey's 0x4553
    private const int WH_KEYBOARD_LL = 13;
    private const int WM_KEYDOWN = 0x100, WM_SYSKEYDOWN = 0x104;
    private readonly Action _toggle;
    private readonly Action<string> _failure;
    private readonly Func<bool>? _suppress;
    private readonly string _name; // for the failure notice: 黑场 / 切换编辑器
    private readonly string _insideHint; // what still works inside EveryStage when global fails
    private readonly HookProc _hookProc; // kept alive: Windows calls it through a function pointer
    private readonly SynchronizationContext? _ui;
    private Keys _key = Keys.None;
    private bool _enabled;
    private bool _registered;
    private IntPtr _hook;
    private bool _keyDown;
    private bool _disposed;

    /// <summary>RegisterHotKey succeeded.</summary>
    public bool Registered => _registered;

    /// <summary>The keyboard-hook fallback is active (registration was refused).</summary>
    public bool HookActive => _hook != IntPtr.Zero;

    /// <summary>The key works globally, by either route.</summary>
    public bool Global => _registered || HookActive;

    /// <summary>Whether the global routes are currently meant to be up (the setting).</summary>
    public bool Enabled => _enabled;

    /// <summary>The global key is switched on and has a key, but neither global route is up (and
    /// the hotkey recorder is not holding the routes).</summary>
    public bool GloballyIneffective => _enabled && _key != Keys.None && !Global && !EmergencyStopHotkey.Recording;

    /// <summary>Raised whenever the global state may have changed (Configure, recording
    /// start/stop).</summary>
    internal event Action? GlobalStateChanged;

    public Keys Key => _key;

    private delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct KbdLlHookStruct
    {
        public uint VkCode, ScanCode, Flags, Time;
        public IntPtr ExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr window, int id, uint modifiers, uint key);
    [DllImport("user32.dll")]
    private static extern bool UnregisterHotKey(IntPtr window, int id);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, HookProc proc, IntPtr module, uint threadId);
    [DllImport("user32.dll")]
    private static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int key);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? name);

    /// <param name="toggle">What the key does.</param>
    /// <param name="failure">Shown once when neither global route can be set up.</param>
    /// <param name="suppress">When true, the key is left alone on all three routes (typing).</param>
    /// <param name="name">The action's short name for the failure notice （黑场 / 切换编辑器）.</param>
    /// <param name="insideHint">What pressing the key inside EveryStage still does, for that notice.</param>
    public GlobalHotkey(Action toggle, Action<string> failure, Func<bool>? suppress = null,
        string name = "黑场", string insideHint = "仍可黑场")
    {
        _toggle = toggle;
        _failure = failure;
        _suppress = suppress;
        _name = name;
        _insideHint = insideHint;
        _hookProc = OnKeyboardHook;
        _ui = SynchronizationContext.Current;
        CreateHandle(new CreateParams { Parent = new IntPtr(-3), Caption = $"EveryStage {name}" });
        Application.AddMessageFilter(this);
        EmergencyStopHotkey.RecordingChanged += OnRecordingChanged;
    }

    private void OnRecordingChanged()
    {
        if (_disposed) return;
        if (EmergencyStopHotkey.Recording) ReleaseGlobal();
        else if (_enabled && !Global && _key != Keys.None)
        {
            _enabled = false; // force Configure to set up again
            Configure(true, _key);
        }
        GlobalStateChanged?.Invoke();
    }

    public void Configure(bool enabled) => Configure(enabled, _key);

    /// <summary>Makes <paramref name="key"/> global when <paramref name="enabled"/>; inside EveryStage the
    /// key toggles either way (unless suppressed).</summary>
    public void Configure(bool enabled, Keys key)
    {
        if (_disposed) return;
        if (enabled == _enabled && key == _key && (Global || !enabled)) return;
        ReleaseGlobal();
        _enabled = enabled;
        _key = key;
        if (!enabled || key == Keys.None)
        {
            GlobalStateChanged?.Invoke();
            return;
        }
        uint modifiers = 0x4000; // MOD_NOREPEAT
        if (key.HasFlag(Keys.Alt)) modifiers |= 0x0001;
        if (key.HasFlag(Keys.Control)) modifiers |= 0x0002;
        if (key.HasFlag(Keys.Shift)) modifiers |= 0x0004;
        _registered = RegisterHotKey(Handle, HotkeyId, modifiers, (uint)(key & Keys.KeyCode));
        if (_registered)
        {
            GlobalStateChanged?.Invoke();
            return;
        }
        int error = Marshal.GetLastWin32Error();
        _hook = SetWindowsHookEx(WH_KEYBOARD_LL, _hookProc, GetModuleHandle(null), 0);
        if (_hook == IntPtr.Zero)
            _failure($"全局{_name} {Data.Hotkeys.Format(key)} 无法在全局生效（注册错误 {error}，键盘监听错误 {Marshal.GetLastWin32Error()}）。" +
                     $"在 EveryStage 窗口内按此键{_insideHint}；也可在「设置 · 热键」换一个键。");
        GlobalStateChanged?.Invoke();
    }

    private void ReleaseGlobal()
    {
        if (_registered) UnregisterHotKey(Handle, HotkeyId);
        _registered = false;
        if (_hook != IntPtr.Zero) UnhookWindowsHookEx(_hook);
        _hook = IntPtr.Zero;
        _keyDown = false;
    }

    /// <summary>The low-level hook: matches only this key (with its modifiers), on the key-down
    /// edge, posts the toggle and always passes the key on. Never throws: an exception escaping
    /// a low-level hook proc destabilises input system-wide, so the fire is guarded and the key
    /// is passed on regardless.</summary>
    private IntPtr OnKeyboardHook(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code >= 0 && !EmergencyStopHotkey.Recording && _key != Keys.None)
        {
            var data = Marshal.PtrToStructure<KbdLlHookStruct>(lParam);
            if ((Keys)data.VkCode == (_key & Keys.KeyCode))
            {
                int message = wParam.ToInt32();
                bool down = message is WM_KEYDOWN or WM_SYSKEYDOWN;
                if (down && !_keyDown && ModifiersHeld() == (_key & Keys.Modifiers) && _suppress?.Invoke() != true)
                {
                    try
                    {
                        if (_ui != null) _ui.Post(_ => _toggle(), null); else _toggle();
                    }
                    catch (Exception) { } // the toggle must never take the hook down with it
                }
                _keyDown = down;
            }
        }
        return CallNextHookEx(_hook, code, wParam, lParam);
    }

    private static Keys ModifiersHeld()
    {
        static bool Held(Keys key) => (GetAsyncKeyState((int)key) & 0x8000) != 0;
        var modifiers = Keys.None;
        if (Held(Keys.ControlKey)) modifiers |= Keys.Control;
        if (Held(Keys.ShiftKey)) modifiers |= Keys.Shift;
        if (Held(Keys.Menu)) modifiers |= Keys.Alt;
        return modifiers;
    }

    public bool PreFilterMessage(ref Message m)
    {
        // Inside this application. A registered hotkey arrives as WM_HOTKEY instead; with the hook active,
        // the hook has already seen this key press. Suppressed (typing) keys fall through to the control.
        if ((m.Msg == WM_KEYDOWN || m.Msg == WM_SYSKEYDOWN) && _key != Keys.None && !EmergencyStopHotkey.Recording && !HookActive
            && (Keys)m.WParam.ToInt32() == (_key & Keys.KeyCode) && Control.ModifierKeys == (_key & Keys.Modifiers)
            && _suppress?.Invoke() != true)
        {
            _toggle();
            return true;
        }
        return false;
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == 0x312 && m.WParam.ToInt32() == HotkeyId)
        {
            if (_registered && _suppress?.Invoke() != true) _toggle();
            return;
        }
        base.WndProc(ref m);
    }

    public void Dispose()
    {
        if (_disposed) return;
        Configure(false);
        EmergencyStopHotkey.RecordingChanged -= OnRecordingChanged;
        _disposed = true;
        Application.RemoveMessageFilter(this);
        DestroyHandle();
    }
}
