using EveryStage.Rendering.Audio;
using EveryStage.Rendering.Decode;

namespace EveryStage.Terminal.ContentEngine;

/// <summary>
/// Standalone-audio playback for the Content Engine (PLANNING.md §6 "音频特殊性") — plays a
/// non-background <c>MediaFile</c> (<c>IsBackgroundAudio == false</c>) as a normal queue item, the
/// same way <see cref="VideoContentController"/> plays video: takes over the current playback slot,
/// has a real completion action, participates in sequential auto-advance. See
/// <c>PlaybackEngine</c>'s doc comment for exactly what remains out of scope — background-audio
/// overlay (playing concurrently with other visual content, PLANNING.md's "叠加在其他视觉内容之上
/// 播放，不占用主队列顺序位") needs a genuinely concurrent playback-track model this class doesn't
/// attempt.
///
/// <see cref="Play"/>'s optional <c>fadeDuration</c> implements BOTH halves of PLANNING.md §6's
/// "淡入/淡出时长 + 音量是否随渐变" (<c>MediaFile.FadeDuration</c>/<c>VolumeFollowsFade</c>) — see
/// <see cref="ComputeFadeMultiplier"/>'s own doc comment for how fade-in and fade-out combine.
/// Fade-in only ever needed "how long has this file been playing", which
/// <see cref="CurrentPosition"/> already tracks precisely — no lookup required. Fade-out needs the
/// file's total duration in advance (to know when the final fade window begins), which is why it
/// was deferred a round past fade-in: see <see cref="AudioDecodeSource.TryGetDuration"/>'s own doc
/// comment for the considerable, explicitly flagged risk in that one call (the least-verified Media
/// Foundation call in this whole codebase, going through <c>dynamic</c> specifically because of
/// that) — a wrong guess there degrades to "no fade-out for this file" rather than breaking
/// anything else.
///
/// <see cref="TrySeekTo"/> implements PLANNING.md §8.2's audio play-bar "进度" — see its own doc
/// comment for why seeking has to rebuild <see cref="_audioClock"/> rather than just repositioning
/// <see cref="_source"/>, and for <see cref="AudioDecodeSource.TrySeek"/>'s own doc comment on why
/// this is, if anything, an even less-verified Media Foundation call than
/// <see cref="AudioDecodeSource.TryGetDuration"/>.
///
/// Reuses <see cref="AudioPlaybackClock"/> (WASAPI output) exactly as
/// <see cref="VideoContentController"/> does for a video's own audio track, but with nothing to pace
/// against except the audio itself — there's no separate video frame clock to stay in sync with
/// here, so <see cref="AheadBudgetTicks"/> exists purely to stop this loop from decoding arbitrarily
/// far ahead of what <see cref="AudioPlaybackClock"/>'s internal buffer can actually hold (see that
/// field's own doc comment).
/// </summary>
public sealed class AudioContentController : IDisposable
{
    internal Func<int, int, AudioPlaybackClock>? AudioOutputFactory { get; set; }
    private bool _recoveringToDefault;
    private bool _recoveryAttempted;
    // See RunPlaybackLoopCore: how far ahead of actual playback position this loop lets itself
    // decode before pausing. AudioPlaybackClock's BufferedWaveProvider holds 5 seconds with
    // DiscardOnBufferOverflow — without some cap here, decode (typically much cheaper than video
    // decode) would tear through an entire file into that 5-second buffer almost immediately, and
    // everything past the 5-second window would then be silently discarded before ever reaching
    // WASAPI. One second of slack is comfortably more than any single decode/enqueue iteration
    // should ever take, while staying well under that 5-second ceiling.
    private static readonly long AheadBudgetTicks = TimeSpan.TicksPerSecond;

    private PlaybackWorker? _worker;
    private AudioDecodeSource? _source;
    private string? _sourcePath;
    private AudioPlaybackClock? _audioClock;
    private int _playbackGeneration;
    internal int PlaybackGeneration => Volatile.Read(ref _playbackGeneration);

    // Set fresh by each Play() call (unlike _volume below) — null means "no fade in/out for the
    // current file", not "fade finished", so RunPlaybackLoopCore can tell the two apart. Used for
    // both the fade-in ramp (always available) and the fade-out ramp (only when _totalDuration
    // below is also non-null) — PLANNING.md's MediaFile.FadeDuration is a single field covering
    // both directions, not a separate in/out pair.
    private TimeSpan? _fadeDuration;

    // Set fresh by each Play() call, from AudioDecodeSource.TryGetDuration() — null whenever that
    // call fails for any reason (see its own doc comment for how thoroughly unverified it is).
    // Queried unconditionally now (not just when a fade was requested, as in the previous round):
    // TrySeekTo/CurrentPosition/TotalDuration need it too, for the audio play bar's position
    // readout and to know a sensible upper bound isn't strictly required (seeking past the real
    // end just reaches end-of-stream naturally, see TrySeekTo's own doc comment) but is still nice
    // to show. A null value here silently degrades this file to fade-in-only and an
    // unknown-duration position readout — exactly the graceful behavior this class already had
    // before either feature could query real duration at all.
    private TimeSpan? _totalDuration;

    // Ticks the current AudioPlaybackClock's own PositionTicks needs added to it to get "position
    // within the file" — 0 for a fresh Play(), the seek target for whatever AudioPlaybackClock
    // TrySeekTo most recently built. See TrySeekTo's own doc comment for why a seek can't just let
    // the existing clock keep counting: WASAPI's own hardware position counter only ever counts
    // forward from 0 for a given AudioPlaybackClock instance, so a seek needs a fresh one, and this
    // field is what makes "current position in the file" and "current clock's own counter" the
    // same only when this is 0 (immediately after Play(), never after a TrySeekTo()).
    private long _seekBaseTicks;

    // Decode-to-target: MF audio seeks can land before the requested time (FLAC seek points, WMA
    // packets), so decoded audio before the last requested start is trimmed away. See PcmTrim.
    private long _seekTargetTicks;

    // Survives across Play() calls (unlike _audioClock, which gets torn down and rebuilt every
    // time) precisely so adjusting volume once stays in effect for whatever file plays next within
    // this controller's lifetime, not just the currently-playing one — matches how a real player's
    // volume control behaves, rather than silently resetting to full volume every track.
    private float _volume = 1f;

    // Preview mutes itself while Program is live so preview audio never reaches the venue; the fade
    // multiplier is remembered so toggling mute or volume mid-fade lands on the right level.
    private bool _muted;
    private bool _paused;
    private double _fadeMultiplier = 1.0;
    private double _outputDim = 1.0;

    /// <summary>DEV-18: the fade-to-black dim, 0..1, applied on top of volume, fade and mute.
    /// The user's volume and mute intent are untouched: dimming to 0 silences output without
    /// changing either, so restoring the picture restores the exact previous level. Never
    /// resurrects stopped audio — a stopped clock gets no volume applied at all.</summary>
    public double OutputDim
    {
        get => _outputDim;
        set { _outputDim = Math.Clamp(value, 0.0, 1.0); ApplyVolume(); }
    }

    /// <summary>Silences output without affecting timing or position.</summary>
    public bool Muted
    {
        get => _muted;
        set { _muted = value; ApplyVolume(); }
    }

    public bool IsPaused => _paused;

    private float EffectiveVolume => _muted ? 0f : (float)(_volume * _fadeMultiplier * _outputDim);

    private void ApplyVolume()
    {
        var clock = _audioClock;
        if (clock == null) return;
        try { clock.Volume = EffectiveVolume; } catch (Exception) { }
    }

    /// <summary>Playback volume, 0.0 (silent) to 1.0 (full) — clamped on write. Applied immediately
    /// to <see cref="_audioClock"/> if something is currently playing, and to whatever
    /// <see cref="AudioPlaybackClock"/> the next <see cref="Play"/> call constructs, since a fresh
    /// clock always starts at NAudio's own default volume (1.0) otherwise.</summary>
    public float Volume
    {
        get => _volume;
        set
        {
            _volume = Math.Clamp(value, 0f, 1f);
            ApplyVolume();
        }
    }

    /// <summary>Current position within the file, accounting for any <see cref="TrySeekTo"/> calls
    /// since <see cref="Play"/> started (<see cref="_seekBaseTicks"/>) and counting only content actually
    /// played — not silence the device rendered while decoding stalled (audit B-22, see
    /// <see cref="AudioTimeline"/>). <see cref="TimeSpan.Zero"/> if nothing is currently playing.</summary>
    public TimeSpan CurrentPosition =>
        _timeline is { } timeline ? TimeSpan.FromTicks(_seekBaseTicks + timeline.ContentTicks) : TimeSpan.Zero;

    private volatile AudioTimeline? _timeline;

    /// <summary>Test hook: one decode stall of this length once a second of content has played (a slow
    /// disk or network share).</summary>
    internal static TimeSpan SimulatedStall { get; set; }

    /// <summary>Best-effort total duration of the current file — null if nothing is playing, or if
    /// <see cref="AudioDecodeSource.TryGetDuration"/> failed for it (see that method's own doc
    /// comment for how thoroughly unverified it is). For PLANNING.md §8.2's audio play-bar position
    /// readout ("00:15 / 03:42"-style); a null value here just means the readout shows position
    /// alone, with no "/ total" suffix.</summary>
    public TimeSpan? TotalDuration => _totalDuration;

    /// <summary>Raised (from the background playback thread — marshal to the UI thread if the
    /// handler touches UI) when the audio stream reaches end-of-stream.</summary>
    public event Action? PlaybackCompleted;

    /// <summary>Same "don't let the thread vanish silently" reasoning as
    /// <see cref="VideoContentController.PlaybackFailed"/>.</summary>
    public event Action<Exception>? PlaybackFailed;

    /// <summary>Raised from the background playback thread with each newly-decoded PCM chunk's peak
    /// amplitude, normalized to [0, 1] — the only consumer is <c>PlaybackEngine</c>'s
    /// <c>AudioVisual.Waveform</c> handling. Assumes 16-bit PCM (see
    /// <see cref="AudioDecodeSource"/>'s <c>MFAudioFormat_PCM</c> negotiation).</summary>
    public event Action<float>? LevelChanged;

    /// <summary>Stops whatever is currently playing (if anything) and starts <paramref
    /// name="path"/> from the beginning. <paramref name="fadeDuration"/>, when given, ramps
    /// <see cref="_audioClock"/>'s volume from 0 up to <see cref="_volume"/> linearly over that
    /// span at the start, AND — best-effort, see <see cref="AudioDecodeSource.TryGetDuration"/>'s
    /// own doc comment — ramps back down to 0 over the same span at the end. See
    /// <see cref="ComputeFadeMultiplier"/> for where both ramps are actually computed.</summary>
    public void Play(string path, TimeSpan? fadeDuration = null, TimeSpan startAt = default, bool startPaused = false)
    {
        Stop();
        PlayPrepared(CreateSource(path), path, fadeDuration, startAt, startPaused);
    }

    /// <summary>The expensive half of <see cref="Play"/>: opening the file and negotiating formats
    /// with Media Foundation (<see cref="AudioDecodeSource"/>'s constructor). Touches no controller
    /// state, so it is safe to call on a background thread — <c>PlaybackEngine</c> does exactly that
    /// so opening an audio file no longer freezes the UI (audit P-16), and pre-constructs the next
    /// item's source the same way (P-22). The caller owns the returned source until
    /// <see cref="PlayPrepared"/> takes it over (or disposes it itself if playback moved on).</summary>
    internal AudioDecodeSource CreateSource(string path) => new(path);

    /// <summary>The cheap half of <see cref="Play"/>: adopts a source built by
    /// <see cref="CreateSource"/> (possibly on a background thread), opens the audio output for it
    /// and starts playing. Playback must already be stopped (<see cref="Play"/> stops itself;
    /// asynchronous callers stop first). Takes ownership of <paramref name="source"/> even on
    /// failure — it is disposed before the exception escapes, exactly as <see cref="Play"/>'s own
    /// construction path behaved.</summary>
    internal void PlayPrepared(AudioDecodeSource source, string path, TimeSpan? fadeDuration = null, TimeSpan startAt = default, bool startPaused = false)
    {
        _recoveryAttempted = false;
        _source = source;
        _sourcePath = path;
        try
        {
            _audioClock = OpenOutput(source);
            _fadeDuration = fadeDuration is { Ticks: > 0 } ? fadeDuration : null;
            _totalDuration = source.TryGetDuration();
            _seekBaseTicks = startAt > TimeSpan.Zero && source.TrySeek(startAt) ? startAt.Ticks : 0;
            _seekTargetTicks = _seekBaseTicks;
            _paused = startPaused;
            StartPlaybackThread(source, _audioClock);
        }
        catch
        {
            Stop();
            throw;
        }
    }

    /// <summary>Quiesce the reader before seeking. Keep the buffered clock and timeline if
    /// the reader refuses the position. A successful seek needs a fresh WASAPI clock because
    /// its hardware position only advances. Both paths preserve pause.</summary>
    public bool TrySeekTo(TimeSpan position) => TrySeekTo(position, reportFailure: true);

    private bool TrySeekTo(TimeSpan position, bool reportFailure)
    {
        if (_source is not { } source || _audioClock is not { } clock || _timeline is not { } timeline
            || _worker?.IsCurrent == true) return false;
        if (position < TimeSpan.Zero) position = TimeSpan.Zero;
        if (!StopWorker())
        {
            if (reportFailure) PlaybackFailed?.Invoke(new TimeoutException("音频解码线程未能及时停止，已取消跳转。"));
            return false;
        }

        try
        {
            if (!source.TrySeek(position))
            {
                StartWorker(source, clock, timeline);
                return false;
            }

            ReleaseClock();
            _seekBaseTicks = _seekTargetTicks = position.Ticks;
            _audioClock = OpenOutput(source);
            StartPlaybackThread(source, _audioClock);
            return true;
        }
        catch (Exception ex)
        {
            Stop();
            if (reportFailure) PlaybackFailed?.Invoke(ex);
            return false;
        }
    }

    /// <summary>One bounded retry after a selected device disappears, preserving the last audible position.</summary>
    internal bool TryRecoverOnDefault()
    {
        if (_recoveryAttempted || _worker?.IsCurrent == true
            || _audioClock is not { IsFaulted: true, SelectedDeviceId: not null }) return false;
        _recoveryAttempted = true;
        // TrySeekTo joins the failed worker before touching its reader.
        var position = CurrentPosition;
        _recoveringToDefault = true;
        try { return TrySeekTo(position, reportFailure: false); }
        finally { _recoveringToDefault = false; }
    }

    /// <summary>Move a stream already following Windows default to its new endpoint.</summary>
    internal bool TryMoveToCurrentDefault() => TryOpenCurrentDefault(null, allowFaulted: false);

    internal bool TryResumeOnDefault(TimeSpan position, string path, TimeSpan? fadeDuration, bool paused = false)
    {
        if (_source != null && _sourcePath != null) return TryOpenCurrentDefault(position, allowFaulted: true);
        _recoveringToDefault = true;
        try { Play(path, fadeDuration, position, paused); return true; }
        catch (Exception) { return false; }
        finally { _recoveringToDefault = false; }
    }

    private bool TryOpenCurrentDefault(TimeSpan? resumePosition, bool allowFaulted)
    {
        if (_sourcePath == null || _source == null || _worker?.IsCurrent == true) return false;
        if (!allowFaulted && _audioClock is not { SelectedDeviceId: null }) return false;
        AudioDecodeSource? replacement = null;
        AudioPlaybackClock? clock = null;
        try
        {
            replacement = new AudioDecodeSource(_sourcePath);
            clock = new AudioPlaybackClock(replacement.AudioSampleRate, replacement.AudioChannels);
            var position = resumePosition ?? CurrentPosition;
            if (!replacement.TrySeek(position)) return false;
            // The previous device stays live until the replacement has opened and sought.
            // After this handoff each resource has exactly one owner, even if Start throws.
            var oldSource = _source;
            bool joined = StopPlaybackThreadAndClock();
            _source = replacement;
            replacement = null;
            _audioClock = clock;
            clock = null;
            _seekBaseTicks = _seekTargetTicks = position.Ticks;
            try
            {
                if (joined) oldSource.Dispose();
                StartPlaybackThread(_source, _audioClock);
                return true;
            }
            catch (Exception ex)
            {
                Stop();
                if (!allowFaulted) PlaybackFailed?.Invoke(ex);
                return false;
            }
        }
        catch (Exception) { return false; }
        finally { clock?.Dispose(); replacement?.Dispose(); }
    }

    /// <summary>Opens the audio output for <paramref name="source"/>, turning a failure (no output device,
    /// audit B-20) into an error the Preview card can show.</summary>
    private AudioPlaybackClock OpenOutput(AudioDecodeSource source)
    {
        try
        {
            return (_recoveringToDefault ? null : AudioOutputFactory)?.Invoke(source.AudioSampleRate, source.AudioChannels)
                ?? new AudioPlaybackClock(source.AudioSampleRate, source.AudioChannels);
        }
        catch (Exception ex)
        {
            throw new MediaOpenException(MediaFailureStage.Render, $"无法打开声音输出设备（{ex.Message.Trim()}）", ex, audioCodec: source.AudioCodec);
        }
    }

    /// <summary>The output stopped on its own mid-play (endpoint removed, audit A-24). A standalone
    /// audio item cannot continue without it, so the playback thread fails with this.</summary>
    private static Exception OutputLost(AudioPlaybackClock clock)
    {
        var error = new MediaOpenException(MediaFailureStage.Render, $"声音输出已断开（{clock.FaultReason}）", null);
        error.Data["AudioOutputLost"] = true;
        return error;
    }

    /// <summary>Pauses in place — unlike <see cref="VideoContentController"/> (whose <c>Stop()</c>
    /// tears the decode source down entirely, see its own doc comment on why video pause-in-place
    /// isn't implemented), audio can pause safely here because <see cref="AudioPlaybackClock"/>'s
    /// underlying WASAPI output has a real pause primitive (<c>WasapiOut.Pause()</c>) that leaves
    /// playback position exactly where it stopped — nothing about the decode source/thread needs to
    /// be torn down or reconstructed. The background <see cref="RunPlaybackLoopCore"/> loop doesn't
    /// need to be told to pause separately: it already only decodes/enqueues as far ahead of
    /// <see cref="AudioPlaybackClock.PositionTicks"/> as <see cref="AheadBudgetTicks"/> allows, and
    /// that position stops advancing the moment WASAPI is paused — so the loop naturally blocks in
    /// its existing wait spin the same way it would if playback were simply running slow, not
    /// stopped. No-op if nothing is currently playing (<see cref="_audioClock"/> null).</summary>
    public void Pause() { _paused = true; _audioClock?.Pause(); }

    /// <summary>Resumes playback paused by <see cref="Pause"/> from the exact position it left off —
    /// see that method's own doc comment. No-op if nothing is currently playing.</summary>
    public void Resume() { _paused = false; _audioClock?.Resume(); }

    public void Stop()
    {
        // A hung worker keeps its source: disposing it under the thread would crash, not stop.
        if (StopPlaybackThreadAndClock()) _source?.Dispose();
        _source = null;
        _sourcePath = null;
        _seekBaseTicks = 0;
        _seekTargetTicks = 0;
        _paused = false;
    }

    private bool StopWorker()
    {
        bool joined = _worker?.Stop() ?? true;
        _worker = null;
        if (!joined)
        {
            // The abandoned worker may still be in ReadSample. A later Stop or seek must
            // never reclaim its source or clock just because the thread field is now null.
            _source = null;
            _audioClock = null;
            _timeline = null;
        }
        return joined;
    }

    private void ReleaseClock()
    {
        var clock = _audioClock;
        _audioClock = null;
        _timeline = null;
        clock?.Dispose();
    }

    private bool StopPlaybackThreadAndClock()
    {
        if (!StopWorker()) return false;
        ReleaseClock();
        return true;
    }

    private void StartPlaybackThread(AudioDecodeSource source, AudioPlaybackClock audioClock)
    {
        _fadeMultiplier = _fadeDuration.HasValue ? ComputeFadeMultiplier(_seekBaseTicks) : 1.0;
        audioClock.Volume = EffectiveVolume;
        // While paused (Play(startPaused) or a seek during pause) the fresh clock is NOT started: starting
        // and immediately pausing races NAudio's playback thread, which calls IAudioClient::Start on its own
        // thread and can do so after our Stop — audio then plays on while reported "paused". Resume()
        // starts it (WasapiOut.Play covers both "never started" and "paused").
        if (!_paused) audioClock.Start();
        var timeline = new AudioTimeline(audioClock, source.AudioSampleRate, source.AudioChannels);
        _timeline = timeline;
        StartWorker(source, audioClock, timeline);
    }

    private void StartWorker(AudioDecodeSource source, AudioPlaybackClock audioClock, AudioTimeline timeline)
    {
        Interlocked.Increment(ref _playbackGeneration);
        var worker = new PlaybackWorker("EveryStage.AudioPlayback", source, audioClock,
            token => RunPlaybackLoop(source, audioClock, timeline, token));
        _worker = worker;
        try { worker.Start(); }
        catch { _worker = null; throw; }
    }

    private void RunPlaybackLoop(AudioDecodeSource source, AudioPlaybackClock audioClock, AudioTimeline timeline, CancellationToken token)
    {
        try
        {
            RunPlaybackLoopCore(source, audioClock, timeline, token);
        }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested) PlaybackFailed?.Invoke(ex);
        }
    }

    /// <summary>The fade ramp is applied here, once per chunk, rather than on a timer: this loop
    /// already runs roughly once per chunk duration (tens of milliseconds), which is frequent
    /// enough for a linear volume ramp to sound smooth, and piggybacking on an already-running loop
    /// avoids adding a second timer/thread just for this. See <see cref="ComputeFadeMultiplier"/>
    /// for the math and why <see cref="CurrentPosition"/> (not wall-clock elapsed time) is the right
    /// time base — it keeps the ramp correct across a <see cref="Pause"/>/<see cref="Resume"/> and a
    /// <see cref="TrySeekTo"/> alike.</summary>
    private void RunPlaybackLoopCore(AudioDecodeSource source, AudioPlaybackClock audioClock, AudioTimeline timeline, CancellationToken token)
    {
        bool stallSimulated = false;
        while (!token.IsCancellationRequested)
        {
            var decoded = source.ReadNextChunk();
            if (token.IsCancellationRequested) return;
            if (SimulatedStall > TimeSpan.Zero && !stallSimulated && timeline.ContentTicks > TimeSpan.TicksPerSecond)
            {
                stallSimulated = true;
                Thread.Sleep(SimulatedStall);
            }
            if (decoded == null)
            {
                // Decoding runs up to AheadBudgetTicks ahead of the speaker, so end-of-stream is NOT the
                // end of playback. Reporting completion here fired ~1 s early: sequential playback then
                // started the next item and cut the last second of every track. Wait until the device has
                // actually played everything handed to it — an empty BufferedWaveProvider only means WASAPI
                // has taken the data, about one device period before it is heard (audit C-33). Waits
                // indefinitely while paused; abandoned on Stop/seek.
                while (!token.IsCancellationRequested && timeline.ContentTicks < timeline.EnqueuedContentTicks)
                {
                    if (audioClock.IsFaulted) throw OutputLost(audioClock); // ContentTicks reads the position, which detects a stopped output
                    Thread.Sleep(10);
                }
                if (token.IsCancellationRequested) return;
                PlaybackCompleted?.Invoke();
                return;
            }
            var trimmed = PcmTrim.ToTarget(decoded.Value.Pcm, decoded.Value.TimestampTicks, _seekTargetTicks, source.AudioSampleRate, source.AudioChannels);
            if (trimmed == null) continue; // entirely before the seek target

            // Line the chunk up with the end of the content already queued (file time = _seekBaseTicks +
            // the clock's content time): a gap in the track becomes silence, an overlap is trimmed
            // (audit B-22). Unlike video, audio that arrives late after a stall is NOT dropped — nothing
            // else plays against it, so every bit of the file is heard.
            var pcm = PcmTrim.AlignTo(trimmed.Value.Pcm, trimmed.Value.TimestampTicks, _seekBaseTicks + timeline.EnqueuedContentTicks,
                source.AudioSampleRate, source.AudioChannels);
            if (pcm == null) continue;

            // Pace on what is queued, not on timestamps against the clock: the clock also counts silence
            // it rendered while starved, so after a decode stall a timestamp comparison let decoding run
            // unbounded and overflow the 5 s buffer, silently discarding content (audit B-22).
            while (!token.IsCancellationRequested && audioClock.BufferedDurationTicks > AheadBudgetTicks)
            {
                _ = audioClock.PositionTicks; // reading the position is what detects a stopped output
                // A stopped output never drains: without this the wait would hold forever (audit A-24).
                if (audioClock.IsFaulted) throw OutputLost(audioClock);
                Thread.Sleep(5);
            }
            if (audioClock.IsFaulted) throw OutputLost(audioClock);

            if (token.IsCancellationRequested) return;

            if (_fadeDuration.HasValue)
            {
                _fadeMultiplier = ComputeFadeMultiplier(_seekBaseTicks + timeline.ContentTicks);
                audioClock.Volume = EffectiveVolume;
            }

            timeline.Enqueue(pcm);
            LevelChanged?.Invoke(ComputePeakLevel(pcm));
        }
    }

    /// <summary>Combined fade-in/fade-out volume multiplier (before <see cref="_volume"/> itself is
    /// applied) for a given position within the file — shared by <see cref="RunPlaybackLoopCore"/>'s
    /// per-chunk update and <see cref="TrySeekTo"/>'s own upfront one, so a seek's very first chunk
    /// and every chunk after it compute this identically. Only meaningful when
    /// <see cref="_fadeDuration"/> is set — callers already guard that themselves rather than this
    /// method returning some default for "no fade requested", since that default's correct value
    /// (1.0, i.e. no suppression) would be indistinguishable from "the fade windows just don't reach
    /// this far" without a caller-side check anyway.
    ///
    /// The two ramps combine as <c>min(fadeInMultiplier, fadeOutMultiplier)</c>, not a sum or an
    /// either/or switch — this is what correctly handles a file shorter than
    /// <c>2 * _fadeDuration</c> (the fade-in and fade-out windows overlap): volume never reaches
    /// full even briefly in the middle, which is the audibly correct behavior a real fade
    /// implementation needs, not an edge case this round is skipping. <c>fadeOutMultiplier</c>
    /// itself defaults to 1 (no suppression at all) whenever <see cref="_totalDuration"/> is null —
    /// the same "silently fade-in-only" degradation that field's own doc comment describes.</summary>
    private double ComputeFadeMultiplier(long positionTicks)
    {
        double fadeInMultiplier = Math.Clamp(positionTicks / (double)_fadeDuration!.Value.Ticks, 0.0, 1.0);

        double fadeOutMultiplier = 1.0;
        if (_totalDuration.HasValue)
        {
            long remainingTicks = _totalDuration.Value.Ticks - positionTicks;
            fadeOutMultiplier = Math.Clamp(remainingTicks / (double)_fadeDuration.Value.Ticks, 0.0, 1.0);
        }

        return Math.Min(fadeInMultiplier, fadeOutMultiplier);
    }

    /// <summary>Peak (not RMS) absolute sample value in this chunk, normalized against
    /// <see cref="short.MaxValue"/> — a peak meter reacts more visibly to percussive/transient audio
    /// than an RMS average would, which matters more for "does this look alive" than for accurate
    /// loudness measurement. Assumes 16-bit little-endian PCM and silently ignores a trailing odd
    /// byte, if the chunk length is odd (should never happen for whole-sample PCM chunks, but this
    /// is display-only data, not something worth throwing over).</summary>
    private static float ComputePeakLevel(byte[] pcm)
    {
        short peak = 0;
        int sampleCount = pcm.Length / 2;
        for (int i = 0; i < sampleCount; i++)
        {
            short sample = (short)(pcm[i * 2] | (pcm[i * 2 + 1] << 8));
            short abs = sample == short.MinValue ? short.MaxValue : Math.Abs(sample);
            if (abs > peak) peak = abs;
        }
        return peak / (float)short.MaxValue;
    }

    public void Dispose() => Stop();
}
