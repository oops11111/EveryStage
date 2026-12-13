using System.Reflection;
using EveryStage.Terminal.ContentEngine;
using EveryStage.Terminal.Data;
using EveryStage.Terminal.Playback;

internal static class PlaybackWorkerTests
{
    private sealed class Resource(bool throwOnDispose = false) : IDisposable
    {
        private int _count;
        public int Count => Volatile.Read(ref _count);

        public void Dispose()
        {
            Interlocked.Increment(ref _count);
            if (throwOnDispose) throw new IOException("Simulated device cleanup failure");
        }
    }

    // Inject a failure into the existing event queue without opening a file or audio endpoint.
    // The test synchronization context drains posted callbacks in FIFO order at Task.Yield.
    public static async Task RunAsync()
    {
        var source = new Resource();
        var clock = new Resource();
        var normal = new PlaybackWorker("Normal stop", source, clock, token => token.WaitHandle.WaitOne());
        normal.Start();
        if (!normal.Stop() || source.Count != 0 || clock.Count != 0)
            throw new InvalidOperationException("Successful join must leave the reader and clock with the controller.");

        foreach (bool fault in new[] { false, true })
        {
            var oldSource = new Resource();
            var oldClock = new Resource(fault);
            using var release = new ManualResetEventSlim();
            using var entered = new ManualResetEventSlim();
            var stuck = new PlaybackWorker("Delayed reader", oldSource, oldClock, _ =>
            {
                entered.Set();
                release.Wait();
            });
            stuck.Start();
            try
            {
                if (!entered.Wait(3000) || stuck.Stop(TimeSpan.FromMilliseconds(30)))
                    throw new InvalidOperationException("Expected a bounded timeout on the blocked reader.");
                if (oldSource.Count != 0 || oldClock.Count != 0)
                    throw new InvalidOperationException("Resources released while the decoder was still reading.");
            }
            finally { release.Set(); }

            if (!SpinWait.SpinUntil(() => oldSource.Count != 0, 3000)
                || oldClock.Count != 1 || oldSource.Count != 1)
                throw new InvalidOperationException("Late exit must release both resources once, even if the clock throws.");
        }
        Console.WriteLine("PASS: playback worker ownership, timeout and delayed cleanup");

        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        foreach (string scenario in new[] { "current", "stop", "seek", "dispose" })
        {
            var store = new MusicLibraryStore(Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".json"));
            using var music = new MusicChannel(store);
            var audio = (AudioContentController)typeof(MusicChannel).GetField("_audio", flags)!.GetValue(music)!;
            var failure = (Action<Exception>)typeof(AudioContentController)
                .GetField(nameof(AudioContentController.PlaybackFailed), flags)!.GetValue(audio)!;
            failure(new IOException("simulated read failure"));
            switch (scenario)
            {
                case "stop": music.Stop(); break;
                case "seek":
                    // A seek replaces the worker, but keeps the same track.
                    typeof(AudioContentController).GetField("_playbackGeneration", flags)!
                        .SetValue(audio, audio.PlaybackGeneration + 1);
                    break;
                case "dispose": music.Dispose(); break;
            }
            await Task.Yield();
            if ((music.LastError != null) != (scenario == "current"))
                throw new InvalidOperationException($"Music callback routed incorrectly after {scenario}.");
        }
        Console.WriteLine("PASS: music callbacks follow the current track, worker and channel lifetime");
    }
}
