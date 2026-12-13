using System.Reflection;
using System.Runtime.InteropServices;
using EveryStage.Terminal.Documents;
using EveryStage.Terminal.ContentEngine;
using EveryStage.Terminal.Data;
using EveryStage.Terminal.Display;
using EveryStage.Terminal.Playback;
using EveryStage.Terminal.StateMachine;

// In-memory substitutes only. Never call Start, EnsureOpenAsync or any display API.
// The dynamic Office binder in Terminal needs public types and members.
public static class OfficeFailureTests
{
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    private static object Controller(OfficeSession session) =>
        typeof(OfficeSession).GetField("Controller", Instance)!.GetValue(session)!;

    private static void Set(object instance, string field, object? value) =>
        instance.GetType().GetField(field, Instance)!.SetValue(instance, value);

    private static void Check(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }

    public sealed class Document
    {
        public bool Busy, SaveFails, SaveCancelled, Clean;
        public int Saves, Closes;
        public bool ReadOnly => false;
        public string FullName { get; private set; } = "original.docx";
        public WriterWindow ActiveWindow { get; } = new();
        public void SaveAs2(string path)
        {
            if (SaveCancelled) return;
            FullName = path;
            Clean = true;
        }
        public bool Saved => Busy ? throw new COMException("busy") : Clean;
        public void Save()
        {
            Saves++;
            if (SaveFails) throw new IOException("disk full");
            if (!SaveCancelled) Clean = true;
        }
        public void Close(int mode) => Closes++;
    }

    public sealed class WriterWindow
    {
        public WriterWindow View => this;
        public WriterWindow Zoom => this;
        public bool ShowAll { get; set; } = true;
        public int PageFit { get; set; }
        public int VerticalPercentScrolled { get; set; }
    }

    public sealed class ApplicationStub
    {
        public WriterWindow ActiveWindow { get; } = new();
        public ApplicationStub Options => this;
        public bool CheckSpellingAsYouType { get; set; } = true;
        public bool CheckGrammarAsYouType { get; set; } = true;
        public string Name => "Simulated Office";
        public int QuitCalls;
        public ApplicationStub Documents => this;
        public int Count => throw new COMException("busy");
        public void Quit(int mode) => QuitCalls++;
    }

    public sealed class WindowStub
    {
        public WindowStub View => this;
        public int CurrentShowPosition => 4;
        public bool Busy = true;
        public int Exits;
        public void Exit() => Exits++;
        public int State => Busy ? throw new COMException("busy", unchecked((int)0x8001010A)) : 1;
    }

    private static OfficeSessionManager Manager() =>
        new(Path.Combine(Path.GetTempPath(), "EveryStage-OfficeTests", Guid.NewGuid().ToString("N")));

    private static WriterSession Writer(OfficeSessionManager manager, Document doc)
    {
        var session = manager.AcquireWriter("simulated.docx", OfficeSuite.MicrosoftOffice);
        Set(Controller(session), "_document", doc);
        return session;
    }

    private static void TestWriterIsolation()
    {
        var writer = new OfficeApplicationController(OfficeSuite.MicrosoftOffice, OfficeAppKind.Writer);
        var doc = new Document { SaveCancelled = true };
        var app = new ApplicationStub();
        Set(writer, "_app", app);
        Set(writer, "_document", doc);
        typeof(OfficeApplicationController).GetMethod("PrepareWriterView", Instance)!.Invoke(writer, null);
        writer.SetWriterScrollPercent(35);
        writer.SetWriterPageFit(true);
        Check(doc.ActiveWindow.VerticalPercentScrolled == 35 && doc.ActiveWindow.PageFit == 1
            && app.ActiveWindow.VerticalPercentScrolled == 0 && app.ActiveWindow.PageFit == 0,
            "Writer controls operated on an unrelated active window");
        Check(app.CheckSpellingAsYouType && app.CheckGrammarAsYouType, "Writer changed global proofing options");

        string path = Path.GetFullPath("copy.docx");
        try { writer.Save(); throw new InvalidOperationException("Cancelled save reported success"); }
        catch (OfficeOperationException) { }
        doc.Clean = true;
        try { writer.SaveAs(path); throw new InvalidOperationException("Wrong Save As target accepted"); }
        catch (OfficeOperationException) { }
        doc.SaveCancelled = false;
        writer.SaveAs(path);
        Check(doc.FullName == path, "Save As did not reach the target");
        Console.WriteLine("PASS: Writer window isolation, proofing preferences and save confirmation");
    }

    private static async Task TestPresenterColumnsAsync()
    {
        int requested = 0;
        Task<Bitmap?> Image(int slide, int width) { requested = slide; return Task.FromResult<Bitmap?>(null); }
        Task<string> Notes(int slide) => Task.FromResult($"notes {slide}");
        var live = await PresenterContentLoader.LoadColumnAsync(2, 8, false, Image, Notes, () => true);
        Check(requested == 3 && live.Notes == "notes 2", "Live presenter lost next slide or current notes");
        var browse = await PresenterContentLoader.LoadColumnAsync(8, 8, true, Image, Notes, () => true);
        Check(requested == 8 && browse.Notes == "notes 8", "Private preview skipped the last slide");
        requested = 0;
        await PresenterContentLoader.LoadColumnAsync(8, 8, false, Image, Notes, () => true);
        await PresenterContentLoader.LoadColumnAsync(4, 8, true, Image, Notes, () => false);
        Check(requested == 0, "Out-of-range or obsolete presenter image requested");
        Console.WriteLine("PASS: Presenter live, private, last and obsolete slide requests");
    }

    public static async Task RunAsync()
    {
        TestWriterIsolation();
        await TestPresenterColumnsAsync();
        foreach (string scenario in new[] { "busy", "save-failed", "save-cancelled", "no-prompt", "prompt-error", "dismissed" })
        {
            var manager = Manager();
            var doc = new Document { Busy = scenario == "busy", SaveFails = scenario == "save-failed",
                SaveCancelled = scenario == "save-cancelled" };
            var session = Writer(manager, doc);
            int prompts = 0;
            if (scenario != "no-prompt")
                manager.ConfirmSaveOnClose = _ =>
                {
                    prompts++;
                    if (scenario == "prompt-error") throw new InvalidOperationException("UI unavailable");
                    return Task.FromResult<bool?>(scenario == "dismissed" ? null : true);
                };
            Check(!await manager.CloseAllAsync(), $"{scenario}: close should be vetoed");
            Check(manager.Sessions.Single() == session && session.Status != OfficeSessionStatus.Closed
                && doc.Closes == 0, $"{scenario}: editor was lost");
            Check(prompts == (scenario is "busy" or "no-prompt" ? 0 : 1), $"{scenario}: unexpected prompt count");
            int previousSaves = doc.Saves;
            doc.Busy = doc.SaveFails = doc.SaveCancelled = false;
            manager.ConfirmSaveOnClose = _ => Task.FromResult<bool?>(true);
            var retry = manager.AcquireWriter(session.SourcePath, session.Suite);
            Check(ReferenceEquals(retry, session) && retry.References == 1, $"{scenario}: lost retry ownership");
            await manager.ReleaseAsync(retry);
            Check(doc.Saves == previousSaves + 1 && doc.Closes == 1 && manager.Sessions.Count == 0,
                $"{scenario}: retry failed to save and close exactly once");
        }

        var discard = Manager();
        var edited = new Document();
        discard.ConfirmSaveOnClose = _ => Task.FromResult<bool?>(false);
        await discard.ReleaseAsync(Writer(discard, edited));
        Check(edited.Saves == 0 && edited.Closes == 1, "Explicit discard should work");

        var shared = Manager();
        var clean = new Document { Clean = true };
        var writer = Writer(shared, clean);
        var app = new ApplicationStub();
        Set(Controller(writer), "_app", app);
        await shared.ReleaseAsync(writer);
        Check(clean.Closes == 1 && app.QuitCalls == 0, "Unowned Office must not be quit");
        Check(!OfficeApplicationController.CanQuitApplication(false, () => 0)
            && !OfficeApplicationController.CanQuitApplication(true, () => throw new COMException("busy"))
            && !OfficeApplicationController.CanQuitApplication(true, () => null)
            && !OfficeApplicationController.CanQuitApplication(true, () => 1)
            && OfficeApplicationController.CanQuitApplication(true, () => 0), "Office ownership or empty check");

        foreach (bool cancel in new[] { false, true })
        {
            var pending = Manager();
            var prompt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var answer = new TaskCompletionSource<bool?>(TaskCreationOptions.RunContinuationsAsynchronously);
            pending.ConfirmSaveOnClose = _ => { prompt.SetResult(); return answer.Task; };
            var releasing = pending.ReleaseAsync(Writer(pending, new Document()));
            await prompt.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var exiting = pending.CloseAllAsync();
            Check(!exiting.IsCompleted && !releasing.IsCompleted, "Exit bypassed a pending save prompt");
            answer.SetResult(cancel ? null : true);
            Check(await exiting == !cancel, "Exit did not honour pending decision");
            await releasing;
            pending.ConfirmSaveOnClose = _ => Task.FromResult<bool?>(true);
            Check(await pending.CloseAllAsync(), "Exit retry did not drain pending releases");
        }

        var shows = Manager();
        var show = shows.AcquireSlideShow("simulated.pptx", OfficeSuite.MicrosoftOffice, 1, null,
            false, false, Rectangle.Empty, true);
        var window = new WindowStub();
        Set(Controller(show), "_app", new ApplicationStub());
        Set(Controller(show), "_showWindow", window);
        Set(show, "<ShowRunning>k__BackingField", true);
        typeof(OfficeSession).GetMethod("SetStatus", Instance)!.Invoke(show, [OfficeSessionStatus.Ready, null]);
        Task Tick() => (Task)typeof(SlideShowSession).GetMethod("RefreshPositionAsync", Instance)!.Invoke(show, null)!;
        await Tick();
        Check(show.Status == OfficeSessionStatus.Ready, "Transient Office rejection ended the show");
        window.Busy = false;
        await Tick();
        Check(show.Position.Slide == 4 && show.Status == OfficeSessionStatus.Ready, "Poll did not recover");
        Set(Controller(show), "_showWindow", null);
        await Tick();
        Check(show.Status == OfficeSessionStatus.Ended, "A confirmed end was ignored");
        await shows.ReleaseAsync(show);
        Console.WriteLine("PASS: Office save, discard, retry, ownership, pending shutdown and transient show polling");
        await DirectLifecycleAsync();
    }

    private sealed class MemoryOutput : IPlaybackOutput
    {
        public ContentSurface ContentSurface { get; } = new();
        public Rectangle? OutputScreenBounds => null;
        public int ImageRequests;
        public void ShowImageSurface() => ImageRequests++;
        public void ShowVideoSurface() => throw new InvalidOperationException("Unexpected video surface");
        public void Post(Action action) => action();
    }

    // Drive one timer tick deterministically without a display, a message pump or actual playback.
    internal static void CheckDocumentFreeze(string root, PdfDocumentView view)
    {
        var output = new MemoryOutput();
        using var surface = output.ContentSurface;
        using var program = new PlaybackEngine(PlaybackChannel.Program, output, null,
            new SettingsStore(Path.Combine(root, "settings.json")), new ScenarioStore(), new OutputStateMachine(), root);
        var file = new MediaFile { SourcePath = Path.Combine(root, "range.pdf"), Kind = MediaKind.Document };
        Set(program, "_currentFile", file);
        Set(program, "_pdfView", view);
        Set(program, "_documentMode", DocumentPlaybackMode.Pdf);
        Set(program, "<State>k__BackingField", PlaybackChannelState.Playing);
        try
        {
            var settings = new DocumentPlaybackSettings { SecondsPerPage = 60 };
            typeof(PlaybackEngine).GetMethod("ArmDocumentAutoTimer", Instance)!.Invoke(program, [file, settings]);
            var timer = (System.Windows.Forms.Timer)typeof(PlaybackEngine).GetField("_documentAutoTimer", Instance)!.GetValue(program)!;
            void Tick() => typeof(System.Windows.Forms.Timer).GetMethod("OnTick", Instance)!.Invoke(timer, [EventArgs.Empty]);
            int page = view.CurrentPage;
            program.FreezeDocumentOutput();
            Tick();
            Check(view.CurrentPage == page && !timer.Enabled, "Frozen PDF advanced on an automatic tick");
            program.Pause();
            program.UpdateDocumentOutput();
            Tick();
            Check(view.CurrentPage == page && program.IsPaused, "Unfreezing resumed a paused document");
            program.Resume();
            Tick();
            Check(view.CurrentPage == page + 1 && timer.Enabled, "Unfrozen PDF failed to resume automatic advance");
            program.FreezeDocumentOutput();
            program.SetDocumentLiveSync(true);
            Check(timer.Enabled && !program.DocumentFrozen, "Live sync left the automatic timer frozen");
            Console.WriteLine("PASS: Frozen PDF holds through automatic ticks and respects independent pause");
        }
        finally
        {
            typeof(PlaybackEngine).GetMethod("StopDocumentAutoTimer", Instance)!.Invoke(program, null);
            Set(program, "_pdfView", null);
        }
    }

    private static async Task DirectLifecycleAsync()
    {
        var sessions = Manager();
        string root = Directory.CreateTempSubdirectory("EveryStage-DirectTests-").FullName;
        string path = Path.Combine(root, "simulated.pptx");
        File.WriteAllText(path, "synthetic file identity only");
        SlideShowSession Acquire(int slide) => sessions.AcquireSlideShow(path, OfficeSuite.MicrosoftOffice,
            slide, 8, false, false, Rectangle.Empty, true);
        var prepared = Acquire(1);
        await (Task)typeof(SlideShowSession).GetMethod("AfterOpenAsync", Instance)!
            .Invoke(prepared, [new DocumentPlaybackSettings()])!;
        Check(prepared.ShowDeferred && !prepared.ShowRunning, "Preheat started a live show");
        sessions.HoldPrewarmedDocument(prepared, nextOnly: true);
        sessions.ReleasePrewarmedDocuments(nextOnly: false);
        var taken = Acquire(4);
        Check(ReferenceEquals(taken, prepared) && taken.InitialSlide == 4 && taken.References == 1,
            "Next-only preheat lost its document or retained the preheat page");
        var window = new WindowStub { Busy = false };
        Set(Controller(taken), "_showWindow", window);
        Set(taken, "<ShowRunning>k__BackingField", true);
        sessions.ParkSession(taken);
        Check(sessions.Sessions.Count == 0 && await sessions.CloseAllAsync() && window.Exits == 1,
            "Direct show was parked with the timeline still running");

        Check(OfficeApplicationController.UniqueWindow([]) == IntPtr.Zero
            && OfficeApplicationController.UniqueWindow([1, 2]) == IntPtr.Zero
            && OfficeApplicationController.UniqueWindow([3]) == 3, "Ambiguous audience window accepted");

        var previous = SynchronizationContext.Current;
        try
        {
            // No window, video device, renderer or output connection. Inject the final
            // notification rather than starting playback or issuing a real Take.
            var output = new MemoryOutput();
            using var surface = output.ContentSurface;
            using var program = new PlaybackEngine(PlaybackChannel.Program, output, null,
                new SettingsStore(Path.Combine(root, "settings.json")), new ScenarioStore(),
                new OutputStateMachine(), root) { OfficeSessions = sessions };
            var ended = Acquire(1);
            typeof(OfficeSession).GetMethod("SetStatus", Instance)!.Invoke(ended, [OfficeSessionStatus.Ended, null]);
            Set(program, "_currentFile", new MediaFile { SourcePath = path, Kind = MediaKind.Document,
                OnCompletion = CompletionAction.BlackScreen });
            Set(program, "_officeSession", ended);
            Set(ended, "<SlideCount>k__BackingField", 8);
            Set(ended, "<Position>k__BackingField", new SlideShowPosition(2, 8, 0, 0, SlideShowScreen.Running));
            Set(program, "_presenterBrowseSlide", 6);
            Check(program.CaptureSnapshot()?.Slide == 2, "Program snapshot leaked a private slide selection");
            Console.WriteLine("PASS: Program snapshot preserves the on-air slide");
            Set(program, "<IsPassthroughHandoff>k__BackingField", true);
            Set(program, "<State>k__BackingField", PlaybackChannelState.Playing);
            Set(program, "_documentMode", DocumentPlaybackMode.PassthroughShow);
            var sync = new DocumentProgramSync(program, () => program);
            Check(sync.ProgramShowsSameDocument && !sync.CanControlOutput, "Passthrough offered capture controls");
            sync.ToggleFreeze();
            sync.SetLiveSync(false);
            Check(!program.DocumentFrozen && program.DocumentLiveSync, "Passthrough changed local capture state");
            Console.WriteLine("PASS: Passthrough does not offer capture-only sync or freeze");
            int handoffs = 0;
            program.PassthroughHandoffChanged += () => handoffs++;
            typeof(PlaybackEngine).GetMethod("OnOfficeSessionChanged", Instance)!.Invoke(program, null);
            Check(!program.IsPassthroughHandoff && handoffs == 1 && program.OfficeSession == null
                && output.ImageRequests > 0 && program.IsCompleted, "Ended show left the output hidden");
        }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
        Check(await sessions.CloseAllAsync(), "Direct lifecycle left an open session");
        Console.WriteLine("PASS: document-only preheat, direct exit, window ambiguity and end-of-show handoff");
    }
}
