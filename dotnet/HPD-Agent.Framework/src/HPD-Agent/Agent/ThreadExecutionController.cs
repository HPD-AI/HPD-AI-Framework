using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace HPD.Agent;

/// <summary>Requests exclusive in-process ownership of one durable thread execution.</summary>
internal sealed record ThreadExecutionStartRequest(
    ThreadKey Thread,
    string ThreadExecutionId,
    Agent Agent);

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
    /// <summary>Attempts to acquire exclusive execution authority.</summary>
    ValueTask<ThreadExecutionLeaseResult> TryAcquireAsync(
        ThreadExecutionStartRequest request,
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
    private readonly ConcurrentDictionary<ThreadKey, ThreadExecutionLease> _active = new();
    private long _fence;

    public async ValueTask<ThreadExecutionLeaseResult> TryAcquireAsync(
        ThreadExecutionStartRequest request,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(request);
        var lease = new ThreadExecutionLease(
            request.Thread,
            request.ThreadExecutionId,
            request.Agent,
            Interlocked.Increment(ref _fence));
        if (_active.TryAdd(request.Thread, lease))
        {
            try
            {
                await EnsureStartedAsync(request, cancellationToken).ConfigureAwait(false);
                return new ThreadExecutionLeaseResult(true, lease, null);
            }
            catch
            {
                _active.TryRemove(new KeyValuePair<ThreadKey, ThreadExecutionLease>(request.Thread, lease));
                throw;
            }
        }
        var current = _active.GetValueOrDefault(request.Thread);
        return new ThreadExecutionLeaseResult(
            false,
            null,
            current?.ThreadExecutionId);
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
            AgentInputResult.Steered => new ThreadExecutionSteerResult(true, expectedThreadExecutionId, AgentInputDisposition.Accepted),
            AgentInputResult.Control control => new ThreadExecutionSteerResult(false, control.ThreadExecutionId, control.Disposition),
            _ => new ThreadExecutionSteerResult(false, expectedThreadExecutionId, AgentInputDisposition.ActiveInputNotSteerable)
        });
    }

    public ValueTask<ThreadExecutionCancelResult> CancelAsync(
        ThreadKey thread,
        string expectedThreadExecutionId,
        string? reason,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_active.TryGetValue(thread, out var active))
            return ValueTask.FromResult(new ThreadExecutionCancelResult(false, null, AgentInputDisposition.NoActiveExecution));
        if (!string.Equals(active.ThreadExecutionId, expectedThreadExecutionId, StringComparison.Ordinal))
            return ValueTask.FromResult(new ThreadExecutionCancelResult(false, active.ThreadExecutionId, AgentInputDisposition.ActiveExecutionMismatch));
        var result = active.Agent.CancelRuntimeExecution(expectedThreadExecutionId, reason);
        return ValueTask.FromResult(new ThreadExecutionCancelResult(
            result.Disposition == AgentInputDisposition.Accepted,
            result.ThreadExecutionId,
            result.Disposition));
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
                _active.TryRemove(new KeyValuePair<ThreadKey, ThreadExecutionLease>(lease.Thread, current));
            }
        }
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
                        ThreadId = request.Thread.ThreadId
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
