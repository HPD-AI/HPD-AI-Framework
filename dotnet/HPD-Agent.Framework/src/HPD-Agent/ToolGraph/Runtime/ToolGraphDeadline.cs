namespace HPD.Agent.ToolGraph;

/// <summary>
/// The plan's deadline (048 9.10): a cancellation that fires once <c>timeout</c> of running time has passed, and that does not run
/// while paused. Graph's own execution timeout cannot be paused, so the plan enforces its deadline here and hands Graph the
/// token (the compiled graph's <c>ExecutionTimeout</c> is not given to Graph).
/// </summary>
internal sealed class ToolGraphDeadline : IDisposable
{
    // CancelAfter takes at most uint.MaxValue - 1 ms.
    private static readonly TimeSpan Longest = TimeSpan.FromMilliseconds(uint.MaxValue - 1);

    private readonly TimeProvider _time;
    private readonly CancellationTokenSource _expiry;
    private readonly CancellationTokenSource _source;
    private readonly object _gate = new();
    private TimeSpan _remaining;
    private long _runningSince;
    private bool _paused;
    private bool _disposed;

    /// <param name="timeout">How much running time the plan has.</param>
    /// <param name="cancellationToken">The caller's token: cancelling it cancels <see cref="Token"/> too,.</param>
    /// <param name="used">Active running time the plan used before this run: a resumed plan has what it had left, whatever the downtime was.</param>
    /// <param name="time">The clock the running time is measured with; the system's by default.</param>
    public ToolGraphDeadline(TimeSpan timeout, CancellationToken cancellationToken, TimeSpan used = default, TimeProvider? time = null)
    {
        _time = time ?? TimeProvider.System;
        _expiry = new CancellationTokenSource(Timeout.InfiniteTimeSpan, _time);
        _source = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _expiry.Token);
        _limit = timeout;
        _remaining = timeout - used;
        Start();
    }

    private readonly TimeSpan _limit;

    /// <summary>The active running time used so far, from the plan's first start on: what a checkpoint records. Paused time is not in it.</summary>
    public TimeSpan Active
    {
        get
        {
            lock (_gate)
            {
                var remaining = _paused || _disposed ? _remaining : _remaining - _time.GetElapsedTime(_runningSince);
                var used = _limit - remaining;
                return used < TimeSpan.Zero ? TimeSpan.Zero : used > _limit ? _limit : used;
            }
        }
    }

    /// <summary>Cancelled by the deadline or by the caller's token (the caller tells the two apart: its own token is cancelled in the second case).</summary>
    public CancellationToken Token => _source.Token;

    /// <summary>Stops the clock; the time left is kept. No effect when already paused.</summary>
    public void Pause()
    {
        lock (_gate)
        {
            if (_disposed || _paused) return;
            _paused = true;
            _remaining -= _time.GetElapsedTime(_runningSince);
            _expiry.CancelAfter(Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>Starts the clock again with the time that was left. No effect when running.</summary>
    public void Resume()
    {
        lock (_gate)
        {
            if (_disposed || !_paused) return;
            _paused = false;
            Start();
        }
    }

    private void Start()
    {
        _runningSince = _time.GetTimestamp();
        if (_remaining <= TimeSpan.Zero)
            _expiry.Cancel();
        else
            _expiry.CancelAfter(_remaining < Longest ? _remaining : Longest);
    }

    public void Dispose()
    {
        // The clock stops here: a checkpoint of a step that ends after the plan still reads the time the plan used.
        lock (_gate)
        {
            if (!_disposed && !_paused)
                _remaining -= _time.GetElapsedTime(_runningSince);
            _disposed = true;
        }
        _source.Dispose();
        _expiry.Dispose();
    }
}

/// <summary>
/// The approval waits of the calls of one plan, as the permission middleware reports them (<see cref="IPlanInvocationScope.WatchApprovalWaits"/>).
/// The clock of the plan's deadline does not run while ANY wait of the plan is open (several concurrent waits pause it once, and it
/// starts again when the last one ends); with <see cref="ToolGraphSettings.CountApprovalWaits"/> it never pauses. When the plan runs as a
/// background operation the operation shows <c>InputRequired</c> while a wait is open (the same transition a parent question makes).
/// </summary>
internal sealed class ToolGraphApprovalWaits(ToolGraphDeadline? pausable, Func<bool, ValueTask>? waiting)
{
    private readonly object _gate = new();
    private readonly SemaphoreSlim _transition = new(1, 1);
    private int _open;
    private bool _closed;

    /// <summary>How many waits are open now.</summary>
    public int Open
    {
        get { lock (_gate) return _open; }
    }

    /// <summary>A wait started (<paramref name="started"/>) or ended.</summary>
    public async ValueTask ChangedAsync(bool started)
    {
        bool edge;
        lock (_gate)
        {
            if (_closed)
                return;
            if (started)
                edge = ++_open == 1;
            else if (_open == 0)
                return;
            else
                edge = --_open == 0;
            if (edge)
            {
                if (started) pausable?.Pause(); else pausable?.Resume();
            }
        }
        if (!edge || waiting is null)
            return;
        await ShowAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// The plan is over: waits still open (a call whose approval the plan stopped waiting for) are no longer reported, and the state
    /// shown goes back to running, so the operation can complete.
    /// </summary>
    public async ValueTask CloseAsync()
    {
        bool shown;
        lock (_gate)
        {
            shown = _open > 0;
            _closed = true;
            _open = 0;
        }
        if (shown && waiting is not null)
            await ShowAsync().ConfigureAwait(false);
    }

    // The state shown follows what is open when the turn comes, so quick start/end pairs cannot leave it stale.
    private async ValueTask ShowAsync()
    {
        await _transition.WaitAsync().ConfigureAwait(false);
        try
        {
            await waiting!(Open > 0).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is InvalidOperationException or ObjectDisposedException)
        {
            // The operation is already finished (or cancelling): there is no state to show.
        }
        finally
        {
            _transition.Release();
        }
    }
}
