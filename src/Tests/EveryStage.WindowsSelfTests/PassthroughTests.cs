using EveryStage.Terminal.Data;
using EveryStage.Terminal.Documents;
using EveryStage.Terminal.Display;
using EveryStage.Terminal.Playback;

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
        }
        await SharedStartAsync();
        await StaleRequestsAsync();
        await FailedStartAsync();
        await SessionOwnershipAsync();
        await OfficeFailureTests.RunAsync();
        StopOrder();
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
