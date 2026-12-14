using System.Reflection;
using EveryStage.Terminal.ContentEngine;
using EveryStage.Terminal.Data;
using EveryStage.Terminal.Display;
using EveryStage.Terminal.Logging;
using EveryStage.Terminal.Playback;
using EveryStage.Terminal.StateMachine;

internal static class ActivityPlaybackTests
{
    // No window or decoder. A missing video surface deterministically exercises
    // synchronous failure after a request is accepted, including a same-file loop.
    private sealed class MemoryOutput : IPlaybackOutput
    {
        public ContentSurface ContentSurface { get; } = new();
        public Rectangle? OutputScreenBounds => null;
        public void ShowImageSurface() { }
        public void ShowVideoSurface() { }
        public void Post(Action action) => action();
    }

    public static void Run()
    {
        string root = Directory.CreateTempSubdirectory("EveryStage-Activity-").FullName;
        try
        {
            foreach (string test in new[] { "reorder", "removed", "decline", "manual-declined",
                "loop-failure", "hold", "auto", "boundary", "manual", "manual-mode", "declined-auto", "stop", "group-once", "group-loop", "group-next", "group-manual" })
                RunCase(root, test);
        }
        finally { Directory.Delete(root, recursive: true); }
        Console.WriteLine("PASS: activity restore, declined navigation, stop, group repeat and automatic boundaries");
    }

    private static void RunCase(string root, string test)
    {
        var machine = new OutputStateMachine();
        var output = new MemoryOutput();
        using var surface = output.ContentSurface;
        var settings = new SettingsStore(Path.Combine(root, "settings.json"));
        settings.Current.AutoAdvanceToNextActivity = test != "boundary";
        MediaFile FileAt(string name) => new() { Kind = MediaKind.Video, SourcePath = Path.Combine(root, name) };
        var a = FileAt("a.mp4");
        var b = FileAt("b.mp4");
        var current = new Activity { Name = "First", Files = { a } };
        var other = new Activity { Name = "Second", Files = { FileAt("c.mp4") } };
        var scenario = new Scenario { Name = "Test", Activities = { current, new Activity { Name = "Empty" }, other } };
        var store = new ScenarioStore { Scenarios = { scenario } };
        using var engine = new PlaybackEngine(PlaybackChannel.Program, output, null, settings, store, machine, root);
        int declines = 0;
        engine.PlaybackDeclinedByCastSwitch += _ => declines++;
        if (test is "decline" or "manual-declined" or "declined-auto") machine.SetCastSwitch(false);
        // A restore is allowed even if new local output requests are disabled.
        var snapshot = new PlaybackEngine.Snapshot(a, current, 0, TimeSpan.Zero, false);
        if (test == "reorder") current.Files.Insert(0, b);
        if (test == "removed") current.Files.Remove(a);
        if (!engine.RequestPlay(snapshot, PlaybackTrigger.DeviceRestore) || engine.CurrentFile != a)
            throw new InvalidOperationException($"Activity restore refused in {test}.");
        void Complete(CompletionAction action)
        {
            a.OnCompletion = action;
            typeof(PlaybackEngine).GetMethod("HandleCompletion", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(engine, [a]);
        }
        bool ok;
        switch (test)
        {
            case "stop":
            case "group-once":
                current.DefaultPlayMode = PlayMode.GroupOnce;
                if (test == "stop") current.Files.Add(b);
                Complete(test == "stop" ? CompletionAction.Stop : CompletionAction.NextItem);
                ok = engine.CurrentFile == null && engine.State == PlaybackChannelState.Idle && machine.State == OutputState.Idle;
                break;
            case "group-next":
            case "group-loop":
                current.DefaultPlayMode = test == "group-next" ? PlayMode.GroupOnce : PlayMode.GroupLoop;
                if (test == "group-next") current.Files.Add(b);
                else current.Files.Insert(0, b);
                Complete(CompletionAction.NextItem);
                ok = engine.CurrentActivity == current && engine.CurrentFile == b;
                break;
            case "group-manual":
                current.DefaultPlayMode = PlayMode.GroupLoop;
                ok = !engine.NextManual() && engine.CurrentFile == a;
                break;
            case "reorder":
                ok = engine.CurrentActivity == current && engine.CaptureSnapshot()?.FileIndex == 1;
                break;
            case "removed":
                ok = engine.CurrentActivity == null && engine.CaptureSnapshot()?.FileIndex == -1;
                break;
            case "decline":
                ok = !engine.RequestPlay(other, 0) && !engine.RequestPlay(b) && declines == 2
                    && engine.CurrentActivity == current && engine.CurrentFile == a;
                break;
            case "manual-declined":
                current.Files.Add(b);
                ok = !engine.NextManual() && declines == 1 && engine.CaptureSnapshot()?.FileIndex == 0;
                break;
            case "declined-auto":
                current.Files.Add(b);
                Complete(CompletionAction.NextItem);
                ok = declines == 1 && engine.CurrentActivity == current && engine.CurrentFile == a;
                break;
            case "loop-failure":
                Complete(CompletionAction.Loop);
                ok = engine.State == PlaybackChannelState.Failed && !engine.IsCompleted;
                break;
            case "hold":
                Complete(CompletionAction.HoldOnLastFrame);
                ok = engine.IsPaused && engine.IsCompleted;
                break;
            case "manual":
                ok = !engine.NextManual() && engine.CurrentActivity == current;
                break;
            default:
                if (test == "manual-mode") a.PlayModeOverride = PlayMode.ManualSelect;
                Complete(CompletionAction.NextItem);
                ok = test == "auto" ? engine.CurrentActivity == other && engine.CurrentFile == other.Files[0]
                    : engine.CurrentActivity == current && engine.IsCompleted;
                break;
        }
        if (!ok) throw new InvalidOperationException($"Activity playback regression in {test}.");
    }
}
