using EveryStage.Terminal.Data;
using EveryStage.Terminal.Documents;
using EveryStage.Terminal.Display;
using EveryStage.Terminal.Playback;
using Candidate = EveryStage.Terminal.Documents.OfficeApplicationController.PresenterCandidate;

public sealed class PresenterSettingsStub<T>
{
    public T ShowPresenterView { get; set; } = default!;
}

public sealed record AudienceStub(string FullName, int HWND)
{
    public AudienceStub Presentation => this;
    public AudienceStub View => this;
    public int State { get; init; } = 1;
}

public sealed class ShowListStub(params AudienceStub[] list)
{
    public ShowListStub SlideShowWindows => this;
    public int Count => list.Length;
    public AudienceStub Item(int index) => list[index - 1];
}

public sealed class PresenterMenuStub(params PresenterButtonStub[] buttons)
{
    public bool BuiltIn => true;
    public int Type => 2;
    public PresenterMenuStub Controls => this;
    public int Count => buttons.Length;
    public PresenterButtonStub Item(int index) => buttons[index - 1];
    public PresenterMenuStub Item(string name) => name == "幻灯片放映" ? this : throw new ArgumentException();
}

public sealed record PresenterAppStub(ShowListStub SlideShowWindows, PresenterMenuStub CommandBars);

public sealed class PresenterButtonStub(string caption)
{
    public string Caption => caption;
    public int Type => 1;
    public bool BuiltIn { get; set; } = true;
    public bool Enabled { get; set; } = true;
    public int State { get; set; }
    public int Executed { get; private set; }
    public void Execute() => Executed++;
}

// No Office automation, real media, playback engine, audio device, hotkeys or output window.
internal static class PassthroughTests
{
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    public static async Task RunAsync()
    {
        foreach (bool master in new[] { false, true })
        foreach (bool documents in new[] { false, true })
        foreach (bool next in new[] { false, true })
        {
            var settings = new AppSettings
            {
                PassthroughEnabled = master,
                PassthroughPreheatDocuments = documents,
                PassthroughPreheatNextShow = next,
            };
            Check(PlaybackEngine.ShouldPrewarmDocuments(settings) == (master && documents), "Document preheat gate");
            Check(PlaybackEngine.ShouldPrewarmNextShow(settings) == (master && next), "Next-show preheat gate");
            Check(PlaybackEngine.UseWpsPresenterWindow(settings, OfficeSuite.Wps) == master,
                "WPS presenter recipe must default on");
            settings.WpsPresenterCompatibility = false;
            Check(!PlaybackEngine.UseWpsPresenterWindow(settings, OfficeSuite.Wps),
                "WPS presenter recipe opt-out ignored");
            settings.WpsPresenterCompatibility = true;
            Check(PlaybackEngine.UseWpsPresenterWindow(settings, OfficeSuite.Wps) == master
                && !PlaybackEngine.UseWpsPresenterWindow(settings, OfficeSuite.MicrosoftOffice),
                "WPS visible mode affected PowerPoint or disabled passthrough");
        }
        PresenterWindows();
        PresenterCommands();
        AudienceWindows();
        ConversionWarmup();
        await SharedStartAsync();
        await StaleRequestsAsync();
        await FailedStartAsync();
        await SessionOwnershipAsync();
        await OfficeFailureTests.RunAsync();
        StopOrder();
    }

    private static void ConversionWarmup()
    {
        var settings = new AppSettings { PassthroughEnabled = true };
        var file = new MediaFile { SourcePath = "test.pptx", Kind = MediaKind.Document };
        Check(!PlaybackEngine.CanWarmConversion(file, settings), "Auto deck was opened for export before Take");
        file.Document = new DocumentPlaybackSettings { PresentationMode = PresentationMode.Passthrough };
        Check(!PlaybackEngine.CanWarmConversion(file, settings), "Concurrent direct/convert warm-up");
        file.Document.PresentationMode = PresentationMode.Static;
        Check(PlaybackEngine.CanWarmConversion(file, settings), "Static conversion warm-up disabled");
        settings.PassthroughEnabled = false;
        file.Document.PresentationMode = PresentationMode.Passthrough;
        Check(PlaybackEngine.CanWarmConversion(file, settings), "Disabled passthrough needs static conversion");
        Console.WriteLine("PASS: direct decks skip background PDF export, static decks still preconvert");
    }

    private static void AudienceWindows()
    {
        var first = new AudienceStub(@"C:\other\same.pptx", 20);
        var second = new AudienceStub(@"C:\event\same.pptx", 21);
        var found = OfficeApplicationController.FindDocumentShow(new ShowListStub(first, second),
            @"C:\Event\same.pptx");
        Check(OfficeApplicationController.ReadWindowHandle(found) == 21, "Selected the wrong document's window");
        Check(OfficeApplicationController.FindDocumentShow(new ShowListStub(first), second.FullName) == null
            && OfficeApplicationController.FindDocumentShow(new ShowListStub(second, second), second.FullName) == null,
            "Missing or ambiguous document match accepted");
        Check(OfficeApplicationController.ReadWindowHandle(new object()) == 0, "Missing HWND accepted");
        Check(OfficeApplicationController.SameWpsInstall(@"C:\WPS\wpsoffice.exe", @"C:\wps\wpp.exe")
            && !OfficeApplicationController.SameWpsInstall(@"C:\wps\wpsoffice.exe", @"D:\WPS\wpp.exe")
            && !OfficeApplicationController.SameWpsInstall(@"C:\wps\wps.exe", @"C:\wps\another.exe"),
            "Unexpected WPS process ownership");

        var program = new Rectangle(1920, 0, 1920, 1080);
        var local = new Rectangle(0, 0, 1920, 1080);
        var screen = new Candidate(10, program, "", "screenClass");
        var generic = screen with { ClassName = "QtWindow" };
        var left = new Rectangle(-2560, 0, 2560, 1440);
        var qt = new Candidate(42, left, "", "Qt5QWindowIcon");
        var activation = OfficeApplicationController.ObserveShowActivation(0, 0, [qt], 0);
        // 2026-12-16 field log: WPS 12.8 Qt show window, exact Program bounds
        // and matching COM geometry, but Activate() never foregrounded it and
        // 3 of 5 starts fell back to static. Unique + geometry accepts;
        // position alone or a second candidate still rejects.
        Check(OfficeApplicationController.SelectAudienceOnProgram([qt], left, [], 0, activation, true) == 42
            && OfficeApplicationController.SelectAudienceOnProgram([qt], left, [], 0, activation, false) == 0
            && OfficeApplicationController.SelectAudienceOnProgram([qt, qt with { Handle = 43 }], left, [], 0, activation, true) == 0,
            "WPS Qt audience needs a unique window and matching COM geometry");
        activation = OfficeApplicationController.ObserveShowActivation(activation, 42, [qt], 300);
        Check(OfficeApplicationController.SelectAudienceOnProgram([qt], left, [], 0, activation, true) == 42
            && OfficeApplicationController.ObserveShowActivation(activation, 0, [qt], 500) == 42
            && OfficeApplicationController.ObserveShowActivation(0, 42, [qt], 1600) == 0
            && OfficeApplicationController.ObserveShowActivation(0, 42, [qt with { Title = "演讲者视图" }], 200) == 0,
            "Delayed Qt activation was missed or an unrelated foreground window was accepted");
        Console.WriteLine("PASS: WPS Qt audience confirmed by COM geometry or delayed foreground on left 2560x1440 display");
        IntPtr Select(bool geometry, params Candidate[] windows) =>
            OfficeApplicationController.SelectAudienceOnProgram(windows, program, [11], 12, 10, geometry);
        Check(OfficeApplicationController.MatchesProgram(new RectangleF(1440, 0, 1440, 810), program)
            && !OfficeApplicationController.MatchesProgram(new RectangleF(0, 0, 1440, 810), program),
            "Equal-sized operator and output displays confused");
        Check(Select(true, generic) == 10 && Select(false, generic) == 0, "Unconfirmed full-screen window accepted");
        Check(Select(false, screen, generic with { Bounds = local, Handle = 13 }) == 10,
            "Unique audience window missed");
        Check(Select(true, screen with { Bounds = local }, screen with { Handle = 11 },
            screen with { Handle = 12 }, screen with { Title = "WPS 演讲者视图" },
            screen with { ClassName = "#32770" }, generic with { Handle = 15 }) == 0,
            "Editor, presenter, dialog, unrelated or pre-existing window accepted");
        Check(Select(true, screen, screen with { Handle = 14 }) == 0, "Ambiguous audience displays accepted");
        Console.WriteLine("PASS: WPS audience window lookup, same-name decks, split processes, display role and ambiguity");
    }

    private static void PresenterCommands()
    {
        var deck = new AudienceStub(@"C:\show\演讲.pptx", 41);
        var start = new PresenterButtonStub("从头开始放映");
        var toggle = new PresenterButtonStub("显示演讲者视图(&W)");
        var menu = new PresenterMenuStub(start, toggle);
        var app = new PresenterAppStub(new ShowListStub(deck), menu);
        string Run(PresenterAppStub target) =>
            OfficeApplicationController.TryShowPresenterCommand(target, deck.FullName, () => true);
        Check(Run(app) == "executed" && toggle.Executed == 1, "Presenter command was not invoked");
        var modeToggle = new PresenterButtonStub("演讲者模式");
        Check(Run(app with { CommandBars = new PresenterMenuStub(start, modeToggle) }) == "executed"
            && modeToggle.Executed == 1, "Presenter mode caption missed");
        toggle.State = -1;
        Check(Run(app) == "disabled-or-on", "Toggled off the active presenter");
        toggle.State = 0;
        toggle.BuiltIn = false;
        string noMenu = Run(app);
        Check(noMenu.StartsWith("no-menu") && noMenu.Contains("显示演讲者视图"),
            "Executed a custom command or lost the menu diagnostics");
        toggle.BuiltIn = true;
        Check(Run(app with { CommandBars = new PresenterMenuStub(toggle, toggle) }) == "ambiguous",
            "Ambiguous presenter commands executed");
        Check(Run(app with { SlideShowWindows = new ShowListStub(deck, deck) }) == "other-show"
            && Run(app with { SlideShowWindows = new ShowListStub(deck with { FullName = @"C:\other\演讲.pptx" }) }) == "other-show"
            && Run(app with { SlideShowWindows = new ShowListStub(deck with { State = 5 }) }) == "other-show",
            "Acted on another, ambiguous or ended presentation");
        Check(OfficeApplicationController.TryShowPresenterCommand(app, deck.FullName, () => false) == "inactive"
            && toggle.Executed == 1 && start.Executed == 0, "Repeated a command or restarted the show");
        Console.WriteLine("PASS: WPS presenter command targets only the active deck and never restarts it");
    }

    private static void PresenterWindows()
    {
        var office = new PresenterSettingsStub<int>();
        var wps = new PresenterSettingsStub<bool>();
        Check(OfficeApplicationController.TryEnablePresenterView(office) && office.ShowPresenterView == -1,
            "Office tri-state presenter request");
        Check(OfficeApplicationController.TryEnablePresenterView(wps) && wps.ShowPresenterView,
            "WPS Boolean presenter request");
        Check(!OfficeApplicationController.TryEnablePresenterView(new object()), "Unsupported setting reported success");

        var area = new Rectangle(-1920, 0, 1920, 1040);
        var program = new Rectangle(0, 0, 1920, 1080);
        var audience = new Candidate(1, program, "放映", "WPS");
        var editor = new Candidate(2, area, "活动.pptx - WPS", "WPS");
        var reused = new Candidate(3, area, "WPS 演讲者视图", "WPS");
        var late = new Candidate(4, area, "", "WPS");
        Check(OfficeApplicationController.CanConsiderPresenter(reused, false, true, false, false, false)
            && OfficeApplicationController.CanConsiderPresenter(reused, true, true, true, false, true)
            && OfficeApplicationController.CanConsiderPresenter(reused, true, false, false, false, false),
            "Missed a named presenter in a sibling process, minimized or hidden");
        Check(!OfficeApplicationController.CanConsiderPresenter(reused, false, true, false, false, true)
            && !OfficeApplicationController.CanConsiderPresenter(editor, true, false, false, false, false)
            && !OfficeApplicationController.CanConsiderPresenter(late, false, true, false, false, false),
            "Selected unrelated or hidden editor window");
        IntPtr Select(params Candidate[] list) =>
            OfficeApplicationController.SelectPresenterWindow(list, audience.Handle, program, area, [1, 2, 3]);
        Check(Select(audience, editor) == 0, "Activated editor before presenter appeared");
        Check(Select(audience, editor, late) == 4, "Late full-screen presenter missed");
        Check(Select(editor, late, reused) == 3, "Reused WPS presenter missed");
        Check(Select(reused with { Title = "Presenter View" }) == 3, "English presenter missed");
        Check(Select(reused with { Bounds = program }) == 0 && Select(reused with { Handle = 1 }) == 0,
            "Selected an audience window");
        Check(Select(reused with { ClassName = "#32770" }, editor with { Handle = 5 }) == 0,
            "Selected a dialog or a new editor");
        Check(Select(late, late with { Handle = 5 }) == 0 && Select(reused, reused with { Handle = 5 }) == 0,
            "Ambiguous presenters must not activate");
        Check(OfficeApplicationController.SelectPresenterWindow([reused], 1, area, area, []) == 0,
            "Selected presenter on shared display");
    }

    private static async Task SharedStartAsync()
    {
        var ui = Environment.CurrentManagedThreadId;
        var gate = new DeferredShowStart();
        var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var starting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int starts = 0;
        Task Start()
        {
            Check(Environment.CurrentManagedThreadId == ui, "Show start left the owner thread");
            starts++;
            starting.TrySetResult();
            return running.Task;
        }
        bool preheatCurrent = true;
        Task<bool> preheat = gate.EnsureAsync(opened.Task, () => preheatCurrent, () => Task.CompletedTask, Start);
        Task<bool> take = gate.EnsureAsync(opened.Task, () => true, () => Task.CompletedTask, Start);
        Check(starts == 0 && !take.IsCompleted, "Take bypassed document open");
        await Task.Run(() => opened.SetResult());
        await starting.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Check(!take.IsCompleted && !preheat.IsCompleted, "Shared start reported ready before the window existed");
        preheatCurrent = false;
        await Task.Run(() => running.SetResult());
        Check(await take && !await preheat && starts == 1, "Stale preheat cancelled or duplicated the Take");
        Check(await gate.EnsureAsync(opened.Task, () => true, () => Task.CompletedTask, Start) && starts == 1,
            "Adopted show started a second time");
    }

    private static async Task StaleRequestsAsync()
    {
        foreach (bool stopDuringOpen in new[] { false, true })
        {
            var gate = new DeferredShowStart();
            var wait = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            bool current = true;
            var ready = gate.EnsureAsync(stopDuringOpen ? wait.Task : Task.CompletedTask, () => current,
                () => stopDuringOpen ? Task.CompletedTask : wait.Task, () => throw new Exception("Stale show started"));
            current = false;
            wait.SetResult();
            Check(!await ready && !gate.Started, "Stop was ignored while opening or verifying");
        }
    }

    private static async Task FailedStartAsync()
    {
        var gate = new DeferredShowStart();
        var failure = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int starts = 0;
        Task<bool> Request() => gate.EnsureAsync(Task.CompletedTask, () => true, () => Task.CompletedTask,
            () => { starts++; return failure.Task; });
        var requests = new[] { Request(), Request() };
        failure.SetException(new TimeoutException("Synthetic startup timeout"));
        foreach (var request in requests)
        {
            try { await request; throw new Exception("Failed start was treated as ready"); }
            catch (TimeoutException) { }
        }
        Check(starts == 1, "Failed show was started twice");
    }

    private static void StopOrder()
    {
        // A null screen short-circuits before any screen capture or curtain creation.
        var events = new List<string>();
        using var black = new FadeToBlackController(
            () => { events.Add("reset"); return null; }, () => null,
            () => { events.Add("cover requested"); return null; }, () => 0);
        black.RunStop(true, () =>
        {
            events.Add("disconnect");
            black.Reset(); // synchronous Idle notification
            black.RunStop(true, () => throw new Exception("Nested stop should be ignored"));
            events.Add("retired");
        });
        Check(events.SequenceEqual(new[] { "cover requested", "disconnect", "retired", "reset" }),
            "Early curtain reset during direct stop");
        events.Clear();
        try { black.RunStop(false, () => { events.Add("stop"); throw new TimeoutException(); }); }
        catch (TimeoutException) { }
        Check(events.SequenceEqual(new[] { "stop", "reset" }), "Stop failure skipped cleanup");
    }

    private static async Task SessionOwnershipAsync()
    {
        string root = Path.Combine(Path.GetTempPath(), "EveryStage-SessionTests", Guid.NewGuid().ToString("N"));
        var sessions = new OfficeSessionManager(root);
        string deck = Path.Combine(root, "unopened.pptx");
        SlideShowSession Acquire(OfficeSuite suite, bool direct, int first, int last, bool loop) =>
            sessions.AcquireSlideShow(deck, suite, first, last, loop, false, Rectangle.Empty, direct);
        // Acquire only. No EnsureOpenAsync and no connection to a running Office application.
        var sweep = Acquire(OfficeSuite.Wps, true, 1, 3, false);
        var take = Acquire(OfficeSuite.Wps, true, 4, 8, true);
        var captured = Acquire(OfficeSuite.Wps, false, 1, 3, false);
        var other = Acquire(OfficeSuite.MicrosoftOffice, true, 1, 3, false);
        var visible = sessions.AcquireSlideShow(deck, OfficeSuite.Wps, 1, 3, false, false, Rectangle.Empty,
            directToScreen: true, visiblePresenterDocument: true);
        Check(!ReferenceEquals(visible, take) && visible.VisiblePresenterDocument && !take.VisiblePresenterDocument,
            "WPS visible document reused a hidden session");
        await sessions.ReleaseAsync(visible);
        Check(ReferenceEquals(sweep, take) && take.References == 2, "In-flight document was not shared");
        Check(take.InitialSlide == 4 && take.EndSlide == 8 && take.Loop, "Stale preheat range or loop");
        Check(!ReferenceEquals(take, captured) && !ReferenceEquals(take, other) && take.DirectToScreen,
            "Sharing changed the suite or capture mode");
        Check(!take.HasLiveDirectWindow, "An unopened document was considered live");
        await sessions.ReleaseAsync(sweep);
        Check(take.References == 1, "Preheat took the Take reference");
        await sessions.ReleaseAsync(take);
        await sessions.ReleaseAsync(captured);
        await sessions.ReleaseAsync(other);
        Check(sessions.Sessions.Count == 0, "Unopened sessions leaked");
    }
}
