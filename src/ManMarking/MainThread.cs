using System.Collections.Concurrent;

namespace ManMarking;

/// <summary>
/// Work queue for the game's main thread. IL2CPP objects must never be touched from the HTTP
/// thread; it enqueues lambdas here and awaits the result. Drained by CommandRunner.Pump, which runs
/// every frame through the GamePlugin.Tick hook.
/// While FM is minimized the main thread barely ticks, so callers give up after a timeout and the
/// queued item then skips its body: stale work must never run in a burst after restore.
/// </summary>
internal static class MainThread
{
    static readonly ConcurrentQueue<Func<bool>> Queue = new();   // returns false if skipped
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Run f on the main thread. Faults with TimeoutException if it hasn't started within timeout
    /// (default 5 s; Timeout.InfiniteTimeSpan = wait forever). Once started, it always runs to the end.
    /// </summary>
    public static Task<T> Run<T>(Func<T> f, TimeSpan? timeout = null)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var state = new int[1];   // 0 queued, 1 started, 2 abandoned by the caller
        var t = timeout ?? DefaultTimeout;
        if (t != Timeout.InfiniteTimeSpan)
        {
            var cts = new CancellationTokenSource(t);
            cts.Token.Register(() =>
            {
                if (Interlocked.CompareExchange(ref state[0], 2, 0) == 0)
                    tcs.TrySetException(new TimeoutException($"FM's main thread did not respond within {t.TotalSeconds:0.#} s (minimized?)"));
            });
            tcs.Task.ContinueWith(_ => cts.Dispose(), TaskScheduler.Default);
        }
        Queue.Enqueue(() =>
        {
            if (Interlocked.CompareExchange(ref state[0], 1, 0) != 0) return false;   // caller gave up: skip
            try { tcs.SetResult(f()); }
            catch (Exception e) { tcs.SetException(e); }
            return true;
        });
        return tcs.Task;
    }

    public static Task Run(Action a, TimeSpan? timeout = null) => Run(() => { a(); return true; }, timeout);

    /// <summary>Main thread only.</summary>
    public static void Drain()
    {
        // Bound the work per frame (Pump may run several times a frame) so a burst of requests can't
        // stall one; an item may start a binding job.
        var frame = UnityEngine.Time.frameCount;
        if (frame != _frame) { _frame = frame; _budget = 4; }
        while (_budget > 0 && Queue.TryDequeue(out var a)) if (a()) _budget--;   // skipped items are free
    }

    static int _frame = -1, _budget;
}
