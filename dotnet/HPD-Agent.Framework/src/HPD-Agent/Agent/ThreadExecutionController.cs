using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace HPD.Agent;

/// <summary>
/// Requests exclusive in-process ownership of one durable thread execution. <paramref name="Inputs"/> are the inputs
/// its turn answers, recorded on its started event.
/// </summary>
internal sealed record ThreadExecutionStartRequest(
    ThreadKey Thread,
    string ThreadExecutionId,
    Agent Agent,
    IReadOnlyList<AgentTurnInput>? Inputs = null);

/// <summary>Represents an acquired exclusive thread execution.</summary>
internal sealed record ThreadExecutionLease(
    ThreadKey Thread,
    string ThreadExecutionId,
    Agent Agent,
    long Fence)
{
    /// <summary>When the execution acquired the thread.</summary>
    public DateTimeOffset StartedAt { get; init; } = DateTimeOffset.UtcNow;
}

/// <summary>Reports whether execution ownership was acquired.</summary>
internal sealed record ThreadExecutionLeaseResult(
    bool Acquired,
    ThreadExecutionLease? Lease,
    string? ActiveThreadExecutionId);

/// <summary>Describes the active execution for one thread.</summary>
/// <param name="IsActive">Whether an execution runs on the thread.</param>
/// <param name="ThreadExecutionId">The live execution, when one runs.</param>
/// <param name="AgentId">The agent that runs the live execution, when one runs.</param>
/// <param name="StartedAt">When the live execution acquired the thread.</param>
public sealed record ActiveThreadExecutionLookup(
    bool IsActive,
    string? ThreadExecutionId,
    string? AgentId = null,
    DateTimeOffset? StartedAt = null)
{
    /// <summary>The built agent that runs the live execution; control input for the thread routes to it.</summary>
    internal Agent? Owner { get; init; }
}

/// <summary>Reports exact-execution steering.</summary>
public sealed record ThreadExecutionSteerResult(
    bool Accepted,
    string? ActiveThreadExecutionId,
    AgentInputDisposition Disposition);

/// <summary>Reports exact-execution cancellation.</summary>
public sealed record ThreadExecutionCancelResult(
    bool Accepted,
    string? ActiveThreadExecutionId,
    AgentInputDisposition Disposition);

/// <summary>Describes the terminal state used to release execution authority.</summary>
public sealed record ThreadExecutionTerminalResult(
    ThreadExecutionOutcome Outcome,
    string? ErrorType = null,
    string? ErrorMessage = null);

/// <summary>One cursor-addressed execution observation.</summary>
public sealed record ThreadExecutionObservation(
    ThreadJournalCursor Cursor,
    string ThreadExecutionId,
    string Status,
    AgentEvent Event);

/// <summary>Owns one active execution per durable <see cref="ThreadKey"/>.</summary>
internal interface IThreadExecutionController
{
    /// <summary>Attempts to acquire exclusive execution authority, without waiting.</summary>
    ValueTask<ThreadExecutionLeaseResult> TryAcquireAsync(
        ThreadExecutionStartRequest request,
        CancellationToken cancellationToken = default);
    /// <summary>
    /// Acquires exclusive execution authority, waiting while another execution holds the thread.
    /// Waiters are served in arrival order per thread, whichever agent they belong to.
    /// </summary>
    /// <param name="request">The execution that wants the thread.</param>
    /// <param name="waiting">Called once, with the active execution's ID, when the request has to wait.</param>
    /// <param name="cancellationToken">Cancels the wait; a cancelled waiter leaves the line.</param>
    ValueTask<ThreadExecutionLease> AcquireAsync(
        ThreadExecutionStartRequest request,
        Action<string>? waiting = null,
        CancellationToken cancellationToken = default);
    /// <summary>Finds the active execution without acquiring it.</summary>
    ValueTask<ActiveThreadExecutionLookup> FindActiveAsync(
        ThreadKey thread,
        CancellationToken cancellationToken = default);
    /// <summary>Steers only the exact active execution.</summary>
    ValueTask<ThreadExecutionSteerResult> SteerAsync(
        ThreadKey thread,
        string expectedThreadExecutionId,
        UserMessagesInputEvent input,
        CancellationToken cancellationToken = default);
    /// <summary>Cancels only the exact active execution.</summary>
    ValueTask<ThreadExecutionCancelResult> CancelAsync(
        ThreadKey thread,
        string expectedThreadExecutionId,
        string? reason,
        CancellationToken cancellationToken = default);
    /// <summary>
    /// Cancels the exact active execution for a newer input, once the user messages it answers are written.
    /// </summary>
    ValueTask<ThreadExecutionCancelResult> SupersedeAsync(
        ThreadKey thread,
        string expectedThreadExecutionId,
        CancellationToken cancellationToken = default);
    /// <summary>
    /// Registers an input that interrupts the thread, and supersedes the ones registered before it that have not run
    /// yet. Dispose it when the input has ended.
    /// </summary>
    ThreadInterruption Interrupt(ThreadKey thread);
    /// <summary>
    /// Writes the streamed text that a lost process left staged on the thread to its journal, once per thread. Every
    /// execution does this before it starts, so what a live execution of this process streams is never taken for lost.
    /// </summary>
    ValueTask RecoverLostDeltasAsync(ThreadKey thread, CancellationToken cancellationToken = default);
    /// <summary>Idempotently releases an acquired execution.</summary>
    ValueTask ReleaseAsync(
        ThreadExecutionLease lease,
        ThreadExecutionTerminalResult terminal,
        CancellationToken cancellationToken = default);
    /// <summary>Observes the exact execution from a journal cursor.</summary>
    IAsyncEnumerable<ThreadExecutionObservation> ObserveAsync(
        ThreadKey thread,
        string expectedThreadExecutionId,
        ThreadJournalCursor from,
        CancellationToken cancellationToken = default);
}

/// <summary>An input that interrupts its thread, until it has ended.</summary>
internal sealed class ThreadInterruption(Action<ThreadInterruption> ended) : IDisposable
{
    private volatile bool _superseded;

    /// <summary>Whether a newer input interrupts the thread too, so nobody waits for this one's answer.</summary>
    public bool Superseded => _superseded;

    public void Supersede() => _superseded = true;

    public void Dispose() => ended(this);
}

/// <summary>Resolves one shared controller for every agent using the same store instance.</summary>
internal static class ThreadExecutionControllerRegistry
{
    private static readonly ConditionalWeakTable<ISessionStore, InProcessThreadExecutionController> Controllers = new();

    /// <summary>Returns the process-wide controller shared by every execution bound to the given store instance.</summary>
    public static IThreadExecutionController For(ISessionStore store) =>
        Controllers.GetValue(store, static authority => new InProcessThreadExecutionController(authority));
}

internal sealed class InProcessThreadExecutionController(ISessionStore store) : IThreadExecutionController
{
    private readonly ISessionStore _store = store;
    // Written only under _gate; read without it.
    private readonly ConcurrentDictionary<ThreadKey, ThreadExecutionLease> _active = new();
    // Waiters per thread, in arrival order. A thread has waiters only while it has an active lease:
    // releasing a lease hands the thread straight to the first waiter, so no caller can slip in between.
    private readonly Dictionary<ThreadKey, LinkedList<LeaseWaiter>> _waiters = new();
    // The newest input that interrupts each thread, while it waits or runs.
    private readonly Dictionary<ThreadKey, ThreadInterruption> _interruptions = new();
    // The threads whose deltas of a lost process are written, and the one recovery each has.
    private readonly ConcurrentDictionary<ThreadKey, SemaphoreSlim> _deltaRecoveries = new();
    private readonly ConcurrentDictionary<ThreadKey, byte> _deltasRecovered = new();
    private readonly object _gate = new();
    private long _fence;

    public async ValueTask<ThreadExecutionLeaseResult> TryAcquireAsync(
        ThreadExecutionStartRequest request,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(request);
        ThreadExecutionLease lease;
        lock (_gate)
        {
            if (_active.TryGetValue(request.Thread, out var current))
                return new ThreadExecutionLeaseResult(false, null, current.ThreadExecutionId);
            lease = NewLease(request);
            _active[request.Thread] = lease;
        }
        await StartAsync(request, lease, cancellationToken).ConfigureAwait(false);
        return new ThreadExecutionLeaseResult(true, lease, null);
    }

    public async ValueTask<ThreadExecutionLease> AcquireAsync(
        ThreadExecutionStartRequest request,
        Action<string>? waiting = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(request);
        ThreadExecutionLease? lease = null;
        LeaseWaiter? waiter = null;
        string? activeExecutionId = null;
        lock (_gate)
        {
            if (_active.TryGetValue(request.Thread, out var current))
            {
                waiter = new LeaseWaiter(request);
                if (!_waiters.TryGetValue(request.Thread, out var line))
                    _waiters[request.Thread] = line = new LinkedList<LeaseWaiter>();
                waiter.Node = line.AddLast(waiter);
                activeExecutionId = current.ThreadExecutionId;
            }
            else
            {
                lease = NewLease(request);
                _active[request.Thread] = lease;
            }
        }

        if (waiter is not null)
        {
            waiting?.Invoke(activeExecutionId!);
            using (cancellationToken.Register(() => LeaveLine(waiter)))
            {
                lease = await waiter.Lease.Task.ConfigureAwait(false);
            }
            if (cancellationToken.IsCancellationRequested)
            {
                // Handed the thread as the wait was cancelled: pass it on, unstarted.
                Vacate(lease);
                cancellationToken.ThrowIfCancellationRequested();
            }
        }

        await StartAsync(request, lease!, cancellationToken).ConfigureAwait(false);
        return lease!;
    }

    public ValueTask<ActiveThreadExecutionLookup> FindActiveAsync(
        ThreadKey thread,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(_active.TryGetValue(thread, out var active)
            ? new ActiveThreadExecutionLookup(true, active.ThreadExecutionId, active.Agent.AgentId, active.StartedAt) { Owner = active.Agent }
            : new ActiveThreadExecutionLookup(false, null));
    }

    public ValueTask<ThreadExecutionSteerResult> SteerAsync(
        ThreadKey thread,
        string expectedThreadExecutionId,
        UserMessagesInputEvent input,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_active.TryGetValue(thread, out var active))
            return ValueTask.FromResult(new ThreadExecutionSteerResult(false, null, AgentInputDisposition.NoActiveExecution));
        if (!string.Equals(active.ThreadExecutionId, expectedThreadExecutionId, StringComparison.Ordinal))
            return ValueTask.FromResult(new ThreadExecutionSteerResult(false, active.ThreadExecutionId, AgentInputDisposition.ActiveExecutionMismatch));
        var result = active.Agent.JoinRunningExecution(input with
        {
            SessionId = thread.SessionId,
            ThreadId = thread.ThreadId
        }, expectedThreadExecutionId);
        return ValueTask.FromResult(result switch
        {
            AgentInputResult.Control { Disposition: AgentInputDisposition.Accepted } =>
                new ThreadExecutionSteerResult(true, expectedThreadExecutionId, AgentInputDisposition.Accepted),
            AgentInputResult.Control control => new ThreadExecutionSteerResult(false, control.ThreadExecutionId, control.Disposition),
            _ => new ThreadExecutionSteerResult(false, expectedThreadExecutionId, AgentInputDisposition.ActiveInputNotSteerable)
        });
    }

    public ValueTask<ThreadExecutionCancelResult> CancelAsync(
        ThreadKey thread,
        string expectedThreadExecutionId,
        string? reason,
        CancellationToken cancellationToken = default) =>
        Cancel(thread, expectedThreadExecutionId, cancellationToken,
            agent => agent.CancelRuntimeExecution(expectedThreadExecutionId, reason));

    public ValueTask<ThreadExecutionCancelResult> SupersedeAsync(
        ThreadKey thread,
        string expectedThreadExecutionId,
        CancellationToken cancellationToken = default) =>
        Cancel(thread, expectedThreadExecutionId, cancellationToken,
            agent => agent.CancelRuntimeExecution(expectedThreadExecutionId, "interrupted", superseded: true));

    public ThreadInterruption Interrupt(ThreadKey thread)
    {
        var interruption = new ThreadInterruption(ended =>
        {
            lock (_gate)
            {
                if (_interruptions.TryGetValue(thread, out var newest) && ReferenceEquals(newest, ended))
                    _interruptions.Remove(thread);
            }
        });
        lock (_gate)
        {
            if (_interruptions.TryGetValue(thread, out var before))
                before.Supersede();
            _interruptions[thread] = interruption;
        }
        return interruption;
    }

    private ValueTask<ThreadExecutionCancelResult> Cancel(
        ThreadKey thread,
        string expectedThreadExecutionId,
        CancellationToken cancellationToken,
        Func<Agent, AgentInputResult.Control> cancel)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_active.TryGetValue(thread, out var active))
            return ValueTask.FromResult(new ThreadExecutionCancelResult(false, null, AgentInputDisposition.NoActiveExecution));
        if (!string.Equals(active.ThreadExecutionId, expectedThreadExecutionId, StringComparison.Ordinal))
            return ValueTask.FromResult(new ThreadExecutionCancelResult(false, active.ThreadExecutionId, AgentInputDisposition.ActiveExecutionMismatch));
        var result = cancel(active.Agent);
        return ValueTask.FromResult(new ThreadExecutionCancelResult(
            result.Disposition == AgentInputDisposition.Accepted,
            result.ThreadExecutionId,
            result.Disposition));
    }

    public async ValueTask RecoverLostDeltasAsync(ThreadKey thread, CancellationToken cancellationToken = default)
    {
        if (_store is not IThreadDeltaStore deltas || _deltasRecovered.ContainsKey(thread))
            return;
        var recovery = _deltaRecoveries.GetOrAdd(thread, static _ => new SemaphoreSlim(1, 1));
        await recovery.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_deltasRecovered.ContainsKey(thread))
                return;
            await deltas.RecoverThreadDeltasAsync(thread, cancellationToken).ConfigureAwait(false);
            _deltasRecovered.TryAdd(thread, 0);
        }
        finally
        {
            recovery.Release();
        }
    }

    public async ValueTask ReleaseAsync(
        ThreadExecutionLease lease,
        ThreadExecutionTerminalResult terminal,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_active.TryGetValue(lease.Thread, out var current) && current.Fence == lease.Fence)
        {
            try
            {
                await EnsureFinishedAsync(lease, terminal, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                Vacate(current);
            }
        }
    }

    private ThreadExecutionLease NewLease(ThreadExecutionStartRequest request) =>
        new(request.Thread, request.ThreadExecutionId, request.Agent, Interlocked.Increment(ref _fence));

    private async ValueTask StartAsync(
        ThreadExecutionStartRequest request,
        ThreadExecutionLease lease,
        CancellationToken cancellationToken)
    {
        try
        {
            await RecoverLostDeltasAsync(request.Thread, cancellationToken).ConfigureAwait(false);
            await EnsureStartedAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            Vacate(lease);
            throw;
        }
    }

    /// <summary>Ends the lease and hands the thread to the first waiter still in line.</summary>
    private void Vacate(ThreadExecutionLease lease)
    {
        lock (_gate)
        {
            if (!_active.TryGetValue(lease.Thread, out var current) || current.Fence != lease.Fence)
                return;
            _active.TryRemove(lease.Thread, out _);
            if (!_waiters.TryGetValue(lease.Thread, out var line))
                return;
            while (line.First is { } first)
            {
                line.RemoveFirst();
                var next = first.Value;
                next.Node = null;
                var handed = NewLease(next.Request);
                _active[lease.Thread] = handed;
                if (next.Lease.TrySetResult(handed))
                    break;
                _active.TryRemove(lease.Thread, out _);
            }
            if (line.Count == 0)
                _waiters.Remove(lease.Thread);
        }
    }

    private void LeaveLine(LeaseWaiter waiter)
    {
        lock (_gate)
        {
            if (waiter.Node is not { } node || !waiter.Lease.TrySetCanceled())
                return;
            var line = node.List!;
            line.Remove(node);
            waiter.Node = null;
            if (line.Count == 0)
                _waiters.Remove(waiter.Request.Thread);
        }
    }

    private sealed class LeaseWaiter(ThreadExecutionStartRequest request)
    {
        public ThreadExecutionStartRequest Request { get; } = request;
        public TaskCompletionSource<ThreadExecutionLease> Lease { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        // Guarded by the controller's gate.
        public LinkedListNode<LeaseWaiter>? Node { get; set; }
    }

    public async IAsyncEnumerable<ThreadExecutionObservation> ObserveAsync(
        ThreadKey thread,
        string expectedThreadExecutionId,
        ThreadJournalCursor from,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var batch in _store.ObserveThreadEventsAsync(
            thread,
            from,
            new ThreadObservationOptions(),
            cancellationToken).ConfigureAwait(false))
        {
            foreach (var evt in batch.Events.Where(evt =>
                         string.Equals(evt.ThreadExecutionId, expectedThreadExecutionId, StringComparison.Ordinal) ||
                         evt is ThreadExecutionStartedEvent started && started.ThreadExecutionId == expectedThreadExecutionId ||
                         evt is ThreadExecutionFinishedEvent finished && finished.ThreadExecutionId == expectedThreadExecutionId))
            {
                var status = evt is ThreadExecutionFinishedEvent terminal
                    ? terminal.Outcome switch
                    {
                        ThreadExecutionOutcome.Succeeded => ThreadExecutionStatus.Succeeded,
                        ThreadExecutionOutcome.Cancelled => ThreadExecutionStatus.Cancelled,
                        _ => ThreadExecutionStatus.Failed
                    }
                    : ThreadExecutionStatus.Active;
                yield return new ThreadExecutionObservation(
                    new ThreadJournalCursor(evt.ThreadSequenceNumber),
                    expectedThreadExecutionId,
                    status,
                    evt);
                if (evt is ThreadExecutionFinishedEvent) yield break;
            }
        }
    }

    private async ValueTask EnsureStartedAsync(
        ThreadExecutionStartRequest request,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 16; attempt++)
        {
            var head = await _store.GetThreadEventHeadAsync(request.Thread, cancellationToken).ConfigureAwait(false);
            if (head is null)
            {
                var session = await _store.LoadSessionAsync(
                    request.Thread.SessionId,
                    cancellationToken).ConfigureAwait(false);
                throw session is null
                    ? new SessionNotFoundException(request.Thread.SessionId)
                    : new SessionNotFoundException(
                        request.Thread.SessionId,
                        request.Thread.ThreadId);
            }
            if (await ContainsExecutionEventAsync<ThreadExecutionStartedEvent>(
                    request.Thread, request.ThreadExecutionId, head, cancellationToken).ConfigureAwait(false))
                return;
            try
            {
                await request.Agent.CommitAndPublishExecutionEventsAsync(
                    _store,
                    request.Thread,
                    [new ThreadExecutionStartedEvent(
                        request.ThreadExecutionId, request.Agent.AgentId, DateTimeOffset.UtcNow)
                    {
                        SessionId = request.Thread.SessionId,
                        ThreadId = request.Thread.ThreadId,
                        Inputs = request.Inputs ?? []
                    }],
                    new ThreadAppendCondition(head.Cursor),
                    cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (ThreadAppendConflictException) when (attempt < 15) { }
        }
        throw new InvalidOperationException("thread_execution_start_conflict");
    }

    private async ValueTask EnsureFinishedAsync(
        ThreadExecutionLease lease,
        ThreadExecutionTerminalResult terminal,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 16; attempt++)
        {
            var head = await _store.GetThreadEventHeadAsync(lease.Thread, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException("thread_execution_thread_missing");
            if (await ContainsExecutionEventAsync<ThreadExecutionFinishedEvent>(
                    lease.Thread, lease.ThreadExecutionId, head, cancellationToken).ConfigureAwait(false))
                return;
            var error = terminal.Outcome == ThreadExecutionOutcome.Failed
                ? new ThreadExecutionError(
                    terminal.ErrorType ?? "ThreadExecutionFailed",
                    terminal.ErrorMessage ?? "Thread execution failed.")
                : null;
            // Requests the execution left unanswered can no longer be answered; they end with it.
            var journal = await _store.CollectThreadEventsAsync(lease.Thread, cancellationToken).ConfigureAwait(false) ?? [];
            var terminalEvents = AgentRequestProjector
                .ProjectPending(journal, lease.ThreadExecutionId)
                .OfType<IAgentRequestEvent>()
                .Select(request => (AgentEvent)new AgentRequestTerminatedEvent(
                    request.RequestId,
                    request.SourceName,
                    AgentRequestTerminalKind.Abandoned,
                    "The owning thread execution finished before the request received a response.",
                    DateTimeOffset.UtcNow)
                {
                    SessionId = lease.Thread.SessionId,
                    ThreadId = lease.Thread.ThreadId,
                    ThreadExecutionId = lease.ThreadExecutionId
                })
                .ToList();
            terminalEvents.Add(new ThreadExecutionFinishedEvent(
                lease.ThreadExecutionId, lease.Agent.AgentId, terminal.Outcome, DateTimeOffset.UtcNow, error)
            {
                SessionId = lease.Thread.SessionId,
                ThreadId = lease.Thread.ThreadId
            });
            try
            {
                await lease.Agent.CommitAndPublishExecutionEventsAsync(
                    _store,
                    lease.Thread,
                    terminalEvents,
                    new ThreadAppendCondition(head.Cursor),
                    cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (ThreadAppendConflictException) when (attempt < 15) { }
        }
        throw new InvalidOperationException("thread_execution_finish_conflict");
    }

    private async ValueTask<bool> ContainsExecutionEventAsync<TEvent>(
        ThreadKey thread,
        string executionId,
        ThreadEventHead head,
        CancellationToken cancellationToken)
        where TEvent : AgentEvent
    {
        await foreach (var batch in _store.ReadThreadEventsAsync(
                           thread,
                           new ThreadEventReadRequest(ThreadJournalCursor.Start, head.ThreadSequenceNumber),
                           cancellationToken).ConfigureAwait(false))
            if (batch.Events.Any(evt => evt is TEvent &&
                string.Equals(evt.ThreadExecutionId, executionId, StringComparison.Ordinal)))
                return true;
        return false;
    }
}
