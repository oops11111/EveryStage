using System.Diagnostics;

namespace EveryStage.Terminal.Documents;

internal enum PresenterResult { NotFound, Ambiguous, UnsafeDisplay, FocusDenied, Active }

internal sealed partial class OfficeApplicationController
{
    private volatile PresenterResult _presenterStatus;
    internal PresenterResult PresenterStatus { get => _presenterStatus; private set => _presenterStatus = value; }
    internal string PresenterDiagnostics { get; private set; } = "";
    private volatile uint[] _presenterProcesses = [];

    // This process walk stays on the Office STA. WPS may host the controls
    // separately from both the editor and the full-screen slide surface.
    private void RefreshPresenterProcesses()
    {
        if (Suite != OfficeSuite.Wps || _showProcess == 0) return;
        var found = new HashSet<uint>();
        try
        {
            using var host = Process.GetProcessById((int)_showProcess);
            string? path = host.MainModule?.FileName;
            foreach (string name in new[] { "wps", "wpp", "wpsoffice" })
            foreach (var process in Process.GetProcessesByName(name))
            {
                using (process)
                {
                    try
                    {
                        if (SameWpsInstall(path, process.MainModule?.FileName))
                            found.Add((uint)process.Id);
                    }
                    catch (Exception) { } // A short-lived helper may already have exited.
                }
            }
        }
        catch (Exception) { }
        _presenterProcesses = found.ToArray();
    }

    private bool IsPresenterProcess(IntPtr handle)
    {
        NativeMethods.GetWindowThreadProcessId(handle, out uint pid);
        return pid != 0 && (pid == _showProcess || pid == _applicationProcess || _presenterProcesses.Contains(pid));
    }

    private IEnumerable<PresenterCandidate> PresenterWindows(IntPtr audience, Rectangle operatorArea)
    {
        var pids = _presenterProcesses.Append(_showProcess).Append(_applicationProcess).Where(p => p != 0).Distinct();
        foreach (uint pid in pids)
        foreach (var h in NativeMethods.TopLevelWindowsOf((int)pid, includeHidden: true))
        {
            if (h == audience) continue;
            bool visible = NativeMethods.IsWindowVisible(h);
            bool iconic = NativeMethods.IsIconic(h);
            var window = DescribeWindow(h);
            if (h == _editorWindow && !window.ClassName.Contains("PresenterView", StringComparison.OrdinalIgnoreCase))
                continue;
            bool known = h == _presenterWindow;
            bool related = pid == _showProcess || pid == _applicationProcess;
            if (!CanConsiderPresenter(window, related, visible, iconic, known, _windowsBeforeShow.Contains(h))) continue;
            // A minimized window has a sentinel rectangle near (-32000, -32000).
            // Restore it only when Windows places it on the operator monitor.
            if (iconic)
            {
                if (Screen.FromHandle(h).WorkingArea != operatorArea) continue;
                window = window with { Bounds = operatorArea };
            }
            yield return window;
        }
    }

    // Pre-filter dump for the log: what top-level windows the suite processes
    // actually own when no presenter candidate survives, so a field log can
    // distinguish "never created" from "created but filtered out". Class,
    // bounds and state only; never titles or document content.
    private string DescribeSuiteWindows(IntPtr audience)
    {
        var pids = _presenterProcesses.Append(_showProcess).Append(_applicationProcess)
            .Where(p => p != 0).Distinct().ToArray();
        var parts = new List<string>();
        foreach (uint pid in pids)
        foreach (var h in NativeMethods.TopLevelWindowsOf((int)pid, includeHidden: true))
        {
            if (h == audience || parts.Count >= 12) continue;
            var window = DescribeWindow(h);
            parts.Add($"pid={pid} {window.ClassName}{window.Bounds} vis={NativeMethods.IsWindowVisible(h)}"
                + $" iconic={NativeMethods.IsIconic(h)} named={IsPresenter(window)}");
        }
        return $"pids=[{string.Join(",", pids)}] suiteWindows=[{string.Join("; ", parts)}]";
    }

    internal static bool CanConsiderPresenter(PresenterCandidate window, bool related, bool visible,
        bool iconic, bool known, bool existed)
    {
        if (window.ClassName == "#32770") return false;
        // A sibling WPS instance must have a newly created, explicitly named presenter.
        // Never reveal a generic hidden editor, helper or old unrelated presenter.
        if (!related && (!IsPresenter(window) || existed)) return false;
        if (!visible && (!IsPresenter(window) || existed && !known)) return false;
        if (iconic && !known && !IsPresenter(window)) return false;
        return true;
    }

    // Use only a built-in action from the live slideshow popup. Never send Alt+F5,
    // change a global WPS preference or start a second show on top of Program.
    internal static string TryShowPresenterCommand(object? application, string? path, Func<bool> current)
    {
        if (application == null || string.IsNullOrWhiteSpace(path) || !current()) return "inactive";
        dynamic app = application;
        bool OwnsOnlyShow()
        {
            dynamic windows = app.SlideShowWindows;
            if ((int)windows.Count != 1) return false;
            dynamic window = windows.Item(1);
            return string.Equals((string)window.Presentation.FullName, path, StringComparison.OrdinalIgnoreCase)
                && (int)window.View.State is >= 1 and <= 4;
        }

        try
        {
            if (!OwnsOnlyShow()) return "other-show";
            dynamic bars = app.CommandBars;
            // Field diagnostics: a bare "no-menu" cannot distinguish a missing
            // CommandBars surface from a caption this build does not know.
            var probe = new List<string>();
            try { probe.Add($"bars={(int)bars.Count}"); } catch (Exception) { probe.Add("bars=unavailable"); }
            foreach (string name in new[] { "Slide Show", "Slide Show Popup", "SlideShow", "幻灯片放映", "放映" })
            {
                if (!current()) return "inactive";
                object? candidate;
                try { candidate = bars.Item(name); } catch (Exception) { probe.Add($"{name}:missing"); continue; }
                if (candidate == null) { probe.Add($"{name}:missing"); continue; }
                dynamic menu = candidate;
                if (!(bool)menu.BuiltIn || (int)menu.Type != 2) // msoBarTypePopup
                {
                    probe.Add($"{name}:builtIn={(bool)menu.BuiltIn} type={(int)menu.Type}");
                    continue;
                }
                dynamic controls = menu.Controls;
                int count = controls.Count;
                if (count > 100) return "unsupported-menu";
                object? match = null;
                var captions = new List<string>();
                for (int index = 1; index <= count && current(); index++)
                {
                    dynamic button = controls.Item(index);
                    if ((int)button.Type != 1) continue;
                    string caption = ((string)button.Caption).Split('\t')[0].Replace("&", "").Trim();
                    if (caption.EndsWith("(W)", StringComparison.OrdinalIgnoreCase)) caption = caption[..^3].TrimEnd();
                    if (captions.Count < 12 && caption.Length > 0) captions.Add(caption);
                    if (!(bool)button.BuiltIn) continue;
                    if (caption is not ("演讲者视图" or "显示演讲者视图" or "演示者视图" or "显示演示者视图"
                        or "演讲者模式" or "显示演讲者模式" or "演示者模式" or "显示演示者模式"
                        or "Show Presenter View" or "Presenter View")) continue;
                    if (match != null) return "ambiguous";
                    match = button;
                }
                if (match == null)
                {
                    probe.Add($"{name}:controls={count} captions=[{string.Join("/", captions)}]");
                    continue;
                }
                dynamic action = match;
                if (!(bool)action.Enabled || (int)action.State != 0) return "disabled-or-on";
                if (!OwnsOnlyShow() || !current()) return "inactive";
                action.Execute();
                return "executed";
            }
            return $"no-menu {string.Join(" ", probe)}";
        }
        catch (Exception ex) { return $"unavailable-0x{ex.HResult:X8}"; }
    }
}
