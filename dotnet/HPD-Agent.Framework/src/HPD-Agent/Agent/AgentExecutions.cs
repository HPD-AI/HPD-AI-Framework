namespace HPD.Agent;

/// <summary>
/// Reads the executions of the runtime's threads. A subagent's executions are the executions of
/// its child thread. Starting, steering, answering, and cancelling go through
/// <see cref="Agent.RunAsync(AgentInputEvent, AgentRunOptions?, CancellationToken)"/> with an input event.
/// </summary>
public sealed class AgentExecutions
{
    private readonly Agent _agent;

    internal AgentExecutions(Agent agent) =>
        _agent = agent ?? throw new ArgumentNullException(nameof(agent));

    /// <summary>Returns the thread's live execution, or an inactive lookup when nothing runs on it.</summary>
    /// <param name="thread">The thread to inspect.</param>
    /// <param name="cancellationToken">Cancels the lookup.</param>
    public ValueTask<ActiveThreadExecutionLookup> GetActiveAsync(
        ThreadKey thread,
        CancellationToken cancellationToken = default)
    {
        ValidateThread(thread);
        return ThreadExecutionControllerRegistry.For(_agent.SessionStore)
            .FindActiveAsync(thread, cancellationToken);
    }

    /// <summary>
    /// Returns the activity of the thread's latest execution: its status, the report it submitted,
    /// and the requests it is waiting on.
    /// </summary>
    /// <param name="thread">The thread to inspect, such as a subagent's child thread.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    public Task<SubAgentActivity> GetActivityAsync(
        ThreadKey thread,
        CancellationToken cancellationToken = default)
    {
        ValidateThread(thread);
        return SubAgentActivityReader.ReadAsync(_agent.SessionStore, thread, cancellationToken);
    }

    /// <summary>
    /// Returns the thread's journal head and live execution. An execution that started but has no
    /// live owner, such as one interrupted by a process restart, is finished as failed first, so the
    /// state never reports work that is no longer running.
    /// </summary>
    /// <param name="thread">The thread to read.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The state, or null when the thread does not exist.</returns>
    public async Task<AgentThreadState?> GetStateAsync(
        ThreadKey thread,
        CancellationToken cancellationToken = default)
    {
        ValidateThread(thread);
        await RecoverInterruptedAsync(thread, cancellationToken).ConfigureAwait(false);
        var head = await _agent.SessionStore.GetThreadEventHeadAsync(thread, cancellationToken).ConfigureAwait(false);
        if (head is null)
            return null;
        var active = await GetActiveAsync(thread, cancellationToken).ConfigureAwait(false);
        return new AgentThreadState(head.Cursor, active);
    }

    /// <summary>
    /// Finishes as failed every execution on the thread that started but has no live owner, and
    /// abandons the requests it left pending. The terminal events are committed and published live.
    /// </summary>
    /// <returns>The number of executions finished.</returns>
    internal async Task<int> RecoverInterruptedAsync(
        ThreadKey thread,
        CancellationToken cancellationToken = default)
    {
        ValidateThread(thread);
        var store = _agent.SessionStore;
        var controller = ThreadExecutionControllerRegistry.For(store);
        while (true)
        {
            var head = await store.GetThreadEventHeadAsync(thread, cancellationToken).ConfigureAwait(false);
            if (head is null)
                return 0;

            var journal = await store.CollectThreadEventsAsync(thread, cancellationToken).ConfigureAwait(false);
            if (journal is null)
                return 0;
            var verifiedHead = await store.GetThreadEventHeadAsync(thread, cancellationToken).ConfigureAwait(false);
            if (verifiedHead?.Cursor != head.Cursor)
                continue;

            var live = await controller.FindActiveAsync(thread, cancellationToken).ConfigureAwait(false);
            var liveExecutionId = live.IsActive ? live.ThreadExecutionId : null;
            var interrupted = journal
                .OfType<ThreadExecutionStartedEvent>()
                .Select(static started => started.AgentId)
                .Where(static agentId => !string.IsNullOrWhiteSpace(agentId))
                .Distinct(StringComparer.Ordinal)
                .SelectMany(agentId => ThreadExecutionProjector.Project(
                    agentId!,
                    thread.SessionId,
                    thread.ThreadId,
                    journal,
                    liveExecutionId))
                .Where(static execution => execution.Status == ThreadExecutionStatus.Interrupted)
                .ToArray();
            if (interrupted.Length == 0)
                return 0;

            var terminalEvents = new List<AgentEvent>();
            foreach (var execution in interrupted)
            {
                terminalEvents.AddRange(AgentRequestProjector
                    .ProjectPending(journal, execution.ThreadExecutionId)
                    .OfType<IAgentRequestEvent>()
                    .Select(request => (AgentEvent)new AgentRequestTerminatedEvent(
                        request.RequestId,
                        request.SourceName,
                        AgentRequestTerminalKind.Abandoned,
                        "The host recovered an interrupted thread execution.",
                        DateTimeOffset.UtcNow)
                    {
                        SessionId = thread.SessionId,
                        ThreadId = thread.ThreadId,
                        ThreadExecutionId = execution.ThreadExecutionId
                    }));
                terminalEvents.Add(new ThreadExecutionFinishedEvent(
                    execution.ThreadExecutionId,
                    execution.AgentId,
                    ThreadExecutionOutcome.Failed,
                    DateTimeOffset.UtcNow,
                    new ThreadExecutionError(
                        "HostExecutionLost",
                        "The host recovered an execution that had no live runtime owner."))
                {
                    SessionId = thread.SessionId,
                    ThreadId = thread.ThreadId
                });
            }

            try
            {
                await _agent.CommitAndPublishExecutionEventsAsync(
                        store,
                        thread,
                        terminalEvents,
                        new ThreadAppendCondition(head.Cursor),
                        cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (ThreadAppendConflictException)
            {
                continue;
            }

            return interrupted.Length;
        }
    }

    private static void ValidateThread(ThreadKey thread)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(thread.SessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(thread.ThreadId);
    }
}

/// <summary>A thread's journal head and live execution.</summary>
/// <param name="Head">The journal position the state was read at.</param>
/// <param name="Active">The live execution, or an inactive lookup when nothing runs on the thread.</param>
public sealed record AgentThreadState(ThreadJournalCursor Head, ActiveThreadExecutionLookup Active);
