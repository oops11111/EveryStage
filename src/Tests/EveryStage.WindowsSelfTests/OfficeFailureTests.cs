using System.Reflection;
using System.Runtime.InteropServices;
using EveryStage.Terminal.Documents;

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
        public bool Saved => Busy ? throw new COMException("busy") : Clean;
        public void Save()
        {
            Saves++;
            if (SaveFails) throw new IOException("disk full");
            if (!SaveCancelled) Clean = true;
        }
        public void Close(int mode) => Closes++;
    }

    public sealed class ApplicationStub
    {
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

    public static async Task RunAsync()
    {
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
    }
}
