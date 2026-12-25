using EveryStage.Terminal.ContentEngine;
using EveryStage.Terminal.Data;

namespace EveryStage.Terminal.Playback;

/// <summary>
/// The background-music channel: plays the current <see cref="Playlist"/> on its own audio output,
/// independent of the Preview and Program engines, so switching what is on screen never interrupts the
/// music. Tracks fade in and out (2 s) for smooth changes; 「淡出停止」 ramps the volume down before
/// stopping; while the big screen plays video with sound (<see cref="ShouldDuck"/>) the music drops to the
/// library's duck level and comes back afterwards.
///
/// All members are called on the UI thread; the controller's completion and failure events are marshalled
/// back to it.
/// </summary>
public sealed class MusicChannel : IDisposable
{
    private static readonly TimeSpan TrackFade = TimeSpan.FromSeconds(2);
    private const double FadeOutSeconds = 3;

    private readonly MusicLibraryStore _store;
    private readonly SettingsStore? _settingsStore;
    private readonly AudioContentController _audio = new();
    private readonly SynchronizationContext? _ui;
    private readonly System.Windows.Forms.Timer _timer;
    private readonly Random _random = new();
    private double _duck = 1.0;          // 1 = full, DuckLevel = ducked; eased toward its target
    private double _fadeOut = 1.0;       // 1 = no fade-out; 0 = silent (then stopped)
    private double _outputDim = 1.0;     // DEV-18 FTB dim: 1 = full; 0 = silent (BGM stays loaded)
    private bool _fadingOut;
    private volatile bool _disposed;
    private int _generation;             // bumps on every Play/Stop, so stale completions are ignored
    private string? _audioOnlyTrack;     // 「仅播放音频」: a video file's audio track, outside any playlist
    private (string Track, TimeSpan Position, int Generation)? _waitingAudioOutput;

    public MusicChannel(MusicLibraryStore store, SettingsStore? settingsStore = null)
    {
        _store = store;
        _settingsStore = settingsStore;
        if (settingsStore != null)
        {
            _audio.AudioOutputFactory = settingsStore.OpenAudioOutput;
            settingsStore.DefaultAudioOutputChanged += OnDefaultAudioOutputChanged;
        }
        _ui = SynchronizationContext.Current;
        _audio.PlaybackCompleted += () => PostForCurrentPlayback(OnTrackCompleted);
        _audio.PlaybackFailed += ex => PostForCurrentPlayback(() => OnTrackFailed(ex));
        _timer = new System.Windows.Forms.Timer { Interval = 100 };
        _timer.Tick += (_, _) => Tick();
        _timer.Start();
        ApplyVolume();
    }

    public MusicLibrary Library => _store.Library;
    public MusicLibraryStore Store => _store;

    /// <summary>True while the big screen plays something whose sound the music should give way to.</summary>
    public Func<bool>? ShouldDuck { get; set; }

    public Playlist? Playlist { get; private set; }
    public int TrackIndex { get; private set; } = -1;
    public string? CurrentTrack => _audioOnlyTrack
        ?? (Playlist != null && TrackIndex >= 0 && TrackIndex < Playlist.Tracks.Count ? Playlist.Tracks[TrackIndex] : null);

    /// <summary>True while a 「仅播放音频」 video track (not a playlist song) is loaded.</summary>
    public bool IsAudioOnlyTrack => _audioOnlyTrack != null;
    public bool IsPlaying { get; private set; }
    public bool IsPaused => _audio.IsPaused;
    public bool IsDucked => _duck < 0.999;
    public bool IsFadingOut => _fadingOut;
    public TimeSpan Position => IsPlaying ? _audio.CurrentPosition : TimeSpan.Zero;
    public TimeSpan? Duration => IsPlaying ? _audio.TotalDuration : null;
    public string? LastError { get; private set; }

    /// <summary>Raised on the UI thread whenever the track, play state or playlist changes.</summary>
    public event Action? Changed;

    public float Volume
    {
        get => Library.Volume;
        set
        {
            Library.Volume = Math.Clamp(value, 0f, 1f);
            ApplyVolume();
        }
    }

    /// <summary>Starts <paramref name="playlist"/> at <paramref name="index"/> (and makes it current).</summary>
    public void Play(Playlist playlist, int index = 0)
    {
        _audioOnlyTrack = null;
        Library.CurrentPlaylistId = playlist.Id;
        Playlist = playlist;
        PlayTrack(index);
    }

    /// <summary>「仅播放音频」: plays one file's audio track (a video file's — the decoder only
    /// ever selects the audio stream) on this channel, replacing whatever music was playing,
    /// exactly like picking a song. Not part of any playlist: the music bar shows it with its
    /// progress/pause/volume, 上一首/下一首 do nothing, and it stops at the end instead of
    /// advancing. Returns the failure in words (no audio track, unreadable file…) or null on
    /// success; on failure nothing is left in a playing state.</summary>
    public string? PlayAudioOnlyTrack(string path)
    {
        _generation++;
        _waitingAudioOutput = null;
        _audioOnlyTrack = path;
        _fadingOut = false;
        _fadeOut = 1.0;
        ApplyVolume();
        try
        {
            _audio.Play(path, TrackFade);
            IsPlaying = true;
            LastError = null;
            Changed?.Invoke();
            return null;
        }
        catch (Exception ex)
        {
            if (ex is EveryStage.Rendering.Decode.MediaOpenException { Stage: EveryStage.Rendering.Decode.MediaFailureStage.Render })
                _waitingAudioOutput = (path, TimeSpan.Zero, _generation);
            else
                _audioOnlyTrack = null;
            IsPlaying = false;
            LastError = $"无法仅播放音频 {Path.GetFileName(path)}：{ex.Message}";
            Changed?.Invoke();
            return LastError;
        }
    }

    /// <summary>⏯: pause / resume, or start the current playlist when nothing plays.</summary>
    public void PlayPause()
    {
        if (!IsPlaying)
        {
            if (Library.Current is { Tracks.Count: > 0 } current) Play(current, Math.Max(0, Playlist == current ? TrackIndex : 0));
            return;
        }
        if (_audio.IsPaused) _audio.Resume(); else _audio.Pause();
        Changed?.Invoke();
    }

    public void Next()
    {
        if (_audioOnlyTrack != null) return; // a lone 仅播放音频 track has no next song
        if (Playlist is not { Tracks.Count: > 0 } playlist) return;
        PlayTrack(Playlist.Mode == PlaylistMode.Shuffle ? RandomOtherIndex(playlist) : (TrackIndex + 1) % playlist.Tracks.Count);
    }

    public void Previous()
    {
        if (_audioOnlyTrack != null)
        {
            // Same >3 s rule as a song: restart the track; earlier than that there is no previous.
            if (Position > TimeSpan.FromSeconds(3)) PlayAudioOnlyTrack(_audioOnlyTrack);
            return;
        }
        if (Playlist is not { Tracks.Count: > 0 } playlist) return;
        // Like most players: more than 3 s in, ⏮ restarts the track.
        if (Position > TimeSpan.FromSeconds(3)) { PlayTrack(TrackIndex); return; }
        PlayTrack((TrackIndex - 1 + playlist.Tracks.Count) % playlist.Tracks.Count);
    }

    public bool Seek(double fraction)
    {
        if (Duration is not { Ticks: > 0 } duration) return false;
        bool paused = _audio.IsPaused;
        bool ok = _audio.TrySeekTo(TimeSpan.FromTicks((long)(duration.Ticks * Math.Clamp(fraction, 0, 1))));
        if (paused) _audio.Pause();
        return ok;
    }

    /// <summary>「淡出停止」: ramps down over 3 s, then stops.</summary>
    public void FadeOutStop()
    {
        if (!IsPlaying || _fadingOut) return;
        if (_audio.IsPaused) { Stop(); return; }
        _fadingOut = true;
        Changed?.Invoke();
    }

    public void Stop()
    {
        _generation++;
        _waitingAudioOutput = null;
        _audioOnlyTrack = null;
        _audio.Stop();
        IsPlaying = false;
        _fadingOut = false;
        _fadeOut = 1.0;
        ApplyVolume();
        Changed?.Invoke();
    }

    /// <summary>Starts the playlist marked 「启动后自动播放」, if any.</summary>
    public void AutoPlayOnStartup()
    {
        if (Library.Playlists.FirstOrDefault(p => p.AutoPlayOnStartup && p.Tracks.Count > 0) is { } playlist) Play(playlist);
    }

    /// <summary>Call after the playlists were edited: keeps the playing track if it is still there.</summary>
    /// <summary>The playing playlist's songs were reordered: the song that is playing is now at
    /// <paramref name="index"/> (so 上一首 / 下一首 continue from where it really is).</summary>
    public void CurrentTrackMoved(Playlist playlist, int index)
    {
        if (ReferenceEquals(Playlist, playlist) && index >= 0 && index < playlist.Tracks.Count) TrackIndex = index;
    }

    public void PlaylistsEdited()
    {
        if (_audioOnlyTrack != null)
        {
            // A 仅播放音频 track is not playlist content; editing playlists never stops it.
            Changed?.Invoke();
            return;
        }
        if (Playlist != null && !Library.Playlists.Contains(Playlist))
        {
            Stop();
            Playlist = null;
            TrackIndex = -1;
        }
        else if (Playlist != null && TrackIndex >= Playlist.Tracks.Count) TrackIndex = Playlist.Tracks.Count - 1;
        Changed?.Invoke();
    }

    private void PlayTrack(int index)
    {
        if (Playlist is not { } playlist || playlist.Tracks.Count == 0) { Stop(); return; }
        index = Math.Clamp(index, 0, playlist.Tracks.Count - 1);
        _generation++;
        _waitingAudioOutput = null;
        TrackIndex = index;
        _fadingOut = false;
        _fadeOut = 1.0;
        ApplyVolume();
        try
        {
            _audio.Play(playlist.Tracks[index], TrackFade);
            IsPlaying = true;
            LastError = null;
        }
        catch (Exception ex)
        {
            if (ex is EveryStage.Rendering.Decode.MediaOpenException { Stage: EveryStage.Rendering.Decode.MediaFailureStage.Render }
                && CurrentTrack is { } track)
                _waitingAudioOutput = (track, TimeSpan.Zero, _generation);
            IsPlaying = false;
            LastError = $"无法播放 {Path.GetFileName(playlist.Tracks[index])}：{ex.Message}";
        }
        Changed?.Invoke();
    }

    private void OnTrackCompleted()
    {
        if (_audioOnlyTrack != null) { Stop(); return; } // a lone track ends; nothing advances
        if (!IsPlaying || Playlist is not { } playlist) return;
        switch (playlist.Mode)
        {
            case PlaylistMode.LoopOne: PlayTrack(TrackIndex); break;
            case PlaylistMode.Shuffle: PlayTrack(RandomOtherIndex(playlist)); break;
            case PlaylistMode.PlayOnce when TrackIndex + 1 >= playlist.Tracks.Count: Stop(); break;
            default: PlayTrack((TrackIndex + 1) % playlist.Tracks.Count); break;
        }
    }

    private void OnTrackFailed(Exception ex)
    {
        var interruptedPosition = _audio.CurrentPosition;
        if (ex.Data.Contains("AudioOutputLost") && _audio.TryRecoverOnDefault())
        {
            _settingsStore?.NotifyAudioOutputFallback("背景音乐的输出设备已断开，已从当前位置切换到系统默认设备。");
            Changed?.Invoke();
            return;
        }
        if (ex.Data.Contains("AudioOutputLost") && CurrentTrack is { } track)
            _waitingAudioOutput = (track, interruptedPosition, _generation);
        LastError = $"播放中断：{ex.Message}";
        if (_waitingAudioOutput == null) _audioOnlyTrack = null;
        IsPlaying = false;
        Changed?.Invoke();
    }

    private void OnDefaultAudioOutputChanged(string _)
    {
        if (_disposed) return;
        if (_waitingAudioOutput is { } waiting && waiting.Generation == _generation
            && string.Equals(waiting.Track, CurrentTrack, StringComparison.OrdinalIgnoreCase)
            && _audio.TryResumeOnDefault(waiting.Position, waiting.Track, TrackFade, _audio.IsPaused))
        {
            _waitingAudioOutput = null;
            IsPlaying = true;
            LastError = null;
            _settingsStore?.NotifyAudioOutputFallback("背景音乐输出设备已恢复，已从中断位置继续播放。");
            Changed?.Invoke();
            return;
        }
        if (IsPlaying && _audio.TryMoveToCurrentDefault())
        {
            Changed?.Invoke();
        }
    }

    private int RandomOtherIndex(Playlist playlist)
    {
        if (playlist.Tracks.Count <= 1) return 0;
        int next;
        do next = _random.Next(playlist.Tracks.Count); while (next == TrackIndex);
        return next;
    }

    private void Tick()
    {
        bool duck = Library.DuckForVideo && IsPlaying && ShouldDuck?.Invoke() == true;
        double target = duck ? Math.Clamp(Library.DuckLevel, 0f, 1f) : 1.0;
        bool changed = false;
        if (Math.Abs(_duck - target) > 0.001)
        {
            // ~1 s to duck, ~2 s to come back up.
            double step = _duck > target ? 0.1 : 0.05;
            _duck = _duck > target ? Math.Max(target, _duck - step) : Math.Min(target, _duck + step);
            changed = true;
        }
        if (_fadingOut)
        {
            _fadeOut = Math.Max(0, _fadeOut - 0.1 / FadeOutSeconds);
            changed = true;
            if (_fadeOut <= 0) { Stop(); return; }
        }
        if (changed) ApplyVolume();
    }

    /// <summary>DEV-18: the fade-to-black dim for the background music, 0..1, applied on top of
    /// the library volume, duck and fade-out. The library volume itself is never ramped, so
    /// restoring the picture restores the exact previous level, and a stopped channel stays
    /// stopped (its fade-out already silenced it; the dim multiplies, never revives).</summary>
    public double OutputDim
    {
        get => _outputDim;
        set { _outputDim = Math.Clamp(value, 0.0, 1.0); ApplyVolume(); }
    }

    private void ApplyVolume() => _audio.Volume = (float)(Library.Volume * _duck * _fadeOut * _outputDim);

    // Play and Stop invalidate the track. Seek and device recovery can restart the
    // decoder for the same track, so its playback generation must also match.
    private void PostForCurrentPlayback(Action action)
    {
        if (_disposed) return;
        int track = Volatile.Read(ref _generation);
        int playback = _audio.PlaybackGeneration;
        void Dispatch()
        {
            if (!_disposed && track == _generation && playback == _audio.PlaybackGeneration) action();
        }
        if (_ui != null) _ui.Post(_ => Dispatch(), null);
        else Dispatch();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        IsPlaying = false;
        _waitingAudioOutput = null;
        if (_settingsStore != null) _settingsStore.DefaultAudioOutputChanged -= OnDefaultAudioOutputChanged;
        _timer.Dispose();
        _audio.Dispose();
    }
}
