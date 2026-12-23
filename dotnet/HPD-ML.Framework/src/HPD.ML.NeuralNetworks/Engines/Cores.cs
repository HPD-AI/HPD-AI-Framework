namespace HPD.ML.NeuralNetworks;

using System.Diagnostics;
using System.Runtime.ExceptionServices;

/// <summary>Where one operation finds its numbers and puts its result.</summary>
/// <param name="A">The first input, if there is one.</param>
/// <param name="B">The second one.</param>
/// <param name="C">The third one.</param>
/// <param name="Result">Whatever is in it is written over.</param>
/// <param name="Scratch">Room to work in, as much as the operation asked for.</param>
/// <param name="All">Only for a <see cref="Chain"/>: the numbers of every step.</param>
internal readonly record struct Places(
    ArraySegment<float> A, ArraySegment<float> B, ArraySegment<float> C, ArraySegment<float> Result, ArraySegment<float> Scratch,
    ArraySegment<float>[]? All = null);

/// <summary>Work in parts that do not need each other.</summary>
internal interface IParts
{
    void Do(in Places places, int part);
}

/// <summary>
/// Shares the parts of an operation between the cores. The calling thread always works too, and does everything
/// itself when no other thread comes to help, so it never waits for a thread that has not started.
/// </summary>
/// <remarks>
/// It has threads of its own. A training step is many short operations, and those of the thread pool come so late that
/// much of the work is done by then. These look out for more work for a moment before they go to sleep.
/// </remarks>
internal static class Cores
{
    // How long a thread looks out before it sleeps. The gaps in a training step are shorter.
    private static readonly long Patience = Stopwatch.Frequency / 5_000;

    /// <summary>How many numbers must be between two places that two cores write to all the time.</summary>
    public const int Apart = 32;

    // The jobs that take helpers now. If there are ever more, those are done without.
    private static readonly Job?[] Open = new Job?[16];

    private static readonly Lock Starting = new();
    private static readonly object Bed = new();
    private static int _news, _asleep;
    private static bool _started;

    [ThreadStatic]
    private static Job[]? _jobs;

    /// <summary>How many there are. No result depends on it, and the tests change it to show that.</summary>
    public static int Count { get; set; } = Environment.ProcessorCount;

    public static void Run(IParts work, int parts, in Places places)
    {
        // A thread has more than one job only when a part shares work again.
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

    private static void Start()
    {
        lock (Starting)
        {
            if (_started)
                return;
            for (int i = 1; i < Environment.ProcessorCount; i++)
                new Thread(Help) { IsBackground = true, Name = "HPD-ML" }.UnsafeStart();
            _started = true;
        }
    }

    /// <summary>What each of the threads does, for as long as the program runs.</summary>
    private static void Help()
    {
        while (true)
        {
            int news = Volatile.Read(ref _news);
            for (int i = 0; i < Open.Length; i++)
                if (Volatile.Read(ref Open[i]) is { } job)
                    job.HelpAt(ref Open[i]);

            for (long since = Stopwatch.GetTimestamp(); Volatile.Read(ref _news) == news && Stopwatch.GetTimestamp() - since < Patience;)
                Thread.SpinWait(10);
            if (Volatile.Read(ref _news) != news)
                continue;
            lock (Bed)
            {
                // First it says that it sleeps and then it looks once more, and Tell does these the other way around.
                // So one of the two always sees the other.
                Interlocked.Increment(ref _asleep);
                while (Volatile.Read(ref _news) == news)
                    Monitor.Wait(Bed);
                Interlocked.Decrement(ref _asleep);
            }
        }
    }

    private static void Tell()
    {
        Interlocked.Increment(ref _news);
        if (Volatile.Read(ref _asleep) > 0)
            lock (Bed)
                Monitor.PulseAll(Bed);
    }

    // It is used again, so that sharing work makes nothing new.
    private sealed class Job
    {
        private IParts? _work;
        private Places _places;
        private int _parts, _next, _unfinished, _seats, _inside;
        private ExceptionDispatchInfo? _error;

        // Only its own thread asks.
        public bool IsFree => _work is null;

        public void Run(IParts work, int parts, in Places places)
        {
            if (!Volatile.Read(ref _started))
                Start();
            (_work, _parts, _places) = (work, parts, places);
            _next = 0;
            _unfinished = parts;
            _seats = Math.Min(parts, Count) - 1;
            int place = 0;
            while (place < Open.Length && Interlocked.CompareExchange(ref Open[place], this, null) is not null)
                place++;
            if (place < Open.Length)
                Tell();

            Work();
            var wait = new SpinWait();
            while (Volatile.Read(ref _unfinished) > 0)
                wait.SpinOnce(sleep1Threshold: -1);

            // Nobody can come in any more, and who is inside finds nothing left to do.
            if (place < Open.Length)
                Interlocked.Exchange(ref Open[place], null);
            while (Volatile.Read(ref _inside) > 0)
                wait.SpinOnce(sleep1Threshold: -1);

            var error = _error;
            (_work, _places, _error) = (null, default, null);
            error?.Throw();
        }

        /// <summary>Does some of the parts, if the job is still open when this thread has come in.</summary>
        public void HelpAt(ref Job? place)
        {
            Interlocked.Increment(ref _inside);
            if (Volatile.Read(ref place) == this && Interlocked.Decrement(ref _seats) >= 0)
                Work();
            Interlocked.Decrement(ref _inside);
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
