namespace HPD.Agent;

// Sessions and threads: create, restore, fork, and delete.
public sealed partial class AgentRuntime
{
    /// <summary>
    /// Creates a session and its first thread, and returns the first thread. A run that names the session but no
    /// thread runs on it.
    /// </summary>
    /// <param name="sessionId">Session identifier. If null, a new GUID is generated.</param>
    /// <param name="metadata">Optional metadata to attach to the session.</param>
    /// <param name="place">
    /// Where its agents work when their own definition names no place; omitted, the default environment. It is stored with the session.
    /// </param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The session's first thread; <see cref="ThreadHandle.SessionId"/> is the session's id.</returns>
    /// <exception cref="InvalidOperationException">A session with the same ID already exists.</exception>
    public async Task<ThreadHandle> CreateSessionAsync(
        string? sessionId = null,
        Dictionary<string, object>? metadata = null,
        SessionPlace? place = null,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (place is not null)
            Environments.Check(place);
        var id = string.IsNullOrWhiteSpace(sessionId) ? Guid.NewGuid().ToString() : sessionId;
        var firstThreadId = Guid.NewGuid().ToString("N");
        var session = await SessionStore.CreateSessionAsync(id, metadata, firstThreadId, place, cancellationToken)
            .ConfigureAwait(false);
        await SessionStore.CreateThreadAsync(session.Id, firstThreadId, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        return new ThreadHandle(this, new ThreadKey(session.Id, firstThreadId));
    }

    /// <summary>
    /// Chooses where a session's agents work from their next run on, when their own definition names no place. Their files do not move with
    /// them; an agent that worked elsewhere before is told so in its next run. A run that is going on stays where it is.
    /// </summary>
    /// <param name="sessionId">Session identifier.</param>
    /// <param name="place">The place; null is the default environment.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <exception cref="SessionNotFoundException">The session does not exist.</exception>
    /// <exception cref="HPD.Environment.Contracts.AgentEnvironmentException">The runtime does not have the place.</exception>
    public async Task MoveSessionAsync(string sessionId, SessionPlace? place, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ThrowIfDisposed();
        if (place is not null)
            Environments.Check(place);
        await SessionStoreQueryExtensions.WithSessionLockAsync(SessionStore, sessionId, async () =>
        {
            var session = await SessionStore.LoadSessionAsync(sessionId, cancellationToken).ConfigureAwait(false)
                ?? throw new SessionNotFoundException(sessionId);
            session.Place = place;
            await SessionStore.SaveSessionAsync(session, cancellationToken).ConfigureAwait(false);
            return true;
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Returns a handle on a known thread. Nothing is read: a missing thread fails on first use.</summary>
    public ThreadHandle Thread(ThreadKey key) => new(this, key);

    /// <summary>Returns a handle on a known thread. Nothing is read: a missing thread fails on first use.</summary>
    public ThreadHandle Thread(string sessionId, string threadId) => new(this, new ThreadKey(sessionId, threadId));

    /// <summary>Opens a session by id and returns its first thread, the thread it was created with.</summary>
    /// <exception cref="SessionNotFoundException">The session does not exist.</exception>
    /// <exception cref="AmbiguousThreadException">
    /// The session's first thread was deleted, or it was stored without one and has threads; name the thread with
    /// <see cref="Thread(string, string)"/>.
    /// </exception>
    public async Task<ThreadHandle> OpenSessionAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ThrowIfDisposed();
        var threadId = await SessionFirstThread.ResolveAsync(SessionStore, sessionId, cancellationToken)
            .ConfigureAwait(false);
        return new ThreadHandle(this, new ThreadKey(sessionId, threadId));
    }

    /// <summary>Creates an empty thread in an existing session.</summary>
    /// <param name="sessionId">Session identifier.</param>
    /// <param name="threadId">Thread identifier. If null, a new GUID is generated.</param>
    /// <param name="name">Optional display name for the thread.</param>
    /// <param name="description">Optional description.</param>
    /// <param name="tags">Optional tags.</param>
    /// <param name="metadata">Optional metadata; entries with a null value are ignored.</param>
    /// <param name="parent">
    /// Optional thread the new thread sits beneath. It is stored with the thread, so the thread's events are routed
    /// beneath the parent live and on replay, as a subagent's thread is beneath its caller's. The parent must exist;
    /// it may be in another session.
    /// </param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The created thread.</returns>
    /// <exception cref="SessionNotFoundException">The session or the parent thread does not exist.</exception>
    /// <exception cref="ThreadExistsException">The session already has a thread with this ID.</exception>
    public async Task<ThreadHandle> CreateThreadAsync(
        string sessionId,
        string? threadId = null,
        string? name = null,
        string? description = null,
        IReadOnlyList<string>? tags = null,
        IReadOnlyDictionary<string, object?>? metadata = null,
        ThreadKey? parent = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ThrowIfDisposed();
        var thread = await SessionStore.CreateThreadAsync(
                sessionId,
                threadId,
                name,
                description,
                tags,
                metadata,
                parent,
                cancellationToken)
            .ConfigureAwait(false);
        if (parent is not null)
            await LoadThreadLineageAsync(new ThreadKey(sessionId, thread.Id), cancellationToken).ConfigureAwait(false);
        return new ThreadHandle(this, new ThreadKey(sessionId, thread.Id));
    }

    /// <summary>Routes the thread's live events beneath its stored parents, as replay does.</summary>
    internal ValueTask LoadThreadLineageAsync(ThreadKey thread, CancellationToken cancellationToken) =>
        AgentEventRoutes.LoadStoredLineageAsync(_eventCoordinator, SessionStore, thread, cancellationToken);

    /// <summary>
    /// Restores an existing thread into an agent's runtime scope without starting a run. Active Goals of the thread
    /// are reconciled by that agent; paused and terminal Goals do not resume automatically.
    /// </summary>
    /// <param name="sessionId">Existing session identity.</param>
    /// <param name="threadId">Existing thread identity.</param>
    /// <param name="agentId">The agent the thread is restored into; omitted, the default agent.</param>
    /// <param name="cancellationToken">Cancellation for building the agent and loading the persisted thread.</param>
    public async Task RestoreThreadAsync(
        string sessionId,
        string threadId,
        string? agentId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(threadId);
        var agent = await GetAgentAsync(agentId, cancellationToken).ConfigureAwait(false);
        await agent.RestoreThreadAsync(sessionId, threadId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Returns the session's threads and the branch choices among them. A fork group gathers a
    /// source thread and the forks that diverge from the same message, and places the branch
    /// control on the message where each branch differs. Only forks and their lineage are read in
    /// full; every other thread is read from its descriptor.
    /// </summary>
    /// <param name="sessionId">Session identifier.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The graph, or null when the session does not exist.</returns>
    public async Task<ThreadGraph?> GetThreadGraphAsync(
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ThrowIfDisposed();
        var store = SessionStore;
        if (await store.LoadSessionAsync(sessionId, cancellationToken).ConfigureAwait(false) is null)
            return null;

        var descriptors = await store.CollectThreadDescriptorsAsync(sessionId, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        var threads = new List<Thread>();
        foreach (var descriptor in ThreadForkGraph.SelectThreadsToProject(descriptors))
        {
            var thread = await store.ProjectThreadAsync(
                    sessionId,
                    descriptor.Key.ThreadId,
                    ThreadProjectionPurpose.ThreadHistory,
                    cancellationToken)
                .ConfigureAwait(false);
            if (thread is not null)
                threads.Add(thread);
        }

        var byId = descriptors.ToDictionary(descriptor => descriptor.Key.ThreadId, StringComparer.Ordinal);
        return new ThreadGraph(descriptors, ThreadForkGraph.BuildForkGroups(threads, byId));
    }

    /// <summary>
    /// Forks a thread from its latest message. Creates a new thread with the full current source thread
    /// history, plus thread-scoped middleware state. Returns the authoritative durable fork result.
    /// </summary>
    /// <param name="sessionId">Session identifier</param>
    /// <param name="sourceThreadId">Source thread to fork from</param>
    /// <param name="newThreadId">New thread identifier</param>
    /// <param name="metadata">Optional metadata to attach to the new thread.</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The durable operation identity, boundary, target, status, and child outcomes.</returns>
    public Task<ThreadForkResult> ForkThreadAsync(
        string sessionId,
        string sourceThreadId,
        string newThreadId,
        Dictionary<string, object>? metadata = null,
        CancellationToken cancellationToken = default)
        => ForkThreadAsync(
            sessionId,
            sourceThreadId,
            newThreadId,
            ThreadForkOptions.FromMetadata(metadata),
            cancellationToken);

    /// <summary>
    /// Forks a thread from its latest message. Creates a new thread with the full current source thread
    /// history, plus thread-scoped middleware state. Returns the authoritative durable fork result.
    /// </summary>
    /// <param name="sessionId">Session identifier</param>
    /// <param name="sourceThreadId">Source thread to fork from</param>
    /// <param name="newThreadId">New thread identifier</param>
    /// <param name="forkOptions">
    /// Options for the fork operation. <see cref="ThreadForkOptions.AgentId"/> selects the agent whose definition
    /// supplies fork defaults; omitted, the default agent.
    /// </param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The durable operation identity, boundary, target, status, and child outcomes.</returns>
    public async Task<ThreadForkResult> ForkThreadAsync(
        string sessionId,
        string sourceThreadId,
        string newThreadId,
        ThreadForkOptions forkOptions,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(forkOptions);
        var agent = await GetAgentAsync(forkOptions.AgentId, cancellationToken).ConfigureAwait(false);
        return await agent.ForkThreadAsync(
            sessionId, sourceThreadId, newThreadId, forkOptions with { AgentId = null }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Forks a thread at a specific message id. Creates a new thread with messages up to the fork point, plus
    /// thread-scoped middleware state. Returns the authoritative durable fork result.
    /// </summary>
    /// <param name="sessionId">Session identifier</param>
    /// <param name="sourceThreadId">Source thread to fork from</param>
    /// <param name="newThreadId">New thread identifier</param>
    /// <param name="fromMessageId">Message id to fork at (inclusive)</param>
    /// <param name="metadata">Optional metadata to attach to the new thread.</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The durable operation identity, boundary, target, status, and child outcomes.</returns>
    public Task<ThreadForkResult> ForkThreadAsync(
        string sessionId,
        string sourceThreadId,
        string newThreadId,
        string? fromMessageId,
        Dictionary<string, object>? metadata = null,
        CancellationToken cancellationToken = default)
        => ForkThreadAsync(
            sessionId,
            sourceThreadId,
            newThreadId,
            fromMessageId,
            ThreadForkOptions.FromMetadata(metadata),
            cancellationToken);

    /// <summary>
    /// Forks a thread at a specific message id. Creates a new thread with messages up to the fork point, plus
    /// thread-scoped middleware state. Forks and deletes in one session run one at a time.
    /// </summary>
    /// <param name="sessionId">Session identifier</param>
    /// <param name="sourceThreadId">Source thread to fork from</param>
    /// <param name="newThreadId">New thread identifier</param>
    /// <param name="fromMessageId">Message id to fork at (inclusive); null forks the whole thread.</param>
    /// <param name="forkOptions">
    /// Options for the fork operation. <see cref="ThreadForkOptions.AgentId"/> selects the agent whose definition
    /// supplies fork defaults; omitted, the default agent.
    /// </param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The durable operation identity, boundary, target, status, and child outcomes.</returns>
    public async Task<ThreadForkResult> ForkThreadAsync(
        string sessionId,
        string sourceThreadId,
        string newThreadId,
        string? fromMessageId,
        ThreadForkOptions forkOptions,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(forkOptions);
        var agent = await GetAgentAsync(forkOptions.AgentId, cancellationToken).ConfigureAwait(false);
        return await agent.ForkThreadAsync(
            sessionId, sourceThreadId, newThreadId, fromMessageId, forkOptions with { AgentId = null }, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Deletes a thread. With <paramref name="recursive"/>, its forked descendants are deleted too;
    /// without it, a thread that has children is not deleted.
    /// </summary>
    /// <exception cref="KeyNotFoundException">The thread does not exist.</exception>
    /// <exception cref="ThreadHasChildrenException">The thread has children and <paramref name="recursive"/> is false.</exception>
    /// <exception cref="ThreadExecutionActiveException">The thread or a descendant has a live execution.</exception>
    public Task DeleteThreadAsync(
        string sessionId,
        string threadId,
        bool recursive = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(threadId);
        ThrowIfClosed();
        var store = SessionStore;
        return SessionStoreQueryExtensions.WithSessionLockAsync(store, sessionId, async () =>
        {
            var thread = await store.ProjectThreadAsync(
                    sessionId, threadId, ThreadProjectionPurpose.ThreadHistory, cancellationToken)
                .ConfigureAwait(false)
                ?? throw new KeyNotFoundException($"Thread '{threadId}' not found in session '{sessionId}'.");
            if (thread.ChildThreads.Count > 0 && !recursive)
                throw new ThreadHasChildrenException(new ThreadKey(sessionId, threadId), thread.ChildThreads.ToArray());

            var subtree = new List<Thread>();
            await CollectSubtreeAsync(store, sessionId, thread, subtree, cancellationToken).ConfigureAwait(false);
            var controller = ThreadExecutionControllerRegistry.For(store);
            foreach (var member in subtree)
            {
                var active = await controller.FindActiveAsync(new ThreadKey(sessionId, member.Id), cancellationToken)
                    .ConfigureAwait(false);
                if (active.IsActive)
                    throw new ThreadExecutionActiveException(
                        new ThreadKey(sessionId, member.Id), active.ThreadExecutionId ?? string.Empty);
            }

            // Descendants first, so each parent still exists while its child list is updated.
            for (var index = subtree.Count - 1; index >= 0; index--)
            {
                var member = subtree[index];
                if (member.ForkedFrom is { } parentId)
                {
                    var parent = await store.ProjectThreadAsync(
                            sessionId, parentId, ThreadProjectionPurpose.ThreadHistory, cancellationToken)
                        .ConfigureAwait(false);
                    if (parent is not null && parent.ChildThreads.Remove(member.Id))
                    {
                        parent.LastActivity = DateTime.UtcNow;
                        await store.AppendThreadUpdatedAsync(parent, cancellationToken).ConfigureAwait(false);
                    }
                }
                await store.DeleteThreadAsync(sessionId, member.Id, cancellationToken).ConfigureAwait(false);
                AgentEventRoutes.Forget(_eventCoordinator, new ThreadKey(sessionId, member.Id));
                Environments.Forget(new ThreadKey(sessionId, member.Id));
            }
            await DeleteThreadContentAsync(sessionId, subtree.Select(static member => member.Id), cancellationToken)
                .ConfigureAwait(false);

            if (await store.LoadSessionAsync(sessionId, cancellationToken).ConfigureAwait(false) is { } session)
            {
                session.LastActivity = DateTime.UtcNow;
                await store.SaveSessionAsync(session, cancellationToken).ConfigureAwait(false);
            }
            return true;
        }, cancellationToken);
    }

    /// <summary>Saves session metadata manually (advanced use).</summary>
    /// <param name="session">Session to save</param>
    /// <param name="cancellationToken">Cancellation token</param>
    public async Task SaveSessionAsync(
        Session session,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ThrowIfDisposed();
        await SessionStore.SaveSessionAsync(session, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Deletes an entire session: its threads and its content.</summary>
    /// <param name="sessionId">Session identifier</param>
    /// <param name="cancellationToken">Cancellation token</param>
    public async Task DeleteSessionAsync(
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ThrowIfDisposed();
        var store = SessionStore;
        var threads = await store.CollectThreadDescriptorsAsync(sessionId, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        await store.DeleteSessionAsync(sessionId, cancellationToken).ConfigureAwait(false);
        foreach (var thread in threads)
        {
            AgentEventRoutes.Forget(_eventCoordinator, thread.Key);
            Environments.Forget(thread.Key);
        }
        if (ContentStore is IContentStoreLifecycle lifecycle)
        {
            await DeleteThreadContentAsync(sessionId, threads.Select(static thread => thread.Key.ThreadId), cancellationToken)
                .ConfigureAwait(false);
            await lifecycle.DeleteScopeAsync(ContentScope.Create(sessionId), cancellationToken).ConfigureAwait(false);
            var cleanupEvent = new ContentScopeCleanedEvent
            {
                Scope = sessionId,
                SessionId = sessionId
            };
            try
            {
                await _eventCoordinator.EmitAsync(
                    cleanupEvent,
                    AgentEventRoutes.Create(_eventCoordinator, cleanupEvent),
                    cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                // Session deletion has already committed and must not be rolled back by telemetry.
            }
        }
    }

    /// <summary>Deletes the content each thread owns; a deleted thread's uploads go with it.</summary>
    private async Task DeleteThreadContentAsync(
        string sessionId,
        IEnumerable<string> threadIds,
        CancellationToken cancellationToken)
    {
        if (ContentStore is not IContentStoreLifecycle lifecycle)
            return;
        foreach (var threadId in threadIds)
        {
            await lifecycle.DeleteScopeAsync(
                    ContentScope.Create(ContentStoreScopes.ForThread(sessionId, threadId)),
                    cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private static async Task CollectSubtreeAsync(
        ISessionStore store,
        string sessionId,
        Thread thread,
        List<Thread> subtree,
        CancellationToken cancellationToken)
    {
        subtree.Add(thread);
        foreach (var childId in thread.ChildThreads.ToList())
        {
            if (await store.ProjectThreadAsync(sessionId, childId, ThreadProjectionPurpose.ThreadHistory, cancellationToken)
                    .ConfigureAwait(false) is { } child)
                await CollectSubtreeAsync(store, sessionId, child, subtree, cancellationToken).ConfigureAwait(false);
        }
    }
}
