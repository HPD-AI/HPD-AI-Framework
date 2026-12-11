using System.Collections.Concurrent;
using HPD.TUI.Core;

namespace HPD.Agent.TUI.Tests.Infrastructure;

/// <summary>A dispatcher with its own thread, like an application's event loop.</summary>
public sealed class TestDispatcher : ITuiDispatcher, IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);
    private readonly BlockingCollection<Action> _queue = new();
    private readonly System.Threading.Thread _thread;
    private int _threadId;

    public TestDispatcher()
    {
        _thread = new System.Threading.Thread(Loop) { IsBackground = true, Name = "test-dispatcher" };
        _thread.Start();
    }

    public int Turns;

    public ConcurrentQueue<Exception> Errors { get; } = new();

    public bool CheckAccess() => System.Environment.CurrentManagedThreadId == Volatile.Read(ref _threadId);

    public void Post(Action callback) => _queue.Add(callback);

    public ValueTask InvokeAsync(Action callback, CancellationToken cancellationToken = default)
        => new(Run(() => { callback(); return true; }));

    public ValueTask InvokeAsync(Func<ValueTask> callback, CancellationToken cancellationToken = default)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Post(() =>
        {
            try
            {
                var pending = callback();
                if (pending.IsCompletedSuccessfully)
                    completion.TrySetResult();
                else
                    pending.AsTask().ContinueWith(task =>
                    {
                        if (task.Exception is { } exception) completion.TrySetException(exception.InnerExceptions);
                        else completion.TrySetResult();
                    }, TaskScheduler.Default);
            }
            catch (Exception exception)
            {
                completion.TrySetException(exception);
            }
        });
        return new ValueTask(completion.Task);
    }

    /// <summary>Runs <paramref name="read"/> on the dispatcher and returns its result.</summary>
    public Task<T> Run<T>(Func<T> read)
    {
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        Post(() =>
        {
            try { completion.TrySetResult(read()); }
            catch (Exception exception) { completion.TrySetException(exception); }
        });
        return completion.Task.WaitAsync(Timeout);
    }

    /// <summary>Runs <paramref name="action"/> on the dispatcher.</summary>
    public Task Run(Action action) => Run(() => { action(); return true; });

    /// <summary>Waits until <paramref name="condition"/>, read on the dispatcher, holds.</summary>
    public async Task WaitUntilAsync(Func<bool> condition, string because, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? Timeout);
        while (true)
        {
            if (await Run(condition))
                return;
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException($"Timed out waiting until {because}.");
            await Task.Delay(20);
        }
    }

    public void Dispose() => _queue.CompleteAdding();

    private void Loop()
    {
        Volatile.Write(ref _threadId, System.Environment.CurrentManagedThreadId);
        foreach (var action in _queue.GetConsumingEnumerable())
        {
            Interlocked.Increment(ref Turns);
            try
            {
                action();
            }
            catch (Exception exception)
            {
                Errors.Enqueue(exception);
            }
        }
    }
}
