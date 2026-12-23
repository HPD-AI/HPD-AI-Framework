namespace HPD.ML.NeuralNetworks;

using System.Runtime.ExceptionServices;

/// <summary>Where one operation finds its numbers and puts its result.</summary>
/// <param name="A">The first input, if there is one.</param>
/// <param name="B">The second one.</param>
/// <param name="C">The third one.</param>
/// <param name="Result">Whatever is in it is written over.</param>
/// <param name="Scratch">Room to work in, as much as the operation asked for.</param>
internal readonly record struct Places(
    ArraySegment<float> A, ArraySegment<float> B, ArraySegment<float> C, ArraySegment<float> Result, ArraySegment<float> Scratch);

/// <summary>Work in parts that do not need each other.</summary>
internal interface IParts
{
    void Do(in Places places, int part);
}

/// <summary>
/// Shares the parts of an operation between the cores. The calling thread always works too, and does everything
/// itself when no other thread comes to help, so it never waits for a thread that has not started.
/// </summary>
internal static class Cores
{
    [ThreadStatic]
    private static Job[]? _jobs;

    /// <summary>How many there are. No result depends on it, and the tests change it to show that.</summary>
    public static int Count { get; set; } = Environment.ProcessorCount;

    public static void Run(IParts work, int parts, in Places places)
    {
        // Helpers that came too late may still hold a job. If they hold all of them, the other cores are busy anyway.
        if (parts > 1 && Count > 1 && Array.Find(_jobs ??= [new(), new(), new(), new()], static j => j.IsFree) is { } job)
            job.Run(work, parts, places);
        else
            for (int part = 0; part < parts; part++)
                work.Do(places, part);
    }

    /// <summary>
    /// Does something large, such as reading a photo, for every number below count. If some fail, gives the error of
    /// the lowest one, and its number.
    /// </summary>
    public static (int At, Exception Error)? ForEach(int count, Action<int> action)
    {
        var errors = new Exception?[count];
        Parallel.For(0, count, new ParallelOptions { MaxDegreeOfParallelism = Count }, i =>
        {
            try
            {
                action(i);
            }
            catch (Exception error)
            {
                errors[i] = error;
            }
        });
        return Array.FindIndex(errors, e => e is not null) is >= 0 and var first ? (first, errors[first]!) : null;
    }

    // It is used again, so that sharing work makes nothing new.
    private sealed class Job : IThreadPoolWorkItem
    {
        private IParts? _work;
        private Places _places;
        private int _parts, _next, _unfinished, _helpers;
        private ExceptionDispatchInfo? _error;

        // Not while its own thread is still in a part, which may share work again.
        public bool IsFree => _work is null && Volatile.Read(ref _helpers) == 0;

        public void Run(IParts work, int parts, in Places places)
        {
            (_work, _parts, _places) = (work, parts, places);
            _next = 0;
            _unfinished = parts;
            int helpers = Math.Min(parts, Count) - 1;
            Volatile.Write(ref _helpers, helpers);
            for (int i = 0; i < helpers; i++)
                ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: false);

            Work();
            var wait = new SpinWait();
            while (Volatile.Read(ref _unfinished) > 0)
                wait.SpinOnce(sleep1Threshold: -1);

            var error = _error;
            (_work, _places, _error) = (null, default, null);
            error?.Throw();
        }

        void IThreadPoolWorkItem.Execute()
        {
            Work();
            Interlocked.Decrement(ref _helpers);
        }

        private void Work()
        {
            for (int part; (part = Interlocked.Increment(ref _next) - 1) < _parts;)
            {
                try
                {
                    _work!.Do(_places, part);
                }
                catch (Exception error)
                {
                    _error = ExceptionDispatchInfo.Capture(error);
                }
                Interlocked.Decrement(ref _unfinished);
            }
        }
    }
}
