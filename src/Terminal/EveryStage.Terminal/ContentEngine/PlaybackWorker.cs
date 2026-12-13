using System.Diagnostics;

namespace EveryStage.Terminal.ContentEngine;

/// <summary>Single-use decoder thread. Only a failed join transfers ownership of the
/// clock and reader to the worker. Cleanup never looks at the controller's next file.</summary>
internal sealed class PlaybackWorker
{
    private readonly CancellationTokenSource _stop = new();
    private readonly TaskCompletionSource _finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Thread _thread;
    private readonly IDisposable _source;
    private readonly IDisposable? _clock;

    public PlaybackWorker(string name, IDisposable source, IDisposable? clock, Action<CancellationToken> run)
    {
        _source = source;
        _clock = clock;
        _thread = new Thread(() =>
        {
            try { run(_stop.Token); }
            finally { _finished.SetResult(); }
        }) { Name = name, IsBackground = true };
    }

    public bool IsCurrent => Thread.CurrentThread == _thread;

    public void Start()
    {
        try { _thread.Start(); }
        catch { _stop.Dispose(); throw; }
    }

    public bool Stop(TimeSpan? timeout = null)
    {
        _stop.Cancel();
        if (!IsCurrent && BoundedJoin.Join(_thread, _thread.Name!, timeout))
        {
            _stop.Dispose();
            return true;
        }

        // No blocked pool thread or polling timer if the native read never returns.
        _ = _finished.Task.ContinueWith(_ =>
        {
            Release(_clock);
            Release(_source);
            _stop.Dispose();
        }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        return false;
    }

    private static void Release(IDisposable? resource)
    {
        try { resource?.Dispose(); }
        catch (Exception ex) { Trace.WriteLine($"EveryStage: deferred playback cleanup failed: {ex}"); }
    }
}
