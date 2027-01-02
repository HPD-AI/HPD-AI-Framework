namespace HPD.ML.LightGBM.Native;

/// <summary>
/// LightGBM keeps num_threads in one variable for the whole process, which every call that takes parameters
/// sets. A booster sizes its buffers per thread by it and later runs as many threads as it then says, so a
/// training with another count writes beyond those buffers and crashes the process. So only trainings with the
/// same count run at the same time. They start in the order they asked, so that none waits forever.
/// </summary>
internal static class NativeThreads
{
    private static readonly object Gate = new();
    private static readonly LinkedList<int> Waiting = new();
    private static int _running, _count;

    // What this thread already holds: a progress observer may train again from inside a training.
    [ThreadStatic] private static int _held;
    [ThreadStatic] private static int _heldCount;

    /// <summary>Whether this thread is inside a training, so that other threads must not be waited for.</summary>
    internal static bool IsHeld => _held > 0;

    /// <summary>Waits until LightGBM can be called with this num_threads. Dispose on the same thread.</summary>
    internal static Lease Use(int numberOfThreads, CancellationToken ct = default)
    {
        int count = Math.Max(numberOfThreads, 0); // 0 and below are all LightGBM's default

        if (_held > 0)
        {
            if (count != _heldCount)
                throw new InvalidOperationException(
                    $"NumberOfThreads is {numberOfThreads}, but this thread is inside a LightGBM training with " +
                    $"{_heldCount}. LightGBM has one thread count for the whole process.");
            _held++;
            return new Lease();
        }

        lock (Gate)
        {
            var turn = Waiting.AddLast(count);
            try
            {
                while (Waiting.First != turn || (_running > 0 && _count != count))
                {
                    ct.ThrowIfCancellationRequested();
                    Monitor.Wait(Gate, 100);
                }
                _count = count;
                _running++;
            }
            finally
            {
                Waiting.Remove(turn);
                Monitor.PulseAll(Gate);
            }
        }

        _held = 1;
        _heldCount = count;
        return new Lease();
    }

    internal readonly struct Lease : IDisposable
    {
        public void Dispose()
        {
            if (--_held > 0) return;
            lock (Gate)
            {
                _running--;
                Monitor.PulseAll(Gate);
            }
        }
    }
}
