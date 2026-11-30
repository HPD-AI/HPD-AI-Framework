#nullable enable

using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace HPD.Media.Sip;

/// <summary>
/// A unit of work run on a <see cref="SipSerialExecutor"/>. Subclass it to post work without a delegate allocation.
/// </summary>
internal abstract class SipWorkItem
{
    /// <summary>
    /// Runs the work on the executor. Work items of one executor never run concurrently, and each finishes (its returned
    /// task completes) before the next starts.
    /// </summary>
    /// <param name="cancellationToken">Cancelled when the executor is being disposed; queued work still runs, with this token cancelled.</param>
    public abstract ValueTask RunAsync(CancellationToken cancellationToken);
}

/// <summary>
/// One serialized asynchronous execution context: a single-reader channel of
/// <see cref="SipWorkItem"/> and one consumer loop. A dialog set's received requests and responses, its timer expiries,
/// and the API calls on it are posted here, so its state changes on one logical thread and its callbacks run in order,
/// never concurrently (pjsip uses a group lock per dialog, <c>pj/sip_dialog.c</c>; libre is single-threaded).
/// </summary>
/// <remarks>
/// <para>
/// <b>Ordering.</b> Items run in the order they entered the queue, whichever method queued them. Items from one producer
/// run in the order that producer queued them; items from producers racing for room run in the order they were admitted.
/// </para>
/// <para>
/// <b>Bounded queue.</b> Items queued with <see cref="TryPost(SipWorkItem)"/>, <see cref="PostAsync(SipWorkItem, CancellationToken)"/>,
/// and <see cref="InvokeAsync(Func{CancellationToken, ValueTask}, CancellationToken)"/> count against <see cref="Capacity"/>
/// until they start; <see cref="TryPost(SipWorkItem)"/> refuses when it is reached (the dialog layer then answers a new
/// request 500 with <c>Retry-After: 1</c>) and the other two wait for room. Items queued with
/// <see cref="PostRequired(SipWorkItem)"/> (responses, ACKs, timer expiries: they stop retransmissions, so they are never
/// refused for queue pressure) and timer expiries do not count and are never refused while the executor runs.
/// </para>
/// <para>
/// <b>Exceptions.</b> An exception from a posted item is reported to the handler given at construction (or through
/// an error log event when there is none) and counted in <see cref="FaultCount"/>; the loop goes on with
/// the next item. An exception from an item run through <c>InvokeAsync</c> goes to its caller instead.
/// <see cref="OperationCanceledException"/> raised after disposal began is not reported.
/// </para>
/// <para>
/// <b>Re-entrancy.</b> <see cref="IsCurrent"/> is true inside a work item, across its awaits, and false once the item has
/// finished. <c>InvokeAsync</c> called from inside a work item runs the delegate inline instead of queuing it, so a work
/// item can call APIs that marshal onto the executor without deadlocking itself.
/// </para>
/// <para>
/// <b>Application callbacks.</b> A work item runs application code (a request handler, a description handler method)
/// through <see cref="RunCallbackAsync{TState}(Func{TState, CancellationToken, ValueTask}, TState, CancellationToken)"/>
/// or <see cref="RunCallback{TState}(Action{TState}, TState)"/>. While the callback runs, the callback and whatever it
/// awaits count as executor work, since the item is waiting for them: a session operation the callback awaits runs inline
/// or starts off the executor instead of queuing behind the item that waits for it. Once the callback returns, work it
/// started and did not finish (<c>Task.Run</c>, an unawaited async method that later resumes, a timer) no longer counts:
/// its session operations queue onto the executor like any other caller's, and wait for their result.
/// </para>
/// <para>
/// <b>Recognizing executor work.</b> Each work item and each callback gets its own scope, carried by an async-local value
/// that flows with the <see cref="ExecutionContext"/>; the scope ends when the item or the callback finishes, and
/// <see cref="IsCurrent"/> holds only inside a scope that has not ended. A copy of the context captured by work that
/// outlives its item or callback therefore stops counting as executor work by itself, without the application having to
/// suppress the context's flow.
/// </para>
/// <para>
/// <b>Disposal.</b> <see cref="DisposeAsync"/> stops admission (posting returns false or throws
/// <see cref="ObjectDisposedException"/>), cancels <see cref="Stopping"/> and every timer, runs the items already queued
/// (each sees the cancelled token, so it can finish its protocol obligations quickly), and then completes
/// <see cref="Completion"/>. Called from inside a work item, it does not wait for the loop (that would wait for itself).
/// </para>
/// <para>
/// <b>Timers.</b> <see cref="CreateTimer"/> creates a <see cref="TimeProvider"/> timer whose expiry is posted onto the
/// executor; a callback that was already queued when the timer is changed or disposed does not run.
/// </para>
/// </remarks>
internal sealed class SipSerialExecutor : IAsyncDisposable
{
    private static readonly AsyncLocal<WorkScope?> Current = new();

    private readonly Channel<Entry> channel;
    private readonly SemaphoreSlim room;
    private readonly CancellationTokenSource stopping = new();
    private readonly TimeProvider timeProvider;
    private readonly Action<Exception>? unhandledException;
    private readonly ILogger logger;
    private readonly Task loop;
    private readonly Lock timersGate = new();
    private readonly HashSet<SerialTimer> timers = [];
    private int disposed;
    private long faults;
    private long processed;

    /// <summary>Creates an executor and starts its consumer loop.</summary>
    /// <param name="capacity">How many bounded items may wait; at least 1 (<c>DialogQueueCapacity</c>, 256).</param>
    /// <param name="timeProvider">The clock for <see cref="CreateTimer"/>.</param>
    /// <param name="unhandledException">Receives exceptions from posted items, or null to log them as errors.</param>
    /// <param name="logger">The logger of faults no handler takes, or null for none.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="capacity"/> is below 1.</exception>
    public SipSerialExecutor(int capacity, TimeProvider timeProvider, Action<Exception>? unhandledException = null, ILogger? logger = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        ArgumentNullException.ThrowIfNull(timeProvider);
        Capacity = capacity;
        this.timeProvider = timeProvider;
        this.unhandledException = unhandledException;
        this.logger = logger ?? NullLogger.Instance;
        room = new SemaphoreSlim(capacity, capacity);
        channel = Channel.CreateUnbounded<Entry>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = false, AllowSynchronousContinuations = false });

        // The loop must not inherit the creator's execution context (its AsyncLocals, including Current).
        using (ExecutionContext.SuppressFlow())
        {
            loop = Task.Run(RunLoopAsync);
        }
    }

    /// <summary>Gets how many bounded items may wait.</summary>
    public int Capacity { get; }

    /// <summary>Gets how many bounded items are waiting to start.</summary>
    public int PendingBounded => Capacity - room.CurrentCount;

    /// <summary>
    /// Gets whether the caller runs inside a work item of this executor, or inside an application callback such an item
    /// is running (<see cref="RunCallbackAsync{TState}(Func{TState, CancellationToken, ValueTask}, TState, CancellationToken)"/>).
    /// False for work that outlived the item or callback that started it.
    /// </summary>
    public bool IsCurrent => Current.Value is { } scope && ReferenceEquals(scope.Executor, this) && scope.IsActive;

    /// <summary>Gets whether disposal has begun.</summary>
    public bool IsDisposed => Volatile.Read(ref disposed) != 0;

    /// <summary>Gets a token cancelled when disposal begins.</summary>
    public CancellationToken Stopping => stopping.Token;

    /// <summary>Gets a task that completes when the loop has run every queued item after disposal.</summary>
    public Task Completion => loop;

    /// <summary>Gets how many posted items ended with an exception.</summary>
    public long FaultCount => Interlocked.Read(ref faults);

    /// <summary>Gets how many items have run.</summary>
    public long ProcessedCount => Interlocked.Read(ref processed);

    /// <summary>
    /// Queues a bounded item unless the queue is full or the executor is disposed.
    /// </summary>
    /// <returns>False when <see cref="Capacity"/> items are already waiting or disposal has begun.</returns>
    public bool TryPost(SipWorkItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (IsDisposed || !room.Wait(0))
        {
            return false;
        }

        if (!channel.Writer.TryWrite(new Entry(item, bounded: true)))
        {
            room.Release();
            return false;
        }

        return true;
    }

    /// <summary>Queues a bounded delegate unless the queue is full or the executor is disposed (see <see cref="TryPost(SipWorkItem)"/>).</summary>
    public bool TryPost<TState>(Func<TState, CancellationToken, ValueTask> work, TState state) =>
        TryPost(new DelegateItem<TState>(work ?? throw new ArgumentNullException(nameof(work)), state));

    /// <summary>
    /// Queues an item that is never refused for queue pressure: responses, ACKs, and other input that stops a peer's
    /// retransmissions.
    /// </summary>
    /// <returns>False only when disposal has begun.</returns>
    public bool PostRequired(SipWorkItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        return !IsDisposed && channel.Writer.TryWrite(new Entry(item, bounded: false));
    }

    /// <summary>Queues a delegate that is never refused for queue pressure (see <see cref="PostRequired(SipWorkItem)"/>).</summary>
    public bool PostRequired<TState>(Func<TState, CancellationToken, ValueTask> work, TState state) =>
        PostRequired(new DelegateItem<TState>(work ?? throw new ArgumentNullException(nameof(work)), state));

    /// <summary>
    /// Queues a bounded item, waiting for room when the queue is full (back-pressure for API producers).
    /// </summary>
    /// <exception cref="ObjectDisposedException">Disposal began before the item was queued.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled while waiting for room.</exception>
    public async ValueTask PostAsync(SipWorkItem item, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        if (!room.Wait(0))
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, stopping.Token);
            try
            {
                await room.WaitAsync(linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new ObjectDisposedException(nameof(SipSerialExecutor));
            }
        }

        if (IsDisposed || !channel.Writer.TryWrite(new Entry(item, bounded: true)))
        {
            room.Release();
            throw new ObjectDisposedException(nameof(SipSerialExecutor));
        }
    }

    /// <summary>
    /// Runs <paramref name="work"/> on the executor and returns when it has run: inline when called from a work item of
    /// this executor, otherwise queued as a bounded item (waiting for room). Exceptions go to the caller.
    /// </summary>
    /// <exception cref="ObjectDisposedException">The executor was disposed before the work was queued.</exception>
    public Task InvokeAsync(Func<CancellationToken, ValueTask> work, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(work);
        return InvokeAsync(
            static async (Func<CancellationToken, ValueTask> inner, CancellationToken token) =>
            {
                await inner(token).ConfigureAwait(false);
                return true;
            },
            work,
            cancellationToken);
    }

    /// <summary>
    /// Runs <paramref name="work"/> on the executor and returns its result (see <see cref="InvokeAsync(Func{CancellationToken, ValueTask}, CancellationToken)"/>).
    /// </summary>
    public Task<T> InvokeAsync<T>(Func<CancellationToken, ValueTask<T>> work, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(work);
        return InvokeAsync(static (Func<CancellationToken, ValueTask<T>> inner, CancellationToken token) => inner(token), work, cancellationToken);
    }

    /// <summary>
    /// Runs <paramref name="work"/> with <paramref name="state"/> on the executor and returns its result (see
    /// <see cref="InvokeAsync(Func{CancellationToken, ValueTask}, CancellationToken)"/>).
    /// </summary>
    public async Task<T> InvokeAsync<TState, T>(Func<TState, CancellationToken, ValueTask<T>> work, TState state, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(work);
        if (IsCurrent)
        {
            return await work(state, stopping.Token).ConfigureAwait(false);
        }

        var item = new InvokeItem<TState, T>(work, state);
        await PostAsync(item, cancellationToken).ConfigureAwait(false);
        return await item.Task.ConfigureAwait(false);
    }

    /// <summary>
    /// Runs an application callback from a work item in its own scope: the callback and what it awaits count as executor
    /// work (<see cref="IsCurrent"/>) until it returns, and work it leaves running afterwards does not. Called outside the
    /// executor, it just runs the callback.
    /// </summary>
    /// <param name="callback">The application code.</param>
    /// <param name="state">The callback's state.</param>
    /// <param name="cancellationToken">The token passed to the callback.</param>
    public ValueTask RunCallbackAsync<TState>(Func<TState, CancellationToken, ValueTask> callback, TState state, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(callback);
        return IsCurrent ? RunInScopeAsync(callback, state, cancellationToken) : callback(state, cancellationToken);
    }

    /// <summary>
    /// Runs an application callback that returns a result in its own scope (see
    /// <see cref="RunCallbackAsync{TState}(Func{TState, CancellationToken, ValueTask}, TState, CancellationToken)"/>).
    /// </summary>
    public ValueTask<T> RunCallbackAsync<TState, T>(Func<TState, CancellationToken, ValueTask<T>> callback, TState state, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(callback);
        return IsCurrent ? RunInScopeAsync(callback, state, cancellationToken) : callback(state, cancellationToken);
    }

    /// <summary>
    /// Runs a synchronous application callback in its own scope (see
    /// <see cref="RunCallbackAsync{TState}(Func{TState, CancellationToken, ValueTask}, TState, CancellationToken)"/>).
    /// </summary>
    public void RunCallback<TState>(Action<TState> callback, TState state)
    {
        ArgumentNullException.ThrowIfNull(callback);
        if (!IsCurrent)
        {
            callback(state);
            return;
        }

        WorkScope? previous = Current.Value;
        var scope = new WorkScope(this);
        Current.Value = scope;
        try
        {
            callback(state);
        }
        finally
        {
            scope.End();
            Current.Value = previous;
        }
    }

    /// <summary>
    /// Creates a timer on the executor's clock whose expiries run <paramref name="callback"/> on the executor. Created
    /// disarmed; arm it with <see cref="ITimer.Change"/>. An expiry already queued when the timer is changed or disposed
    /// does not run. Disposing the executor disposes its timers.
    /// </summary>
    /// <exception cref="ObjectDisposedException">The executor is disposed.</exception>
    public ITimer CreateTimer(Func<CancellationToken, ValueTask> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        var timer = new SerialTimer(this, callback);
        lock (timersGate)
        {
            timers.Add(timer);
        }

        // The TimeProvider callback runs on a pool thread (or inside a fake clock's Advance); it only queues the expiry.
        using (ExecutionContext.SuppressFlow())
        {
            timer.Attach(timeProvider.CreateTimer(static state => ((SerialTimer)state!).Fire(), timer, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan));
        }

        return timer;
    }

    /// <summary>
    /// Stops admission, cancels <see cref="Stopping"/> and the timers, runs the items already queued, and waits for the
    /// loop to end (unless called from inside a work item).
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            if (!IsCurrent)
            {
                await loop.ConfigureAwait(false);
            }

            return;
        }

        SerialTimer[] snapshot;
        lock (timersGate)
        {
            snapshot = timers.ToArray();
            timers.Clear();
        }

        foreach (SerialTimer timer in snapshot)
        {
            timer.Dispose();
        }

        stopping.Cancel();
        channel.Writer.TryComplete();
        if (!IsCurrent)
        {
            await loop.ConfigureAwait(false);
        }
    }

    private async Task RunLoopAsync()
    {
        ChannelReader<Entry> reader = channel.Reader;
        while (await reader.WaitToReadAsync().ConfigureAwait(false))
        {
            while (reader.TryRead(out Entry entry))
            {
                if (entry.Bounded)
                {
                    room.Release();
                }

                // Each item runs in its own scope, which ends with the item: work it leaves running is not executor work.
                var scope = new WorkScope(this);
                Current.Value = scope;
                try
                {
                    await entry.Item.RunAsync(stopping.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stopping.IsCancellationRequested)
                {
                    // Work abandoned because the executor is stopping.
                }
                catch (Exception exception)
                {
                    Report(exception);
                }
                finally
                {
                    scope.End();
                    Interlocked.Increment(ref processed);
                }
            }

            // The loop waits for the next item outside any scope.
            Current.Value = null;
        }
    }

    /// <summary>Runs a callback with a new scope set for its flow; an async method, so the caller's scope is untouched.</summary>
    private async ValueTask RunInScopeAsync<TState>(Func<TState, CancellationToken, ValueTask> callback, TState state, CancellationToken cancellationToken)
    {
        var scope = new WorkScope(this);
        Current.Value = scope;
        try
        {
            await callback(state, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            scope.End();
        }
    }

    private async ValueTask<T> RunInScopeAsync<TState, T>(Func<TState, CancellationToken, ValueTask<T>> callback, TState state, CancellationToken cancellationToken)
    {
        var scope = new WorkScope(this);
        Current.Value = scope;
        try
        {
            return await callback(state, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            scope.End();
        }
    }

    private void Report(Exception exception)
    {
        Interlocked.Increment(ref faults);
        if (unhandledException is null)
        {
            SipDialogLog.ExecutorWorkItemFailed(logger, exception);
            return;
        }

        try
        {
            unhandledException(exception);
        }
        catch (Exception handlerFailure)
        {
            SipDialogLog.ExecutorExceptionHandlerFailed(logger, new AggregateException(exception, handlerFailure));
        }
    }

    private void Forget(SerialTimer timer)
    {
        lock (timersGate)
        {
            timers.Remove(timer);
        }
    }

    /// <summary>
    /// The scope of one work item or one application callback. The async-local value that carries it flows into every
    /// continuation and every task started inside; ending the scope makes all those copies stop counting as executor work.
    /// </summary>
    private sealed class WorkScope(SipSerialExecutor executor)
    {
        private volatile bool ended;

        public SipSerialExecutor Executor { get; } = executor;

        public bool IsActive => !ended;

        public void End() => ended = true;
    }

    private readonly struct Entry(SipWorkItem item, bool bounded)
    {
        public SipWorkItem Item { get; } = item;

        public bool Bounded { get; } = bounded;
    }

    private sealed class DelegateItem<TState>(Func<TState, CancellationToken, ValueTask> work, TState state) : SipWorkItem
    {
        public override ValueTask RunAsync(CancellationToken cancellationToken) => work(state, cancellationToken);
    }

    private sealed class InvokeItem<TState, T>(Func<TState, CancellationToken, ValueTask<T>> work, TState state) : SipWorkItem
    {
        private readonly TaskCompletionSource<T> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<T> Task => completion.Task;

        public override async ValueTask RunAsync(CancellationToken cancellationToken)
        {
            try
            {
                completion.TrySetResult(await work(state, cancellationToken).ConfigureAwait(false));
            }
            catch (OperationCanceledException exception)
            {
                completion.TrySetCanceled(exception.CancellationToken);
            }
            catch (Exception exception)
            {
                // Surfaced to the caller of InvokeAsync, not to the executor's handler.
                completion.TrySetException(exception);
            }
        }
    }

    /// <summary>A timer whose expiries are queued onto the executor; a generation number drops stale expiries.</summary>
    private sealed class SerialTimer(SipSerialExecutor owner, Func<CancellationToken, ValueTask> callback) : ITimer
    {
        private readonly Func<CancellationToken, ValueTask> callback = callback;
        private ITimer? inner;
        private long generation;
        private int timerDisposed;

        public void Attach(ITimer timer) => inner = timer;

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            if (Volatile.Read(ref timerDisposed) != 0)
            {
                return false;
            }

            Interlocked.Increment(ref generation);
            return inner!.Change(dueTime, period);
        }

        public void Fire()
        {
            if (Volatile.Read(ref timerDisposed) != 0)
            {
                return;
            }

            owner.PostRequired(new Expiry(this, Interlocked.Read(ref generation)));
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref timerDisposed, 1) != 0)
            {
                return;
            }

            Interlocked.Increment(ref generation);
            inner?.Dispose();
            owner.Forget(this);
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }

        private sealed class Expiry(SerialTimer timer, long generation) : SipWorkItem
        {
            public override ValueTask RunAsync(CancellationToken cancellationToken)
            {
                // A Change or Dispose after the expiry was queued supersedes it. A periodic timer keeps its generation, so
                // each period's expiry runs.
                if (Volatile.Read(ref timer.timerDisposed) != 0 || Interlocked.Read(ref timer.generation) != generation)
                {
                    return ValueTask.CompletedTask;
                }

                return timer.callback(cancellationToken);
            }
        }
    }
}
