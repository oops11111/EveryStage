using System.Diagnostics;
using System.Net;
using Microsoft.Win32;
using EveryStage.Discovery;
using EveryStage.Terminal.Audio;
using EveryStage.Terminal.Data;
using EveryStage.Terminal.Devices;
using EveryStage.Terminal.Display;
using EveryStage.Terminal.Documents;
using EveryStage.Terminal.Logging;
using EveryStage.Terminal.Playback;
using EveryStage.Terminal.Receiving;
using EveryStage.Terminal.StateMachine;
using EveryStage.Terminal.Tray;
using EveryStage.Terminal.UI;

namespace EveryStage.Terminal;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        // Custom chrome and the fixed-pixel media cards must be scaled by WinForms for the DPI of
        // the monitor they are actually on. Without an explicit process mode Windows can bitmap-
        // stretch the whole window on 125%/150% displays (or after moving it between monitors),
        // producing the blurred text and incorrect initial dimensions seen on Windows 10.
        // One Terminal per Windows session: a second launch (double-click, autostart racing a manual
        // start) brings the running window to the front and exits, rather than fighting the first one
        // for the extended display, the UDP ports and the data files.
        using var singleInstance = new Mutex(initiallyOwned: true, SingleInstance.MutexName, out bool firstInstance);
        if (!firstInstance)
        {
            SingleInstance.SignalRunningInstance();
            return;
        }

        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        // This session found three real bugs sharing one root cause: an exception on a background
        // thread or in a fire-and-forget Task, thrown from a narrower type than whatever caught it
        // expected (or caught by nothing at all), silently killing a whole background loop/callback
        // chain forever with zero visible symptom — see EveryStage.Discovery's
        // DiscoveryProtocol.Decode and this project's own PlaybackEngine.PlayImageAsync/
        // PlayDocumentAsync fixes for two of them (this project's README documents both). Those two
        // are fixed at their own source now, but nothing stopped a THIRD, not-yet-found instance of
        // the same shape from existing somewhere else in this codebase, or from being introduced
        // later — and separately, nothing at all protected the UI thread itself: any WinForms event
        // handler (a button click, a menu item) throwing would hit .NET's default unhandled-exception
        // behavior, which for an unattended device (PLANNING.md §14.4's whole framing) means the
        // Terminal stops functioning until someone physically restarts it — a far worse outcome than
        // any single subsystem getting stuck. These three handlers are this session's answer: not a
        // fix for a specific bug, but the safety net PLANNING.md's own "无人值守" requirement implies
        // should have existed from the start. See CrashLogger's own doc comment for why this writes
        // to a fourth, ad-hoc log category rather than one of PLANNING.md §14.4's three named ones.
        var crashLogger = new CrashLogger();

        // UnhandledExceptionMode.CatchException routes a UI-thread exception (e.g. a Toast action
        // button's callback throwing) to ThreadException below INSTEAD OF .NET's default crash/WER
        // dialog behavior — and critically, the message loop keeps running afterward. Must be set
        // before Application.Run, and ideally before any Control exists at all.
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => crashLogger.LogUnhandledException("Application.ThreadException", e.Exception);

        // Last-chance logging for an exception that reaches the very top on some OTHER thread —
        // .NET does NOT let this handler prevent the process from terminating (isTerminating is
        // always true in practice for this event), so this can only make sure the reason gets
        // written down before the Terminal goes dark, not actually keep it running.
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            crashLogger.LogUnhandledException("AppDomain.UnhandledException", e.ExceptionObject as Exception);

        // Catches exactly the PlayImageAsync/PlayDocumentAsync bug's shape (a fire-and-forget Task
        // whose fault nobody ever awaits) for any OTHER instance of it this session's own fixes
        // didn't happen to find. SetObserved() marks the exception handled so it doesn't also
        // trigger a second-chance report — this handler's whole job is to make sure it gets logged
        // instead of vanishing, not to let it crash anything further.
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            crashLogger.LogUnhandledException("TaskScheduler.UnobservedTaskException", e.Exception);
            e.SetObserved();
        };

        // Guarantee a WindowsFormsSynchronizationContext exists on this thread before anything
        // that runs on a background thread (DiscoveryService's UDP loops) needs to marshal work
        // back onto it. WinForms normally installs one automatically the first time a Control is
        // constructed, but that's an implicit ordering detail this code shouldn't depend on —
        // TerminalApplicationContext's constructor may run entirely without creating a Control at
        // all (no extended display -> no OverlayWindow) before it needs to post pairing-dialog work.
        if (SynchronizationContext.Current is not WindowsFormsSynchronizationContext)
            SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());

        var repository = new ScenarioRepository();
        // Startup stage timings (P-23): see TraceStartup below for the channel choice.
        var storeLoadClock = Stopwatch.StartNew();
        var store = repository.Load();
        TraceStartup($"启动阶段 方案存储加载：{storeLoadClock.ElapsedMilliseconds} ms");

        using var context = new TerminalApplicationContext(store, repository, crashLogger);
        using var activation = SingleInstance.ListenForActivation(context.ActivateMainWindow);
        Application.Run(context);
        GC.KeepAlive(singleInstance);
    }

    /// <summary>P-23: one startup-timing line to the daily startup log under the standard log
    /// root (plus a Debug mirror). Never throws — a logging failure must not break startup.</summary>
    internal static void TraceStartup(string line)
    {
        Debug.WriteLine(line);
        try
        {
            string dir = Path.Combine(LogPaths.DefaultRoot, "startup");
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, $"startup-{DateTime.Now:yyyyMMdd}.log"),
                $"{DateTime.Now:HH:mm:ss} {line}\n");
        }
        catch (Exception) { /* best effort only */ }
    }
}

/// <summary>The single-instance guard: a named mutex held for the process lifetime, and a named event
/// a second launch sets so the running Terminal shows and activates its main window.</summary>
internal static class SingleInstance
{
    public const string MutexName = @"Local\EveryStage.Terminal.SingleInstance";
    private const string ActivateEventName = @"Local\EveryStage.Terminal.Activate";

    public static void SignalRunningInstance()
    {
        try
        {
            using var activate = EventWaitHandle.OpenExisting(ActivateEventName);
            activate.Set();
        }
        catch (Exception ex) when (ex is WaitHandleCannotBeOpenedException or UnauthorizedAccessException or IOException) { }
    }

    /// <summary>Calls <paramref name="activate"/> on the UI thread each time another launch signals.
    /// Dispose to stop listening.</summary>
    public static IDisposable ListenForActivation(Action activate)
    {
        var ui = SynchronizationContext.Current;
        var signal = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateEventName);
        var registration = ThreadPool.RegisterWaitForSingleObject(signal, (_, _) =>
        {
            if (ui != null) ui.Post(_ => activate(), null); else activate();
        }, null, Timeout.Infinite, executeOnlyOnce: false);
        return new Listener(signal, registration);
    }

    private sealed class Listener(EventWaitHandle signal, RegisteredWaitHandle registration) : IDisposable
    {
        public void Dispose()
        {
            registration.Unregister(null);
            signal.Dispose();
        }
    }
}

/// <summary>
/// Wires the framework pieces together: state machine, overlay window, audio takeover, device
/// discovery (including the periodic <see cref="SendCastStatus"/> acknowledgment back to whichever
/// Caster is currently casting here — see <c>DiscoveryProtocol.CastStatusMessage</c>), the main
/// window (with its 文件/活动/设备/设置 panels), the floating preview window, and the pairing
/// confirmation dialog.
/// </summary>
internal sealed class TerminalApplicationContext : ApplicationContext
{
    private readonly ScenarioStore _store;
    private readonly ScenarioRepository _repository;
    private readonly SettingsStore _settingsStore;
    private readonly DeviceIdentity _identity;
    private readonly OutputStateMachine _stateMachine = new();
    private readonly AudioTakeoverService _audioTakeover = new();
    private readonly TrayIconController _tray;
    private readonly DiscoveryService _discovery;
    private TransitionController? _transitions;
    private readonly SynchronizationContext _uiContext;
    private OverlayWindow? _overlay;
    private VideoSurface? _videoSurface;
    private PlaybackEngine? _playback;
    private readonly MainWindow _mainWindow;
    private DeviceCastController? _deviceCastController;
    private DefaultAudioDeviceMonitor? _defaultAudioDeviceMonitor;
    private readonly System.Windows.Forms.Timer _castStatusTimer;
    private readonly DeviceConnectionLogger _connectionLog = new();
    private readonly CrashLogger _crashLogger;

    // Set once, the first time HandleDisplaySettingsChanged notices a display became available
    // after this Terminal started with none bound — guards the one and only TryBindExtendedDisplay
    // attempt that branch ever makes (see that method's own doc comment for why a failed attempt
    // isn't retried on every subsequent firing) as well as the fallback "please restart" notice for
    // when that attempt fails. Never reset back to false: repeating either notice on every subsequent
    // DisplaySettingsChanged firing (a resolution tweak on some OTHER monitor, for instance) would be
    // pure noise once the operator has already been told once, and once binding SUCCEEDS this whole
    // branch is never reached again anyway (_overlay is non-null from then on).
    private bool _notifiedDisplayAvailableAfterStartup;

    // How many _castStatusTimer ticks (1s each) between LogConnectionQuality runs — a diagnostic
    // *log* entry every second would spam the on-disk log with what's meant to be a periodic
    // summary, not a per-tick stream; this tick counter piggybacks on the timer that already exists
    // rather than adding a whole second System.Windows.Forms.Timer for one coarser-grained check.
    private const int ConnectionQualityCheckEveryNTicks = 15;
    private int _castStatusTickCount;

    public TerminalApplicationContext(ScenarioStore store, ScenarioRepository repository, CrashLogger crashLogger)
    {
        // P-23: per-stage startup timings — everything below runs serially before the main
        // window is shown, and until now nothing measured where that time goes. The marks only
        // ever measure the SYNCHRONOUS part of each stage (DiscoveryService.Start, for instance,
        // returns once its background loops are launched, not once they have done any work).
        // Channel choice: every existing logger in this project is bound to one PLANNING.md
        // §14.4 category (crash/playback/file/device/document) and none accepts a generic
        // startup entry — CrashLogger in particular records only unhandled exceptions, so
        // writing timings there would falsify the crash record. TraceStartup therefore writes
        // a dedicated daily file under the same log root (and mirrors to Debug output; the
        // Debug mirror alone would compile away in Release, which is why the file exists).
        var startupClock = Stopwatch.StartNew();
        long lastStageMark = 0;
        void MarkStartupStage(string stage)
        {
            long now = startupClock.ElapsedMilliseconds;
            Program.TraceStartup($"启动阶段 {stage}：{now - lastStageMark} ms");
            lastStageMark = now;
        }

        _store = store;
        _repository = repository;
        _crashLogger = crashLogger;
        _stateMachine.SubscriberFailed = (source, ex) => _crashLogger.LogUnhandledException(source, ex);
        VideoSurface.DeviceRemoved += OnGpuDeviceRemoved;
        _uiContext = SynchronizationContext.Current
            ?? throw new InvalidOperationException("Expected Program.Main to have installed a WindowsFormsSynchronizationContext first.");

        _settingsStore = new SettingsStore();

        // Applied once, here, at startup — AppSettings.CastSwitchDefaultOn's own doc comment
        // explains why this never runs again after this point (it's a default, not a live toggle).
        _stateMachine.SetCastSwitch(_settingsStore.Current.CastSwitchDefaultOn);
        MarkStartupStage("设置加载");
        // P-17(b): the Data-layer pre-show check asks this probe instead of referencing the
        // Documents layer itself (CoreSelfTests compiles PreShowCheck standalone).
        PreShowCheck.ConversionCachedProbe = path => DocumentConversionCache.Shared.TryGet(path) != null;
        PreShowCheck.OfficeSuiteProbe = path => DocumentFormats.Of(path) switch
        {
            DocumentFormat.Word => OfficeInstallation.HasWriter,
            DocumentFormat.Presentation => OfficeInstallation.HasPresentation,
            _ => true,
        };

        var extendedDisplay = MonitorService.GetBoundExtendedDisplay(preferredDeviceName: _settingsStore.Current.PreferredMonitorDeviceName);
        if (extendedDisplay != null) TryBindExtendedDisplay(extendedDisplay);
        // extendedDisplay == null: no second monitor attached yet (or a GPU-init failure inside
        // TryBindExtendedDisplay just above degraded into this same state). No overlay also means no
        // VideoSurface/PlaybackEngine/preview window yet, and OnCastStartRequested below already
        // no-ops when _overlay is null; MainWindow's file panel tolerates _playback being null
        // (RequestPlay just never gets called) until a display shows up. Bug fixed here (this
        // project's README "已知风险"): this comment used to claim "the tray tooltip below reflects
        // it", but TrayIconController.UpdateTooltip only ever reads
        // OutputStateMachine.State/CastSwitchOn — neither of which knows anything about whether
        // _overlay exists at all, so that claim was never actually true.
        // HandleDisplaySettingsChanged's own "no overlay yet" branch (see its doc comment) now
        // actually tries to build this whole graph live once a display shows up, rather than only
        // ever telling the operator to restart.

        MarkStartupStage("扩展屏绑定");

        // Runtime display-configuration changes (PLANNING.md §5, this project's README "已知风险" on
        // OverlayWindow.Rebind/VideoSurface.Resize previously existing but never having a caller) —
        // covers "the extended display this Terminal already bound at startup moved or changed
        // resolution" (Rebind/Resize), "that same display got unplugged entirely" (a clean
        // Disconnect()), and "no display was bound at startup, but one showed up since" (a live
        // TryBindExtendedDisplay attempt, falling back to a one-time restart notice only if that
        // fails — see HandleDisplaySettingsChanged's own doc comment for the full story, including why
        // this used to only ever show that notice). Subscribed unconditionally (not just when
        // _overlay already exists) precisely so that third case has an event to fire on in the first
        // place — with _overlay staying null forever otherwise, nothing would ever call
        // HandleDisplaySettingsChanged for it to check.
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;

        _stateMachine.StateChanged += OnOutputStateChanged;
        _stateMachine.CastSwitchChanged += OnCastSwitchChanged;

        _identity = DeviceIdentity.LoadOrCreate("terminal");
        var pairedDevices = new PairedDeviceStore();
        _discovery = new DiscoveryService(_identity, pairedDevices, _connectionLog);
        _discovery.PairingRequested += OnPairingRequested;
        _discovery.CastStartRequested += OnCastStartRequested;
        _discovery.CastStopRequested += OnCastStopRequested;
        _discovery.Start();
        MarkStartupStage("设备身份与发现服务");

        // Periodic acknowledgment back to whichever Caster is currently casting to this Terminal —
        // see DiscoveryProtocol.CastStatusMessage for why this exists — plus the reverse check
        // (CheckCastLiveness): a Caster that crashes or loses network never gets to send
        // CastStopMessage, and without this a CastReceiver would keep "casting" a frozen last frame
        // forever. CheckDecodeHealth is the third, previously-missing policy check this same timer
        // now also drives (see its own doc comment) — all three started/stopped alongside
        // DeviceCastController in Connect()/Stop(), never left running with nothing to
        // report or check.
        _castStatusTimer = new System.Windows.Forms.Timer { Interval = 1000 };
        _castStatusTimer.Tick += (_, _) =>
        {
            CheckCastLiveness();
            CheckDecodeHealth();
            SendCastStatus();
            // OP-27: the stall indicator refreshes on the same 1 s tick that samples the frame
            // counter (CheckCastLiveness runs first, so the sample is fresh).
            _mainWindow?.SetDeviceSignalStalled(_deviceCastController?.IsSignalStalled ?? false);
            if (++_castStatusTickCount % ConnectionQualityCheckEveryNTicks == 0) _ = LogConnectionQualityAsync();
        };

        var library = new FileLibraryStore();
        MarkStartupStage("文件库加载");
        _mainWindow = new MainWindow(_stateMachine, _playback, library, pairedDevices, _store, _repository, _settingsStore, _identity, _connectionLog);
        MarkStartupStage("主窗口构造");
        // Unpairing a device (or taking away 「允许投放」) while it casts stops that cast immediately and
        // falls back to what was on screen before (P0-D3); it never needs the Caster's cooperation.
        _mainWindow.DeviceRefreshRequested += () => _ = _discovery.AnnounceNowAsync();
        _mainWindow.DeviceAccessRevoked += deviceId =>
        {
            _discovery.RevokeActiveCast(deviceId);
            _deviceCastController?.StopForDevice(deviceId);
        };
        _httpControl = new EveryStage.Terminal.Remote.HttpControlServer(HttpStatus, _mainWindow.EmergencyStop,
            EveryStage.Terminal.Remote.HttpControlToken.Current, _uiContext);
        ApplyHttpControl(_settingsStore.Current);
        _settingsStore.SettingsChanged += settings => _uiContext.Post(_ => ApplyHttpControl(settings), null);
        MarkStartupStage("HTTP 外控启动");
        _deviceCastController = new DeviceCastController(
            _mainWindow, _identity.DeviceId, _discovery, _connectionLog, _stateMachine,
            () => _overlay, () => _videoSurface, () => _playback, audioOutputFactory: _settingsStore.OpenAudioOutput,
            audioRecovered: _settingsStore.NotifyAudioOutputFallback);
        _deviceCastController.SessionStarted += () =>
        {
            _castStatusTickCount = 0;
            _castStatusTimer.Start();
        };
        _deviceCastController.SessionEnded += () => _castStatusTimer.Stop();
        _mainWindow.DeviceTakeRequested += TakeDeviceCastToProgram;
        _mainWindow.DeviceRevertRequested += RevertDeviceCastFromProgram;
        _mainWindow.DeviceVideoHostResized += (w, h) =>
        {
            _deviceCastController?.ResizeDeviceSurface(w, h);
        };
        // 大屏 · PGM monitor: a copy of the extended display while it is on air (local window = second screen).
        // During a passthrough handoff the overlay is hidden but its bounds are still the screen
        // the show is on: the black-screen screenshot must keep using them instead of reporting
        // "no screen". (The PGM mirror does not use them then — it is suppressed for the handoff.)
        _mainWindow.ProgramScreenBounds = () => _overlay is { IsDisposed: false } overlay
            && (_playback?.IsPassthroughHandoff == true || overlay.Visible)
            && overlay.WindowState != FormWindowState.Minimized ? overlay.Bounds : null;
        _mainWindow.DevicePresence = id =>
        {
            var seen = _discovery.LastSighting(id);
            return (seen?.Address.ToString(), seen?.At, _discovery.ActiveCasterDeviceId == id);
        };
        MarkStartupStage("设备投屏接线");
        _mainWindow.Show();
        MarkStartupStage("主窗口显示");
        try { _defaultAudioDeviceMonitor = new DefaultAudioDeviceMonitor(_uiContext, id =>
        {
            _settingsStore.NotifyDefaultAudioOutputChanged(id);
            _deviceCastController?.OnDefaultAudioOutputChanged();
        }); }
        catch (Exception ex) { _crashLogger.LogUnhandledException("DefaultAudioDeviceMonitor.Start", ex); }
        MarkStartupStage("默认音频设备监视");
        _mainWindow.StartBackgroundMusic();
        MarkStartupStage("开机背景音乐");

        _tray = new TrayIconController(_stateMachine);
        _tray.ExitRequested += OnExitRequested;
        _tray.MainWindowRequested += ActivateMainWindow;

        if (_settingsStore.ReadOnlyNewerSchema)
            _mainWindow.ShowStartupProblem("设置来自更新版本：本版本只读运行，不覆盖原设置（已另存 settings.json.newer）。请安装新版本后再修改设置。");

        // Files in %ProgramData%\EveryStage owned by another account (or by an elevated first run) make
        // every later save fail with "access denied". Say so now, not at the operator's first import.
        if (EveryStage.Terminal.Data.DataDirectory.FindUnwritable() is { } unwritable)
        {
            _crashLogger.LogUnhandledException("TerminalApplicationContext.DataDirectoryPermission",
                new UnauthorizedAccessException($"Cannot write {unwritable}"));
            _mainWindow.ShowStartupProblem("数据文件无法修改：导入、方案和设置都将无法保存。\n" + EveryStage.Terminal.Data.DataDirectory.PermissionHint);
            _tray.ShowNotification("EveryStage 数据目录无法写入", "导入和保存会失败。请重新运行 EveryStage 安装程序修复权限。");
        }

        MarkStartupStage("托盘与启动检查");
        Program.TraceStartup($"启动总时长：{startupClock.ElapsedMilliseconds} ms");
    }

    /// <summary>Shows, restores and activates the main window (tray 「打开」, a second launch).</summary>
    public void ActivateMainWindow()
    {
        if (_mainWindow.IsDisposed) return;
        _mainWindow.Show();
        if (_mainWindow.WindowState == FormWindowState.Minimized) _mainWindow.WindowState = FormWindowState.Normal;
        _mainWindow.Activate();
    }

    /// <summary>Builds the whole local-playback object graph — <see cref="_overlay"/>/
    /// <see cref="_videoSurface"/>/<see cref="_playback"/> — for
    /// <paramref name="monitor"/>. Extracted from this constructor's own original inline try/catch
    /// (this project's README used to record that whole block as never having a second call site) so
    /// <see cref="HandleDisplaySettingsChanged"/> can run the exact same path at runtime when a
    /// display shows up after startup with none bound — see that method's own doc comment for why this
    /// used to be a deliberately-deferred, restart-required scope limit and what changed.
    ///
    /// Bug this whole extraction preserves rather than fixes (documented here since it's the reason
    /// this needs to be a try/catch at all): this constructor's own original comment already explains
    /// why a raw, unguarded call here would be worse than degrading gracefully — a GPU/D3D11
    /// construction failure (no compatible hardware/driver — a real, not hypothetical, condition this
    /// repo has flagged repeatedly elsewhere) must never be allowed to crash the whole unattended
    /// Terminal, whether it happens during startup (before <see cref="Application.Run"/> even starts
    /// the message loop, where <see cref="Application.ThreadException"/> can't help at all) or, now,
    /// during a live rebind attempt triggered from a <see cref="SystemEvents.DisplaySettingsChanged"/>
    /// callback well after the Terminal is already running.
    ///
    /// Returns false (and leaves every field null, exactly as if this had never run) on any
    /// construction failure. Does NOT touch <see cref="_mainWindow"/> or anything downstream of it —
    /// at construction time <see cref="_mainWindow"/> doesn't exist yet (it's built afterward, already
    /// reading whatever this method left in <see cref="_playback"/>); at runtime, the caller
    /// (<see cref="HandleDisplaySettingsChanged"/>) is responsible for calling
    /// <see cref="MainWindow.AttachPlaybackEngine"/> on success — this method only ever needs to know
    /// how to build the graph, not who else needs to be told about it.</summary>
    private bool TryBindExtendedDisplay(MonitorInfo monitor)
    {
        try
        {
            _overlay = new OverlayWindow(monitor);
            // One D3D11 device/swap chain for the overlay's video HWND, shared between local video
            // playback and a live device cast — see VideoSurface's doc comment for why this can't be
            // two independent ones anymore.
            _videoSurface = new VideoSurface(_overlay.VideoHost.Handle, _overlay.VideoHost.ClientSize.Width, _overlay.VideoHost.ClientSize.Height);
            _playback = new PlaybackEngine(PlaybackChannel.Program, _overlay, _videoSurface, _settingsStore, _store, _stateMachine);
            _playback.LocalPlaybackStarting += OnLocalPlaybackStarting;
            _playback.PassthroughHandoffChanged += OnPassthroughHandoffChanged;
            _transitions = new TransitionController(_playback, _overlay, _settingsStore);
            return true;
        }
        catch (Exception ex)
        {
            _crashLogger.LogUnhandledException("TerminalApplicationContext.ExtendedDisplayInit", ex);
            _transitions?.Dispose();
            _transitions = null;
            if (_playback != null) _playback.LocalPlaybackStarting -= OnLocalPlaybackStarting;
            if (_playback != null) _playback.PassthroughHandoffChanged -= OnPassthroughHandoffChanged;
            _playback?.Dispose();
            _playback = null;
            _videoSurface?.Dispose();
            _videoSurface = null;
            _overlay?.Dispose();
            _overlay = null;
            return false;
        }
    }

    /// <summary>A passthrough show took (or released) the extended display: hide the output
    /// window while the show is the picture, show it again when the handoff ends — but only
    /// while the output is on air (an output that was stopped stays hidden). The overlay stays
    /// hidden for the whole handoff, including across a passthrough→passthrough Take:
    /// RetireDocument clears the handoff first, so the overlay briefly shows the old picture
    /// until the new show is ready — the least-bad gap, and never the desktop.</summary>
    private void OnPassthroughHandoffChanged()
    {
        if (_playback == null || _overlay == null) return;
        if (_playback.IsPassthroughHandoff) _overlay.HideOverlay();
        else if (_stateMachine.State == OutputState.Active) _overlay.ShowOverlay();
    }

    private void OnOutputStateChanged(OutputState state)
    {
        if (state == OutputState.Active)
        {
            // A live handoff owns the overlay's visibility: going on air must not show the
            // output window over the direct show.
            if (_playback?.IsPassthroughHandoff != true) _overlay?.ShowOverlay();
            _ = _audioTakeover.TakeoverAsync(); // fire-and-forget: UI thread must not block on this.
        }
        else
        {
            _overlay?.HideOverlay();
            _audioTakeover.Restore();
            _deviceCastController?.DropFromProgram(discardRestorePoint: true);
        }
    }

    private void OnCastSwitchChanged(bool on)
    {
        if (!on) _deviceCastController?.RetractForCastSwitchOff();
    }

    private void OnPairingRequested(PairingRequest request)
    {
        // Raised from DiscoveryService's background receive loop — a modal dialog must be shown
        // from the UI thread. One dialog at a time: each request used to open its own modal dialog
        // from inside the previous one's message loop, so a burst of requests stacked dialogs the
        // operator had to click away one by one (audit A-22). Later requests wait their turn.
        _uiContext.Post(_ =>
        {
            _pairingQueue.Enqueue(request);
            if (_pairingDialogOpen) return;
            _pairingDialogOpen = true;
            try
            {
                while (_pairingQueue.TryDequeue(out var next))
                {
                    // OP-33: a request that waited in the queue past its 2-minute deadline is
                    // already dead in DiscoveryService (pruned, or past its deadline but not
                    // yet pruned) — never pop a dialog for it. The Caster side timed out at
                    // 2:15 and already reports "终端未回应"; answering here would call
                    // RespondToPairing on a request that no longer exists, and an accept would
                    // look like a success that never happened. The prune log keeps the trace.
                    var deadline = _discovery.PairingDeadline(next.RequestId);
                    if (deadline == null || deadline <= DateTimeOffset.Now) continue;
                    _mainWindow.ShowPairingRequest(next);
                    using var dialog = new PairingConfirmationDialog(next, _discovery.PairingDeadline(next.RequestId));
                    if (_overlay != null) OperatorScreen.PlaceOnOperatorScreen(dialog, _mainWindow, _overlay.Monitor);
                    else OperatorScreen.PlaceOnOperatorScreen(dialog, _mainWindow, null);
                    // A hidden or minimized owner would hide the request with it: show it unowned then.
                    if (_mainWindow.Visible && _mainWindow.WindowState != FormWindowState.Minimized) dialog.ShowDialog(_mainWindow);
                    else dialog.ShowDialog();
                    bool answered = _discovery.RespondToPairing(next.RequestId, dialog.Accepted, dialog.TrustMode, dialog.AllowCast, dialog.AllowMonitor);
                    // The dialog counts down to the request's expiry and closes itself there; an
                    // accept after that (or an expiry with no answer) used to do nothing silently.
                    if (answered && dialog.Accepted && _discovery.LastPairingSaveError is { } saveError)
                        MessageBox.Show(_mainWindow,
                            $"配对没有完成：终端机无法保存配对记录。\n\n{saveError}\n\n" +
                            "通常是 %ProgramData%\\EveryStage\\secure 里的文件属于另一个账户或权限被改过。" +
                            "请用管理员身份删除这个 secure 文件夹，重启终端机后在投屏器上重新配对。",
                            "配对没有完成", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    if (!answered && (dialog.Accepted || dialog.Expired))
                        MessageBox.Show(_mainWindow, $"来自 \"{next.DeviceName}\" 的配对请求已超时，未完成配对。请在投屏机上重新发起配对。",
                            "配对已超时", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    _mainWindow.ClearPairingRequest(next.RequestId);
                }
            }
            finally
            {
                _pairingDialogOpen = false;
            }
        }, null);
    }

    private readonly Queue<PairingRequest> _pairingQueue = new();
    private bool _pairingDialogOpen;

    private void OnCastStartRequested(DiscoveryService.CastStartInfo info)
    {
        // DEV-06: ConnectAsync awaits the operator's replacement decision on a non-modal notice;
        // it never throws out of the posted callback (every failure answers the request itself),
        // so discarding the task here cannot lose an unobserved exception.
        _uiContext.Post(_ => _ = _deviceCastController?.ConnectAsync(info), null);
    }

    private void OnCastStopRequested(Guid deviceId)
    {
        _uiContext.Post(_ => _deviceCastController?.StopForDevice(deviceId), null);
    }

    private void OnLocalPlaybackStarting()
    {
        _deviceCastController?.DropFromProgram(discardRestorePoint: true);
    }

    private void TakeDeviceCastToProgram() => _deviceCastController?.TakeToProgram();

    private void RevertDeviceCastFromProgram() => _deviceCastController?.RevertProgram();

    private void CheckCastLiveness() => _deviceCastController?.CheckLiveness();

    private void CheckDecodeHealth() => _deviceCastController?.CheckDecodeHealth();

    private void SendCastStatus() => _deviceCastController?.SendStatus();

    /// <summary>Fills in PLANNING.md §14.4's "连接质量指标（丢包率/延迟）" for
    /// <see cref="DeviceConnectionLogger.LogQualityMetric"/> — a method that has existed since this
    /// project's very first logging round but, until now, had no caller anywhere (see this project's
    /// README): nothing on this side had ever measured either a real latency or a real packet-loss
    /// figure to pass it. Latency comes from <see cref="DiscoveryService.PingAsync"/> (Terminal
    /// actively pinging the Caster it's currently receiving a cast from — the mirror image of
    /// <c>Caster.Casting.LiveCastSession</c>'s own <c>RunPingLoop</c>, which pings this Terminal for
    /// its own UI). Packet loss comes from <see cref="CastReceiver.EstimatedPacketLossPercent"/> —
    /// see that property's own doc comment for why it's an honest approximation, not exact. Called
    /// roughly every <see cref="ConnectionQualityCheckEveryNTicks"/> seconds rather than every
    /// <see cref="SendCastStatus"/> tick — a diagnostic log entry once a second would spam the
    /// on-disk log with what's meant to be a periodic summary.</summary>
    private async Task LogConnectionQualityAsync()
    {
        if (_deviceCastController != null) await _deviceCastController.LogConnectionQualityAsync();
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        // SystemEvents raises this from its own internal message-pump thread, not necessarily this
        // process's UI thread — same "marshal before touching UI-affine state" reasoning this class
        // already applies to DiscoveryService's background-thread callbacks. _uiContext was captured
        // from the WindowsFormsSynchronizationContext Program.Main guarantees exists before this
        // constructor runs, so Post here always lands back on the UI thread regardless of which
        // thread SystemEvents actually used to raise this on (NOTE: this repo has no way to verify
        // SystemEvents' real threading behavior on an actual Windows machine — Post is used
        // defensively rather than assuming the common case that it's already on the UI thread).
        _uiContext.Post(_ => HandleDisplaySettingsChanged(), null);
    }

    /// <summary>Three cases now. Two are for the extended display this Terminal already bound at
    /// startup (<see cref="_overlay"/> non-null): it moved position or changed resolution/orientation
    /// (<see cref="OverlayWindow.Rebind"/>/<see cref="VideoSurface.Resize"/> — this project's README
    /// used to flag both as written but never called by anything), or it got unplugged entirely
    /// (<see cref="OutputStateMachine.Disconnect"/> — the same clean "断" a user clicking it manually
    /// would trigger: restores audio, hides the now-nowhere-to-be-seen overlay, and stops any active
    /// device cast; a no-op if output was already Idle). Disconnecting rather than tearing down
    /// <see cref="_overlay"/>/<see cref="_videoSurface"/>/<see cref="_playback"/> themselves is
    /// deliberate — that graph stays alive so a later replug is just another
    /// <see cref="OnDisplaySettingsChanged"/> firing, handled by whichever of these two branches
    /// applies then (same monitor identity back -> no-op via the structural-equality check below;
    /// different bounds/position -> Rebind/Resize, already covered).
    ///
    /// The third case — a display being plugged in for the first time after this Terminal already
    /// started with none bound (<see cref="_overlay"/> null) — USED to only show a one-time "please
    /// restart" tray balloon, with this project's README explicitly recording "actually build the
    /// whole graph live" as a deliberately-deferred, substantially-bigger scope limit. Confirmed with
    /// the user this round that it was worth attempting despite the risk (this codebase's own biggest
    /// remaining architecture change, and one this sandbox has no way to verify against real hardware
    /// or the concurrent scenarios PLANNING.md never specifies — see this project's README for the
    /// full disclosure). It now calls <see cref="TryBindExtendedDisplay"/> — the SAME construction
    /// path this constructor itself uses at startup, extracted rather than duplicated — and, on
    /// success, <see cref="MainWindow.AttachPlaybackEngine"/> to propagate the freshly-built
    /// <see cref="PlaybackEngine"/> into the already-showing <see cref="_mainWindow"/> (and,
    /// transitively, <see cref="ActivitiesPanel"/>/<see cref="FilesPanel"/> — see that method's own
    /// doc comment). Concurrency risk this specific case turns out NOT to have, on inspection: nothing
    /// could have been actively playing/casting locally while <see cref="_overlay"/> was still null
    /// (every local-content path requires <see cref="_playback"/> non-null first), so there is no
    /// "torn down mid-playback" race to worry about here — that concern only applies to the OPPOSITE
    /// direction (an ALREADY-bound display being unplugged while something is happening), which the
    /// <see cref="OutputStateMachine.Disconnect"/> branch below already handles and always has.
    /// Attempted at most once per process lifetime, same one-shot guard
    /// (<see cref="_notifiedDisplayAvailableAfterStartup"/>) as before — a construction failure here
    /// is presumably the same persistent GPU/driver problem <see cref="TryBindExtendedDisplay"/>'s own
    /// doc comment describes, not something retrying on every subsequent unrelated
    /// <see cref="OnDisplaySettingsChanged"/> firing would fix, so a failed attempt falls back to the
    /// original "please restart" notice exactly as before, rather than retrying indefinitely.</summary>
    private void HandleDisplaySettingsChanged()
    {
        if (_overlay == null || _videoSurface == null)
        {
            if (_notifiedDisplayAvailableAfterStartup) return;

            var detected = MonitorService.GetBoundExtendedDisplay(preferredDeviceName: _settingsStore.Current.PreferredMonitorDeviceName);
            if (detected == null) return;

            _notifiedDisplayAvailableAfterStartup = true;
            if (TryBindExtendedDisplay(detected))
            {
                _mainWindow.AttachPlaybackEngine(_playback!); // non-null — TryBindExtendedDisplay only returns true after setting it.
                _tray.ShowNotification("检测到扩展屏", "EveryStage 终端机现在可以向扩展屏输出了，无需重启。");
            }
            else
            {
                _tray.ShowNotification("检测到扩展屏", "EveryStage 终端机检测到扩展屏，但初始化失败。请重启终端机以重试。");
            }
            return;
        }

        var updated = MonitorService.GetBoundExtendedDisplay(preferredDeviceName: _settingsStore.Current.PreferredMonitorDeviceName);
        if (updated == null)
        {
            _stateMachine.Disconnect(); // the bound display disappeared entirely — see this method's own doc comment.
            return;
        }
        if (updated == _overlay.Monitor) return; // MonitorInfo is a record — structural equality catches "nothing actually changed".

        _overlay.Rebind(updated);
        _videoSurface.Resize(updated.Bounds.Width, updated.Bounds.Height);
    }

    /// <summary>DXGI device removed / reset while presenting (driver reset, TDR, GPU unplugged): switch
    /// the big screen to safe black — local media stops (the image layer shows black), a device cast is
    /// taken off air — log GetDeviceRemovedReason and tell the operator. No automatic rebuild yet.</summary>
    private void OnGpuDeviceRemoved(string reason)
    {
        _uiContext.Post(_ =>
        {
            _crashLogger.LogUnhandledException("VideoSurface.DeviceRemoved", new InvalidOperationException($"GPU device removed: {reason}"));
            // Remember what was on air BEFORE stopping: Stop() clears the engine's current
            // file, and the retry below needs it.
            bool wasLiveLocal = _stateMachine.State == OutputState.Active && _stateMachine.Source == ProgramSource.LocalMedia;
            var wasPlaying = wasLiveLocal ? _playback?.CurrentFile : null;
            if (_stateMachine.State == OutputState.Active && _stateMachine.Source == ProgramSource.DeviceCast) _stateMachine.Disconnect();
            _playback?.Stop();
            string message = $"显卡设备已丢失（{reason}），大屏已切黑场。请检查显卡驱动或连接后重启。";
            if (!wasLiveLocal)
            {
                _mainWindow.ShowStartupProblem(message);
                return;
            }
            // OP-09: _playback.Stop() does NOT migrate the state machine (verified in code) —
            // without this, the machine still claims Active while the overlay is black. Record
            // the failure explicitly (title bar + dock chip) instead of inventing a third
            // OutputState, and offer a retry that replays the interrupted file: if the driver
            // reset has completed by then, playback resumes; if not, it fails again and the
            // same toast returns. No automatic rebuild (none exists).
            _mainWindow.ReportProgramFailure();
            if (wasPlaying != null)
                _mainWindow.ShowStartupProblem(message,
                    new ToastAction("重试播出", () => _playback?.RequestPlay(wasPlaying, PlaybackTrigger.ManualSkip)));
            else
                _mainWindow.ShowStartupProblem(message);
        }, null);
    }

    private EveryStage.Terminal.Remote.HttpControlServer? _httpControl;

    /// <summary>HTTP 外控 follows 设置 · 网络 at once (127.0.0.1 only).</summary>
    private void ApplyHttpControl(AppSettings settings)
    {
        if (_httpControl == null) return;
        if (!settings.HttpControlEnabled) { _httpControl.Stop(); return; }
        if (!_httpControl.Running && !_httpControl.Start() && _httpControl.LastError is { } error)
            _mainWindow.ShowStartupProblem("HTTP 外控启动失败：" + error);
    }

    /// <summary>GET /status for HTTP 外控 (runs on the UI thread).</summary>
    private object HttpStatus() => new
    {
        app = "EveryStage.Terminal",
        version = Application.ProductVersion,
        output = _stateMachine.State == OutputState.Active ? "on_air" : "off_air",
        source = _stateMachine.State != OutputState.Active ? null : _stateMachine.Source == ProgramSource.DeviceCast ? "device_cast" : "local_media",
        castSwitch = _stateMachine.CastSwitchOn,
        extendedDisplay = _overlay != null,
        program = _playback?.CurrentFile is { } file
            ? new { file = Path.GetFileName(file.SourcePath), state = _playback.State.ToString(), paused = _playback.IsPaused }
            : null,
    };

    private bool _exitPending;

    private async void OnExitRequested()
    {
        if (_exitPending) return;
        _exitPending = true;
        try
        {
            var sessions = OfficeSessionManager.Shared;
            if (sessions.Sessions.Count != 0 || sessions.HasPendingClose) ActivateMainWindow();
            _mainWindow.StopForExit();
            // Keep the tray, editor prompts and UI dispatcher alive until every decision
            // has completed. A veto or timeout leaves the application usable for retry.
            if (!await sessions.CloseAllAsync().WaitAsync(TimeSpan.FromSeconds(30))
                || _stateMachine.State != OutputState.Idle || sessions.Sessions.Count != 0)
            {
                ActivateMainWindow();
                _mainWindow.ShowToast("退出已取消。请确认文档已保存并停止播放后重试。", ToastSeverity.Warning);
                return;
            }
        }
        catch (Exception ex)
        {
            _crashLogger.LogUnhandledException("Office.CloseAll", ex);
            ActivateMainWindow();
            _mainWindow.ShowToast("未完成文档关闭，已取消退出。请检查编辑器和保存提示。", ToastSeverity.Critical);
            return;
        }
        finally { _exitPending = false; }
        _httpControl?.Dispose();
        VideoSurface.DeviceRemoved -= OnGpuDeviceRemoved;
        _repository.Save(_store);
        _stateMachine.Disconnect(); // ensure audio is restored / overlay hidden before teardown.

        // Unconditional now, matching the unconditional subscribe above (this event is subscribed
        // regardless of whether _overlay ever ended up non-null).
        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;

        try { _defaultAudioDeviceMonitor?.Dispose(); }
        catch (Exception ex) { _crashLogger.LogUnhandledException("DefaultAudioDeviceMonitor.Stop", ex); }

        _tray.Dispose();
        _discovery.Dispose();
        _castStatusTimer.Dispose();
        _deviceCastController?.Dispose();
        _transitions?.Dispose();
        _playback?.Dispose();
        // _videoSurface after _playback/_deviceCastController, never before — both present through it and
        // must be torn down first (see VideoSurface's doc comment).
        _videoSurface?.Dispose();
        _overlay?.Dispose();
        _audioTakeover.Dispose();
        _mainWindow.Dispose();

        Application.Exit();
    }
}
