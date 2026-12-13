using EveryStage.Terminal.ContentEngine;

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

    public static void Run()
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
    }
}
