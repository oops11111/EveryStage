using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;

namespace EveryStage.Terminal.Documents;

internal sealed partial class OfficeApplicationController
{
    internal string WindowResolution { get; private set; } = "";
    internal string WindowDiagnostics { get; private set; } = "";
    private string _windowIssue = "";
    private IntPtr _editorWindow;

    // Some servers expose the window via IOleWindow even when the dispatch
    // property is missing or returns zero.
    [ComImport, Guid("00000114-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IOleWindow
    {
        [PreserveSig] int GetWindow(out IntPtr handle);
        [PreserveSig] int ContextSensitiveHelp([MarshalAs(UnmanagedType.Bool)] bool enterMode);
    }

    internal static IntPtr ReadWindowHandle(object? window)
    {
        if (window == null) return IntPtr.Zero;
        try
        {
            object reported = ((dynamic)window).HWND;
            IntPtr hwnd = reported is IntPtr ptr ? ptr : new IntPtr(Convert.ToInt64(reported));
            if (hwnd != IntPtr.Zero) return hwnd;
        }
        catch (Exception) { }
        try
        {
            if (window is IOleWindow ole && ole.GetWindow(out var handle) == 0) return handle;
        }
        catch (Exception) { }
        return IntPtr.Zero;
    }

    // Only use the collection when it identifies *this* presentation uniquely.
    // Index 1 can be another open show or a different preheated deck.
    internal static object? FindDocumentShow(object? application, string? path)
    {
        if (application == null || string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            dynamic shows = ((dynamic)application).SlideShowWindows;
            int count = shows.Count;
            object? match = null;
            for (int i = 1; i <= count; i++)
            {
                dynamic window = shows.Item(i);
                string fullName = window.Presentation.FullName;
                if (!string.Equals(fullName, path, StringComparison.OrdinalIgnoreCase)) continue;
                if (match != null) return null;
                match = window;
            }
            return match;
        }
        catch (Exception) { return null; }
    }

    private static bool IsPresenter(PresenterCandidate w) =>
        w.Title.Contains("演讲者视图") || w.Title.Contains("演讲者模式") || w.Title.Contains("演讲者放映")
        || w.Title.Contains("演示者视图") || w.Title.Contains("演示者模式")
        || w.Title.Contains("Presenter View", StringComparison.OrdinalIgnoreCase)
        || w.ClassName.Contains("Presenter", StringComparison.OrdinalIgnoreCase);

    private static PresenterCandidate DescribeWindow(IntPtr handle) =>
        new(handle, NativeMethods.GetVisibleFrame(handle), NativeMethods.WindowText(handle), NativeMethods.ClassName(handle));

    // Integrated WPS can run the editor and the audience window in different
    // processes. Accept a sibling only from the very same WPS installation.
    private bool IsSuiteProcess(uint pid)
    {
        if (pid == 0) return false;
        if (pid == _applicationProcess) return true;
        if (_applicationProcess == 0) return _showProcess == 0 || _showProcess == pid;
        try
        {
            using var app = Process.GetProcessById((int)_applicationProcess);
            using var show = Process.GetProcessById((int)pid);
            return SameWpsInstall(app.MainModule?.FileName, show.MainModule?.FileName);
        }
        catch (Exception) { return false; }
    }

    internal static bool SameWpsInstall(string? app, string? show)
    {
        static bool IsWps(string? path) => !string.IsNullOrWhiteSpace(path) && Path.IsPathFullyQualified(path)
            && Path.GetFileNameWithoutExtension(path).ToLowerInvariant() is "wpp" or "wps" or "wpsoffice";
        return IsWps(app) && IsWps(show)
            && string.Equals(Path.GetDirectoryName(app), Path.GetDirectoryName(show), StringComparison.OrdinalIgnoreCase);
    }

    private IntPtr ReportedShowWindow()
    {
        IntPtr Resolve(object? window, string source)
        {
            if (window == null) return IntPtr.Zero;
            var hwnd = ReadWindowHandle(window);
            if (hwnd == IntPtr.Zero) return IntPtr.Zero;
            var root = NativeMethods.GetAncestor(hwnd, NativeMethods.GA_ROOT);
            if (root == IntPtr.Zero || !NativeMethods.IsWindowVisible(root))
            {
                _windowIssue = "句柄尚不可见";
                return IntPtr.Zero;
            }
            NativeMethods.GetWindowThreadProcessId(root, out uint pid);
            if (!IsSuiteProcess(pid))
            {
                _windowIssue = $"进程不匹配 app={_applicationProcess} show={pid}";
                return IntPtr.Zero;
            }
            var candidate = DescribeWindow(root);
            if (root == _editorWindow || candidate.ClassName == "#32770" || IsPresenter(candidate)
                || source == "SlideShowWindows" && _windowsBeforeShow.Contains(root))
            {
                _windowIssue = "返回了编辑器、对话框或演讲者窗口";
                return IntPtr.Zero;
            }
            _showWindow = window;
            WindowResolution = $"{source} class={candidate.ClassName} pid={pid}";
            return root;
        }

        var handle = Resolve((object?)_showWindow, "Run");
        if (handle != IntPtr.Zero) return handle;
        object? direct = null;
        try { direct = _document!.SlideShowWindow; } catch (Exception) { }
        handle = Resolve(direct, "Presentation.SlideShowWindow");
        if (handle != IntPtr.Zero) return handle;
        var matching = FindDocumentShow((object?)_app, _path);
        handle = Resolve(matching, "SlideShowWindows");
        // Preserve a usable COM view for control/cleanup even on a handle-less WPS build.
        if (handle == IntPtr.Zero && direct is { } alternate)
        {
            try
            {
                _ = ((dynamic)alternate).View.State;
                _showWindow = alternate;
            }
            catch (Exception) { _showWindow ??= alternate; }
        }
        return handle;
    }

    // Without an explicit handle, never move a window from another display.
    // Require a new full-screen window already on Program, corroborated by the
    // suite's show view. A new window or a large rectangle alone is insufficient.
    internal static IntPtr SelectAudienceOnProgram(IEnumerable<PresenterCandidate> windows,
        Rectangle program, HashSet<IntPtr> before, IntPtr editor, IntPtr activated, bool geometryMatches)
    {
        if (program.Width <= 0 || program.Height <= 0) return IntPtr.Zero;
        var candidates = windows.Where(w => w.Handle != IntPtr.Zero && w.Handle != editor
            && !before.Contains(w.Handle) && w.Bounds == program && w.ClassName != "#32770" && !IsPresenter(w)).ToArray();
        return UniqueWindow(candidates.Where(w =>
            w.ClassName.Equals("screenClass", StringComparison.OrdinalIgnoreCase)
            || w.ClassName.Contains("WppSlideShow", StringComparison.OrdinalIgnoreCase)
            || w.Handle == activated && (geometryMatches || w.Title.Contains("幻灯片放映")
                || w.Title.Contains("Slide Show", StringComparison.OrdinalIgnoreCase))
            // WPS 12.8 hosts the show in a Qt window and Activate() may never
            // foreground it: the 2026-12-16 field log shows 3 of 5 starts
            // falling back to static with exactly this shape. A lone new Qt
            // window exactly covering Program while the COM view geometry
            // matches Program is the show surface. Position alone
            // (geometryMatches false) or a second candidate still rejects.
            || geometryMatches && candidates.Length == 1
                && w.ClassName.Equals("Qt5QWindowIcon", StringComparison.OrdinalIgnoreCase))
            .Select(w => w.Handle));
    }

    // SlideShowWindow coordinates are in points. Check the origin as well as
    // the dimensions: two displays of the same resolution are common on site.
    internal static bool MatchesProgram(RectangleF points, Rectangle program)
    {
        if (points.Width <= 0 || points.Height <= 0 || program.Width <= 0 || program.Height <= 0) return false;
        double scale = program.Width / (double)points.Width;
        return Math.Abs(points.Height * scale - program.Height) <= 2
            && Math.Abs(points.Left * scale - program.Left) <= 2
            && Math.Abs(points.Top * scale - program.Top) <= 2;
    }

    // Activate can return before a Qt window reaches the foreground. Observe
    // the short handoff, then retain the match for the second stability poll.
    internal static IntPtr ObserveShowActivation(IntPtr previous, IntPtr foreground,
        IEnumerable<PresenterCandidate> onProgram, long sinceActivationMs)
    {
        if (sinceActivationMs is < 0 or > 1500 || foreground == IntPtr.Zero) return previous;
        return onProgram.Any(w => w.Handle == foreground && w.ClassName != "#32770" && !IsPresenter(w))
            ? foreground : previous;
    }

    private IntPtr WaitForAudienceWindow(Rectangle program)
    {
        var timer = Stopwatch.StartNew();
        _windowIssue = "未返回有效句柄";
        WindowDiagnostics = "";
        IntPtr previous = IntPtr.Zero;
        IntPtr activated = IntPtr.Zero;
        long activationTime = -1;
        string evidence = "未确认放映状态";
        while (timer.ElapsedMilliseconds < 6000)
        {
            var reported = ReportedShowWindow();
            if (reported != IntPtr.Zero) return reported;
            if (timer.ElapsedMilliseconds >= 600 && _showWindow != null && ReadShowRunning() == true)
            {
                if (activationTime < 0)
                {
                    try
                    {
                        _showWindow!.Activate();
                        activationTime = timer.ElapsedMilliseconds;
                        activated = NativeMethods.GetForegroundWindow();
                    }
                    catch (Exception) { }
                }
                bool geometryMatches = false;
                try
                {
                    dynamic view = _showWindow!;
                    geometryMatches = MatchesProgram(new RectangleF((float)view.Left, (float)view.Top,
                        (float)view.Width, (float)view.Height), program);
                }
                catch (Exception) { }
                var windows = ProcessWindows().Except(_windowsBeforeShow)
                    .Where(h => !NativeMethods.IsIconic(h) && IsSuiteWindow(h))
                    .Select(DescribeWindow).ToArray();
                var candidates = windows.Where(w => w.Bounds == program).ToArray();
                if (activationTime >= 0)
                    activated = ObserveShowActivation(activated, NativeMethods.GetForegroundWindow(),
                        candidates, timer.ElapsedMilliseconds - activationTime);
                // Do not write window titles, notes or slide content to the log.
                WindowDiagnostics = $"appPid={_applicationProcess} target={program} new=" + string.Join(", ",
                    windows.Take(8).Select(w => $"{w.ClassName}{w.Bounds} presenter={IsPresenter(w)} activated={w.Handle == activated}"));
                evidence = $"扩展屏候选 {candidates.Length}，位置匹配 {geometryMatches}，激活匹配 {candidates.Any(w => w.Handle == activated)}";
                var candidate = SelectAudienceOnProgram(candidates, program, _windowsBeforeShow,
                    _editorWindow, activated, geometryMatches);
                if (candidate != IntPtr.Zero && candidate == previous)
                {
                    WindowResolution = $"program-confirmed class={NativeMethods.ClassName(candidate)} geometry={geometryMatches}";
                    return candidate;
                }
                previous = candidate;
            }
            Thread.Sleep(150);
        }
        WindowResolution = $"{_windowIssue}，{evidence}，放映对象 {(_showWindow == null ? "无" : "有")}";
        WindowDiagnostics = $"requestedPresenter={PresenterRequested} elapsed={timer.ElapsedMilliseconds}ms {WindowResolution} {WindowDiagnostics}";
        return IntPtr.Zero;
    }

    private bool IsSuiteWindow(IntPtr hwnd)
    {
        NativeMethods.GetWindowThreadProcessId(hwnd, out uint pid);
        return IsSuiteProcess(pid);
    }
}
