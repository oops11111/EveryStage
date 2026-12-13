using System.Diagnostics;
using System.Drawing.Imaging;
using System.Net;
using EveryStage.Rendering;
using EveryStage.Discovery;
using EveryStage.Terminal.Data;
using EveryStage.Terminal.Devices;
using EveryStage.Terminal.Display;
using EveryStage.Terminal.Logging;
using EveryStage.Terminal.Playback;
using EveryStage.Terminal.Receiving;
using EveryStage.Terminal.StateMachine;
using EveryStage.Terminal.UI;
using Vortice.MediaFoundation;

/// <summary>
/// End-to-end tests of the Preview / Program playback architecture against real media decoded by the
/// real pipeline (Media Foundation, D3D11 video processor, WASAPI, GDI+). All sample files are generated
/// here with Windows' own encoders. Audio runs at volume 0 and the Program overlay is never shown, so the
/// run neither makes sound nor covers the desktop.
/// </summary>
internal static class PreviewProgramTests
{
    public static void Run(string directory)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { RunCore(directory); }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        // Sections 7-9 play several 8 s clips in real time (audio output loss, slow decode, decode stall).
        if (!thread.Join(TimeSpan.FromMinutes(6))) throw new TimeoutException("Preview/Program tests did not finish.");
        if (failure != null) throw new InvalidOperationException("Preview/Program tests failed: " + failure.Message, failure);
    }

    private static void RunCore(string directory)
    {
        string media = Path.Combine(directory, "media");
        string logs = Path.Combine(directory, "logs");
        Directory.CreateDirectory(media);

        int externalOpens = 0;
        ExternalOpener.TestHook = _ => { externalOpens++; return true; };
        try
        {
            TestScaleMath();
            TestOperatorScreenPlacement();
            var fixtures = GenerateFixtures(media);

            using var form = new Form { ShowInTaskbar = false, StartPosition = FormStartPosition.Manual, Location = new Point(-32000, -32000), ClientSize = new Size(400, 300) };
            var previewSurface = new PreviewSurface { Dock = DockStyle.Fill };
            form.Controls.Add(previewSurface);
            _ = form.Handle;
            form.PerformLayout();
            Require(previewSurface.Viewport == previewSurface.ClientRectangle, "Preview content does not use the whole preview area.");

            // Hosted CI runners have no GPU video processor and no audio endpoint. Probe both, run what the
            // machine supports and report the rest as SKIP (the app itself degrades the same way: no video
            // surface → video shows an error card; images/documents/audio still preview).
            using var previewVideo = SimulateNoVideo ? null : TryCreateVideoSurface(previewSurface.VideoHost.Handle, Math.Max(1, previewSurface.VideoHost.Width), Math.Max(1, previewSurface.VideoHost.Height));
            bool hasVideo = previewVideo != null;
            bool hasAudio = !SimulateNoAudio && CanOpenAudioOutput();
            if (previewVideo != null) previewSurface.VideoHostResized += (w, h) => previewVideo.Resize(w, h);
            Console.WriteLine($"INFO: GPU video processing {(hasVideo ? "available" : "UNAVAILABLE")}, audio output device {(hasAudio ? "available" : "UNAVAILABLE")}");
            var settings = new SettingsStore(Path.Combine(directory, "settings.json"));
            var scenarios = new ScenarioStore();
            using var preview = new PlaybackEngine(PlaybackChannel.Preview, previewSurface, previewVideo, settings, scenarios, null, logs)
            {
                AudioVolume = 0f,
                Muted = true,
            };

            if (hasAudio)
            {
                var devices = EveryStage.Rendering.Audio.AudioOutputDevices.Enumerate();
                if (devices.Count > 0)
                {
                    var updated = settings.Current.Clone();
                    updated.AudioOutputDeviceId = devices[0].Id;
                    settings.Save(updated);
                    Require(new SettingsStore(Path.Combine(directory, "settings.json")).Current.AudioOutputDeviceId == devices[0].Id,
                        "Selected audio endpoint was not persisted.");
                    using (var selected = settings.OpenAudioOutput(48000, 2))
                        Require(selected.SelectedDeviceId == devices[0].Id, "Configured audio endpoint was not opened.");
                    var musicStore = new MusicLibraryStore(Path.Combine(directory, "routing-playlists.json"));
                    var musicPlaylist = new Playlist { Name = "输出设备测试", Tracks = { Path.Combine(media, "tone.mp3") } };
                    using (var music = new MusicChannel(musicStore, settings))
                    {
                        music.Volume = 0;
                        int musicNotices = 0;
                        void OnMusicFallback(string _) => musicNotices++;
                        settings.AudioOutputFallback += OnMusicFallback;
                        music.Play(musicPlaylist);
                        Require(WaitFor(() => music.IsPlaying && music.Position > TimeSpan.FromMilliseconds(300), 5000),
                            $"Music playlist did not start: {music.LastError}");
                        var musicController = (EveryStage.Terminal.ContentEngine.AudioContentController)typeof(MusicChannel)
                            .GetField("_audio", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(music)!;
                        var musicClock = (EveryStage.Rendering.Audio.AudioPlaybackClock)musicController.GetType()
                            .GetField("_audioClock", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(musicController)!;
                        Require(musicClock.SelectedDeviceId == devices[0].Id, "Music playlist ignored the selected output device.");
                        settings.NotifyDefaultAudioOutputChanged("simulated-new-default");
                        Require(ReferenceEquals(musicClock, musicController.GetType().GetField("_audioClock", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(musicController)),
                            "A pinned music output moved when the system default changed.");
                        var beforeMusicLoss = music.Position;
                        EveryStage.Rendering.Audio.AudioPlaybackClock.SimulateOutputLossForTests();
                        Require(WaitFor(() => musicNotices == 1 && music.IsPlaying
                            && music.Position > beforeMusicLoss + TimeSpan.FromMilliseconds(200), 6000),
                            $"Music playlist did not recover from device loss: {music.LastError}");
                        var clockField = musicController.GetType().GetField("_audioClock", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
                        var priorDefaultClock = clockField.GetValue(musicController);
                        var beforeMusicDefaultChange = music.Position;
                        settings.NotifyDefaultAudioOutputChanged("simulated-new-default");
                        Require(!ReferenceEquals(priorDefaultClock, clockField.GetValue(musicController))
                            && WaitFor(() => music.IsPlaying && music.Position > beforeMusicDefaultChange + TimeSpan.FromMilliseconds(150), 5000),
                            "Music following default did not move and continue after a default-device change.");
                        music.PlayPause();
                        Require(music.IsPaused, "Music did not pause for the default-device test.");
                        priorDefaultClock = clockField.GetValue(musicController);
                        settings.NotifyDefaultAudioOutputChanged("simulated-next-default");
                        Pump(200);
                        Require(!ReferenceEquals(priorDefaultClock, clockField.GetValue(musicController)) && music.IsPaused,
                            "A default-device change did not preserve the music pause state.");
                        music.PlayPause();
                        Require(WaitFor(() => music.IsPlaying && !music.IsPaused && music.Position > TimeSpan.FromMilliseconds(250), 3000),
                            "Music did not resume before the missing-default test.");
                        try
                        {
                            EveryStage.Rendering.Audio.AudioPlaybackClock.SimulateNoOutputDevice = true;
                            EveryStage.Rendering.Audio.AudioPlaybackClock.SimulateOutputLossForTests();
                            Require(WaitFor(() => !music.IsPlaying && music.LastError != null, 5000),
                                "Music did not report loss when no default device was available.");
                        }
                        finally { EveryStage.Rendering.Audio.AudioPlaybackClock.SimulateNoOutputDevice = false; }
                        settings.NotifyDefaultAudioOutputChanged("default-returned");
                        Require(WaitFor(() => music.IsPlaying && music.LastError == null && music.Position > TimeSpan.FromMilliseconds(250), 5000),
                            "Music did not resume after a default device returned.");
                        try
                        {
                            EveryStage.Rendering.Audio.AudioPlaybackClock.SimulateNoOutputDevice = true;
                            EveryStage.Rendering.Audio.AudioPlaybackClock.SimulateOutputLossForTests();
                            Require(WaitFor(() => !music.IsPlaying && music.LastError != null, 5000), "Music did not enter the waiting state.");
                        }
                        finally { EveryStage.Rendering.Audio.AudioPlaybackClock.SimulateNoOutputDevice = false; }
                        music.Stop();
                        settings.NotifyDefaultAudioOutputChanged("default-after-music-stop");
                        Require(!music.IsPlaying, "Default-device return restarted music after the user stopped it.");
                        try
                        {
                            EveryStage.Rendering.Audio.AudioPlaybackClock.SimulateNoOutputDevice = true;
                            music.Play(musicPlaylist);
                            Require(!music.IsPlaying && music.LastError != null, "Music unexpectedly started without an output device.");
                        }
                        finally { EveryStage.Rendering.Audio.AudioPlaybackClock.SimulateNoOutputDevice = false; }
                        settings.NotifyDefaultAudioOutputChanged("default-after-music-open-failed");
                        Require(WaitFor(() => music.IsPlaying && music.Position > TimeSpan.FromMilliseconds(150), 5000),
                            "Music did not start when a default output appeared after its initial open failed.");
                        music.Stop();
                        settings.AudioOutputFallback -= OnMusicFallback;
                        Console.WriteLine("PASS: independent music playlist uses the selected output and recovers on default after loss");
                    }
                    int recovered = 0;
                    void OnRecovered(string _) => recovered++;
                    settings.AudioOutputFallback += OnRecovered;
                    preview.RequestPlay(Media(Path.Combine(media, "tone.mp3")));
                    Require(WaitFor(() => preview.State == PlaybackChannelState.Playing && preview.Position > TimeSpan.FromMilliseconds(300), 5000),
                        "Selected-device audio did not begin playing.");
                    var beforeLoss = preview.Position;
                    EveryStage.Rendering.Audio.AudioPlaybackClock.SimulateOutputLossForTests();
                    Require(WaitFor(() => recovered == 1 && preview.State == PlaybackChannelState.Playing
                        && preview.Position > beforeLoss + TimeSpan.FromMilliseconds(200), 6000),
                        "Selected-device audio did not recover and advance on the system default after output loss.");
                    preview.Stop();
                    preview.RequestPlay(Media(Path.Combine(media, "tone.mp3")));
                    Require(WaitFor(() => preview.State == PlaybackChannelState.Playing && preview.Position > TimeSpan.FromMilliseconds(200), 5000),
                        "Selected-device audio did not restart for the unavailable-default test.");
                    try
                    {
                        EveryStage.Rendering.Audio.AudioPlaybackClock.SimulateNoOutputDevice = true;
                        EveryStage.Rendering.Audio.AudioPlaybackClock.SimulateOutputLossForTests();
                        Require(WaitFor(() => preview.State == PlaybackChannelState.Failed, 6000)
                            && (preview.LastError?.Message ?? "").Contains("声音输出已断开"),
                            "Losing a selected device without a default did not produce the original error.");
                    }
                    finally { EveryStage.Rendering.Audio.AudioPlaybackClock.SimulateNoOutputDevice = false; }
                    settings.NotifyDefaultAudioOutputChanged("default-returned-after-loss");
                    Require(WaitFor(() => preview.State == PlaybackChannelState.Playing && preview.Position > TimeSpan.FromMilliseconds(200), 5000),
                        "Interrupted audio did not resume after a default device returned.");
                    try
                    {
                        EveryStage.Rendering.Audio.AudioPlaybackClock.SimulateNoOutputDevice = true;
                        EveryStage.Rendering.Audio.AudioPlaybackClock.SimulateOutputLossForTests();
                        Require(WaitFor(() => preview.State == PlaybackChannelState.Failed, 5000), "Preview did not enter the waiting state.");
                    }
                    finally { EveryStage.Rendering.Audio.AudioPlaybackClock.SimulateNoOutputDevice = false; }
                    preview.Stop();
                    settings.NotifyDefaultAudioOutputChanged("default-after-preview-stop");
                    Require(preview.State == PlaybackChannelState.Idle, "Default-device return restarted audio after stop.");
                    try
                    {
                        EveryStage.Rendering.Audio.AudioPlaybackClock.SimulateNoOutputDevice = true;
                        preview.RequestPlay(Media(Path.Combine(media, "tone.mp3")));
                        Require(preview.State == PlaybackChannelState.Failed, "Preview unexpectedly opened audio without an output.");
                    }
                    finally { EveryStage.Rendering.Audio.AudioPlaybackClock.SimulateNoOutputDevice = false; }
                    settings.NotifyDefaultAudioOutputChanged("default-after-preview-open-failed");
                    Require(WaitFor(() => preview.State == PlaybackChannelState.Playing && preview.Position > TimeSpan.FromMilliseconds(150), 5000),
                        "Preview audio did not start when an output appeared after its initial open failed.");
                    preview.Stop();
                    try
                    {
                        EveryStage.Rendering.Audio.AudioPlaybackClock.SimulateNoOutputDevice = true;
                        preview.RequestPlay(Media(Path.Combine(media, "tone.mp3")));
                        Require(preview.State == PlaybackChannelState.Failed, "Preview did not wait after initial audio output failure.");
                        preview.RequestPlay(Media(Path.Combine(media, "photo.jpg")));
                        Require(WaitFor(() => preview.State == PlaybackChannelState.Playing, 5000), "Replacement image did not start.");
                    }
                    finally { EveryStage.Rendering.Audio.AudioPlaybackClock.SimulateNoOutputDevice = false; }
                    var replacementFile = preview.CurrentFile;
                    settings.NotifyDefaultAudioOutputChanged("default-after-replacement");
                    Require(ReferenceEquals(preview.CurrentFile, replacementFile) && preview.CurrentFile?.Kind == MediaKind.Image,
                        "Default-device return replaced content the user had already switched to.");
                    preview.Stop();
                    if (hasVideo)
                    {
                        preview.RequestPlay(Media(Path.Combine(media, "av.mp4")));
                        Require(WaitFor(() => preview.State == PlaybackChannelState.Playing && preview.VideoFrameStats.Presented >= 8, 5000),
                            "Selected-device video did not start.");
                        var videoController = (EveryStage.Terminal.ContentEngine.VideoContentController)typeof(PlaybackEngine)
                            .GetField("_videoController", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(preview)!;
                        int videoGeneration = videoController.PlaybackGeneration;
                        settings.NotifyDefaultAudioOutputChanged("simulated-new-default");
                        Require(videoController.PlaybackGeneration == videoGeneration, "Pinned video audio moved when the default changed.");
                        int beforeVideoRecovery = recovered;
                        var positionBeforeVideoLoss = preview.Position;
                        var framesBeforeVideoLoss = preview.VideoFrameStats.Presented;
                        EveryStage.Rendering.Audio.AudioPlaybackClock.SimulateOutputLossForTests();
                        Require(WaitFor(() => recovered == beforeVideoRecovery + 1 && preview.CurrentVideoHasAudio
                            && preview.Position > positionBeforeVideoLoss + TimeSpan.FromMilliseconds(200)
                            && preview.VideoFrameStats.Presented > framesBeforeVideoLoss + 4, 7000),
                            "Video did not recover audio and continue presenting on the default device.");
                        var recoveredClock = (EveryStage.Rendering.Audio.AudioPlaybackClock)videoController.GetType()
                            .GetField("_audioClock", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(videoController)!;
                        Require(recoveredClock.SelectedDeviceId == null && !recoveredClock.IsFaulted
                            && recoveredClock.PositionTicks > TimeSpan.FromMilliseconds(100).Ticks,
                            "Recovered video did not advance its new default-device audio clock.");
                        videoGeneration = videoController.PlaybackGeneration;
                        var beforeVideoDefaultChange = preview.Position;
                        settings.NotifyDefaultAudioOutputChanged("simulated-new-default");
                        Require(videoController.PlaybackGeneration > videoGeneration
                            && WaitFor(() => preview.State == PlaybackChannelState.Playing && preview.CurrentVideoHasAudio
                                && preview.Position > beforeVideoDefaultChange + TimeSpan.FromMilliseconds(150), 5000),
                            "Video following default did not move and continue after the default changed.");
                        preview.Pause();
                        videoGeneration = videoController.PlaybackGeneration;
                        settings.NotifyDefaultAudioOutputChanged("simulated-next-default");
                        Pump(150);
                        Require(videoController.PlaybackGeneration > videoGeneration && preview.State == PlaybackChannelState.Paused,
                            "Video default-device migration did not preserve pause.");
                        preview.Stop();
                        preview.RequestPlay(Media(Path.Combine(media, "av.mp4")));
                        Require(WaitFor(() => preview.State == PlaybackChannelState.Playing && preview.VideoFrameStats.Presented >= 8, 5000),
                            "Selected-device video did not restart for the unavailable-default test.");
                        try
                        {
                            EveryStage.Rendering.Audio.AudioPlaybackClock.SimulateNoOutputDevice = true;
                            EveryStage.Rendering.Audio.AudioPlaybackClock.SimulateOutputLossForTests();
                            var beforeSilent = preview.VideoFrameStats.Presented;
                            Require(WaitFor(() => !preview.CurrentVideoHasAudio && preview.VideoFrameStats.Presented > beforeSilent + 8, 6000)
                                && preview.State == PlaybackChannelState.Playing,
                                "Video did not continue silently when the fallback output was unavailable.");
                        }
                        finally { EveryStage.Rendering.Audio.AudioPlaybackClock.SimulateNoOutputDevice = false; }
                        settings.NotifyDefaultAudioOutputChanged("default-returned-to-video");
                        Require(WaitFor(() => preview.CurrentVideoHasAudio && preview.State == PlaybackChannelState.Playing, 5000),
                            "Silent video did not restore audio when a default device returned.");
                        preview.Stop();
                        try
                        {
                            EveryStage.Rendering.Audio.AudioPlaybackClock.SimulateNoOutputDevice = true;
                            preview.RequestPlay(Media(Path.Combine(media, "av.mp4")));
                            Require(WaitFor(() => preview.State == PlaybackChannelState.Playing && !preview.CurrentVideoHasAudio, 5000),
                                "Video did not continue silently when no output existed at startup.");
                        }
                        finally { EveryStage.Rendering.Audio.AudioPlaybackClock.SimulateNoOutputDevice = false; }
                        settings.NotifyDefaultAudioOutputChanged("default-after-video-open-failed");
                        Require(WaitFor(() => preview.State == PlaybackChannelState.Playing && preview.CurrentVideoHasAudio, 5000),
                            "Video did not restore audio after an output appeared following startup failure.");
                        preview.Stop();
                    }
                    settings.AudioOutputFallback -= OnRecovered;
                    updated = settings.Current.Clone();
                    updated.AudioOutputDeviceId = "EveryStage-missing-test-endpoint";
                    settings.Save(updated);
                    int fallbackCount = 0;
                    void OnFallback(string _) => fallbackCount++;
                    settings.AudioOutputFallback += OnFallback;
                    preview.RequestPlay(Media(Path.Combine(media, "tone.mp3")));
                    Require(WaitFor(() => preview.State == PlaybackChannelState.Playing && preview.Position > TimeSpan.FromMilliseconds(100), 5000)
                        && fallbackCount == 1, "Standalone audio did not use and report the configured-device fallback.");
                    if (hasVideo)
                    {
                        preview.RequestPlay(Media(Path.Combine(media, "av.mp4")));
                        Require(WaitFor(() => preview.State == PlaybackChannelState.Playing && preview.VideoFrameStats.Presented >= 2, 5000)
                            && fallbackCount == 2, "Video audio did not use and report the configured-device fallback.");
                        using var cast = new CastReceiver(previewVideo!, 320, 240, 0, hasAudio: true, audioSampleRate: 48000,
                            audioChannels: 2, audioListenPort: 0, mediaSessionId: Guid.NewGuid(), videoKey: new byte[32],
                            audioKey: new byte[32], expectedAddress: IPAddress.Loopback, audioOutputFactory: settings.OpenAudioOutput);
                        Require(cast.HasAudio && fallbackCount == 3, "New casts did not use and report the configured-device fallback.");
                    }
                    preview.Stop();
                    settings.AudioOutputFallback -= OnFallback;
                    if (hasVideo) TestCastAudioRecovery(previewVideo!, devices[0].Id);
                    updated = settings.Current.Clone();
                    updated.AudioOutputDeviceId = null;
                    settings.Save(updated);
                    preview.RequestPlay(Media(Path.Combine(media, "tone.mp3")));
                    Require(WaitFor(() => preview.State == PlaybackChannelState.Playing && preview.Position > TimeSpan.FromMilliseconds(250), 5000),
                        "Default-device preview audio did not start.");
                    var previewController = (EveryStage.Terminal.ContentEngine.AudioContentController)typeof(PlaybackEngine)
                        .GetField("_audioController", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(preview)!;
                    int oldGeneration = previewController.PlaybackGeneration;
                    var beforeDefaultChange = preview.Position;
                    settings.NotifyDefaultAudioOutputChanged("simulated-new-default");
                    Require(previewController.PlaybackGeneration > oldGeneration
                        && WaitFor(() => preview.State == PlaybackChannelState.Playing
                            && preview.Position > beforeDefaultChange + TimeSpan.FromMilliseconds(150), 5000),
                        "Preview audio did not move to the new default and continue.");
                    preview.Pause();
                    oldGeneration = previewController.PlaybackGeneration;
                    settings.NotifyDefaultAudioOutputChanged("simulated-next-default");
                    Pump(200);
                    Require(previewController.PlaybackGeneration > oldGeneration && preview.State == PlaybackChannelState.Paused,
                        "Preview audio did not preserve pause on a default-device change.");
                    preview.Resume();
                    Require(WaitFor(() => preview.Position > TimeSpan.FromMilliseconds(300), 3000), "Preview audio did not resume after migration.");
                    oldGeneration = previewController.PlaybackGeneration;
                    var beforeFailedMigration = preview.Position;
                    try
                    {
                        EveryStage.Rendering.Audio.AudioPlaybackClock.SimulateNoOutputDevice = true;
                        settings.NotifyDefaultAudioOutputChanged("simulated-unavailable-default");
                    }
                    finally { EveryStage.Rendering.Audio.AudioPlaybackClock.SimulateNoOutputDevice = false; }
                    Require(previewController.PlaybackGeneration == oldGeneration
                        && WaitFor(() => preview.State == PlaybackChannelState.Playing
                            && preview.Position > beforeFailedMigration + TimeSpan.FromMilliseconds(150), 4000),
                        "A failed default-device migration disrupted the existing audio stream.");
                    preview.Stop();
                    Console.WriteLine("PASS: audio endpoint setting persists; local audio, video and new cast open the default with a fallback notice");
                }
            }

            // ── 1. No extended display at all: everything previews internally ───────────────────────
            var matrix = new List<string>();
            foreach (var (name, note) in fixtures)
            {
                if (note != null) { matrix.Add($"{Path.GetExtension(name),-6} 未验证：{note}"); continue; }
                var file = Media(Path.Combine(media, name));
                if (MissingCapability(name, file.Kind, hasVideo, hasAudio) is { } missing)
                {
                    matrix.Add($"{Path.GetExtension(name),-6} SKIP：{missing}");
                    continue;
                }
                preview.RequestPlay(file);
                bool ok = WaitFor(() => preview.State is PlaybackChannelState.Playing or PlaybackChannelState.Paused or PlaybackChannelState.Failed, 8000)
                          && preview.State != PlaybackChannelState.Failed;
                string detail = ok ? DescribePlaying(preview, file) : $"失败：{preview.LastError?.Stage} {preview.LastError?.Message}";
                if (ok && file.Kind == MediaKind.Video)
                {
                    ok = WaitFor(() => preview.VideoFrameStats.Presented >= 5, 5000);
                    if (!ok) detail = "视频未呈现任何帧";
                }
                if (ok && file.Kind == MediaKind.Audio)
                {
                    ok = WaitFor(() => preview.Position > TimeSpan.FromMilliseconds(300), 5000);
                    if (!ok) detail = "音频位置不前进";
                }
                matrix.Add($"{Path.GetExtension(name),-6} {(ok ? "PASS" : "FAIL")}：{detail}");
                Require(ok, $"Internal preview failed for {name}: {detail}");
            }
            preview.Stop();
            Require(preview.State == PlaybackChannelState.Idle && preview.CurrentFile == null, "Stop did not return Preview to Idle.");
            Console.WriteLine("PASS: internal preview without an extended display (images, video with/without audio, audio)");
            foreach (var line in matrix) Console.WriteLine("  FORMAT " + line);

            // ── 2. Preview fills its width, keeps the aspect ratio, crops vertically when needed ──────
            preview.RequestPlay(Media(Path.Combine(media, "wide.png")));
            Require(WaitFor(() => preview.State == PlaybackChannelState.Playing, 5000), "Wide PNG did not load.");
            Pump(200);
            using (var shot = new Bitmap(previewSurface.ContentSurface.Width, previewSurface.ContentSurface.Height))
            {
                previewSurface.ContentSurface.DrawToBitmap(shot, new Rectangle(Point.Empty, shot.Size));
                var top = shot.GetPixel(shot.Width / 2, 2);
                var middle = shot.GetPixel(shot.Width / 2, shot.Height / 2);
                var leftEdge = shot.GetPixel(1, shot.Height / 2);
                var rightEdge = shot.GetPixel(shot.Width - 2, shot.Height / 2);
                Require(top.R < 30 && top.G < 30 && top.B < 30, "Letterbox band missing above a wide image (image was stretched).");
                Require(middle.R > 200 && middle.G < 60, "Wide image content not drawn in the middle of the preview.");
                Require(leftEdge.R > 200 && rightEdge.R > 200, "Wide image does not fill the preview width.");
            }
            preview.RequestPlay(Media(Path.Combine(media, "tall.png")));
            Require(WaitFor(() => preview.State == PlaybackChannelState.Playing, 5000), "Tall PNG did not load.");
            Pump(200);
            using (var shot = new Bitmap(previewSurface.ContentSurface.Width, previewSurface.ContentSurface.Height))
            {
                previewSurface.ContentSurface.DrawToBitmap(shot, new Rectangle(Point.Empty, shot.Size));
                foreach (var p in new[] { new Point(1, 1), new Point(shot.Width - 2, 1), new Point(1, shot.Height - 2), new Point(shot.Width / 2, shot.Height / 2) })
                {
                    var c = shot.GetPixel(p.X, p.Y);
                    Require(c.B > 200 && c.R < 60, $"Tall image not scaled to full width (pixel {p} is {c}): it was fitted instead of filling the width.");
                }
            }
            Console.WriteLine("PASS: preview fills its width with the aspect ratio kept (wide content letterboxed, tall content cropped top/bottom)");

            // ── 2b. Phone photos: EXIF Orientation is applied (audit B-23) ─────────────────────────
            string rotated = Path.Combine(media, "portrait-exif6.jpg");
            WriteOrientedJpeg(rotated, orientation: 6);
            preview.RequestPlay(Media(rotated));
            Require(WaitFor(() => preview.State == PlaybackChannelState.Playing && preview.CurrentThumbnail != null, 5000), "EXIF-rotated JPEG did not load.");
            var upright = preview.CurrentThumbnail!;
            Require(upright.Width == 100 && upright.Height == 200, $"Orientation=6 photo shown {upright.Width}x{upright.Height}, expected upright 100x200.");
            var topPixel = upright.GetPixel(50, 20);
            var bottomPixel = upright.GetPixel(50, 180);
            Require(topPixel.R > 180 && topPixel.B < 80 && bottomPixel.B > 180 && bottomPixel.R < 80,
                $"Orientation=6 photo rotated the wrong way (top {topPixel}, bottom {bottomPixel}).");
            Console.WriteLine("PASS: EXIF orientation is applied (a phone portrait photo shows upright)");

            // ── 2c. Very large photos: bounded memory, no full-size rescale per repaint (audit C-29) ──
            string huge = Path.Combine(media, "huge-48mp.png");
            using (var big = new Bitmap(8000, 6000))
            {
                using (var g = Graphics.FromImage(big)) g.Clear(Color.DarkCyan);
                big.Save(huge, ImageFormat.Png);
            }
            preview.RequestPlay(Media(huge));
            Require(WaitFor(() => preview.State == PlaybackChannelState.Playing && preview.CurrentThumbnail != null, 15000), "48 MP image did not load.");
            var kept = preview.CurrentThumbnail!;
            Require(Math.Max(kept.Width, kept.Height) <= 3840 && kept.Width * 3 == kept.Height * 4,
                $"48 MP image kept at {kept.Width}x{kept.Height} (expected at most 3840 px, same aspect ratio).");
            var surface = previewSurface.ContentSurface;
            using (var shot = new Bitmap(Math.Max(1, surface.Width), Math.Max(1, surface.Height)))
            {
                surface.DrawToBitmap(shot, new Rectangle(Point.Empty, shot.Size)); // first paint scales once
                var repaint = Stopwatch.StartNew();
                for (int i = 0; i < 5; i++) surface.DrawToBitmap(shot, new Rectangle(Point.Empty, shot.Size));
                double perRepaint = repaint.Elapsed.TotalMilliseconds / 5;
                Require(perRepaint < 60, $"Repainting a large still image takes {perRepaint:F0} ms (rescaled on every paint).");
                Console.WriteLine($"PASS: a 48 MP photo is kept at {kept.Width}x{kept.Height} and repaints from a cached scale ({perRepaint:F1} ms)");
            }

            // ── 3. Video: A/V sync, silent video, pause / seek / loop ─────────────────────────────
            var av = Media(Path.Combine(media, "av.mp4"));
            var sw = Stopwatch.StartNew();
            if (hasVideo && hasAudio)
            {
            preview.RequestPlay(av);
            Require(WaitFor(() => preview.IsCompleted, 12000), "Video with audio never completed.");
            var completedVideoController = (EveryStage.Terminal.ContentEngine.VideoContentController)typeof(PlaybackEngine)
                .GetField("_videoController", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(preview)!;
            int completedVideoGeneration = completedVideoController.PlaybackGeneration;
            settings.NotifyDefaultAudioOutputChanged("simulated-after-video-completion");
            Require(preview.IsCompleted && completedVideoController.PlaybackGeneration == completedVideoGeneration,
                "A default-device change restarted completed video.");
            double wall = sw.Elapsed.TotalSeconds;
            var (presented, dropped) = preview.VideoFrameStats;
            Require(preview.CurrentVideoHasAudio, "Video's audio track was not used.");
            Require(presented >= 75 && dropped <= 8, $"A/V pacing poor: presented {presented}, dropped {dropped} of 90.");
            Require(wall is > 2.6 and < 5.0, $"3 s video with audio took {wall:F2} s (clock not driving playback).");
            Console.WriteLine($"PASS: MP4 with audio stays in sync (presented {presented}/90, dropped {dropped}, {wall:F2}s for 3.0s)");
            Require(Directory.GetFiles(Path.Combine(logs, "playback")).Any(f => File.ReadAllText(f).Contains("video_frames")),
                "Completed video did not write its presented/dropped counters to the playback log.");
            TestTransport(preview, av, "video");
            var beforeResize = preview.VideoFrameStats.Presented;
            previewVideo!.Resize(320, 240);
            Require(WaitFor(() => preview.VideoFrameStats.Presented > beforeResize, 5000), "Video stopped presenting after swap-chain resize.");
            previewVideo.Resize(Math.Max(1, previewSurface.VideoHost.Width), Math.Max(1, previewSurface.VideoHost.Height));
            }
            else Console.WriteLine("SKIP: A/V sync and video transport (needs GPU video processing and an audio device)");

            if (hasVideo)
            {
            var silent = Media(Path.Combine(media, "silent.mp4"));
            silent.OnCompletion = CompletionAction.BlackScreen;
            sw.Restart();
            preview.RequestPlay(silent);
            Require(WaitFor(() => preview.IsCompleted, 12000), "Video without audio never completed.");
            Require(!preview.CurrentVideoHasAudio && preview.VideoFrameStats.Presented >= 75, "Silent MP4 did not play all frames.");
            Require(previewSurface.Controls.GetChildIndex(previewSurface.ContentSurface) == 0
                    && previewSurface.Controls.GetChildIndex(previewSurface.VideoHost) > 0
                    && previewSurface.ContentSurface.CurrentFrame == null,
                $"Video did not switch to the cleared image surface at the configured black-screen end action (image z={previewSurface.Controls.GetChildIndex(previewSurface.ContentSurface)}, video z={previewSurface.Controls.GetChildIndex(previewSurface.VideoHost)}, frameNull={previewSurface.ContentSurface.CurrentFrame == null}, action={silent.OnCompletion}, loop={preview.LoopCurrent}).");
            using (var black = new Bitmap(Math.Max(1, previewSurface.ContentSurface.Width), Math.Max(1, previewSurface.ContentSurface.Height)))
            {
                previewSurface.ContentSurface.DrawToBitmap(black, previewSurface.ContentSurface.ClientRectangle);
                var pixel = black.GetPixel(black.Width / 2, black.Height / 2);
                Require(pixel.R < 8 && pixel.G < 8 && pixel.B < 8, $"Black-screen completion drew {pixel} at center.");
            }
            Require(sw.Elapsed.TotalSeconds is > 2.6 and < 5.0, $"Silent 3 s video took {sw.Elapsed.TotalSeconds:F2} s.");
            Console.WriteLine("PASS: silent MP4 plays to completion, then clears the video layer to black");
            }
            else Console.WriteLine("SKIP: silent video playback (needs GPU video processing)");

            if (hasAudio)
            {
            TestTransport(preview, Media(Path.Combine(media, "tone.mp3")), "audio");

            // Audio completion must mean "finished playing", not "finished decoding" (decode runs ~1 s ahead;
            // reporting at end-of-decode cut the last second of every track in sequential playback).
            sw.Restart();
            preview.RequestPlay(Media(Path.Combine(media, "tone.wav")));
            Require(WaitFor(() => preview.IsCompleted, 10000), "3 s WAV never completed.");
            Require(sw.Elapsed.TotalSeconds >= 2.8, $"Audio reported completion after {sw.Elapsed.TotalSeconds:F2} s of a 3.0 s file (tail cut off).");
            var completedController = (EveryStage.Terminal.ContentEngine.AudioContentController)typeof(PlaybackEngine)
                .GetField("_audioController", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(preview)!;
            int completedGeneration = completedController.PlaybackGeneration;
            settings.NotifyDefaultAudioOutputChanged("simulated-after-completion");
            Require(preview.IsCompleted && completedController.PlaybackGeneration == completedGeneration,
                "A default-device change restarted completed audio.");
            Console.WriteLine($"PASS: audio completes only after the tail has played ({sw.Elapsed.TotalSeconds:F2}s for 3.0s)");
            }
            else Console.WriteLine("SKIP: audio transport and completion timing (needs an audio output device)");

            // ── 4. Broken / missing file: internal error details, no external app, next file plays ─
            preview.RequestPlay(Media(Path.Combine(media, "broken.mp4")));
            Require(WaitFor(() => preview.State == PlaybackChannelState.Failed, 8000), "Corrupt MP4 did not fail.");
            var error = preview.LastError!;
            Require(error.Extension == "MP4" && error.Stage.Length > 0 && error.Suggestion.Length > 0 && error.FileName == "broken.mp4",
                "Error card data incomplete for a corrupt file.");
            preview.RequestPlay(Media(Path.Combine(media, "does-not-exist.mp4")));
            Require(WaitFor(() => preview.State == PlaybackChannelState.Failed, 8000) && preview.LastError!.Message.Contains("不存在"),
                "Missing file did not produce a 'not found' error.");
            preview.RequestPlay(Media(Path.Combine(media, "photo.jpg")));
            Require(WaitFor(() => preview.State == PlaybackChannelState.Playing, 5000), "Playback did not recover after a failed file.");
            Require(externalOpens == 0, "A playback path launched an external application.");
            Console.WriteLine("PASS: corrupt/missing files show internal error details and the next file still plays; no external app launched");

            // ── 5. Program channel: cast switch, Take, independent stop, device-cast exclusivity ───
            var machine = new OutputStateMachine();
            using var overlay = new OverlayWindow(new MonitorInfo("SELFTEST", new Rectangle(0, 0, 320, 240), false));
            _ = overlay.Handle; // never shown
            using var programVideo = SimulateNoVideo ? null : TryCreateVideoSurface(overlay.VideoHost.Handle, 320, 240);
            // What goes on air: the A/V clip when the machine can play it, otherwise a still image (the
            // Program/Take/cast-switch/device-cast logic under test is the same for both).
            var onAir = hasVideo && hasAudio ? av : Media(Path.Combine(media, "photo.jpg"));
            using var program = new PlaybackEngine(PlaybackChannel.Program, overlay, programVideo, settings, scenarios, machine, logs)
            {
                AudioVolume = 0f,
                Muted = true,
            };
            int localStarting = 0;
            program.LocalPlaybackStarting += () => localStarting++;

            if (hasAudio)
            {
                var updated = settings.Current.Clone();
                var devices = EveryStage.Rendering.Audio.AudioOutputDevices.Enumerate();
                if (devices.Count > 0)
                {
                    updated.AudioOutputDeviceId = devices[0].Id;
                    settings.Save(updated);
                    int recovered = 0;
                    void OnRecovered(string _) => recovered++;
                    settings.AudioOutputFallback += OnRecovered;
                    var backgroundRecovery = Media(Path.Combine(media, "tone.mp3"));
                    backgroundRecovery.IsBackgroundAudio = true;
                    program.RequestPlay(backgroundRecovery);
                    var controller = (EveryStage.Terminal.ContentEngine.AudioContentController)typeof(PlaybackEngine)
                        .GetField("_backgroundAudioController", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(program)!;
                    Require(WaitFor(() => controller.CurrentPosition > TimeSpan.FromMilliseconds(300), 5000), "Background audio did not start.");
                    var beforeLoss = controller.CurrentPosition;
                    EveryStage.Rendering.Audio.AudioPlaybackClock.SimulateOutputLossForTests();
                    Require(WaitFor(() => recovered == 1 && controller.CurrentPosition > beforeLoss + TimeSpan.FromMilliseconds(200), 6000),
                        "Background audio did not recover and advance on the system default after output loss.");
                    program.Stop();
                    settings.AudioOutputFallback -= OnRecovered;
                }
                updated = settings.Current.Clone();
                updated.AudioOutputDeviceId = null;
                settings.Save(updated);
                var defaultBackground = Media(Path.Combine(media, "tone.mp3"));
                defaultBackground.IsBackgroundAudio = true;
                program.RequestPlay(defaultBackground);
                var backgroundController = (EveryStage.Terminal.ContentEngine.AudioContentController)typeof(PlaybackEngine)
                    .GetField("_backgroundAudioController", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(program)!;
                Require(WaitFor(() => backgroundController.CurrentPosition > TimeSpan.FromMilliseconds(250), 5000), "Default background audio did not start.");
                int backgroundGeneration = backgroundController.PlaybackGeneration;
                var backgroundPosition = backgroundController.CurrentPosition;
                settings.NotifyDefaultAudioOutputChanged("simulated-new-default");
                Require(backgroundController.PlaybackGeneration > backgroundGeneration
                    && WaitFor(() => backgroundController.CurrentPosition > backgroundPosition + TimeSpan.FromMilliseconds(150), 5000),
                    "Background audio did not move and continue after the default-device change.");
                var backgroundFileField = typeof(PlaybackEngine).GetField("_backgroundAudioFile", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
                try
                {
                    EveryStage.Rendering.Audio.AudioPlaybackClock.SimulateNoOutputDevice = true;
                    EveryStage.Rendering.Audio.AudioPlaybackClock.SimulateOutputLossForTests();
                    Require(WaitFor(() => backgroundFileField.GetValue(program) == null, 5000), "Background audio did not report a missing output.");
                }
                finally { EveryStage.Rendering.Audio.AudioPlaybackClock.SimulateNoOutputDevice = false; }
                settings.NotifyDefaultAudioOutputChanged("default-returned-for-background");
                Require(WaitFor(() => ReferenceEquals(backgroundFileField.GetValue(program), defaultBackground)
                    && backgroundController.CurrentPosition > TimeSpan.FromMilliseconds(250), 5000),
                    "Background audio did not resume when the default output returned.");
                try
                {
                    EveryStage.Rendering.Audio.AudioPlaybackClock.SimulateNoOutputDevice = true;
                    EveryStage.Rendering.Audio.AudioPlaybackClock.SimulateOutputLossForTests();
                    Require(WaitFor(() => backgroundFileField.GetValue(program) == null, 5000), "Background audio did not enter the waiting state.");
                }
                finally { EveryStage.Rendering.Audio.AudioPlaybackClock.SimulateNoOutputDevice = false; }
                program.Stop();
                settings.NotifyDefaultAudioOutputChanged("default-after-background-stop");
                Require(backgroundFileField.GetValue(program) == null, "Default-device return restarted stopped background audio.");
                try
                {
                    EveryStage.Rendering.Audio.AudioPlaybackClock.SimulateNoOutputDevice = true;
                    program.RequestPlay(defaultBackground);
                    Require(backgroundFileField.GetValue(program) == null, "Background audio unexpectedly opened without an output.");
                }
                finally { EveryStage.Rendering.Audio.AudioPlaybackClock.SimulateNoOutputDevice = false; }
                settings.NotifyDefaultAudioOutputChanged("default-after-background-open-failed");
                Require(WaitFor(() => ReferenceEquals(backgroundFileField.GetValue(program), defaultBackground)
                    && backgroundController.CurrentPosition > TimeSpan.FromMilliseconds(150), 5000),
                    "Background audio did not start when an output appeared after its initial open failed.");
                program.Stop();
                updated = settings.Current.Clone();
                updated.AudioOutputDeviceId = "EveryStage-missing-test-endpoint";
                settings.Save(updated);
                int fallbackCount = 0;
                void OnFallback(string _) => fallbackCount++;
                settings.AudioOutputFallback += OnFallback;
                var background = Media(Path.Combine(media, "tone.mp3"));
                background.IsBackgroundAudio = true;
                program.RequestPlay(background);
                Require(fallbackCount == 1, "Background audio did not use and report the configured-device fallback.");
                program.Stop();
                settings.AudioOutputFallback -= OnFallback;
                updated = settings.Current.Clone();
                updated.AudioOutputDeviceId = null;
                settings.Save(updated);
            }

            if (hasAudio)
            {
                machine.SetCastSwitch(true);
                program.RequestPlay(Media(Path.Combine(media, "tone.mp3")));
                Require(WaitFor(() => program.State == PlaybackChannelState.Playing && program.Position > TimeSpan.FromMilliseconds(200), 5000),
                    "Program audio did not start for the stop-during-device-loss test.");
                try
                {
                    EveryStage.Rendering.Audio.AudioPlaybackClock.SimulateNoOutputDevice = true;
                    EveryStage.Rendering.Audio.AudioPlaybackClock.SimulateOutputLossForTests();
                    Require(WaitFor(() => program.State == PlaybackChannelState.Failed, 5000), "Program audio did not enter the waiting state.");
                    machine.Disconnect();
                }
                finally { EveryStage.Rendering.Audio.AudioPlaybackClock.SimulateNoOutputDevice = false; }
                settings.NotifyDefaultAudioOutputChanged("default-after-program-disconnect");
                Require(program.State == PlaybackChannelState.Idle && program.CurrentFile == null && machine.State == OutputState.Idle,
                    "Default-device return restarted output after disconnect.");
            }

            preview.RequestPlay(onAir);
            Require(WaitFor(() => preview.State == PlaybackChannelState.Playing, 5000), "Preview content did not start.");

            machine.SetCastSwitch(false);
            bool declined = false;
            program.PlaybackDeclinedByCastSwitch += _ => declined = true;
            program.RequestPlay(onAir);
            Require(declined && program.State == PlaybackChannelState.Idle && machine.State == OutputState.Idle, "Cast switch off did not block Program.");
            Require(preview.State == PlaybackChannelState.Playing, "Cast switch off affected Preview.");
            Console.WriteLine("PASS: cast switch off blocks Program only; Preview keeps playing");

            machine.SetCastSwitch(true);
            Pump(700);
            var snapshot = preview.CaptureSnapshot()!.Value;
            Require(program.RequestPlay(snapshot), "Take was refused with the cast switch on.");
            Require(WaitFor(() => program.State == PlaybackChannelState.Playing, 5000), "Program did not start after Take.");
            Require(machine.State == OutputState.Active && machine.Source == ProgramSource.LocalMedia, "Take did not put local media on air.");
            Require(program.Position >= snapshot.Position - TimeSpan.FromMilliseconds(400), $"Take restarted instead of continuing ({program.Position} < {snapshot.Position}).");
            Console.WriteLine($"PASS: Take continues Preview content on Program at {snapshot.Position.TotalSeconds:F2}s");

            preview.Pause(); // pauses video; a still image without a stay timer simply stays up
            var heldAt = preview.Position;
            var heldState = preview.State;
            machine.SetCastSwitch(false); // switch off while live cuts local Program output
            Require(WaitFor(() => program.State == PlaybackChannelState.Idle, 3000) && machine.State == OutputState.Idle, "Switching off did not stop Program.");
            Require(ReferenceEquals(preview.CurrentFile, onAir) && preview.State == heldState
                    && Math.Abs((preview.Position - heldAt).TotalMilliseconds) < 150, "Stopping Program disturbed Preview's content or position.");
            Console.WriteLine("PASS: stopping Program (cast switch off) keeps Preview content and position");

            machine.SetCastSwitch(true);
            Require(program.RequestPlay(preview.CaptureSnapshot()!.Value), "Re-take failed.");
            Require(WaitFor(() => program.State == PlaybackChannelState.Playing, 5000), "Program did not restart on re-take.");
            program.StopForDeviceCast();          // what Program.cs does before accepting a device cast
            machine.AcceptDeviceCastRequest();
            Require(machine.Source == ProgramSource.DeviceCast && program.State == PlaybackChannelState.Idle, "Device cast did not replace local Program output.");
            Require(ReferenceEquals(preview.CurrentFile, onAir), "Device cast cleared the Preview.");
            machine.SetCastSwitch(false);
            Require(machine.State == OutputState.Active && machine.Source == ProgramSource.DeviceCast,
                "The raw state machine should not reject an admitted device cast; Program retracts it at the controller layer.");
            machine.SetCastSwitch(true);
            int before = localStarting;
            Require(program.RequestPlay(preview.CaptureSnapshot()!.Value), "Local Take over a device cast failed.");
            Require(localStarting == before + 1 && machine.Source == ProgramSource.LocalMedia, "Local Take did not preempt the device cast.");
            machine.Disconnect();
            Require(WaitFor(() => program.State == PlaybackChannelState.Idle, 3000), "Disconnect did not stop Program.");
            Console.WriteLine("PASS: device cast and local Program output are mutually exclusive; Preview is never cleared");

            TestDeviceCastControllerFlow(directory, media, settings, scenarios, hasVideo);
            TestCastReceiverAttachDetachSmoke(hasVideo, media);

            preview.Stop();

            // ── 6. External open only on explicit request ─────────────────────────────────────────
            Require(externalOpens == 0, "Some playback path invoked the system default application.");
            ExternalOpener.OpenWithDefaultApp(null, av.SourcePath);
            Require(externalOpens == 1, "Explicit '使用系统默认程序打开' was not routed through ExternalOpener.");
            Console.WriteLine("PASS: system default application is only used on explicit request");

            // ── 7. Audio output failures (audit A-24 / B-20 / B-21) ─────────────────────────────────
            Console.WriteLine("PHASE: audio output failures (including long media generation)");
            TestAudioOutputFailures(preview, media, logs, hasVideo, hasAudio);

            // ── 8. Decoding slower than real time (audit B-24) ──────────────────────────────────────
            TestSlowDecode(preview, media, logs, hasVideo);

            // ── 9. Audio timestamps vs the rendered-bytes clock (audit B-22) ───────────────────────
            TestAudioTimeline(preview, media, hasAudio);
        }
        finally
        {
            ExternalOpener.TestHook = null;
            EveryStage.Rendering.Audio.AudioPlaybackClock.SimulateNoOutputDevice = false;
            EveryStage.Terminal.ContentEngine.VideoContentController.SimulatedDecodeDelay = TimeSpan.Zero;
            EveryStage.Terminal.ContentEngine.AudioContentController.SimulatedStall = TimeSpan.Zero;
        }
    }

    private static void TestOperatorScreenPlacement()
    {
        Screen primary = Screen.PrimaryScreen ?? Screen.AllScreens.First();
        using var owner = new Form
        {
            ShowInTaskbar = false,
            StartPosition = FormStartPosition.Manual,
            Location = primary.WorkingArea.Location + new Size(24, 24),
            ClientSize = new Size(220, 120),
            Opacity = 0,
        };
        owner.Show();
        Pump(100);

        using var visibleOwnerDialog = new Form { ShowInTaskbar = false, ClientSize = new Size(180, 90) };
        OperatorScreen.PlaceOnOperatorScreen(visibleOwnerDialog, owner, null);
        Point expected = CenterOf(primary.WorkingArea, visibleOwnerDialog.Size);
        Require(visibleOwnerDialog.StartPosition == FormStartPosition.Manual
                && visibleOwnerDialog.Location == expected,
            $"Visible-owner confirmation dialog was not centered on the operator screen: {visibleOwnerDialog.Location} vs {expected}.");

        owner.Hide();
        using var hiddenOwnerDialog = new Form { ShowInTaskbar = false, ClientSize = new Size(180, 90) };
        OperatorScreen.PlaceOnOperatorScreen(
            hiddenOwnerDialog,
            owner,
            new MonitorInfo(primary.DeviceName, primary.Bounds, true));
        expected = CenterOf(primary.WorkingArea, hiddenOwnerDialog.Size);
        Require(hiddenOwnerDialog.StartPosition == FormStartPosition.Manual
                && hiddenOwnerDialog.Location == expected,
            $"Hidden-owner confirmation dialog was not centered on the fallback operator screen: {hiddenOwnerDialog.Location} vs {expected}.");

        Console.WriteLine("PASS: operator confirmation dialogs use the owner screen when visible and the primary fallback when hidden");
    }

    private static Point CenterOf(Rectangle area, Size size) => new(
        area.Left + Math.Max(0, (area.Width - size.Width) / 2),
        area.Top + Math.Max(0, (area.Height - size.Height) / 2));

    /// <summary>The clock counts rendered bytes, silence included. Gaps in a track must be filled and
    /// overlaps trimmed (so a video's sound stays on its picture), and silence rendered during a decode
    /// stall must not count as played content (so an audio file's position and fade-out stay right and
    /// nothing after the stall is skipped).</summary>
    private static void TestDeviceCastControllerFlow(string directory, string media, SettingsStore settings, ScenarioStore scenarios, bool hasVideo)
    {
        if (!hasVideo)
        {
            Console.WriteLine("SKIP: DeviceCastController preview/program/revert flow (needs GPU video processing)");
            return;
        }

        string dir = Path.Combine(directory, "device-controller");
        Directory.CreateDirectory(dir);
        var machine = new OutputStateMachine();
        var identity = DeviceIdentity.LoadOrCreate("device-controller", Path.Combine(dir, "identity.json"));
        using var overlay = new OverlayWindow(new MonitorInfo("DEVICE-SELFTEST", new Rectangle(0, 0, 320, 240), false));
        _ = overlay.Handle;
        using var programVideo = TryCreateVideoSurface(overlay.VideoHost.Handle, 320, 240);
        if (programVideo == null)
        {
            Console.WriteLine("SKIP: DeviceCastController preview/program/revert flow (VideoSurface unavailable)");
            return;
        }

        using var program = new PlaybackEngine(PlaybackChannel.Program, overlay, programVideo, settings, scenarios, machine, dir)
        {
            AudioVolume = 0f,
            Muted = true,
        };
        using var window = new MainWindow(machine, program, new FileLibraryStore(Path.Combine(dir, "library.json")),
            new PairedDeviceStore(Path.Combine(dir, "paired.json")), scenarios, new ScenarioRepository(Path.Combine(dir, "scenarios.json")),
            settings, identity, new DeviceConnectionLogger(dir), new MusicLibraryStore(Path.Combine(dir, "music.json")),
            new FileOperationLogger(dir))
        { Opacity = 0, ShowInTaskbar = false, StartPosition = FormStartPosition.Manual, Location = new Point(-32000, -32000), FirstRunGuideEnabled = false };
        window.Show();
        Pump(300);

        var transport = new FakeDeviceCastTransport();
        var logger = new DeviceConnectionLogger(dir);
        FakeDeviceCastStream? currentStream = null;
        var streams = new List<FakeDeviceCastStream>();
        var replacementDecisions = new Queue<bool>();
        int replacementPrompts = 0;
        string? lastReplacementNewDevice = null;
        string? lastReplacementCurrentDevice = null;
        bool lastReplacementCurrentOnProgram = false;
        bool failNextStart = false;
        DeviceCastController? controller = null;
        controller = new DeviceCastController(window, identity.DeviceId, transport, logger, machine,
            () => overlay, () => programVideo, () => program,
            (surface, width, height, videoPort, hasAudio, audioSampleRate, audioChannels, audioPort,
                audioIsAac, payloadType, audioPayloadType, mediaSessionId, videoKey, audioKey, allowedSender) =>
            {
                currentStream = new FakeDeviceCastStream { FailStart = failNextStart };
                failNextStart = false;
                streams.Add(currentStream);
                return currentStream;
            },
            (info, currentDeviceName, currentOnProgram, _) =>
            {
                replacementPrompts++;
                lastReplacementNewDevice = info.DeviceName;
                lastReplacementCurrentDevice = currentDeviceName;
                lastReplacementCurrentOnProgram = currentOnProgram;
                // DEV-06: the decision delegate is async now (the product answers on a non-modal
                // notice); the test answers synchronously, so the task is already complete and no
                // expectation below changes.
                return Task.FromResult(replacementDecisions.Dequeue());
            });
        // DEV-06: ConnectAsync runs to completion inline here — the injected decision above
        // answers synchronously, so the blocking wait never blocks. Production awaits it.
        void ConnectSync(DiscoveryService.CastStartInfo info) => controller!.ConnectAsync(info).GetAwaiter().GetResult();
        void DropDeviceForLocalTake() => controller?.DropFromProgram(discardRestorePoint: true);
        void DropDeviceForIdle(OutputState state)
        {
            if (state == OutputState.Idle) controller?.DropFromProgram(discardRestorePoint: true);
        }
        void RetractDeviceForCastSwitchOff(bool on)
        {
            if (!on) controller?.RetractForCastSwitchOff();
        }
        program.LocalPlaybackStarting += DropDeviceForLocalTake;
        machine.StateChanged += DropDeviceForIdle;
        machine.CastSwitchChanged += RetractDeviceForCastSwitchOff;
        try
        {
        machine.SetCastSwitch(false);
            var switchOffId = Guid.NewGuid();
            var switchOff = CastInfo(switchOffId, "开关关闭设备", (ready, error, pending) =>
            {
                Require(ready && !pending && error == null,
                    $"Switch-off device request should still enter preview: ready={ready}, pending={pending}, error={error}");
            });
            ConnectSync(switchOff);
            Require(controller.HasReceiver && currentStream != null && currentStream.AudioMuted,
                "Switch-off device request should create a muted preview receiver.");
            controller.StopForDevice(switchOffId);
            Require(!controller.HasReceiver, "Switch-off preview setup did not stop cleanly.");
            machine.SetCastSwitch(true);

            var photo = Media(Path.Combine(media, "photo.jpg"));
            program.RequestPlay(photo);
            Require(WaitFor(() => program.State == PlaybackChannelState.Playing, 5000), "Program restore fixture did not start.");
            Require(machine.Source == ProgramSource.LocalMedia, "Program fixture is not local media.");

            var first = CastInfo(Guid.NewGuid(), "会议室笔记本", (ready, error, pending) =>
            {
                Require(ready && !pending && error == null, $"First device was not accepted: ready={ready}, pending={pending}, error={error}");
            });
            ConnectSync(first);
            Require(controller.HasReceiver && currentStream != null && currentStream.StartCount == 1, "Device did not connect to the preview stream.");
            Require(currentStream!.AudioMuted, "Preview stream should start muted.");
            controller.OnDefaultAudioOutputChanged();
            Require(currentStream.DefaultAudioMigrationRequests == 1, "Default output changes did not reach the active cast stream.");
            Require(machine.Source == ProgramSource.LocalMedia && program.State == PlaybackChannelState.Playing,
                "Connecting a device changed Program before 投屏.");
            controller.SendStatus();
            Require(transport.LastStatus?.DeviceId == identity.DeviceId && transport.LastStatus.OnProgram == false,
                "Preview status should report the Terminal device id and OnProgram=false.");

            controller.TakeToProgram();
            controller.TakeToProgram(); // Double activation must keep the original restore point.
            Require(machine.Source == ProgramSource.DeviceCast && program.State == PlaybackChannelState.Idle,
                "投屏 did not move the device to Program and stop local playback.");
            Require(currentStream.AttachCount == 1 && !currentStream.AudioMuted, "投屏 did not attach/unmute the stream.");
            controller.SendStatus();
            Require(transport.LastStatus?.DeviceId == identity.DeviceId && transport.LastStatus.OnProgram == true,
                "Program status should report the Terminal device id and OnProgram=true.");

            controller.RevertProgram();
            Require(WaitFor(() => machine.Source == ProgramSource.LocalMedia && program.State == PlaybackChannelState.Playing, 5000),
                "回退 did not restore local Program content.");
            Require(currentStream.DetachCount == 1 && currentStream.AudioMuted && controller.HasReceiver,
                "回退 should detach/mute the stream but keep the device connected.");

            controller.TakeToProgram();
            machine.SetCastSwitch(false);
            Require(WaitFor(() => machine.Source == ProgramSource.LocalMedia && program.State == PlaybackChannelState.Playing, 5000)
                    && controller.HasReceiver && !controller.IsOnProgram && currentStream.DetachCount >= 2 && currentStream.AudioMuted,
                "Cast switch off should retract an active device cast to muted preview and restore the previous Program content.");
            machine.SetCastSwitch(true);

            controller.TakeToProgram();
            program.RequestPlay(photo);
            Require(WaitFor(() => machine.Source == ProgramSource.LocalMedia && program.State == PlaybackChannelState.Playing, 5000),
                "Local Take did not preempt the device cast.");
            Require(controller.HasReceiver && !controller.IsOnProgram && currentStream.DetachCount >= 2 && currentStream.AudioMuted,
                "Local Take should return the device to muted preview without disconnecting it.");
            controller.RevertProgram();
            Require(machine.Source == ProgramSource.LocalMedia && program.State == PlaybackChannelState.Playing,
                "A local takeover should discard the device restore point, so 回退 must not replace local Program output.");

            controller.TakeToProgram();
            int promptsBeforeSameDevice = replacementPrompts;
            var oldSameDeviceStream = currentStream!;
            var sameDeviceResponses = new List<(bool Ready, string? Error, bool Pending)>();
            var sameDeviceReconnect = CastInfo(first.DeviceId, "会议室笔记本", (ready, error, pending) =>
                sameDeviceResponses.Add((ready, error, pending)));
            ConnectSync(sameDeviceReconnect);
            Require(replacementPrompts == promptsBeforeSameDevice, "Same-device reconnect should not ask for second-device confirmation.");
            Require(sameDeviceResponses.Count == 1 && sameDeviceResponses[0].Ready && !sameDeviceResponses[0].Pending && sameDeviceResponses[0].Error == null,
                "Same-device reconnect did not complete immediately.");
            Require(oldSameDeviceStream.Disposed && currentStream != null && !ReferenceEquals(currentStream, oldSameDeviceStream)
                    && controller.IsOnProgram && machine.Source == ProgramSource.DeviceCast && !currentStream.AudioMuted
                    && currentStream.AttachCount == 1,
                "Same-device reconnect while on Program did not replace the stream directly on Program.");
            controller.RevertProgram();
            Require(WaitFor(() => machine.Source == ProgramSource.LocalMedia && program.State == PlaybackChannelState.Playing, 5000),
                "Same-device reconnect did not retain the original restore point.");

            var firstStream = currentStream;
            var rejectedResponses = new List<(bool Ready, string? Error, bool Pending)>();
            replacementDecisions.Enqueue(false);
            var rejected = CastInfo(Guid.NewGuid(), "拒绝的设备", (ready, error, pending) =>
                rejectedResponses.Add((ready, error, pending)));
            ConnectSync(rejected);
            Require(replacementPrompts == 1 && lastReplacementNewDevice == "拒绝的设备"
                    && lastReplacementCurrentDevice == "会议室笔记本" && !lastReplacementCurrentOnProgram,
                "Second-device rejection did not show the expected preview-state confirmation.");
            Require(rejectedResponses.Count == 2
                    && !rejectedResponses[0].Ready && rejectedResponses[0].Pending && rejectedResponses[0].Error == null
                    && !rejectedResponses[1].Ready && !rejectedResponses[1].Pending && rejectedResponses[1].Error != null,
                "Second-device rejection did not send Pending then final rejection.");
            Require(controller.DeviceId == first.DeviceId && ReferenceEquals(currentStream, firstStream)
                    && firstStream != null && !firstStream.Disposed && controller.HasReceiver,
                "Rejecting a second device disturbed the current preview session.");

            controller.TakeToProgram();
            int promptsBeforeAccept = replacementPrompts;
            var firstStreamBeforeAccept = currentStream!;
            var acceptedResponses = new List<(bool Ready, string? Error, bool Pending)>();
            replacementDecisions.Enqueue(true);
            var accepted = CastInfo(Guid.NewGuid(), "访客电脑", (ready, error, pending) =>
                acceptedResponses.Add((ready, error, pending)));
            ConnectSync(accepted);
            Require(replacementPrompts == promptsBeforeAccept + 1 && lastReplacementNewDevice == "访客电脑"
                    && lastReplacementCurrentDevice == "会议室笔记本" && lastReplacementCurrentOnProgram,
                "Second-device acceptance did not show the expected on-Program confirmation.");
            Require(acceptedResponses.Count == 2
                    && !acceptedResponses[0].Ready && acceptedResponses[0].Pending && acceptedResponses[0].Error == null
                    && acceptedResponses[1].Ready && !acceptedResponses[1].Pending && acceptedResponses[1].Error == null,
                "Second-device acceptance did not send Pending then final ready.");
            Require(firstStreamBeforeAccept.Disposed && controller.DeviceId == accepted.DeviceId
                    && currentStream != null && !ReferenceEquals(currentStream, firstStreamBeforeAccept)
                    && currentStream.AudioMuted && !controller.IsOnProgram,
                "Accepting a second device did not dispose the old stream and leave the new one muted in preview.");
            Require(WaitFor(() => machine.Source == ProgramSource.LocalMedia && program.State == PlaybackChannelState.Playing, 5000),
                $"Accepting a second device while the first was on Program did not restore local Program output (source={machine.Source}, state={program.State}).");

            controller.TakeToProgram();
            controller.StopForDevice(accepted.DeviceId);
            Require(WaitFor(() => machine.Source == ProgramSource.LocalMedia && program.State == PlaybackChannelState.Playing, 5000),
                "Device disconnect while on Program did not restore local Program content.");
            Require(!controller.HasReceiver, "Device disconnect did not release the receiver.");
            bool loggedFrames = false;
            foreach (var line in Directory.GetFiles(Path.Combine(dir, "device-connection"), "*.log").SelectMany(File.ReadLines))
            {
                using var entry = System.Text.Json.JsonDocument.Parse(line);
                var root = entry.RootElement;
                if (root.GetProperty("event").GetString() != "cast_video_frames"
                    || root.GetProperty("deviceId").GetString() != accepted.DeviceId.ToString()) continue;
                loggedFrames = root.GetProperty("Decoded").GetInt64() == 42
                    && root.GetProperty("ProgramSubmitted").GetInt64() == 21
                    && root.GetProperty("PreviewSkipped").GetInt64() == 3
                    && root.GetProperty("QueueOverflow").GetInt64() == 4
                    && root.GetProperty("AudioLateDropped").GetInt64() == 5;
            }
            Require(loggedFrames, "Disconnect did not record the stream's final frame statistics.");

            var timeoutDevice = CastInfo(Guid.NewGuid(), "超时电脑", (ready, error, pending) =>
            {
                Require(ready && !pending && error == null, $"Timeout device was not accepted: ready={ready}, pending={pending}, error={error}");
            });
            ConnectSync(timeoutDevice);
            controller.TakeToProgram();
            currentStream!.LastPacketReceivedAt = DateTime.UtcNow - TimeSpan.FromSeconds(30);
            controller.CheckLiveness();
            Require(WaitFor(() => machine.Source == ProgramSource.LocalMedia && program.State == PlaybackChannelState.Playing, 5000),
                "Liveness timeout while on Program did not restore local Program content.");
            Require(!controller.HasReceiver && currentStream.Disposed, "Liveness timeout did not release the receiver.");

            var failedDevice = CastInfo(Guid.NewGuid(), "解码失败电脑", (ready, error, pending) =>
            {
                Require(ready && !pending && error == null, $"Failed device was not accepted: ready={ready}, pending={pending}, error={error}");
            });
            ConnectSync(failedDevice);
            controller.TakeToProgram();
            currentStream!.PresentLoopFailed = true;
            controller.CheckDecodeHealth();
            Require(WaitFor(() => machine.Source == ProgramSource.LocalMedia && program.State == PlaybackChannelState.Playing, 5000),
                "Decode/present failure while on Program did not restore local Program content.");
            Require(!controller.HasReceiver && currentStream.Disposed, "Decode/present failure did not release the receiver.");

            ConnectSync(timeoutDevice);
            controller.TakeToProgram();
            failNextStart = true;
            var failedReplies = new List<bool>();
            ConnectSync(CastInfo(timeoutDevice.DeviceId, "重连失败", (ready, error, pending) =>
                failedReplies.Add(!pending && !ready && !string.IsNullOrEmpty(error))));
            Require(failedReplies.SequenceEqual(new[] { true }) && !controller.HasReceiver && currentStream!.Disposed,
                "Failed reconnect did not release the partial receiver and reject once.");
            Require(WaitFor(() => machine.Source == ProgramSource.LocalMedia && program.State == PlaybackChannelState.Playing, 5000),
                "Failed reconnect did not restore the local file.");

            program.Stop();
            machine.Disconnect();
            var second = CastInfo(Guid.NewGuid(), "访客电脑", (ready, error, pending) =>
            {
                Require(ready && !pending && error == null, $"Second device was not accepted: ready={ready}, pending={pending}, error={error}");
            });
            ConnectSync(second);
            Require(currentStream != null && currentStream.AudioMuted, "Second preview stream should start muted.");
            controller.TakeToProgram();
            Require(machine.Source == ProgramSource.DeviceCast, "Idle restore case did not put device on Program.");
            controller.RevertProgram();
            Require(machine.State == OutputState.Idle && !controller.IsOnProgram && controller.HasReceiver,
                "回退 from an originally idle Program should return Program to Idle and keep preview connected.");
            Console.WriteLine("PASS: DeviceCastController keeps device preview local until 投屏, restores Program on 回退/disconnect/timeout/decode failure, same-device reconnect stays on Program, local Take keeps device connected in preview, and idle restore stays idle");
        }
        finally
        {
            program.LocalPlaybackStarting -= DropDeviceForLocalTake;
            machine.StateChanged -= DropDeviceForIdle;
            machine.CastSwitchChanged -= RetractDeviceForCastSwitchOff;
            controller.Dispose();
            window.Close();
        }
    }

    private static DiscoveryService.CastStartInfo CastInfo(Guid deviceId, string name, Action<bool, string?, bool> complete) =>
        new(deviceId, name, 1280, 720, 96,
            true, 48000, 2, 97, false,
            new IPEndPoint(IPAddress.Loopback, DiscoveryProtocol.Port), Guid.NewGuid(),
            new byte[32], new byte[32], complete);

    private static void TestCastAudioRecovery(VideoSurface surface, string selectedDevice)
    {
        int notices = 0;
        using var receiver = new CastReceiver(surface, 320, 240, 0, hasAudio: true, audioSampleRate: 48000,
            audioChannels: 2, audioListenPort: 0, mediaSessionId: Guid.NewGuid(), videoKey: new byte[32],
            audioKey: new byte[32], expectedAddress: IPAddress.Loopback,
            audioOutputFactory: (rate, channels) => new EveryStage.Rendering.Audio.AudioPlaybackClock(rate, channels, selectedDevice),
            audioRecovered: _ => notices++);
        Require(receiver.HasAudio, $"Cast audio setup failed: {receiver.AudioError}");
        receiver.AudioMuted = true;
        var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var stateField = typeof(CastReceiver).GetField("_audioState", flags)!;
        var receive = typeof(CastReceiver).GetMethod("OnAudioPayloadReceived", flags)!;
        var oldState = stateField.GetValue(receiver)!;
        var clock = (EveryStage.Rendering.Audio.AudioPlaybackClock)oldState.GetType().GetProperty("Clock")!.GetValue(oldState)!;
        clock.Start();
        var pcm = new byte[3840];
        receive.Invoke(receiver, new object[] { pcm, 0u });
        receiver.RequestDefaultAudioMigration();
        receive.Invoke(receiver, new object[] { pcm, 1920u });
        Require(ReferenceEquals(oldState, stateField.GetValue(receiver)), "Pinned cast audio moved when the system default changed.");
        EveryStage.Rendering.Audio.AudioPlaybackClock.SimulateOutputLossForTests();
        receive.Invoke(receiver, new object[] { pcm, 480000u }); // detects the failed output
        receive.Invoke(receiver, new object[] { pcm, 481920u }); // next packet triggers recovery
        var newState = stateField.GetValue(receiver)!;
        var newClock = (EveryStage.Rendering.Audio.AudioPlaybackClock)newState.GetType().GetProperty("Clock")!.GetValue(newState)!;
        var offset = (EveryStage.Transport.AvSyncOffsetEstimator)newState.GetType().GetProperty("Offset")!.GetValue(newState)!;
        Require(!ReferenceEquals(oldState, newState) && !receiver.AudioOutputLost && notices == 1
            && newClock.SelectedDeviceId == null && receiver.AudioMuted && offset.TryGetOffset(out var ticks)
            && ticks > TimeSpan.FromSeconds(9).Ticks,
            "Cast audio did not restore the default device and reseed its RTP sync mapping.");
        typeof(CastReceiver).GetMethod("OnAudioClockFaulted", flags)!.Invoke(receiver, new[] { oldState, "late callback" });
        Require(!receiver.AudioOutputLost && notices == 1, "A stale clock callback disrupted recovered cast audio.");
        receiver.RequestDefaultAudioMigration();
        receive.Invoke(receiver, new object[] { pcm, 483840u });
        var movedState = stateField.GetValue(receiver)!;
        var movedOffset = (EveryStage.Transport.AvSyncOffsetEstimator)movedState.GetType().GetProperty("Offset")!.GetValue(movedState)!;
        Require(!ReferenceEquals(newState, movedState) && receiver.AudioMuted && !receiver.AudioOutputLost
            && notices == 1 && movedOffset.TryGetOffset(out var movedTicks) && movedTicks > TimeSpan.FromSeconds(9).Ticks,
            "Cast did not move default output or reseed its sync while preserving mute.");
        try
        {
            EveryStage.Rendering.Audio.AudioPlaybackClock.SimulateNoOutputDevice = true;
            receiver.RequestDefaultAudioMigration();
            receive.Invoke(receiver, new object[] { pcm, 485760u });
        }
        finally { EveryStage.Rendering.Audio.AudioPlaybackClock.SimulateNoOutputDevice = false; }
        Require(ReferenceEquals(movedState, stateField.GetValue(receiver)) && !receiver.AudioOutputLost,
            "An unavailable new default disrupted the existing cast audio output.");
        typeof(CastReceiver).GetMethod("ReleaseRetiredAudioStates", flags)!.Invoke(receiver, null);
        var retired = (System.Collections.ICollection)typeof(CastReceiver).GetField("_retiredAudioStates", flags)!.GetValue(receiver)!;
        Require(retired.Count == 0, "Retired cast audio outputs were not reclaimed.");
        int failedNotices = 0;
        using (var failed = new CastReceiver(surface, 320, 240, 0, hasAudio: true, audioSampleRate: 48000,
            audioChannels: 2, audioListenPort: 0, mediaSessionId: Guid.NewGuid(), videoKey: new byte[32],
            audioKey: new byte[32], expectedAddress: IPAddress.Loopback,
            audioOutputFactory: (rate, channels) => new EveryStage.Rendering.Audio.AudioPlaybackClock(rate, channels, selectedDevice),
            audioRecovered: _ => failedNotices++))
        {
            var failedState = stateField.GetValue(failed)!;
            var failedClock = (EveryStage.Rendering.Audio.AudioPlaybackClock)failedState.GetType().GetProperty("Clock")!.GetValue(failedState)!;
            failedClock.Start();
            try
            {
                EveryStage.Rendering.Audio.AudioPlaybackClock.SimulateNoOutputDevice = true;
                EveryStage.Rendering.Audio.AudioPlaybackClock.SimulateOutputLossForTests();
                receive.Invoke(failed, new object[] { pcm, 0u });
                receive.Invoke(failed, new object[] { pcm, 1920u });
            }
            finally { EveryStage.Rendering.Audio.AudioPlaybackClock.SimulateNoOutputDevice = false; }
            receive.Invoke(failed, new object[] { pcm, 3840u });
            Require(failed.AudioOutputLost && failedNotices == 0 && ReferenceEquals(stateField.GetValue(failed), failedState),
                "Failed cast recovery retried or announced success after the default output was unavailable.");
            failed.RequestDefaultAudioMigration();
            receive.Invoke(failed, new object[] { pcm, 5760u });
            Require(!failed.AudioOutputLost && failedNotices == 1 && !ReferenceEquals(stateField.GetValue(failed), failedState),
                "Cast audio did not recover after the default output returned.");
        }

        CastReceiver? noInitialOutput = null;
        int initialNotices = 0;
        try
        {
            EveryStage.Rendering.Audio.AudioPlaybackClock.SimulateNoOutputDevice = true;
            noInitialOutput = new CastReceiver(surface, 320, 240, 0, hasAudio: true, audioSampleRate: 48000,
                audioChannels: 2, audioListenPort: 0, mediaSessionId: Guid.NewGuid(), videoKey: new byte[32],
                audioKey: new byte[32], expectedAddress: IPAddress.Loopback, audioRecovered: _ => initialNotices++);
            Require(!noInitialOutput.HasAudio && noInitialOutput.AudioOutputLost && noInitialOutput.AudioError != null,
                "Cast did not report its missing initial audio output.");
        }
        finally { EveryStage.Rendering.Audio.AudioPlaybackClock.SimulateNoOutputDevice = false; }
        using (noInitialOutput)
        {
            noInitialOutput!.AudioMuted = true;
            noInitialOutput.RequestDefaultAudioMigration();
            receive.Invoke(noInitialOutput, new object[] { pcm, 1920u });
            Require(noInitialOutput.HasAudio && !noInitialOutput.AudioOutputLost && initialNotices == 1,
                "Cast did not recover when its first output device appeared.");
        }
        using (var invalidFormat = new CastReceiver(surface, 320, 240, 0, hasAudio: true, audioSampleRate: 0,
            audioChannels: 2, audioListenPort: 0, mediaSessionId: Guid.NewGuid(), videoKey: new byte[32],
            audioKey: new byte[32], expectedAddress: IPAddress.Loopback))
        {
            Require(!invalidFormat.HasAudio && invalidFormat.AudioError != null,
                "Cast accepted an invalid audio format as a recoverable output failure.");
        }

        var closing = new CastReceiver(surface, 320, 240, 0, hasAudio: true, audioSampleRate: 48000,
            audioChannels: 2, audioListenPort: 0, mediaSessionId: Guid.NewGuid(), videoKey: new byte[32],
            audioKey: new byte[32], expectedAddress: IPAddress.Loopback,
            audioOutputFactory: (rate, channels) => new EveryStage.Rendering.Audio.AudioPlaybackClock(rate, channels, selectedDevice));
        using var started = new ManualResetEventSlim();
        var packets = Task.Run(() =>
        {
            started.Set();
            for (uint i = 0; i < 2000; i++) receive.Invoke(closing, new object[] { pcm, i * 960 });
        });
        Require(started.Wait(TimeSpan.FromSeconds(2)), "Concurrent cast packet test did not start.");
        closing.Dispose();
        Require(packets.Wait(TimeSpan.FromSeconds(5)), "Cast packet handling did not finish after disposal.");
        Console.WriteLine("PASS: cast audio recovers once on default, preserves mute and reseeds sync; stale faults are ignored");
    }

    private static void TestCastReceiverAttachDetachSmoke(bool hasVideo, string media)
    {
        if (!hasVideo)
        {
            Console.WriteLine("SKIP: CastReceiver shared-GPU Attach/Detach smoke (needs GPU video processing)");
            return;
        }

        using var form = new Form { ShowInTaskbar = false, StartPosition = FormStartPosition.Manual, Location = new Point(-32000, -32000), ClientSize = new Size(640, 240) };
        var previewHost = new Panel { Bounds = new Rectangle(0, 0, 320, 240) };
        var programHost = new Panel { Bounds = new Rectangle(320, 0, 320, 240) };
        form.Controls.Add(previewHost);
        form.Controls.Add(programHost);
        form.Show();
        Pump(100);

        using var previewSurface = TryCreateVideoSurface(previewHost.Handle, 320, 240);
        if (previewSurface == null)
        {
            Console.WriteLine("SKIP: CastReceiver shared-GPU Attach/Detach smoke (VideoSurface unavailable)");
            return;
        }
        using var programSurface = new VideoSurface(previewSurface.Gpu, programHost.Handle, 320, 240);
        CastReceiver? receiver = null;
        try
        {
            receiver = new CastReceiver(previewSurface, 1280, 720, listenPort: 0,
                hasAudio: false, payloadType: 96, mediaSessionId: Guid.NewGuid(),
                videoKey: new byte[32], audioKey: new byte[32], expectedAddress: IPAddress.Loopback);

            var sw = Stopwatch.StartNew();
            receiver.AttachProgram(programSurface);
            receiver.DetachProgram();
            sw.Stop();
            Require(sw.ElapsedMilliseconds < 500, $"Attach/Detach without frames took {sw.ElapsedMilliseconds} ms.");
            using var source = new EveryStage.Rendering.Decode.VideoDecodeSource(Path.Combine(media, "silent.mp4"), previewSurface.Gpu);
            var decoded = source.ReadNextVideoFrame();
            Require(decoded != null, "Could not decode a frame for the two-surface presentation check.");
            var frame = decoded!.Value;
            Require(frame.Sample != null, "Decoded frame did not retain its Media Foundation sample.");
            receiver.AttachProgram(programSurface);
            // The callback takes ownership and releases both texture and sample after presentation.
            typeof(CastReceiver).GetMethod("OnFrameDecoded", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .Invoke(receiver, new object[] { frame.Texture, frame.ArraySlice, frame.Width, frame.Height, frame.TimestampTicks, frame.Sample! });
            var stats = receiver.FrameStatistics;
            Require(stats.Decoded == 1 && stats.ProgramSubmitted == 1 && stats.ProgramSkipped == 0
                    && stats.PreviewSubmitted + stats.PreviewSkipped == 1,
                $"Cast frame counters did not reflect two-surface presentation: {stats}");
            Console.WriteLine("PASS: CastReceiver counts a decoded frame, Program submission and Preview outcome across shared-GPU surfaces");
        }
        finally
        {
            receiver?.Dispose();
        }
    }

    private static void TestAudioTimeline(PlaybackEngine preview, string media, bool hasAudio)
    {
        static long Ticks(double ms) => (long)(ms * TimeSpan.TicksPerMillisecond);
        var chunk = new byte[480 * 4]; // 10 ms, 48 kHz stereo
        var gap = EveryStage.Terminal.ContentEngine.PcmTrim.AlignTo(chunk, Ticks(1100), Ticks(1000), 48000, 2);
        var overlap = EveryStage.Terminal.ContentEngine.PcmTrim.AlignTo(chunk, Ticks(995), Ticks(1000), 48000, 2);
        var late = EveryStage.Terminal.ContentEngine.PcmTrim.AlignTo(chunk, Ticks(900), Ticks(1000), 48000, 2);
        var jitter = EveryStage.Terminal.ContentEngine.PcmTrim.AlignTo(chunk, Ticks(1010), Ticks(1000), 48000, 2);
        Require(gap != null && gap.Length == (4800 + 480) * 4, $"A 100 ms gap was not filled with 100 ms of silence ({gap?.Length / 4} frames).");
        Require(ReferenceEquals(overlap, chunk) && ReferenceEquals(jitter, chunk), "Timestamp jitter within tolerance was altered.");
        Require(late == null, "Audio entirely due before the play head was not dropped.");
        Console.WriteLine("PASS: audio chunks are lined up with their play time (gaps filled, late/overlapping audio trimmed, jitter left alone)");

        if (!hasAudio)
        {
            Console.WriteLine("SKIP: decode-stall position accounting (needs an audio output device)");
            return;
        }
        string tone = Path.Combine(media, "long-tone.wav");
        if (!File.Exists(tone)) MediaFixtures.WriteWav(tone, seconds: 8);
        try
        {
            EveryStage.Terminal.ContentEngine.AudioContentController.SimulatedStall = TimeSpan.FromMilliseconds(2500);
            var sw = Stopwatch.StartNew();
            preview.RequestPlay(Media(tone));
            Pump(5000);
            double wall = sw.Elapsed.TotalSeconds, position = preview.Position.TotalSeconds;
            // ~1 s was buffered when decoding stalled for 2.5 s, so ~1.5 s of padding was rendered.
            Require(position < wall - 1.0 && position > wall - 2.2,
                $"Position counts silence rendered during the stall: {position:F2} s of content at {wall:F2} s wall time.");
            double lastPosition = 0;
            Require(WaitFor(() => { if (!preview.IsCompleted) lastPosition = preview.Position.TotalSeconds; return preview.IsCompleted; }, 9000),
                "Tone never completed after the stall.");
            Require(sw.Elapsed.TotalSeconds > 9.0, $"8 s tone with a stall completed after {sw.Elapsed.TotalSeconds:F2} s: content was skipped.");
            Require(lastPosition > 7.5, $"Position before completion was {lastPosition:F2} s of 8: content was discarded.");
            Console.WriteLine($"PASS: a decode stall does not count as played content ({position:F2} s at {wall:F2} s wall) and nothing after it is skipped");
        }
        finally
        {
            EveryStage.Terminal.ContentEngine.AudioContentController.SimulatedStall = TimeSpan.Zero;
        }
    }

    /// <summary>A machine too slow for the file used to drop every late frame — and every frame is late
    /// once decoding is slower than real time — freezing the picture until the end. The picture must keep
    /// updating (at least every 250 ms), with the reason shown and logged.</summary>
    private static void TestSlowDecode(PlaybackEngine preview, string media, string logs, bool hasVideo)
    {
        if (!hasVideo)
        {
            Console.WriteLine("SKIP: slow-decode handling (needs GPU video processing)");
            return;
        }
        string clip = Path.Combine(media, "long-silent.mp4");
        if (!File.Exists(clip)) MediaFixtures.WriteVideo(clip, TranscodeContainerTypeGuids.Mpeg4, VideoFormatGuids.H264, false, seconds: 8);
        try
        {
            EveryStage.Terminal.ContentEngine.VideoContentController.SimulatedDecodeDelay = TimeSpan.FromMilliseconds(60); // ~16 fps for a 30 fps clip
            preview.RequestPlay(Media(clip));
            Require(WaitFor(() => preview.VideoFrameStats.Presented >= 3, 5000), "Slow-decoded clip did not start.");
            Pump(1000); // well behind real time by now
            long before = preview.VideoFrameStats.Presented;
            Pump(2000);
            long presented = preview.VideoFrameStats.Presented - before;
            // The picture is refreshed on the first frame decoded after a 250 ms gap: ~3/s at this decode speed.
            Require(presented >= 5, $"Picture froze while decoding was too slow: {presented} frames presented in 2 s.");
            Require(preview.VideoFrameStats.Dropped > 0, "No frames were dropped although decoding ran at half speed.");
            Require(WaitFor(() => (preview.CurrentContentNote ?? "").Contains("解码跟不上"), 3000), $"No 'decoding too slow' note: {preview.CurrentContentNote}");
            Require(Directory.GetFiles(Path.Combine(logs, "playback")).Any(f => File.ReadAllText(f).Contains("video_decode_too_slow")),
                "Slow decoding was not logged.");
            preview.Stop();
            Console.WriteLine($"PASS: decoding slower than real time keeps the picture moving ({presented} frames in 2 s), noted and logged");
        }
        finally
        {
            EveryStage.Terminal.ContentEngine.VideoContentController.SimulatedDecodeDelay = TimeSpan.Zero;
        }
    }

    /// <summary>The sound output going away must never freeze or kill a picture, and must never escape to
    /// the UI: a video continues silently (with a reason and a log line), standalone audio fails with an
    /// error card, and multichannel sources are folded to stereo instead of refusing to play.</summary>
    private static void TestAudioOutputFailures(PlaybackEngine preview, string media, string logs, bool hasVideo, bool hasAudio)
    {
        if (!hasAudio)
        {
            Console.WriteLine("SKIP: audio output failure handling (needs an audio output device)");
            return;
        }
        string longClip = Path.Combine(media, "long-av.mp4");
        string longTone = Path.Combine(media, "long-tone.wav");
        string surround = Path.Combine(media, "surround-5.1.wav");
        if (!File.Exists(longClip) && hasVideo)
            MediaFixtures.WriteVideo(longClip, TranscodeContainerTypeGuids.Mpeg4, VideoFormatGuids.H264, true, AudioFormatGuids.Aac, seconds: 8);
        if (!File.Exists(longTone)) MediaFixtures.WriteWav(longTone, seconds: 8);
        if (!File.Exists(surround)) MediaFixtures.WriteWav(surround, seconds: 3, channels: 6);

        // B-20: a 5.1 source used to throw "Value does not fall within the expected range" on a stereo output.
        preview.RequestPlay(Media(surround));
        Require(WaitFor(() => preview.Position > TimeSpan.FromMilliseconds(400), 5000) && preview.State != PlaybackChannelState.Failed,
            $"6-channel WAV did not play: {preview.LastError?.Message}");
        preview.Stop();
        Console.WriteLine("PASS: a 6-channel (5.1) source is folded to stereo and plays");

        if (hasVideo)
        {
            // A-24: output lost mid-video → silent continuation from the same position, not a frozen frame.
            preview.RequestPlay(Media(longClip));
            Require(WaitFor(() => preview.VideoFrameStats.Presented >= 15 && preview.CurrentVideoHasAudio, 6000), "Long clip did not start with sound.");
            EveryStage.Rendering.Audio.AudioPlaybackClock.SimulateOutputLossForTests();
            Pump(300);
            var before = (Frames: preview.VideoFrameStats.Presented, Position: preview.Position);
            Pump(1500);
            long framesGained = preview.VideoFrameStats.Presented - before.Frames;
            double secondsGained = (preview.Position - before.Position).TotalSeconds;
            Require(preview.State == PlaybackChannelState.Playing, $"Video stopped after losing the audio output: {preview.State} {preview.LastError?.Message}");
            Require(framesGained >= 25, $"Video froze after losing the audio output: {framesGained} frames in 1.5 s.");
            Require(secondsGained is > 1.0 and < 2.2, $"Position did not keep advancing in real time after the loss: +{secondsGained:F2} s in 1.5 s.");
            Require(!preview.CurrentVideoHasAudio && (preview.CurrentContentNote ?? "").Contains("声音输出已断开"),
                $"No 'audio lost' note after the loss: {preview.CurrentContentNote}");
            Require(WaitFor(() => preview.IsCompleted, 12000), "Video never completed after losing the audio output.");
            Require(Directory.GetFiles(Path.Combine(logs, "playback")).Any(f => File.ReadAllText(f).Contains("audio_output_lost")),
                "Losing the audio output was not logged.");
            Console.WriteLine($"PASS: losing the audio output mid-video continues silently ({framesGained} frames / +{secondsGained:F2} s in 1.5 s), noted and logged");

            // B-20 / B-21: no output device at all — the video plays silently; a seek never escapes.
            EveryStage.Rendering.Audio.AudioPlaybackClock.SimulateNoOutputDevice = true;
            preview.RequestPlay(Media(longClip));
            Require(WaitFor(() => preview.VideoFrameStats.Presented >= 15, 6000) && preview.State == PlaybackChannelState.Playing,
                $"Video with sound refused to play without an output device: {preview.LastError?.Message}");
            Require((preview.CurrentContentNote ?? "").Contains("无法输出声音"), $"No 'cannot output sound' note: {preview.CurrentContentNote}");
            Require(preview.SeekTo(TimeSpan.FromSeconds(4)) && WaitFor(() => preview.Position > TimeSpan.FromSeconds(4.2), 4000),
                "Seeking a silently playing video failed.");
            preview.Stop();
            EveryStage.Rendering.Audio.AudioPlaybackClock.SimulateNoOutputDevice = false;
            Console.WriteLine("PASS: without an output device a video plays silently with a reason, and seeking works");

            // B-21: the output vanishes, then the operator seeks — the rebuilt clock fails; video keeps going.
            preview.RequestPlay(Media(longClip));
            Require(WaitFor(() => preview.VideoFrameStats.Presented >= 15, 6000), "Long clip did not start.");
            EveryStage.Rendering.Audio.AudioPlaybackClock.SimulateNoOutputDevice = true;
            Require(preview.SeekTo(TimeSpan.FromSeconds(3)), "Seek after the output vanished was refused.");
            Require(WaitFor(() => preview.Position > TimeSpan.FromSeconds(3.5), 4000) && preview.State == PlaybackChannelState.Playing,
                $"Video did not continue after a seek with no output device: {preview.State} {preview.LastError?.Message}");
            preview.Stop();
            EveryStage.Rendering.Audio.AudioPlaybackClock.SimulateNoOutputDevice = false;
            Console.WriteLine("PASS: a seek after the output vanished keeps the video playing (no exception to the UI)");
        }
        else Console.WriteLine("SKIP: video output-loss handling (needs GPU video processing)");

        // Standalone audio cannot continue without an output: error card, not a hang or an escaping exception.
        preview.RequestPlay(Media(longTone));
        Require(WaitFor(() => preview.Position > TimeSpan.FromMilliseconds(500), 5000), "Long tone did not start.");
        EveryStage.Rendering.Audio.AudioPlaybackClock.SimulateOutputLossForTests();
        Require(WaitFor(() => preview.State == PlaybackChannelState.Failed, 3000),
            $"Audio did not fail after losing its output (it would hang forever): {preview.State}");
        Require((preview.LastError?.Message ?? "").Contains("声音输出已断开"), $"Unclear error after losing the output: {preview.LastError?.Message}");

        preview.RequestPlay(Media(longTone));
        Require(WaitFor(() => preview.Position > TimeSpan.FromMilliseconds(500), 5000), "Long tone did not restart.");
        EveryStage.Rendering.Audio.AudioPlaybackClock.SimulateNoOutputDevice = true;
        preview.SeekTo(TimeSpan.FromSeconds(4)); // must not throw
        Require(WaitFor(() => preview.State == PlaybackChannelState.Failed, 3000)
                && (preview.LastError?.Message ?? "").Contains("无法打开声音输出设备"),
            $"Seek with no output device did not end in a clear error card: {preview.State} {preview.LastError?.Message}");

        preview.RequestPlay(Media(longTone));
        Require(WaitFor(() => preview.State == PlaybackChannelState.Failed, 3000)
                && (preview.LastError?.Message ?? "").Contains("无法打开声音输出设备"),
            $"Audio with no output device did not show a clear error card: {preview.State} {preview.LastError?.Message}");
        EveryStage.Rendering.Audio.AudioPlaybackClock.SimulateNoOutputDevice = false;
        preview.Stop();
        Console.WriteLine("PASS: standalone audio losing / lacking its output shows a clear error card (also after a seek)");
    }

    // Let the CI degradation path be exercised on a machine that does have a GPU and a sound card.
    private static bool SimulateNoVideo => Environment.GetEnvironmentVariable("ES_SELFTEST_NO_VIDEO") == "1";

    /// <summary>A 200x100 JPEG (left half red, right half blue) carrying an EXIF Orientation tag — how a
    /// phone stores a portrait photo. Orientation 6 means "rotate 90° clockwise to display".</summary>
    private static void WriteOrientedJpeg(string path, int orientation)
    {
        using var bitmap = new Bitmap(200, 100);
        using (var g = Graphics.FromImage(bitmap))
        {
            g.FillRectangle(Brushes.Red, 0, 0, 100, 100);
            g.FillRectangle(Brushes.Blue, 100, 0, 100, 100);
        }
        // PropertyItem has no public constructor; GDI+ only needs the fields set.
        var item = (PropertyItem)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(PropertyItem));
        item.Id = 0x0112;
        item.Type = 3; // SHORT
        item.Len = 2;
        item.Value = new[] { (byte)orientation, (byte)0 };
        bitmap.SetPropertyItem(item);
        bitmap.Save(path, ImageFormat.Jpeg);
    }
    private static bool SimulateNoAudio => Environment.GetEnvironmentVariable("ES_SELFTEST_NO_AUDIO") == "1";

    private static VideoSurface? TryCreateVideoSurface(IntPtr hwnd, int width, int height)
    {
        try { return new VideoSurface(hwnd, width, height); }
        catch (Exception) { return null; } // no D3D11 video processing (e.g. hosted CI runner)
    }

    private static bool CanOpenAudioOutput()
    {
        try
        {
            using var clock = new EveryStage.Rendering.Audio.AudioPlaybackClock(48000, 2);
            return true;
        }
        catch (Exception)
        {
            return false; // no audio endpoint
        }
    }

    private static string? MissingCapability(string name, MediaKind kind, bool hasVideo, bool hasAudio) => kind switch
    {
        MediaKind.Video when !hasVideo => "本机无 GPU 视频处理能力（如托管 CI 机器），需在有显卡的机器上验证",
        MediaKind.Video when !hasAudio && !name.StartsWith("silent", StringComparison.OrdinalIgnoreCase) => "本机无音频输出设备，带音轨视频需在有声卡的机器上验证",
        MediaKind.Audio when !hasAudio => "本机无音频输出设备，需在有声卡的机器上验证",
        _ => null,
    };

    private static void TestTransport(PlaybackEngine preview, MediaFile file, string label)
    {
        preview.LoopCurrent = false;
        preview.RequestPlay(file);
        Require(WaitFor(() => preview.State == PlaybackChannelState.Playing && preview.Position > TimeSpan.FromMilliseconds(300), 6000), $"{label}: did not start.");

        Require(preview.CanPause, $"{label}: pause not available while playing.");
        preview.Pause();
        // WASAPI settles the reported position ~50 ms (the output latency) after Stop; measure from there.
        Pump(200);
        var p1 = preview.Position;
        Pump(600);
        var p2 = preview.Position;
        Require(preview.State == PlaybackChannelState.Paused && Math.Abs((p2 - p1).TotalMilliseconds) < 60, $"{label}: position moved while paused ({p1} -> {p2}).");
        preview.Resume();
        Require(WaitFor(() => preview.Position > p2 + TimeSpan.FromMilliseconds(250), 3000), $"{label}: resume did not continue.");

        Require(preview.SeekTo(TimeSpan.FromSeconds(2)), $"{label}: seek refused.");
        Pump(150);
        var afterSeek = preview.Position;
        Require(afterSeek >= TimeSpan.FromSeconds(1.8) && afterSeek <= TimeSpan.FromSeconds(2.8), $"{label}: seek to 2 s landed at {afterSeek}.");

        preview.Pause();
        Require(preview.SeekTo(TimeSpan.FromSeconds(1)), $"{label}: seek while paused refused.");
        Pump(300);
        Require(preview.IsPaused && Math.Abs((preview.Position - TimeSpan.FromSeconds(1)).TotalMilliseconds) < 250, $"{label}: seek while paused did not stay paused at 1 s ({preview.Position}).");
        preview.Resume();

        int starts = 0;
        void OnStarted(MediaFile _) => starts++;
        preview.FileStarted += OnStarted;
        preview.LoopCurrent = true;
        preview.SeekTo(TimeSpan.FromSeconds(2.5));
        Require(WaitFor(() => starts >= 1 && preview.State == PlaybackChannelState.Playing && preview.Position < TimeSpan.FromSeconds(1.5), 6000), $"{label}: loop did not restart the file.");
        preview.FileStarted -= OnStarted;
        preview.LoopCurrent = false;
        Console.WriteLine($"PASS: {label} pause / resume / seek (playing and paused) / loop");
    }

    private static void TestScaleMath()
    {
        var (src, dst) = SwapChainPresenter.ComputeRects(VideoScaleMode.Fit, 1920, 1080, 400, 300);
        Require(src.Width == 1920 && dst.Width == 400 && dst.Height == 225 && dst.Top == 37, "Fit rectangle wrong for 16:9 in 4:3.");
        (src, dst) = SwapChainPresenter.ComputeRects(VideoScaleMode.Fill, 1920, 1080, 400, 300);
        Require(dst.Width == 400 && dst.Height == 300 && src.Height == 1080 && src.Width == 1440 && src.Left == 240, "Fill rectangle wrong for 16:9 in 4:3.");
        (src, dst) = SwapChainPresenter.ComputeRects(VideoScaleMode.FitWidth, 1920, 1080, 400, 300);
        Require(src.Width == 1920 && src.Height == 1080 && dst.Left == 0 && dst.Width == 400 && dst.Height == 225 && dst.Top == 37, "FitWidth wrong for a wide frame (should span the width, bars top/bottom).");
        (src, dst) = SwapChainPresenter.ComputeRects(VideoScaleMode.FitWidth, 1080, 1920, 400, 300);
        Require(dst.Width == 400 && dst.Height == 300 && src.Width == 1080 && src.Height == 810 && src.Top == 555, "FitWidth wrong for a tall frame (should span the width, crop top/bottom).");
        (src, dst) = SwapChainPresenter.ComputeRects(VideoScaleMode.Stretch, 1920, 1080, 400, 300);
        Require(src.Width == 1920 && dst.Width == 400 && dst.Height == 300, "Stretch rectangle wrong.");
        Console.WriteLine("PASS: video fit-width / fit / fill / stretch rectangles");
    }

    /// <summary>Returns (file name, null) for generated fixtures and (extension, reason) for formats in
    /// the import whitelist that this machine cannot produce a sample of.</summary>
    private static List<(string Name, string? UnverifiedReason)> GenerateFixtures(string dir)
    {
        var list = new List<(string, string?)>();
        void Add(string name, Action<string> make)
        {
            string path = Path.Combine(dir, name);
            try { make(path); list.Add((name, null)); }
            catch (Exception ex) { list.Add((name, "本机无法生成样本：" + ex.Message.Split('\n')[0])); }
        }

        Add("photo.jpg", p => SaveSolid(p, 320, 240, Color.SteelBlue, ImageFormat.Jpeg));
        Add("photo.jpeg", p => SaveSolid(p, 320, 240, Color.SeaGreen, ImageFormat.Jpeg));
        Add("image.png", p => SaveSolid(p, 320, 240, Color.Orange, ImageFormat.Png));
        Add("image.bmp", p => SaveSolid(p, 320, 240, Color.Purple, ImageFormat.Bmp));
        Add("still.gif", p => SaveSolid(p, 320, 240, Color.Teal, ImageFormat.Gif));
        Add("anim.gif", WriteAnimatedGif);
        Add("pages.tif", WriteTwoPageTiff);
        Add("pages.tiff", WriteTwoPageTiff);
        Add("av.mp4", p => MediaFixtures.WriteVideo(p, TranscodeContainerTypeGuids.Mpeg4, VideoFormatGuids.H264, true, AudioFormatGuids.Aac));
        Add("silent.mp4", p => MediaFixtures.WriteVideo(p, TranscodeContainerTypeGuids.Mpeg4, VideoFormatGuids.H264, false));
        Add("clip.m4v", p => MediaFixtures.WriteVideo(p, TranscodeContainerTypeGuids.Mpeg4, VideoFormatGuids.H264, true, AudioFormatGuids.Aac));
        // QuickTime and MP4 share the ISO base media format; MF's MPEG-4 source is what opens .mov.
        Add("clip.mov", p => MediaFixtures.WriteVideo(p, TranscodeContainerTypeGuids.Mpeg4, VideoFormatGuids.H264, true, AudioFormatGuids.Aac));
        Add("clip.wmv", p => MediaFixtures.WriteVideo(p, TranscodeContainerTypeGuids.Asf, VideoFormatGuids.Wmv3, true, AudioFormatGuids.WMAudioV8));
        Add("tone.mp3", p => MediaFixtures.WriteAudio(p, TranscodeContainerTypeGuids.Mp3, AudioFormatGuids.Mp3));
        Add("tone.m4a", p => MediaFixtures.WriteAudio(p, TranscodeContainerTypeGuids.Mpeg4, AudioFormatGuids.Aac));
        Add("tone.aac", p => MediaFixtures.WriteAudio(p, TranscodeContainerTypeGuids.Adts, AudioFormatGuids.Aac));
        Add("tone.wma", p => MediaFixtures.WriteAudio(p, TranscodeContainerTypeGuids.Asf, AudioFormatGuids.WMAudioV8));
        Add("tone.flac", p => MediaFixtures.WriteAudio(p, TranscodeContainerTypeGuids.Flac, AudioFormatGuids.Flac));
        Add("tone.wav", p => MediaFixtures.WriteWav(p));

        // Whitelisted, but Windows ships no encoder/muxer to produce a sample without third-party tools.
        list.Add((".mkv", "Windows 无 MKV 封装器，需用真实 MKV 文件真机验证"));
        list.Add((".avi", "MF Sink Writer 无法写 H.264 AVI，需用真实 AVI 文件真机验证"));

        // Fixtures used by specific tests (not part of the format matrix loop).
        SaveSolid(Path.Combine(dir, "wide.png"), 200, 100, Color.Red, ImageFormat.Png);
        SaveSolid(Path.Combine(dir, "tall.png"), 100, 200, Color.Blue, ImageFormat.Png);
        File.WriteAllText(Path.Combine(dir, "broken.mp4"), "this is not a video file");

        // Every whitelisted extension must be covered by the matrix (verified or explicitly unverified).
        foreach (var ext in new[] { ".jpg", ".jpeg", ".png", ".bmp", ".gif", ".tif", ".tiff", ".mp4", ".mkv", ".mov", ".avi", ".wmv", ".m4v", ".mp3", ".wav", ".flac", ".aac", ".m4a", ".wma" })
        {
            Require(FileLibraryStore.InferKind("x" + ext) != null, $"{ext} unexpectedly not importable.");
            Require(list.Any(e => Path.GetExtension(e.Item1).Equals(ext, StringComparison.OrdinalIgnoreCase) || e.Item1 == ext), $"{ext} has no test result.");
        }
        Require(FileLibraryStore.InferKind("x.webp") == null, "WebP is importable but GDI+ cannot decode it.");
        return list;
    }

    private static string DescribePlaying(PlaybackEngine engine, MediaFile file) => file.Kind switch
    {
        MediaKind.Image => $"图片 {engine.CurrentThumbnail?.Width}x{engine.CurrentThumbnail?.Height}{(engine.CurrentContentNote is { } n ? "，" + n : "")}",
        MediaKind.Video => $"视频 {engine.CurrentVideoCodec}{(engine.CurrentVideoHasAudio ? " + 音轨" : "，无音轨")}，时长 {engine.Duration?.TotalSeconds:F2}s",
        _ => $"音频，时长 {engine.Duration?.TotalSeconds:F2}s",
    };

    private static MediaFile Media(string path) => new()
    {
        SourcePath = path,
        Kind = FileLibraryStore.InferKind(path) ?? MediaKind.Video,
        OnCompletion = CompletionAction.HoldOnLastFrame,
    };

    private static void SaveSolid(string path, int w, int h, Color color, ImageFormat format)
    {
        using var bitmap = new Bitmap(w, h);
        using (var g = Graphics.FromImage(bitmap)) g.Clear(color);
        bitmap.Save(path, format);
    }

    private static void WriteTwoPageTiff(string path)
    {
        var codec = ImageCodecInfo.GetImageEncoders().First(c => c.MimeType == "image/tiff");
        using var page1 = new Bitmap(160, 120);
        using var page2 = new Bitmap(160, 120);
        using (var g = Graphics.FromImage(page1)) g.Clear(Color.Red);
        using (var g = Graphics.FromImage(page2)) g.Clear(Color.Blue);
        using var parameters = new EncoderParameters(1);
        parameters.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.SaveFlag, (long)EncoderValue.MultiFrame);
        page1.Save(path, codec, parameters);
        parameters.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.SaveFlag, (long)EncoderValue.FrameDimensionPage);
        page1.SaveAdd(page2, parameters);
        parameters.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.SaveFlag, (long)EncoderValue.Flush);
        page1.SaveAdd(parameters);
    }

    /// <summary>A 1x1 two-frame GIF89a, written byte by byte (GDI+ cannot encode animation).</summary>
    private static void WriteAnimatedGif(string path)
    {
        byte[] frame = { 0x21, 0xF9, 0x04, 0x00, 0x0A, 0x00, 0x00, 0x00, 0x2C, 0, 0, 0, 0, 1, 0, 1, 0, 0, 0x02, 0x02, 0x44, 0x01, 0x00 };
        var bytes = new List<byte>();
        bytes.AddRange("GIF89a"u8.ToArray());
        bytes.AddRange(new byte[] { 1, 0, 1, 0, 0x80, 0, 0, 0, 0, 0, 0xFF, 0xFF, 0xFF });
        bytes.AddRange(frame);
        bytes.AddRange(frame);
        bytes.Add(0x3B);
        File.WriteAllBytes(path, bytes.ToArray());
    }

    private static bool WaitFor(Func<bool> condition, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            Application.DoEvents();
            if (condition()) return true;
            Thread.Sleep(10);
        }
        Application.DoEvents();
        return condition();
    }

    private static void Pump(int ms) => WaitFor(() => false, ms);

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class FakeDeviceCastTransport : IDeviceCastTransport
    {
        public DiscoveryProtocol.CastStatusMessage? LastStatus { get; private set; }

        public Task SendCastStatusAsync(IPEndPoint casterEndPoint, DiscoveryProtocol.CastStatusMessage status)
        {
            LastStatus = status;
            return Task.CompletedTask;
        }

        public Task SendCastNackAsync(IPEndPoint casterEndPoint, Guid mediaSessionId, IReadOnlyList<ushort> missingSequences) =>
            Task.CompletedTask;

        public Task<TimeSpan?> PingAsync(IPEndPoint casterEndPoint, TimeSpan? timeout = null) =>
            Task.FromResult<TimeSpan?>(TimeSpan.FromMilliseconds(1));
    }

    private sealed class FakeDeviceCastStream : IDeviceCastStream
    {
        public event Action<IReadOnlyList<ushort>>? VideoPacketsMissing;
        public event Action<string>? AudioDegraded;
        public int DefaultAudioMigrationRequests { get; private set; }
        public void RequestDefaultAudioMigration() => DefaultAudioMigrationRequests++;

        public bool AudioMuted { get; set; }
        public DateTime LastPacketReceivedAt { get; set; } = DateTime.UtcNow;
        public int ConsecutiveVideoDecodeErrors { get; set; }
        public bool PresentLoopFailed { get; set; }
        public bool DecodeLoopFailed { get; set; }
        public long FramesDecoded { get; set; } = 42;
        public CastFrameStatistics FrameStatistics => new(42, 21, 2, 32, 3, 4, 5);
        public long BytesReceived { get; set; } = 4096;
        public string? LastError { get; set; }
        public bool HasAudio { get; set; } = true;
        public long AudioBytesReceived { get; set; } = 2048;
        public string? AudioError { get; set; }
        public long PayloadTypeMismatches { get; set; }
        public double? EstimatedPacketLossPercent { get; set; }
        public long VideoPacketsLost { get; set; }
        public int StartCount { get; private set; }
        public int AttachCount { get; private set; }
        public int DetachCount { get; private set; }
        public bool Disposed { get; private set; }

        public bool FailStart { get; init; }
        public void Start()
        {
            StartCount++;
            if (FailStart) throw new IOException("Simulated cast receiver failure.");
        }
        public void AttachProgram(VideoSurface surface) => AttachCount++;
        public void DetachProgram() => DetachCount++;
        public void Dispose() => Disposed = true;

        public void RaiseMissing(params ushort[] missing) => VideoPacketsMissing?.Invoke(missing);
        public void RaiseAudioDegraded(string reason) => AudioDegraded?.Invoke(reason);
    }
}
