using HPD.Agent.Hosting.Data;
using HPD.Agent.Hosting.Lifecycle;

namespace HPD.Agent.TUI.Threads;

/// <summary>
/// One agent thread for an app: it observes the thread through the hosting services and folds its events into
/// <see cref="Projection"/> on the app's dispatcher, and reconnects when observation fails. <see cref="Actions"/>
/// writes to it.
/// </summary>
/// <remarks>
/// <para>
/// Opening reads the thread's history, then its state (the running execution and the requests waiting, the subagents'
/// included) at the point the history reached, then its live events. After a reconnect, reading resumes after the last
/// event applied; a message still open is read again from its start, and nothing is applied twice.
/// </para>
/// <para>
/// Events are read off the dispatcher and applied on it in batches: everything that arrived while a dispatcher turn was
/// pending is applied in that turn, and <see cref="Changed"/> is raised once for it. A listener that throws is disabled
/// and reported through <see cref="Faulted"/>; the others keep running.
/// </para>
/// </remarks>
public sealed class AgentThread : IAsyncDisposable
{
    private static readonly TimeSpan InitialBackoff = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(5);

    private readonly HPDAgentHostingServices _services;
    private readonly IThreadDispatcher _dispatcher;
    private readonly AgentThreadOptions _options;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _switchGate = new(1, 1);
    private readonly DispatchPump _pump;
    private readonly object _listenerGate = new();
    private Listener[] _listeners = [];
    private volatile ThreadTarget _target;
    private int _generation;
    private FeedRun? _feed;
    private int _disposed;

    private AgentThread(HPDAgentHostingServices services, IThreadDispatcher dispatcher, ThreadTarget target, AgentThreadOptions options)
    {
        _services = services;
        _dispatcher = dispatcher;
        _target = target;
        _options = options;
        Projection = new ThreadProjection(new ThreadProjectionOptions { Extensions = options.Extensions })
        {
            Thread = target.Key
        };
        Projection.Changed += OnProjectionChanged;
        Projection.ExtensionFaulted += (_, exception) => RaiseFault(new AgentThreadFault(AgentThreadFaultKind.Handler, exception));
        _pump = new DispatchPump(dispatcher, Drain, _lifetime.Token);
        Actions = new AgentActions(this);
    }

    /// <summary>
    /// Opens a thread. An existing thread is observed at once; a draft is observed once its first submit creates it.
    /// </summary>
    /// <param name="services">The hosting services the thread reads and writes through.</param>
    /// <param name="dispatcher">The dispatcher events are applied on.</param>
    /// <param name="target">The thread to show.</param>
    /// <param name="options">Observation settings.</param>
    /// <param name="cancellationToken">Cancels opening.</param>
    /// <exception cref="InvalidOperationException">The target thread does not exist.</exception>
    public static async Task<AgentThread> OpenAsync(
        HPDAgentHostingServices services,
        IThreadDispatcher dispatcher,
        ThreadTarget target,
        AgentThreadOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(dispatcher);
        ArgumentNullException.ThrowIfNull(target);
        options ??= new AgentThreadOptions();
        if (!Enum.IsDefined(options.Hierarchy))
            throw new ArgumentOutOfRangeException(nameof(options), options.Hierarchy, "Unknown agent event hierarchy.");

        if (target.Key is { } key)
        {
            var found = await services.Threads.GetThreadAsync(key.SessionId, key.ThreadId, cancellationToken).ConfigureAwait(false);
            if (found.Status != AgentServiceStatus.Success)
                throw new InvalidOperationException($"Thread '{key.SessionId}/{key.ThreadId}' was not found.");
        }

        var thread = new AgentThread(services, dispatcher, target, options);
        if (target.Key is not null)
        {
            await thread._switchGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                thread.StartFeedLocked(target, reset: false);
            }
            finally
            {
                thread._switchGate.Release();
            }
        }
        return thread;
    }

    /// <summary>The thread shown: a draft until the first submit, then the existing thread.</summary>
    public ThreadTarget Target => _target;

    /// <summary>The thread's key; null while it is a draft.</summary>
    public ThreadKey? Key => _target.Key;

    /// <summary>The thread's state. Read it on the dispatcher.</summary>
    public ThreadProjection Projection { get; }

    /// <summary>Writes to the thread: submit, cancel, answer, and thread changes.</summary>
    public AgentActions Actions { get; }

    /// <summary>The dispatcher events are applied on.</summary>
    public IThreadDispatcher Dispatcher => _dispatcher;

    /// <summary>
    /// Raised on the dispatcher after events were applied, with what changed. A listener that throws is disabled and
    /// reported through <see cref="Faulted"/>.
    /// </summary>
    public event Action<ThreadChangeSet>? Changed
    {
        add
        {
            if (value is null)
                return;
            lock (_listenerGate)
                _listeners = [.. _listeners, new Listener(value)];
        }
        remove
        {
            if (value is null)
                return;
            lock (_listenerGate)
            {
                var index = Array.FindLastIndex(_listeners, listener => listener.Handler == value);
                if (index >= 0)
                    _listeners = [.. _listeners[..index], .. _listeners[(index + 1)..]];
            }
        }
    }

    /// <summary>Raised on the dispatcher when a listener, the observation or a request fails.</summary>
    public event Action<AgentThreadFault>? Faulted;

    /// <summary>Whether the thread's events are arriving. Read and changed on the dispatcher.</summary>
    public AgentThreadFeed Feed { get; private set; } = AgentThreadFeed.Idle;

    /// <summary>Raised on the dispatcher when <see cref="Feed"/> changes.</summary>
    public event Action<AgentThreadFeed>? FeedChanged;

    internal HPDAgentHostingServices Services => _services;

    internal CancellationToken Lifetime => _lifetime.Token;

    /// <summary>Raised once when the thread is disposed.</summary>
    internal event Action? Disposing;

    /// <summary>Stops observing the thread. Execution is not affected.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        try
        {
            Disposing?.Invoke();
        }
        catch (Exception)
        {
            // Disposal continues whatever a listener does.
        }
        await _lifetime.CancelAsync().ConfigureAwait(false);
        await _switchGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopFeedLocked().ConfigureAwait(false);
        }
        finally
        {
            _switchGate.Release();
        }
        lock (_listenerGate)
            _listeners = [];
    }

    /// <summary>Returns the thread's key, creating its session and thread first when it is a draft.</summary>
    internal async Task<AgentServiceResult<ThreadKey>> EnsureThreadAsync(CancellationToken cancellationToken)
    {
        if (_target.Key is { } existing)
            return AgentServiceResult<ThreadKey>.Success(existing);
        await _switchGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            var target = _target;
            if (target.Key is { } key)
                return AgentServiceResult<ThreadKey>.Success(key);
            var created = await CreateSessionThreadAsync(cancellationToken).ConfigureAwait(false);
            if (created.Status != AgentServiceStatus.Success || created.Value is null)
                return AgentResults.Fail<ThreadDto, ThreadKey>(created);
            var thread = created.Value;
            // The draft's optimistic message stays: the thread it was sent to is this one.
            StartFeedLocked(ThreadTarget.Existing(thread.SessionId, thread.Id, target.AgentId), reset: false);
            return AgentServiceResult<ThreadKey>.Success(new ThreadKey(thread.SessionId, thread.Id));
        }
        finally
        {
            _switchGate.Release();
        }
    }

    /// <summary>Creates a session and returns its first thread.</summary>
    internal async Task<AgentServiceResult<ThreadDto>> CreateSessionThreadAsync(CancellationToken cancellationToken)
    {
        var session = await _services.Sessions.CreateSessionAsync(null, cancellationToken).ConfigureAwait(false);
        if (session.FirstThreadId is { } firstThreadId)
        {
            var first = await _services.Threads.GetThreadAsync(session.Id, firstThreadId, cancellationToken)
                .ConfigureAwait(false);
            if (first.Status == AgentServiceStatus.Success && first.Value is not null)
                return first;
        }
        // A session service that does not create a thread with the session.
        return await _services.Threads.CreateThreadAsync(
                session.Id,
                new CreateThreadRequest(string.Empty, null, null, null),
                cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Shows another thread: stops the feed, starts the projection again and observes the new thread.</summary>
    internal async Task<AgentServiceResult> SwitchAsync(ThreadTarget target, CancellationToken cancellationToken)
    {
        if (target.Key is { } key)
        {
            var found = await _services.Threads.GetThreadAsync(key.SessionId, key.ThreadId, cancellationToken).ConfigureAwait(false);
            if (found.Status != AgentServiceStatus.Success)
                return new AgentServiceResult(found.Status, found.ErrorCode, found.ErrorMessage, found.ErrorMessages);
        }

        await _switchGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            await StopFeedLocked().ConfigureAwait(false);
            StartFeedLocked(target, reset: true);
        }
        finally
        {
            _switchGate.Release();
        }
        return AgentServiceResult.Success;
    }

    /// <summary>Runs <paramref name="read"/> on the dispatcher after everything queued before it.</summary>
    internal Task<T> RunOnDispatcherAsync<T>(Func<T> read)
    {
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pump.Enqueue(new ActionItem(-1, () =>
        {
            try
            {
                completion.TrySetResult(read());
            }
            catch (Exception exception)
            {
                completion.TrySetException(exception);
            }
        }));
        return completion.Task;
    }

    /// <summary>
    /// Completes with <paramref name="result"/> on the dispatcher, after everything queued before it, so the
    /// projection already shows what happened up to then.
    /// </summary>
    internal Task<T> CompleteOnDispatcherAsync<T>(Task<T> result)
    {
        var completion = new TaskCompletionSource<T>();
        result.ContinueWith(
            finished => _pump.Enqueue(new ActionItem(-1, () =>
            {
                if (finished.IsCanceled)
                    completion.TrySetCanceled();
                else if (finished.Exception is { } exception)
                    completion.TrySetException(exception.InnerExceptions);
                else
                    completion.TrySetResult(finished.Result);
            }, Always: true)),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        return completion.Task;
    }

    /// <summary>Reports a failure on the dispatcher.</summary>
    internal void ReportFault(AgentThreadFault fault)
    {
        if (_dispatcher.CheckAccess())
            RaiseFault(fault);
        else
            _pump.Enqueue(new ActionItem(-1, () => RaiseFault(fault)));
    }

    private void RaiseFault(AgentThreadFault fault)
    {
        try
        {
            Faulted?.Invoke(fault);
        }
        catch (Exception)
        {
            // A failing fault listener must not stop the thread.
        }
    }

    private void OnProjectionChanged(ThreadChangeSet changes)
    {
        foreach (var listener in Volatile.Read(ref _listeners))
        {
            if (listener.Disabled)
                continue;
            try
            {
                listener.Handler(changes);
            }
            catch (Exception exception)
            {
                listener.Disabled = true;
                RaiseFault(new AgentThreadFault(AgentThreadFaultKind.Handler, exception));
            }
        }
    }

    private void StartFeedLocked(ThreadTarget target, bool reset)
    {
        var generation = Interlocked.Increment(ref _generation);
        _target = target;
        _pump.Enqueue(new ActionItem(generation, () =>
        {
            if (reset)
                Projection.Reset();
            Projection.Thread = target.Key;
            SetFeed(target.Key is null ? AgentThreadFeed.Idle : AgentThreadFeed.Connecting);
        }));
        if (target.Key is not { } key)
            return;
        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _feed = new FeedRun(cancellation, Task.Run(() => RunFeedAsync(key, generation, cancellation.Token)));
    }

    private async Task StopFeedLocked()
    {
        if (_feed is not { } feed)
            return;
        _feed = null;
        await feed.Cancellation.CancelAsync().ConfigureAwait(false);
        try
        {
            await feed.Task.ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The feed reports its own failures.
        }
        feed.Cancellation.Dispose();
    }

    private async Task RunFeedAsync(ThreadKey key, int generation, CancellationToken cancellationToken)
    {
        var cursor = new FeedCursor(_options.LoadHistory);
        var delay = InitialBackoff;
        var reconcile = true;
        while (!cancellationToken.IsCancellationRequested)
        {
            IThreadSetObservation? observation = null;
            try
            {
                var opened = await _services.Streaming
                    .ObserveThreadEventsAsync(key, _options.Hierarchy, cancellationToken)
                    .ConfigureAwait(false);
                if (opened.Status == AgentServiceStatus.NotFound)
                {
                    EnqueueFeed(generation, AgentThreadFeed.Stopped);
                    ReportFault(new AgentThreadFault(
                        AgentThreadFaultKind.Feed,
                        new InvalidOperationException($"Thread '{key.SessionId}/{key.ThreadId}' was not found.")));
                    return;
                }
                if (opened.Status != AgentServiceStatus.Success || opened.Value is null)
                    throw new InvalidOperationException(opened.ErrorMessage ?? $"Observing the thread failed: {opened.Status}.");
                observation = opened.Value;
                EnqueueFeed(generation, AgentThreadFeed.Live);

                // The state is applied where the history reaches the point it was read at: the requests it lists
                // replace those the history leaves open, and later events apply on top.
                var state = await ReadStateAsync(key, cancellationToken).ConfigureAwait(false);
                var stateReconciles = reconcile;
                reconcile = false;
                var head = state?.ObservedCursor.SequenceNumber ?? 0;
                if (state is not null && (head <= 0 || !cursor.HasPosition || cursor.Position(key) >= head))
                {
                    EnqueueState(generation, state, stateReconciles);
                    state = null;
                }

                await foreach (var delivery in observation.ReadAsync(cursor.ResumeFrom(), cancellationToken).ConfigureAwait(false))
                {
                    delay = InitialBackoff;
                    if (state is not null && delivery.IsLive)
                    {
                        EnqueueState(generation, state, stateReconciles);
                        state = null;
                    }
                    var reachesHead = state is not null && delivery.Delivery.Route.Origin == key &&
                        delivery.Delivery.Event.ThreadSequenceNumber >= head;
                    if (cursor.Accept(delivery))
                    {
                        await _pump.WaitForRoomAsync(cancellationToken).ConfigureAwait(false);
                        _pump.Enqueue(new DeliveryItem(generation, key, delivery));
                    }
                    if (reachesHead)
                    {
                        EnqueueState(generation, state!, stateReconciles);
                        state = null;
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (ThreadSetObservationFellBehindException)
            {
                // Resume after the last event read.
                EnqueueFeed(generation, AgentThreadFeed.Reconnecting);
            }
            catch (Exception exception)
            {
                EnqueueFeed(generation, AgentThreadFeed.Reconnecting);
                ReportFault(new AgentThreadFault(AgentThreadFaultKind.Feed, exception));
            }
            finally
            {
                if (observation is not null)
                {
                    try
                    {
                        await observation.DisposeAsync().ConfigureAwait(false);
                    }
                    catch (Exception)
                    {
                        // The observation is abandoned either way.
                    }
                }
            }

            try
            {
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, MaxBackoff.Ticks));
        }
    }

    private async Task<ThreadRuntimeStateDto?> ReadStateAsync(ThreadKey key, CancellationToken cancellationToken)
    {
        var state = await _services.Streaming
            .GetThreadStateAsync(key, _options.Hierarchy, cancellationToken)
            .ConfigureAwait(false);
        if (state.Status == AgentServiceStatus.Success && state.Value is { } value)
            return value;
        ReportFault(new AgentThreadFault(
            AgentThreadFaultKind.Feed,
            new InvalidOperationException(state.ErrorMessage ?? $"Reading the thread's state failed: {state.Status}.")));
        return null;
    }

    private void EnqueueFeed(int generation, AgentThreadFeed feed)
        => _pump.Enqueue(new ActionItem(generation, () => SetFeed(feed)));

    private void SetFeed(AgentThreadFeed feed)
    {
        if (Feed == feed)
            return;
        Feed = feed;
        try
        {
            FeedChanged?.Invoke(feed);
        }
        catch (Exception exception)
        {
            RaiseFault(new AgentThreadFault(AgentThreadFaultKind.Handler, exception));
        }
    }

    private void EnqueueState(int generation, ThreadRuntimeStateDto state, bool reconcile)
        => _pump.Enqueue(new ActionItem(generation, () => Projection.ApplyState(state, reconcile)));

    private void Drain(IReadOnlyList<object> items)
    {
        var batch = Projection.BeginBatch();
        try
        {
            foreach (var item in items)
            {
                switch (item)
                {
                    case ActionItem action when action.Always || action.Generation < 0:
                        // Results and faults run outside the batch, after the changes before them were raised.
                        batch.Dispose();
                        try
                        {
                            action.Action();
                        }
                        finally
                        {
                            batch = Projection.BeginBatch();
                        }
                        break;
                    case ActionItem action:
                        if (action.Generation == Volatile.Read(ref _generation))
                            RunApplying(action.Action, null);
                        break;
                    case DeliveryItem delivery:
                        if (delivery.Generation != Volatile.Read(ref _generation))
                            break;
                        var evt = delivery.Delivery.Delivery.Event;
                        var context = CreateContext(delivery);
                        RunApplying(() => Projection.Apply(evt, context), evt);
                        break;
                }
            }
        }
        finally
        {
            batch.Dispose();
        }
    }

    private void RunApplying(Action apply, AgentEvent? evt)
    {
        try
        {
            apply();
        }
        catch (Exception exception)
        {
            RaiseFault(new AgentThreadFault(AgentThreadFaultKind.Handler, exception, evt));
        }
    }

    private static ThreadEventContext CreateContext(DeliveryItem item) => CreateContext(item.Delivery, item.Anchor);

    internal static ThreadEventContext CreateContext(ThreadSetDelivery delivery, ThreadKey anchorThread)
    {
        var route = delivery.Delivery.Route;
        var path = route.Path;
        var anchor = -1;
        for (var index = 0; index < path.Count; index++)
        {
            if (path[index] == anchorThread)
            {
                anchor = index;
                break;
            }
        }
        var depth = anchor < 0 ? Math.Max(0, path.Count - 1) : path.Count - 1 - anchor;
        return new ThreadEventContext
        {
            Phase = delivery.IsLive ? ThreadEventPhase.Live : ThreadEventPhase.Replay,
            Thread = route.Origin,
            Depth = depth,
            Cursor = delivery.Cursor
        };
    }

    private sealed record FeedRun(CancellationTokenSource Cancellation, Task Task);

    private sealed record ActionItem(int Generation, Action Action, bool Always = false);

    private sealed record DeliveryItem(int Generation, ThreadKey Anchor, ThreadSetDelivery Delivery);

    private sealed class Listener(Action<ThreadChangeSet> handler)
    {
        public Action<ThreadChangeSet> Handler { get; } = handler;

        public bool Disabled { get; set; }
    }

    /// <summary>
    /// What the feed has handed to the dispatcher. A reconnect resumes after it, except that a message still open is
    /// read again from its start: the observation then sends the message's stored text whole, and the events between
    /// its start and the last one handed over are skipped, so nothing is applied twice.
    /// </summary>
    private sealed class FeedCursor(bool loadHistory)
    {
        private readonly Dictionary<(ThreadKey Thread, string MessageId), long> _open = [];
        private ThreadSetCursor _delivered = ThreadSetCursor.Start;

        public bool HasPosition { get; private set; } = loadHistory;

        public long Position(ThreadKey thread) => _delivered[thread].SequenceNumber;

        public ThreadSetReadStart ResumeFrom()
        {
            if (!HasPosition)
                return ThreadSetReadStart.Live;
            var from = _delivered;
            foreach (var ((thread, _), before) in _open)
            {
                if (before < from[thread].SequenceNumber)
                    from = from.With(thread, new ThreadJournalCursor(before));
            }
            return ThreadSetReadStart.After(from);
        }

        public bool Accept(ThreadSetDelivery delivery)
        {
            var evt = delivery.Delivery.Event;
            var sequence = evt.ThreadSequenceNumber;
            if (sequence <= 0)
                return true;
            var origin = delivery.Delivery.Route.Origin;
            if (HasPosition && sequence <= _delivered[origin].SequenceNumber)
                return false;
            switch (evt)
            {
                case TextMessageStartEvent start:
                    _open.TryAdd((origin, start.MessageId), sequence - 1);
                    break;
                case ReasoningMessageStartEvent start:
                    _open.TryAdd((origin, start.MessageId), sequence - 1);
                    break;
                case TextMessageEndEvent end:
                    _open.Remove((origin, end.MessageId));
                    break;
                case ReasoningMessageEndEvent end:
                    _open.Remove((origin, end.MessageId));
                    break;
                case ThreadExecutionFinishedEvent:
                    foreach (var open in _open.Keys.Where(key => key.Thread == origin).ToArray())
                        _open.Remove(open);
                    break;
            }
            _delivered = _delivered.With(origin, new ThreadJournalCursor(sequence));
            HasPosition = true;
            return true;
        }
    }
}

/// <summary>Converts hosting results.</summary>
internal static class AgentResults
{
    internal static AgentServiceResult<TOut> Fail<TIn, TOut>(AgentServiceResult<TIn> result)
        => new(result.Status == AgentServiceStatus.Success ? AgentServiceStatus.NotFound : result.Status,
            default, result.ErrorCode, result.ErrorMessage, result.ErrorMessages);

    internal static AgentServiceResult<TOut> Fail<TOut>(AgentServiceResult result)
        => new(result.Status, default, result.ErrorCode, result.ErrorMessage, result.ErrorMessages);
}
