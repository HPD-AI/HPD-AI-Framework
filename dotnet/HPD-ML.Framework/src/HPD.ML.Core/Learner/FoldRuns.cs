namespace HPD.ML.Core;

using System.Runtime.ExceptionServices;
using HPD.ML.Abstractions;

/// <summary>
/// Trains folds at the same time, so that a caller cannot tell it from one after the other except by the time it takes:
/// the error is that of the first fold that fails, and the progress events are told fold by fold, none of a fold after
/// the failed one.
/// </summary>
internal sealed class FoldRuns
{
    private readonly Lock _gate = new();
    private readonly List<Action>[] _held; // events not yet told
    private readonly bool[] _done;
    private readonly Exception?[] _errors;
    private readonly CancellationTokenSource[] _stops;
    private int _head; // the fold whose events are told now
    private bool _telling; // only one thread tells, and it holds no lock while it does

    private readonly Func<int, InvalidOperationException, Exception> _describe;

    private FoldRuns(int folds, Func<int, InvalidOperationException, Exception> describe, CancellationToken ct)
    {
        _describe = describe;
        _held = [.. Enumerable.Range(0, folds).Select(_ => new List<Action>())];
        _done = new bool[folds];
        _errors = new Exception?[folds];
        _stops = [.. Enumerable.Range(0, folds).Select(_ => CancellationTokenSource.CreateLinkedTokenSource(ct))];
    }

    /// <param name="progress">Where the fits report.</param>
    /// <param name="run">Trains one fold.</param>
    /// <param name="describe">Makes the error of a fold whose observer threw while another thread told it.</param>
    public static T[] Together<T>(
        int folds, int atOnce, ProgressSubject progress, Func<int, CancellationToken, T> run,
        Func<int, InvalidOperationException, Exception> describe, CancellationToken ct)
    {
        var runs = new FoldRuns(folds, describe, ct);
        var results = new T[folds];
        int next = -1;
        try
        {
            // Threads of their own: a fold is long and may wait, which would hold up the thread pool, and with a busy
            // pool fewer folds than asked for would run. The calling thread is one of them.
            var others = Enumerable.Range(0, atOnce - 1).Select(_ => new Thread(Work) { Name = "HPD-ML fold" }).ToList();
            try
            {
                others.ForEach(thread => thread.Start());
                Work();
            }
            finally
            {
                foreach (var thread in others.Where(t => (t.ThreadState & ThreadState.Unstarted) == 0))
                    thread.Join();
            }

            void Work()
            {
                for (int f; (f = Interlocked.Increment(ref next)) < folds;)
                {
                    int fold = f;
                    try
                    {
                        using (progress.Hold(tell => runs.Report(fold, tell)))
                            results[fold] = run(fold, runs._stops[fold].Token);
                    }
                    catch (Exception error)
                    {
                        runs.Fail(fold, error);
                    }
                    runs.End(fold);
                }
            }
        }
        finally
        {
            foreach (var stop in runs._stops)
                stop.Dispose();
        }

        ct.ThrowIfCancellationRequested();
        if (Array.Find(runs._errors, e => e is not null) is { } first)
            ExceptionDispatchInfo.Throw(first);
        return results;
    }

    /// <summary>The first error of a fold counts. The folds after it are stopped, those before it go on.</summary>
    private void Fail(int fold, Exception error)
    {
        lock (_gate)
            _errors[fold] ??= error;
        for (int f = fold + 1; f < _stops.Length; f++)
            _stops[f].Cancel();
    }

    private void Report(int fold, Action tell)
    {
        lock (_gate)
        {
            _held[fold].Add(tell);
            if (fold != _head || _telling)
                return;
            _telling = true;
        }
        Tell(own: fold);
    }

    private void End(int fold)
    {
        lock (_gate)
        {
            _done[fold] = true;
            if (fold != _head || _telling)
                return;
            _telling = true;
        }
        Tell(own: -1);
    }

    /// <param name="own">The fold that the calling thread trains: what an observer of its events throws goes to its fit.</param>
    private void Tell(int own)
    {
        while (true)
        {
            int head;
            Action[] events;
            lock (_gate)
            {
                head = _head;
                if (_held[head].Count == 0)
                {
                    // Nothing after a fold that failed is ever told.
                    if (_done[head] && _errors[head] is null && head < _done.Length - 1)
                    {
                        _head++;
                        continue;
                    }
                    _telling = false;
                    return;
                }
                events = [.. _held[head]];
                _held[head].Clear();
            }

            try
            {
                foreach (var tell in events)
                    tell();
            }
            catch (Exception error)
            {
                if (head == own)
                {
                    lock (_gate)
                        _telling = false;
                    throw;
                }
                Fail(head, error is InvalidOperationException invalid ? _describe(head, invalid) : error);
            }
        }
    }
}
