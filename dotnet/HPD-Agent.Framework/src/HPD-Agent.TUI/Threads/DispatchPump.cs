using System.Collections.Concurrent;
using HPD.TUI.Core;

namespace HPD.Agent.TUI;

/// <summary>
/// Moves work onto the dispatcher in order. Items queued while a post is pending are taken by that post, so a burst of
/// events becomes one dispatcher turn. A dispatcher that is not running yet is retried until it runs.
/// </summary>
internal sealed class DispatchPump
{
    private const int MaxItemsPerTurn = 512;
    private const int HighWater = 8_192;
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(25);

    private readonly ConcurrentQueue<object> _items = new();
    private readonly ITuiDispatcher _dispatcher;
    private readonly Action<IReadOnlyList<object>> _drain;
    private readonly CancellationToken _stopping;
    private int _scheduled;

    internal DispatchPump(ITuiDispatcher dispatcher, Action<IReadOnlyList<object>> drain, CancellationToken stopping)
    {
        _dispatcher = dispatcher;
        _drain = drain;
        _stopping = stopping;
    }

    /// <summary>Queues an item for the next dispatcher turn.</summary>
    internal void Enqueue(object item)
    {
        _items.Enqueue(item);
        Schedule();
    }

    /// <summary>Waits while the dispatcher is far behind, so a fast reader does not queue without bound.</summary>
    internal async ValueTask WaitForRoomAsync(CancellationToken cancellationToken)
    {
        while (_items.Count >= HighWater)
            await Task.Delay(10, cancellationToken).ConfigureAwait(false);
    }

    private void Schedule()
    {
        if (Interlocked.CompareExchange(ref _scheduled, 1, 0) == 0)
            Post();
    }

    private void Post()
    {
        if (_stopping.IsCancellationRequested)
            return;
        try
        {
            _dispatcher.Post(Run);
        }
        catch (ObjectDisposedException)
        {
        }
        catch (InvalidOperationException)
        {
            // The application loop has not started yet.
            _ = RetryAsync();
        }
    }

    private async Task RetryAsync()
    {
        try
        {
            await Task.Delay(RetryDelay, _stopping).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        Post();
    }

    private void Run()
    {
        Volatile.Write(ref _scheduled, 0);
        if (_stopping.IsCancellationRequested)
            return;
        var items = new List<object>(Math.Min(_items.Count, MaxItemsPerTurn));
        while (items.Count < MaxItemsPerTurn && _items.TryDequeue(out var item))
            items.Add(item);
        try
        {
            if (items.Count > 0)
                _drain(items);
        }
        finally
        {
            if (!_items.IsEmpty)
                Schedule();
        }
    }
}
