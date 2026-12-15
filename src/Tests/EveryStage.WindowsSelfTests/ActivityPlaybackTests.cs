using System.IO.Compression;
using System.Reflection;
using EveryStage.Terminal.ContentEngine;
using EveryStage.Terminal.Data;
using EveryStage.Terminal.Display;
using EveryStage.Terminal.Logging;
using EveryStage.Terminal.Playback;
using EveryStage.Terminal.StateMachine;
using EveryStage.Terminal.UI;
using EveryStage.Terminal.UI.Panels;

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
            TestNextCue(root);
            DocumentTests.TestActivityStates();
            foreach (string test in new[] { "reorder", "removed", "decline", "manual-declined",
                "loop-failure", "hold", "auto", "boundary", "manual", "manual-mode", "declined-auto", "stop", "group-once", "group-loop", "group-next", "group-manual" })
                RunCase(root, test);
        }
        finally { Directory.Delete(root, recursive: true); }
        Console.WriteLine("PASS: activity restore, declined navigation, stop, group repeat and automatic boundaries");
    }

    private static void TestNextCue(string root)
    {
        var live = new MediaFile { Kind = MediaKind.Video, SourcePath = Path.Combine(root, "live.mp4") };
        var music = new MediaFile { Kind = MediaKind.Audio, IsBackgroundAudio = true, SourcePath = Path.Combine(root, "music.mp3") };
        var next = new MediaFile { Kind = MediaKind.Document, SourcePath = Path.Combine(root, "deck.pptx") };
        var group = new Activity { Name = "Show", Files = { live, music, next } };
        var scenario = new Scenario { Name = "Test", Activities = { group } };
        var store = new ScenarioStore { CurrentScenarioId = scenario.Id, Scenarios = { scenario } };
        var settings = new SettingsStore(Path.Combine(root, "cue-settings.json"));
        var output = new MemoryOutput();
        using var surface = output.ContentSurface;
        using var preview = new PlaybackEngine(PlaybackChannel.Preview, output, null, settings, store, null, root);
        if (!settings.Current.AutoPreviewNext || preview.CueActivityItem(group, 2))
            throw new InvalidOperationException("Unmuted preview accepted an automatic cue.");
        preview.Muted = true;
        if (preview.CueActivityItem(group, 1))
            throw new InvalidOperationException("Background music occupied the preview.");
        if (!preview.CueActivityItem(group, 2) || preview.State != PlaybackChannelState.Failed)
            throw new InvalidOperationException("A missing preview must surface a load failure.");
        using (var deck = ZipFile.Open(next.SourcePath, ZipArchiveMode.Create))
        using (var stream = deck.CreateEntry("docProps/thumbnail.png").Open())
        using (var image = new Bitmap(48, 27))
            image.Save(stream, System.Drawing.Imaging.ImageFormat.Png);
        if (!preview.CueActivityItem(group, 2)
            || preview.CurrentFile != next || !preview.IsActivityCue || preview.DocumentMode != DocumentPlaybackMode.Cover
            || preview.State != PlaybackChannelState.Playing)
            throw new InvalidOperationException($"Expected Office cover cue. Got {preview.CurrentFile?.Kind}, {preview.State}, {preview.DocumentMode}, cue={preview.IsActivityCue}, error={preview.LastError}.");
        var start = MainWindow.ActivityStart(group, 2);
        if (start.File != next || start.Activity != group || start.FileIndex != 2 || start.Position != TimeSpan.Zero ||
            start.Paused || !start.FromStart || start.Slide != null || start.PdfState != null)
            throw new InvalidOperationException("Activity GO inherited a preview position or pause.");
        // No GPU is attached. A manual load, including its failure card, still belongs to the operator.
        preview.RequestPlay(live);
        if (preview.IsActivityCue || preview.CueActivityItem(group, 2) || preview.CurrentFile != live)
            throw new InvalidOperationException("Next cue overwrote a manual preview.");
        preview.Stop();
        using var panel = new ActivitiesPanel(store, new ScenarioRepository(Path.Combine(root, "scenario.json")),
            new FileLibraryStore(Path.Combine(root, "library.json")), preview, new FileOperationLogger(root), new OutputStateMachine());
        var ran = new List<int>();
        panel.RunRequested += (activity, index) => ran.Add(index);
        panel.RunNext();
        if (!ran.SequenceEqual(new[] { 0 }) || preview.State != PlaybackChannelState.Idle)
            throw new InvalidOperationException("NextItem must run the first cue without opening Preview.");
        // Use the in-memory channel as a stand-in for Program. No physical output is bound.
        var mirror = new MemoryOutput();
        using var mirrorSurface = mirror.ContentSurface;
        using var program = new PlaybackEngine(PlaybackChannel.Preview, mirror, null, settings, store, null, root) { Muted = true };
        panel.ProgramEngine = () => program;
        live.Kind = MediaKind.Document;
        live.SourcePath = next.SourcePath; // distinct items with the same file path
        if (!program.CueActivityItem(group, 0)) throw new InvalidOperationException("Could not stage the current item.");
        panel.RefreshTree();
        if (panel.NextCue is not { } cue || cue.Live != live || cue.Next != next || cue.Activity != group)
            throw new InvalidOperationException("Next target and the displayed cue must agree across a background track.");
        var rowHost = (IActivityRowHost)panel;
        if (rowHost.NextFile != next || rowHost.StateOf(next) != RunRowState.Next ||
            rowHost.StateOf(music) != RunRowState.Pending || rowHost.StateOf(live) == RunRowState.Live)
            throw new InvalidOperationException("Run sheet confused a preview or background track with the on-air and next items.");
        using var host = new Form { ShowInTaskbar = false, Opacity = 0,
            StartPosition = FormStartPosition.Manual, Location = new Point(-32000, -32000), ClientSize = new Size(552, 460) };
        panel.Dock = DockStyle.Fill;
        host.Controls.Add(panel);
        host.Show();
        Button ButtonNamed(string name) => panel.Controls.OfType<Panel>().SelectMany(p => p.Controls.OfType<Button>())
            .Single(b => b.Text == name);
        var go = ButtonNamed("下一项 · 从头投放");
        var rows = panel.Controls.OfType<FlowLayoutPanel>().Single(p => p.Dock == DockStyle.Fill);
        var bar = go.Parent!;
        void CheckRunBar()
        {
            if (!bar.Visible || bar.Bottom != panel.DisplayRectangle.Bottom || rows.Bottom != bar.Top)
                throw new InvalidOperationException($"Run bar overlaps the list or clips at {panel.ClientSize}: {rows.Bounds}, {bar.Bounds}.");
            foreach (Control control in bar.Controls)
                if (!bar.ClientRectangle.Contains(control.Bounds))
                    throw new InvalidOperationException($"Run control {control.Text} falls outside {bar.ClientSize}: {control.Bounds}.");
        }
        // Check the first layout pass in both directions, including the exact wrap boundary.
        foreach (int width in new[] { 450, 967, 509, 510, 420 })
        {
            host.ClientSize = panel.LogicalToDeviceUnits(new Size(width, 460));
            CheckRunBar();
        }
        var filter = panel.Controls.OfType<Panel>().SelectMany(p => p.Controls.OfType<TextBox>()).Single();
        filter.Text = "no-matching-activity";
        var empty = panel.Controls.OfType<Label>().Single(label => label.Dock == DockStyle.Fill);
        if (!empty.Visible || empty.Bottom != bar.Top)
            throw new InvalidOperationException("The empty activity list overlaps the run bar.");
        filter.Clear();
        CheckRunBar();

        int previewed = -1;
        panel.PreviewRequested = (_, index) => previewed = index;
        ButtonNamed("预览下一项").PerformClick();
        if (previewed != 2 || ran.Count != 1 || !go.Enabled || !go.Visible)
            throw new InvalidOperationException("Preview must target the next file without going live.");
        ButtonNamed("编排").PerformClick();
        panel.RunNext();
        if (ran.Count != 1 || go.Visible) throw new InvalidOperationException("Editing left GO active.");
        host.ClientSize = new Size(panel.LogicalToDeviceUnits(792), panel.LogicalToDeviceUnits(510));
        if (rows.Width >= panel.ClientSize.Width) throw new InvalidOperationException("Wide edit mode lost its property pane.");
        ButtonNamed("播控").PerformClick();
        CheckRunBar();
        if (rows.Width != panel.ClientSize.Width || go.Parent!.Width != rows.Width)
            throw new InvalidOperationException("Program list or run bar still reserved space for the property pane.");
        Console.WriteLine("PASS: activity run bar stays below the list after resizing, filtering and switching modes");
        ButtonNamed("编排").PerformClick();
        if (rows.HorizontalScroll.Visible || rows.Width >= panel.ClientSize.Width)
            throw new InvalidOperationException("Switching to edit mode retained the wide run list's scroll extent.");
        ButtonNamed("播控").PerformClick();
        go.PerformClick();
        panel.RunNext();
        if (!ran.SequenceEqual(new[] { 0, 2, 2 }))
            throw new InvalidOperationException("GO button and NextItem hotkey targets differ.");
        if (!program.CueActivityItem(group, 2)) throw new InvalidOperationException("Could not stage the last item.");
        panel.RefreshTree();
        panel.RunNext();
        if (go.Enabled || panel.NextCue != null || rowHost.NextFile != null || rowHost.StateOf(live) != RunRowState.Done || ran.Count != 3)
            throw new InvalidOperationException("Manual GO crossed the section boundary.");
        Console.WriteLine("PASS: activity edit mode, manual preview, GO button/hotkey and section boundary");
        Console.WriteLine("PASS: muted cue, Office cover, manual preview protection and from-start activity GO");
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
