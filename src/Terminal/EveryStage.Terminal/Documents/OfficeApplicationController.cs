using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using EveryStage.Terminal.Data;

namespace EveryStage.Terminal.Documents;

public enum OfficeSuite { Wps, MicrosoftOffice }

public enum OfficeAppKind { Writer, Presentation }

/// <summary>The automation step that failed, reported to the operator and the document log.</summary>
public enum OfficeStage { StartApplication, OpenFile, GetWindow, StartSlideShow, StripTransitions, Control, Save, Close, Convert }

public sealed class OfficeOperationException : Exception
{
    public OfficeOperationException(OfficeStage stage, string suiteName, string? version, string message, Exception? inner = null)
        : base(message, inner)
    {
        Stage = stage;
        SuiteName = suiteName;
        Version = version;
    }

    public OfficeStage Stage { get; }
    public string SuiteName { get; }
    public string? Version { get; }

    public static string StageName(OfficeStage stage) => stage switch
    {
        OfficeStage.StartApplication => "启动应用",
        OfficeStage.OpenFile => "打开文件",
        OfficeStage.GetWindow => "获取窗口",
        OfficeStage.StartSlideShow => "启动放映",
        OfficeStage.StripTransitions => "去除转场",
        OfficeStage.Control => "放映控制",
        OfficeStage.Save => "保存",
        OfficeStage.Close => "关闭",
        _ => "转换",
    };
}

/// <summary>Which automation servers are registered on this machine.</summary>
public static class OfficeInstallation
{
    public const string Word = "Word.Application", PowerPoint = "PowerPoint.Application";

    // Current WPS registers KWPS/KWPP; older builds (V9 era) register wps/wpp instead. Either reaches
    // the same automation server.
    private static readonly string[] WpsWriterProgIds = { "KWPS.Application", "wps.Application" };
    private static readonly string[] WpsPresentationProgIds = { "KWPP.Application", "wpp.Application" };

    /// <summary>The registered WPS Writer ProgID (the current one when none is registered).</summary>
    public static string WpsWriter => WpsWriterProgIds.FirstOrDefault(IsRegistered) ?? WpsWriterProgIds[0];

    /// <summary>The registered WPS Presentation ProgID (the current one when none is registered).</summary>
    public static string WpsPresentation => WpsPresentationProgIds.FirstOrDefault(IsRegistered) ?? WpsPresentationProgIds[0];

    /// <summary>What to tell the operator when WPS is installed but cannot be automated. The WPS
    /// personal edition — which is what the Microsoft Store installs — does not register its COM
    /// automation interface until this compatibility option is turned on.</summary>
    public const string WpsAutomationDisabledHint =
        "检测到已安装 WPS，但它的 COM 接口未开启（WPS 个人版/微软商店版默认关闭），EveryStage 无法调用它。" +
        "请打开“WPS 配置工具”（开始菜单 → WPS Office → 配置工具，或 WPS 安装目录 office6\\ksomisc.exe），" +
        "在“高级 → 兼容设置”中勾选“WPS Office 兼容第三方系统和软件”，确定后关闭所有 WPS 窗口再重试。" +
        "若已勾选仍无效：在同一工具“高级 → 重置修复 → 重新注册组件”。";

    /// <summary>WPS program files exist on this machine (per-user installs — the personal / Microsoft
    /// Store edition — go to %LocalAppData%\Kingsoft\WPS Office; machine installs to Program Files).</summary>
    public static bool WpsFilesPresent()
    {
        var roots = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        };
        foreach (var root in roots.Where(r => !string.IsNullOrEmpty(r)))
        {
            string wpsRoot = Path.Combine(root, "Kingsoft", "WPS Office");
            try
            {
                if (!Directory.Exists(wpsRoot)) continue;
                foreach (var version in Directory.EnumerateDirectories(wpsRoot))
                {
                    string office6 = Path.Combine(version, "office6");
                    if (File.Exists(Path.Combine(office6, "wps.exe")) || File.Exists(Path.Combine(office6, "wpsoffice.exe")))
                        return true;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return false;
    }

    /// <summary>WPS is installed but neither of its automation servers is registered (see
    /// <see cref="WpsAutomationDisabledHint"/>).</summary>
    public static bool WpsInstalledWithoutAutomation =>
        !SimulateNotInstalled
        && !WpsWriterProgIds.Any(IsRegistered) && !WpsPresentationProgIds.Any(IsRegistered)
        && WpsFilesPresent();

    // Test hook: pretend nothing is installed (degradation paths).
    public static bool SimulateNotInstalled { get; set; }

    public static bool IsRegistered(string progId) => !SimulateNotInstalled && Type.GetTypeFromProgID(progId, throwOnError: false) != null;

    public static bool HasWriter => IsRegistered(WpsWriter) || IsRegistered(Word);
    public static bool HasPresentation => IsRegistered(PowerPoint) || IsRegistered(WpsPresentation);

    /// <summary>Editor for a Word document: the requested suite when installed, otherwise the other one.
    /// WPS first by default (the product's primary office suite).</summary>
    public static OfficeSuite? PickWriter(OfficeOpenMode mode)
    {
        bool wps = IsRegistered(WpsWriter), word = IsRegistered(Word);
        return mode switch
        {
            OfficeOpenMode.MicrosoftOffice when word => OfficeSuite.MicrosoftOffice,
            OfficeOpenMode.Wps when wps => OfficeSuite.Wps,
            _ when wps => OfficeSuite.Wps,
            _ when word => OfficeSuite.MicrosoftOffice,
            _ => null,
        };
    }

    /// <summary>Slide-show engine: PowerPoint first — its full-screen show keeps rendering (and can be
    /// captured) while moved behind the Program output; WPS Presentation second.</summary>
    public static OfficeSuite? PickPresentation() =>
        IsRegistered(PowerPoint) ? OfficeSuite.MicrosoftOffice : IsRegistered(WpsPresentation) ? OfficeSuite.Wps : null;

    /// <summary>Slide-show engine for a passthrough show: the preferred suite when installed,
    /// otherwise the other one. Auto prefers WPS — passthrough is built around WPS's presenter
    /// view; PowerPoint is the fallback, not the other way round.</summary>
    public static OfficeSuite? PickPassthroughSuite(PassthroughSuitePreference preference)
    {
        bool wps = IsRegistered(WpsPresentation), office = IsRegistered(PowerPoint);
        return preference switch
        {
            PassthroughSuitePreference.Wps when wps => OfficeSuite.Wps,
            PassthroughSuitePreference.MicrosoftOffice when office => OfficeSuite.MicrosoftOffice,
            _ when wps => OfficeSuite.Wps,
            _ when office => OfficeSuite.MicrosoftOffice,
            _ => null,
        };
    }
}

/// <summary>
/// Late-bound COM automation of one WPS or Microsoft Office application instance for one document:
/// start, open, save, close, and (for presentations) run and drive a slide show. Every method must run on
/// the owning <see cref="StaDispatcher"/> thread. Failures throw <see cref="OfficeOperationException"/>
/// carrying the stage.
///
/// Only an application identified at startup and confirmed empty may be asked to quit.
/// A hung or shared Office instance can contain unrelated edits and must not be killed.
/// </summary>
internal sealed partial class OfficeApplicationController
{
    private readonly OfficeSuite _suite;
    private readonly OfficeAppKind _kind;
    // No forced cleanup until COM identifies its own newly created application window.
    // A failed/password-protected open may never call Start, and another session can start
    // the same suite concurrently. A process-name diff alone cannot establish ownership.
    private sealed record StartedProcess(int Id, DateTime StartedUtc);
    private volatile StartedProcess? _startedProcess;
    private uint _applicationProcess;
    private dynamic? _app;
    private dynamic? _document;
    private dynamic? _showWindow;
    private bool _openedWithWindow;
    // WPS presenter compatibility recipe: visible application, writable
    // document with a window. Field evidence 2026-12-16: with the application
    // invisible and the document read-only, WPS never created the presenter
    // window even with its own presenter mode checked.
    private bool _presenterRecipe;
    private string? _path;

    public OfficeApplicationController(OfficeSuite suite, OfficeAppKind kind)
    {
        _suite = suite;
        _kind = kind;
    }

    public OfficeSuite Suite => _suite;
    public string SuiteName => _suite == OfficeSuite.Wps ? "WPS" : "Microsoft Office";
    public string? Version { get; private set; }
    public bool IsDocumentOpen => _document != null;

    /// <summary>False once the application process is gone (crashed or killed): its COM server no longer
    /// answers. Any other error (busy, dialog open) counts as alive.</summary>
    public bool ApplicationAlive
    {
        get
        {
            if (_app == null) return false;
            try { _ = _app.Name; return true; }
            catch (System.Runtime.InteropServices.COMException ex) when (ex.HResult is unchecked((int)0x800706BA) or unchecked((int)0x80010108) or unchecked((int)0x800401FD))
            { return false; }
            catch (Exception) { return true; }
        }
    }

    private string ProgId => (_suite, _kind) switch
    {
        (OfficeSuite.Wps, OfficeAppKind.Writer) => OfficeInstallation.WpsWriter,
        (OfficeSuite.Wps, _) => OfficeInstallation.WpsPresentation,
        (_, OfficeAppKind.Writer) => OfficeInstallation.Word,
        _ => OfficeInstallation.PowerPoint,
    };

    // WPS in multi-component mode runs wps.exe / wpp.exe; in integrated mode (the personal edition's
    // default, one tabbed window) documents run in wpsoffice.exe. Looking for only one name meant the
    // slide-show window, dialogs and lingering processes were never found in the other mode. Background
    // services (wpscloudsvr, wpscenter…) are deliberately not listed: they are never ours to touch.
    private string[] ProcessNames => (_suite, _kind) switch
    {
        (OfficeSuite.Wps, OfficeAppKind.Writer) => new[] { "wps", "wpsoffice" },
        (OfficeSuite.Wps, _) => new[] { "wpp", "wpsoffice" },
        (_, OfficeAppKind.Writer) => new[] { "WINWORD" },
        _ => new[] { "POWERPNT" },
    };

    private Process[] SuiteProcesses() => ProcessNames.SelectMany(Process.GetProcessesByName).ToArray();

    private OfficeOperationException Fail(OfficeStage stage, string message, Exception? inner = null) =>
        new(stage, SuiteName, Version, message, inner);

    public void Start()
    {
        _startedProcess = null;
        _applicationProcess = 0;
        var preexisting = SuiteProcesses().Select(p => p.Id).ToHashSet();
        try
        {
            var type = Type.GetTypeFromProgID(ProgId, throwOnError: false)
                ?? throw new InvalidOperationException($"{ProgId} 未注册。");
            _app = Activator.CreateInstance(type) ?? throw new InvalidOperationException($"{ProgId} 无法创建。");
        }
        catch (Exception ex)
        {
            throw Fail(OfficeStage.StartApplication, $"无法启动 {SuiteName}：{ex.Message}", ex);
        }
        try
        {
            var hwnd = new IntPtr(Convert.ToInt64((object)_app.HWND));
            NativeMethods.GetWindowThreadProcessId(hwnd, out uint pid);
            _applicationProcess = pid;
            if (pid != 0 && !preexisting.Contains((int)pid))
            {
                using var process = Process.GetProcessById((int)pid);
                if (ProcessNames.Contains(process.ProcessName, StringComparer.OrdinalIgnoreCase)
                    && !process.ProcessName.Equals("wpsoffice", StringComparison.OrdinalIgnoreCase))
                    _startedProcess = new StartedProcess(process.Id, process.StartTime.ToUniversalTime());
            }
        }
        catch (Exception) { } // No usable HWND or process identity: normal COM close only.
        try { Version = $"{_app!.Name} {_app.Version} ({TryGet(() => (object)_app.Build)})"; }
        catch (Exception) { Version = null; }
    }

    private static string? TryGet(Func<object?> get)
    {
        try { return get()?.ToString(); } catch (Exception) { return null; }
    }

    /// <summary>A .docx/.pptx that is an OLE compound file instead of a zip is encrypted (password to
    /// open). Opening it through automation would pop up a password dialog, so refuse it up front.</summary>
    public static bool IsPasswordProtected(string path)
    {
        string ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext is not (".docx" or ".pptx" or ".ppsx" or ".xlsx")) return false;
        try
        {
            using var stream = File.OpenRead(path);
            Span<byte> head = stackalloc byte[4];
            return stream.Read(head) == 4 && head[0] == 0xD0 && head[1] == 0xCF && head[2] == 0x11 && head[3] == 0xE0;
        }
        catch (IOException) { return false; }
    }

    /// <summary>True when another process holds the file open for writing (so it can only be read).</summary>
    public static bool IsLockedByAnotherProcess(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return false;
        }
        catch (UnauthorizedAccessException) { return false; } // read-only attribute / ACL — reported separately
        catch (IOException) { return true; }
    }

    // ── Writer ───────────────────────────────────────────────────────────────────────────────────

    /// <summary>Opens a Word document in a visible editor window on the operator's screen.</summary>
    public void OpenWriter(string path, bool readOnly, bool visible = true)
    {
        _path = path;
        try
        {
            _app!.Visible = visible;
            if (_startedProcess != null) try { _app.DisplayAlerts = 0; } catch (Exception) { }
            // Encrypted .docx files are refused before this call (IsPasswordProtected). A dummy password
            // argument (to make encrypted .doc files fail fast) made Word wait on a dialog even for
            // unencrypted documents, so an encrypted .doc is left to the open timeout instead.
            _document = _app.Documents.Open(path, false, readOnly, false);
        }
        catch (Exception ex)
        {
            string message = ex.Message.Contains("密码") || ex.Message.Contains("password", StringComparison.OrdinalIgnoreCase)
                ? "文档受密码保护，无法在 EveryStage 中打开。"
                : $"{SuiteName} 无法打开文档：{ex.Message}";
            throw Fail(OfficeStage.OpenFile, message, ex);
        }
        if (visible) PrepareWriterView();
    }

    // A different document may have focus in this Office instance. Never use
    // Application.ActiveWindow as a fallback for capture, scrolling or zoom.
    private dynamic WriterDocumentWindow()
    {
        if (_document == null) throw new InvalidOperationException("文档尚未打开。");
        try { return _document.ActiveWindow ?? _document.Windows[1]; }
        catch (Microsoft.CSharp.RuntimeBinder.RuntimeBinderException) { return _document.Windows[1]; }
    }

    private void PrepareWriterView()
    {
        // Proofing preferences belong to the user and are shared by all windows.
        try { WriterDocumentWindow().View.ShowAll = false; } catch (Exception) { }
    }

    /// <summary>The editor's top-level window.</summary>
    public IntPtr WriterWindow()
    {
        try
        {
            var hwnd = new IntPtr(Convert.ToInt64(WriterDocumentWindow().Hwnd));
            // Word returns its top-level window, WPS its document pane: normalise to the top-level window.
            var root = NativeMethods.GetAncestor(hwnd, NativeMethods.GA_ROOT);
            return root != IntPtr.Zero ? root : hwnd;
        }
        catch (Exception ex)
        {
            throw Fail(OfficeStage.GetWindow, $"无法获取 {SuiteName} 编辑窗口：{ex.Message}", ex);
        }
    }

    public bool WriterIsReadOnly => TryBool(() => _document!.ReadOnly);

    /// <summary>The open document (or presentation) has unsaved edits.</summary>
    public bool IsDirty
    {
        get
        {
            if (_document == null) return false;
            object saved = _document.Saved ?? throw new InvalidOperationException("无法读取文档保存状态。");
            return !Convert.ToBoolean(saved);
        }
    }

    private static bool TryBool(Func<object> get, bool fallback = false)
    {
        try { return Convert.ToBoolean(get()); } catch (Exception) { return fallback; }
    }

    public void SetWriterScrollPercent(double percent)
    {
        try { WriterDocumentWindow().VerticalPercentScrolled = (int)Math.Clamp(percent, 0, 100); } catch (Exception) { }
    }

    /// <summary>Self-test hook: types text at the start of the document (as an operator edit would).</summary>
    internal void InsertTextAtStart(string text) => _document!.Content.InsertBefore(text);

    /// <summary>Editor zoom: the whole page (true) or the page width (false). wdPageFitFullPage = 1, wdPageFitBestFit = 2.</summary>
    public void SetWriterPageFit(bool wholePage)
    {
        try { WriterDocumentWindow().View.Zoom.PageFit = wholePage ? 1 : 2; }
        catch (Exception ex) { throw Fail(OfficeStage.Control, $"无法调整显示比例：{ex.Message}", ex); }
    }

    public void Save()
    {
        if (_document == null) throw Fail(OfficeStage.Save, "没有打开的文档。");
        if (_kind == OfficeAppKind.Writer && WriterIsReadOnly) throw Fail(OfficeStage.Save, "文档以只读方式打开（文件只读或被其他程序占用），不能直接保存。请使用“另存为”。");
        try
        {
            _document.Save();
            if (IsDirty) throw new InvalidOperationException("保存未完成，文档仍有未保存的修改。");
        }
        catch (Exception ex) { throw Fail(OfficeStage.Save, $"保存失败：{ex.Message}", ex); }
    }

    public void SaveAs(string path)
    {
        if (_document == null) throw Fail(OfficeStage.Save, "没有打开的文档。");
        try
        {
            try { _document.SaveAs2(path); }
            catch (Microsoft.CSharp.RuntimeBinder.RuntimeBinderException) { _document.SaveAs(path); }
            string? actual = _document.FullName;
            if (IsDirty || string.IsNullOrWhiteSpace(actual)
                || !string.Equals(Path.GetFullPath(actual), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("未能确认文档已保存到所选位置。");
            _path = path;
        }
        catch (Exception ex) { throw Fail(OfficeStage.Save, $"另存为失败：{ex.Message}", ex); }
    }

    /// <summary>Visible dialog windows of the application (save prompts, compatibility or recovery
    /// notices) — the operator has to answer them in the editor; they never reach Program.</summary>
    public bool HasPendingDialog()
    {
        foreach (var process in SuiteProcesses())
            foreach (var hwnd in NativeMethods.TopLevelWindowsOf(process.Id))
            {
                string cls = NativeMethods.ClassName(hwnd);
                if (cls == "#32770" || cls.StartsWith("bosa_sdm", StringComparison.Ordinal) || cls == "NUIDialog") return true;
            }
        return false;
    }

    // ── Presentation ─────────────────────────────────────────────────────────────────────────────

    public void OpenPresentation(string path, bool withWindow, bool readOnly = false, bool presenterRecipe = false)
    {
        _path = path;
        _presenterRecipe = presenterRecipe;
        try
        {
            if (_startedProcess != null) try { _app!.DisplayAlerts = 1; } catch (Exception) { } // ppAlertsNone
            // The documented external-call recipe makes the application visible
            // before opening; a COM-created instance defaults to invisible and
            // WPS then never creates the presenter window.
            if (presenterRecipe) try { _app!.Visible = true; } catch (Exception) { }
            // Arguments: FileName, ReadOnly, Untitled, WithWindow (msoTrue = -1, msoFalse = 0).
            _document = _app!.Presentations.Open(path, readOnly ? -1 : 0, 0, withWindow ? -1 : 0);
            _openedWithWindow = withWindow;
            if (withWindow && Suite == OfficeSuite.Wps)
            {
                // Activate this document only. WPS can ignore the presenter flag
                // when the automation document has no view or a different tab is active.
                try { _document!.Windows.Item(1).Activate(); } catch (Exception) { }
            }
        }
        catch (Exception ex)
        {
            throw Fail(OfficeStage.OpenFile, $"{SuiteName} 无法打开演示文稿：{ex.Message}", ex);
        }
    }

    public int SlideCount => _document == null ? 0 : TryInt(() => _document.Slides.Count);

    private static int TryInt(Func<object> get, int fallback = 0)
    {
        try { return Convert.ToInt32(get()); } catch (Exception) { return fallback; }
    }

    public string SlideNotes(int slide)
    {
        try
        {
            dynamic shapes = _document!.Slides(slide).NotesPage.Shapes;
            return ((string)shapes.Placeholders(2).TextFrame.TextRange.Text ?? "").Trim();
        }
        catch (Exception) { return ""; }
    }

    /// <summary>Removes the slides' own page transitions from the open presentation (in memory only: the
    /// document is marked unchanged and never saved by a show), so EveryStage's transition is the only one.
    /// Slides whose transition is 平滑 (Morph, PpEntryEffect 3953–3955) or that advance on a timer keep
    /// theirs when asked. Returns the 1-based slides that kept their own transition.</summary>
    public HashSet<int> StripSlideTransitions(bool keepMorph, bool keepAutoAdvance)
    {
        var kept = new HashSet<int>();
        int count = SlideCount;
        bool wasSaved = TryInt(() => _document!.Saved, -1) != 0;
        for (int i = 1; i <= count; i++)
        {
            try
            {
                dynamic transition = _document!.Slides(i).SlideShowTransition;
                int effect = TryInt(() => transition.EntryEffect);
                bool morph = effect is >= 3953 and <= 3955;
                bool timed = TryInt(() => transition.AdvanceOnTime) != 0;
                if (keepMorph && morph || keepAutoAdvance && timed) { kept.Add(i); continue; }
                if (effect != 0) transition.EntryEffect = 0; // ppEffectNone
            }
            catch (Exception) { kept.Add(i); } // could not read or change it: leave the slide as it is
        }
        if (wasSaved) try { _document!.Saved = -1; } catch (Exception) { } // msoTrue: not an edit
        return kept;
    }

    public void ExportSlide(int slide, string path, int width, int height) =>
        _document!.Slides(slide).Export(path, "PNG", width, height);

    /// <summary>The deck's own slide aspect (width/height from PageSetup), or null when it
    /// cannot be read. Slide-image export must use this: a fixed 16:9 height distorts 4:3
    /// and portrait decks in the presenter next-slide and preview browsing.</summary>
    public double? SlideAspect()
    {
        try
        {
            double width = Convert.ToDouble(_document!.PageSetup.SlideWidth);
            double height = Convert.ToDouble(_document!.PageSetup.SlideHeight);
            return width > 0 && height > 0 ? width / height : null;
        }
        catch (Exception) { return null; }
    }

    /// <summary>Run once, then resolve the audience window for this presentation.
    /// The operator UI locates the presenter after Program is bound.</summary>
    public IntPtr StartSlideShow(int startSlide, int? endSlide, bool loop, Rectangle bounds, bool onProgramDisplay)
    {
        _presenterWindow = IntPtr.Zero;
        _presenterProcesses = [];
        _showProcess = 0;
        PresenterStatus = PresenterResult.NotFound;
        PresenterDiagnostics = "";
        _windowsBeforeShow = ProcessWindows();
        _editorWindow = ReadWindowHandle((object?)_app);
        var operatorWindow = NativeMethods.GetForegroundWindow();
        try
        {
            dynamic settings = _document!.SlideShowSettings;
            settings.ShowType = 1; // ppShowTypeSpeaker: full screen (the windowed "browse" show does not render reliably)
            int count = Math.Max(1, SlideCount);
            int first = Math.Clamp(startSlide, 1, count);
            try { settings.RangeType = 2; settings.StartingSlide = first; settings.EndingSlide = Math.Clamp(endSlide ?? count, first, count); } catch (Exception) { } // ppShowSlideRange
            try { settings.LoopUntilStopped = loop ? -1 : 0; } catch (Exception) { }
            // A parked recipe session hid the application when its last show
            // ended; the presenter window only appears for a visible one.
            if (_presenterRecipe) try { _app!.Visible = true; } catch (Exception) { }
            // Apply this last to the same settings instance used by Run.
            PresenterRequested = TryEnablePresenterView((object)settings);
            _showWindow = settings.Run();
        }
        catch (Exception ex)
        {
            throw Fail(OfficeStage.StartSlideShow, $"无法启动放映：{ex.Message}", ex);
        }
        var show = WaitForAudienceWindow(bounds);
        if (show == IntPtr.Zero)
        {
            ExitShow();
            if (operatorWindow != IntPtr.Zero) NativeMethods.SetForegroundWindow(operatorWindow);
            throw Fail(OfficeStage.GetWindow, $"无法确认观众放映窗口（{WindowResolution}），已停止本次放映。");
        }
        if (onProgramDisplay) PlaceShowWindowDirect(show, bounds);
        else PlaceShowWindow(show, bounds);
        // The show grabbed the foreground: hand it back to the operator (EveryStage).
        if (operatorWindow != IntPtr.Zero) NativeMethods.SetForegroundWindow(operatorWindow);
        NativeMethods.GetWindowThreadProcessId(show, out _showProcess);
        return show;
    }

    internal bool PresenterRequested { get; private set; }
    private IntPtr _presenterWindow;
    private uint _showProcess;

    internal bool IsOwnShowWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !NativeMethods.IsWindow(hwnd)) return false;
        NativeMethods.GetWindowThreadProcessId(hwnd, out uint pid);
        return pid != 0 && pid == _showProcess;
    }

    private HashSet<IntPtr> _windowsBeforeShow = new();

    // Only call from the automation STA. Some WPS versions accept a Boolean while
    // others expose the Office MsoTriState. Do not restart a live deck to retry.
    internal string RequestPresenterView(Func<bool> current, bool tryMenu)
    {
        if (_document == null || _showWindow == null || !current()) return "inactive";
        RefreshPresenterProcesses();
        if (!current()) return "inactive";
        // WPS may return a different settings object for an already running show.
        object? settings = null;
        try { settings = _showWindow!.Presentation.SlideShowSettings; } catch (Exception) { }
        bool accepted = false;
        try
        {
            settings ??= _document!.SlideShowSettings;
            accepted = TryEnablePresenterView(settings);
        }
        catch (Exception) { } // The live popup can still work without the settings interface.
        string command = "not-requested";
        if (tryMenu && Suite == OfficeSuite.Wps && current())
            command = TryShowPresenterCommand((object?)_app, _path, current);
        return $"accepted={accepted} liveCommand={command}";
    }

    internal static bool TryEnablePresenterView(object slideShowSettings)
    {
        try
        {
            dynamic settings = slideShowSettings;
            // Boolean true first: that is the documented WPS recipe value, and
            // WPS reads back -1 for the tri-state form without honouring it.
            // PowerPoint converts true to msoTrue (-1) on assignment.
            try { settings.ShowPresenterView = true; } catch (Exception) { }
            if (TryInt(() => settings.ShowPresenterView) is -1 or 1) return true;
            try { settings.ShowPresenterView = -1; } catch (Exception) { }
            return TryInt(() => settings.ShowPresenterView) is -1 or 1;
        }
        catch (Exception) { return false; }
    }

    internal readonly record struct PresenterCandidate(IntPtr Handle, Rectangle Bounds, string Title, string ClassName);

    internal static IntPtr SelectPresenterWindow(IEnumerable<PresenterCandidate> windows, IntPtr audience,
        Rectangle program, Rectangle operatorArea, HashSet<IntPtr> before)
    {
        if (program.IsEmpty || operatorArea.IsEmpty || operatorArea.IntersectsWith(program)) return IntPtr.Zero;
        var possible = windows.Where(w => w.Handle != audience && w.Handle != IntPtr.Zero
            && !w.Bounds.IntersectsWith(program) && w.ClassName != "#32770" && operatorArea.Contains(new Point(w.Bounds.Left + w.Bounds.Width / 2,
                w.Bounds.Top + w.Bounds.Height / 2))
            && w.Bounds.Width >= 320 && w.Bounds.Height >= 200).ToArray();
        // WPS may reuse an existing presenter window. Identify it before considering
        // untitled full-screen windows and ignore palettes and auxiliary dialogs.
        var named = possible.Where(IsPresenter).ToArray();
        if (named.Length != 0) return UniqueWindow(named.Select(w => w.Handle));
        return UniqueWindow(possible.Where(w => !before.Contains(w.Handle) && string.IsNullOrWhiteSpace(w.Title)
            && w.Bounds.Contains(operatorArea) && !w.ClassName.Equals("screenClass", StringComparison.OrdinalIgnoreCase))
            .Select(w => w.Handle));
    }

    // This runs from the operator's UI after the direct show is bound, never from
    // preheating. A late-created window can be discovered again without blocking Take.
    internal bool ActivatePresenterView(IntPtr audience, Rectangle program, Rectangle operatorArea)
    {
        if (operatorArea.IsEmpty || program.IsEmpty || operatorArea.IntersectsWith(program)
            || !IsOwnShowWindow(audience))
        {
            PresenterStatus = PresenterResult.UnsafeDisplay;
            PresenterDiagnostics = $"operator={operatorArea} program={program}";
            return false;
        }
        var windows = PresenterWindows(audience, operatorArea).ToArray();
        var presenter = SelectPresenterWindow(windows, audience, program, operatorArea, _windowsBeforeShow);
        if (presenter == IntPtr.Zero || !IsPresenterProcess(presenter))
        {
            PresenterStatus = windows.Any(IsPresenter) ? PresenterResult.Ambiguous : PresenterResult.NotFound;
            PresenterDiagnostics = $"operator={operatorArea} program={program} windows={windows.Length} "
                + string.Join(", ", windows.Take(8).Select(w => $"{w.ClassName}{w.Bounds} named={IsPresenter(w)}"))
                + " " + DescribeSuiteWindows(audience);
            return false;
        }
        _presenterWindow = presenter;
        if (NativeMethods.GetForegroundWindow() != presenter) NativeMethods.BringToFront(presenter);
        bool active = NativeMethods.IsWindowVisible(presenter) && !NativeMethods.IsIconic(presenter)
            && NativeMethods.GetForegroundWindow() == presenter;
        PresenterStatus = active ? PresenterResult.Active : PresenterResult.FocusDenied;
        PresenterDiagnostics = $"class={NativeMethods.ClassName(presenter)} bounds={NativeMethods.GetVisibleFrame(presenter)}";
        return active;
    }

    internal static IntPtr UniqueWindow(IEnumerable<IntPtr> candidates)
    {
        using var windows = candidates.GetEnumerator();
        if (!windows.MoveNext()) return IntPtr.Zero;
        var first = windows.Current;
        return windows.MoveNext() ? IntPtr.Zero : first;
    }

    public IntPtr RefindShowWindow() => ReadShowRunning() == true ? ReportedShowWindow() : IntPtr.Zero;

    public static void PlaceShowWindow(IntPtr show, Rectangle bounds)
    {
        NativeMethods.SetWindowPos(show, NativeMethods.HWND_NOTOPMOST, bounds.X, bounds.Y, bounds.Width, bounds.Height, NativeMethods.SWP_NOACTIVATE);
        NativeMethods.SetWindowPos(show, NativeMethods.HWND_BOTTOM, 0, 0, 0, 0, NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
    }

    /// <summary>Passthrough placement: the show window covers the extended display and stays above
    /// every other window there, without taking the keyboard focus (the operator drives the show
    /// from the presenter view). Never sent to the bottom: a passthrough show that sinks behind
    /// the Terminal's own output window is invisible to the audience.</summary>
    public static void PlaceShowWindowDirect(IntPtr show, Rectangle bounds)
    {
        if (!NativeMethods.SetWindowPos(show, NativeMethods.HWND_TOPMOST, bounds.X, bounds.Y,
            bounds.Width, bounds.Height, NativeMethods.SWP_NOACTIVATE))
            throw new InvalidOperationException("无法将放映窗口置于扩展屏。");
    }

    private HashSet<IntPtr> ProcessWindows()
    {
        var set = new HashSet<IntPtr>();
        foreach (var process in SuiteProcesses())
            using (process) set.UnionWith(NativeMethods.TopLevelWindowsOf(process.Id));
        if (_suite == OfficeSuite.Wps && _kind == OfficeAppKind.Presentation)
            foreach (var process in Process.GetProcessesByName("wps"))
                using (process) set.UnionWith(NativeMethods.TopLevelWindowsOf(process.Id));
        if (_applicationProcess != 0) set.UnionWith(NativeMethods.TopLevelWindowsOf((int)_applicationProcess));
        return set;
    }

    // An unanswered poll is not evidence that the show ended. Only a missing
    // window, a disconnected COM object or an explicit Done state means end.
    internal bool? ReadShowRunning()
    {
        if (_showWindow == null) return false;
        try { _ = _showWindow.View.State; return true; }
        // RPC_E_CALL_REJECTED / RPC_E_SERVERCALL_RETRYLATER: during startup the
        // window collection can still be empty. Neither signal proves that Run ended.
        catch (COMException ex) when (ex.HResult is unchecked((int)0x80010001)
            or unchecked((int)0x8001010A)) { return null; }
        catch (COMException ex) when (ex.HResult is unchecked((int)0x800706BA)
            or unchecked((int)0x80010108) or unchecked((int)0x800401FD)) { return false; }
        catch (Exception)
        {
            if (!ApplicationAlive) return false;
            // Some suites invalidate View instead of reporting Done. A confirmed
            // empty collection is evidence of end, an unavailable collection is not.
            return TryInt(() => _app!.SlideShowWindows.Count, -1) == 0 ? false : null;
        }
    }

    public (int Slide, int Click, int Clicks, int State) ShowPosition()
    {
        dynamic view = _showWindow!.View;
        // CurrentShowPosition can be relative to a custom show. The Take and GoTo
        // commands use the absolute slide index in the document.
        int slide = TryInt(() => view.Slide.SlideIndex);
        if (slide <= 0) slide = TryInt(() => view.CurrentShowPosition);
        int click = TryInt(() => view.GetClickIndex());
        int clicks = TryInt(() => view.GetClickCount());
        int state = TryInt(() => view.State, 1);
        return (slide, click, clicks, state);
    }

    public void ShowNext() => ShowControl(v => v.Next());
    public void ShowPrevious() => ShowControl(v => v.Previous());
    public void ShowGoTo(int slide) => ShowControl(v => v.GotoSlide(slide));
    /// <summary>ppSlideShowRunning 1, Paused 2, BlackScreen 3, WhiteScreen 4.</summary>
    public void ShowSetState(int state) => ShowControl(v => v.State = state);

    private void ShowControl(Action<dynamic> action)
    {
        if (_showWindow == null) throw Fail(OfficeStage.Control, "放映没有运行。");
        try { action(_showWindow.View); }
        catch (Exception ex) { throw Fail(OfficeStage.Control, $"放映控制失败：{ex.Message}", ex); }
    }

    /// <summary>Ends the show. For a presentation opened without a window this also closes it.</summary>
    public void ExitShow()
    {
        if (_showWindow == null) return;
        try { _showWindow.View.Exit(); } catch (Exception) { }
        _showWindow = null;
        // The recipe made the application visible for the show; do not leave
        // its editor frame on the operator screen between shows.
        if (_presenterRecipe) try { _app!.Visible = false; } catch (Exception) { }
        // A presentation opened without a window is closed together with its show.
        if (!_openedWithWindow && _document != null)
        {
            bool stillOpen;
            try { _ = _document!.Slides.Count; stillOpen = true; } catch (Exception) { stillOpen = false; }
            if (!stillOpen) { try { Marshal.FinalReleaseComObject(_document); } catch (Exception) { } _document = null; }
        }
    }

    /// <summary>Saves the presentation as PDF (static slides / conversion cache).</summary>
    public void SaveAsPdf(string pdfPath)
    {
        try
        {
            if (_kind == OfficeAppKind.Presentation) _document!.SaveAs(pdfPath, 32); // ppSaveAsPDF
            else
            {
                try { _document!.ExportAsFixedFormat(pdfPath, 17); } // wdExportFormatPDF
                catch (Microsoft.CSharp.RuntimeBinder.RuntimeBinderException) { _document!.SaveAs2(pdfPath, 17); }
            }
        }
        catch (Exception ex) { throw Fail(OfficeStage.Convert, $"转换为 PDF 失败：{ex.Message}", ex); }
    }

    // ── Close / quit ─────────────────────────────────────────────────────────────────────────────

    public void CloseDocument(bool saveChanges, bool discardChanges = false)
    {
        if (_showWindow != null) ExitShow();
        if (_document == null) return;
        try
        {
            if (saveChanges) _document.Save();
            // Recheck on the STA immediately before closing. Office can return from Save
            // without saving (cancelled Save As), or an edit may have landed since the prompt.
            if (!discardChanges && IsDirty)
                throw new InvalidOperationException("仍有未保存的修改，请在编辑器中保存或另存后重试。");
            if (_kind == OfficeAppKind.Writer) _document.Close(0);
            else
            {
                if (discardChanges) _document.Saved = -1;
                _document.Close();
            }
        }
        catch (Exception ex) { throw Fail(OfficeStage.Close, $"关闭文档失败：{ex.Message}", ex); }
        // Keep the COM reference on failure so a retry can still save the document.
        try { Marshal.FinalReleaseComObject(_document); } catch (Exception) { }
        _document = null;
    }

    internal static bool CanQuitApplication(bool ownsProcess, Func<object?> readCount)
    {
        if (!ownsProcess) return false;
        try { return readCount() is int count && count == 0; }
        catch (Exception) { return false; }
    }

    public void Quit()
    {
        // Do not turn a failed editor close into an implicit discard.
        if (_document != null) CloseDocument(saveChanges: false);
        if (_app == null) return;
        using var owned = FindStartedProcess();
        if (CanQuitApplication(owned != null, () => _kind == OfficeAppKind.Writer
            ? _app.Documents.Count : _app.Presentations.Count))
        {
            try { if (_kind == OfficeAppKind.Writer) _app.Quit(0); else _app.Quit(); } catch (Exception) { }
        }
        try { Marshal.FinalReleaseComObject(_app); } catch (Exception) { }
        _app = null;
        _startedProcess = null;
    }

    private Process? FindStartedProcess()
    {
        var started = _startedProcess;
        if (started == null) return null;
        Process? process = null;
        try
        {
            process = Process.GetProcessById(started.Id);
            if (process.StartTime.ToUniversalTime() == started.StartedUtc) return process;
        }
        catch (Exception) { } // Exited or inaccessible. Never substitute another process.
        process?.Dispose();
        return null;
    }
}
