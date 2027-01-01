namespace HPD.Agent;

/// <summary>
/// Reads the executions of the runtime's threads. A subagent's executions are the executions of
/// its child thread. Starting, steering, answering, and cancelling go through
/// <see cref="AgentRuntime.RunAsync(AgentInputEvent, AgentRunOptions?, CancellationToken)"/> with an input event.
/// </summary>
public sealed class AgentExecutions
{
    private readonly AgentRuntime _runtime;

    internal AgentExecutions(AgentRuntime runtime) =>
        _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));

    /// <summary>Returns the thread's live execution, or an inactive lookup when nothing runs on it.</summary>
    /// <param name="thread">The thread to inspect.</param>
    /// <param name="cancellationToken">Cancels the lookup.</param>
    public ValueTask<ActiveThreadExecutionLookup> GetActiveAsync(
        ThreadKey thread,
        CancellationToken cancellationToken = default)
    {
        ValidateThread(thread);
        return ThreadExecutionControllerRegistry.For(_runtime.SessionStore)
            .FindActiveAsync(thread, cancellationToken);
    }

    /// <summary>
    /// Returns every execution of the thread, oldest first, whichever agent ran it. The live execution
    /// is <see cref="ThreadExecutionStatus.Active"/> even before its start is readable; an execution that
    /// started but has no live owner and no finish is <see cref="ThreadExecutionStatus.Interrupted"/>.
    /// </summary>
    /// <param name="thread">The thread to read.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The executions, or null when the thread does not exist.</returns>
    public async Task<IReadOnlyList<ThreadExecution>?> ListAsync(
        ThreadKey thread,
        CancellationToken cancellationToken = default)
    {
        ValidateThread(thread);
        var journal = ThreadExecutionJournal.For(_runtime.SessionStore);
        if (await journal.ReadAsync(thread, cancellationToken).ConfigureAwait(false) is not { } events)
            return null;

        var live = await GetActiveAsync(thread, cancellationToken).ConfigureAwait(false);
        var liveId = live.IsActive ? live.ThreadExecutionId : null;

        var executions = Project(events);
        if (executions.Any(static execution => execution.Status == ThreadExecutionStatus.Interrupted))
        {
            // An execution commits its finish and then gives up the thread. One that did both since the journal was read
            // looks interrupted, and its finish is in the journal now. One that started since the lookup is left out:
            // whether it is live is not known.
            if (await journal.ReadAsync(thread, cancellationToken).ConfigureAwait(false) is not { } later)
                return null;
            var known = executions.Select(static execution => execution.ThreadExecutionId).ToHashSet(StringComparer.Ordinal);
            executions = Project(later);
            executions.RemoveAll(execution =>
                !known.Contains(execution.ThreadExecutionId) && execution.ThreadExecutionId != liveId);
        }

        if (liveId is not null && live.AgentId is { } liveAgentId &&
            executions.All(execution => execution.ThreadExecutionId != liveId))
        {
            executions.Add(new ThreadExecution(
                liveId,
                liveAgentId,
                thread.SessionId,
                thread.ThreadId,
                ThreadExecutionStatus.Active,
                live.StartedAt ?? DateTimeOffset.UtcNow,
                FinishedAt: null,
                Error: null,
                Operations: [],
                Models: []));
        }

        return executions.OrderBy(static execution => execution.StartedAt).ToArray();

        // A thread has no agent of its own: project every agent that has run on it.
        List<ThreadExecution> Project(IReadOnlyList<AgentEvent> facts) => facts
            .OfType<ThreadExecutionStartedEvent>()
            .Select(static started => started.AgentId)
            .Where(static id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .SelectMany(id => ThreadExecutionProjector.Project(id!, thread.SessionId, thread.ThreadId, facts, liveId))
            .ToList();
    }

    /// <summary>
    /// Returns one agent's executions across the store, newest first: where the agent has run, on
    /// which threads, and how each run went. The store finds the agent's runs without reading
    /// journals; each run is then read the way <see cref="ListAsync"/> reads it.
    /// </summary>
    /// <param name="query">The agent, optionally one session, and the most executions to return.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    public async Task<IReadOnlyList<ThreadExecution>> QueryAsync(
        ThreadExecutionQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var starts = new List<ThreadExecutionStart>();
        await foreach (var start in _runtime.SessionStore.ListExecutionStartsAsync(query, cancellationToken)
                           .ConfigureAwait(false))
            starts.Add(start);

        var executions = new List<ThreadExecution>(starts.Count);
        foreach (var thread in starts.GroupBy(static start => start.Thread))
        {
            if (await ListAsync(thread.Key, cancellationToken).ConfigureAwait(false) is not { } runs)
                continue;
            var wanted = thread.Select(static start => start.ThreadExecutionId).ToHashSet(StringComparer.Ordinal);
            executions.AddRange(runs.Where(run => wanted.Contains(run.ThreadExecutionId)));
        }
        return executions
            .OrderByDescending(static execution => execution.StartedAt)
            .ThenBy(static execution => execution.ThreadExecutionId, StringComparer.Ordinal)
            .ToArray();
    }

    /// <summary>Returns one execution of the thread.</summary>
    /// <param name="thread">The thread to read.</param>
    /// <param name="threadExecutionId">The execution to return.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The execution, or null when the thread or the execution does not exist.</returns>
    public async Task<ThreadExecution?> GetAsync(
        ThreadKey thread,
        string threadExecutionId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(threadExecutionId);
        var executions = await ListAsync(thread, cancellationToken).ConfigureAwait(false);
        return executions?.FirstOrDefault(execution =>
            string.Equals(execution.ThreadExecutionId, threadExecutionId, StringComparison.Ordinal));
    }

    /// <summary>
    /// Waits until the execution has ended and returns it. It follows the thread's committed events
    /// rather than polling, and returns at once for an execution that has already ended.
    /// </summary>
    /// <param name="thread">The thread the execution runs on.</param>
    /// <param name="threadExecutionId">The execution to wait for.</param>
    /// <param name="cancellationToken">Stops waiting; the execution keeps running.</param>
    /// <returns>The ended execution, or null when the thread or the execution does not exist.</returns>
    public async Task<ThreadExecution?> WaitForFinishAsync(
        ThreadKey thread,
        string threadExecutionId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(threadExecutionId);
        ValidateThread(thread);
        var store = _runtime.SessionStore;

        // Anything committed after this head is observed below; anything before it is in the read.
        var head = await store.GetThreadEventHeadAsync(thread, cancellationToken).ConfigureAwait(false);
        if (head is null)
            return null;
        var execution = await GetAsync(thread, threadExecutionId, cancellationToken).ConfigureAwait(false);
        if (execution is null || execution.IsTerminal)
            return execution;

        await foreach (var observation in ThreadExecutionControllerRegistry.For(store)
            .ObserveAsync(thread, threadExecutionId, head.Cursor, cancellationToken)
            .ConfigureAwait(false))
        {
            if (observation.Status != ThreadExecutionStatus.Active)
                break;
        }

        return await GetAsync(thread, threadExecutionId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Returns the activity of the thread's latest execution: its status, the report it submitted,
    /// and the requests it is waiting on.
    /// </summary>
    /// <param name="thread">The thread to inspect, such as a subagent's child thread.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    public Task<ThreadActivity> GetActivityAsync(
        ThreadKey thread,
        CancellationToken cancellationToken = default)
    {
        ValidateThread(thread);
        return ThreadActivityReader.ReadAsync(_runtime.SessionStore, thread, cancellationToken);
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
        var head = await _runtime.SessionStore.GetThreadEventHeadAsync(thread, cancellationToken).ConfigureAwait(false);
        if (head is null)
            return null;
        var active = await GetActiveAsync(thread, cancellationToken).ConfigureAwait(false);
        // An execution commits its finish just before it gives up the thread. Whoever follows the thread from this head
        // would not see that finish, so an execution that has one by then is not live.
        if (active.ThreadExecutionId is { } activeId &&
            await HasFinishedAsync(thread, activeId, head, cancellationToken).ConfigureAwait(false))
            active = new ActiveThreadExecutionLookup(false, null);
        return new AgentThreadState(head.Cursor, active);
    }

    private async Task<bool> HasFinishedAsync(
        ThreadKey thread, string executionId, ThreadEventHead head, CancellationToken cancellationToken)
    {
        await foreach (var batch in _runtime.SessionStore.ReadThreadEventsAsync(
                           thread,
                           new ThreadEventReadRequest(ThreadJournalCursor.Start, head.ThreadSequenceNumber),
                           cancellationToken).ConfigureAwait(false))
        {
            if (batch.Events.Any(evt => evt is ThreadExecutionFinishedEvent finished && finished.ThreadExecutionId == executionId))
                return true;
        }

        return false;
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
        var store = _runtime.SessionStore;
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

            // What a lost execution had streamed belongs before its finish. Text it adds moves the head: read again.
            await controller.RecoverLostDeltasAsync(thread, cancellationToken).ConfigureAwait(false);
            verifiedHead = await store.GetThreadEventHeadAsync(thread, cancellationToken).ConfigureAwait(false);
            if (verifiedHead?.Cursor != head.Cursor)
                continue;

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
                await _runtime.CommitAndPublishExecutionEventsAsync(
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
