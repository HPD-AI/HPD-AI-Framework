using Microsoft.Extensions.AI;
using System.Collections.Concurrent;
using HPD.Agent.Middleware;
using System.Runtime.CompilerServices;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using System.ComponentModel;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using HPD.Agent.Providers;
using HPD.Agent.StructuredOutput;
using HPD.Events;
using HPD.Events.Struct;
using ClientToolOperationOutcomeEvent = HPD.Agent.ClientTools.ClientToolOperationOutcomeEvent;
using IClientToolOperationRegistry = HPD.Agent.ClientTools.IClientToolOperationRegistry;

namespace HPD.Agent;

// Sessions and threads: create, fork, and delete.
public sealed partial class Agent
{
    /// <summary>
    /// Creates a new session and its default "main" thread in the configured store.
    /// Must be called before <c>RunTurnStreamAsync(userMessage, sessionId)</c> when a store is configured.
    /// </summary>
    /// <param name="sessionId">Session identifier. If null, a new GUID is generated.</param>
    /// <param name="metadata">Optional metadata to attach to the session.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The created session ID.</returns>
    /// <exception cref="InvalidOperationException">Thrown if no session store is configured, or if a session with the same ID already exists.</exception>
    public async Task<string> CreateSessionAsync(
        string? sessionId = null,
        Dictionary<string, object>? metadata = null,
        CancellationToken cancellationToken = default)
    {
        var store = Runtime.SessionStore
            ?? throw new InvalidOperationException(
                "No session store configured. Use WithSessionStore() on AgentBuilder to configure persistence.");

        var id = string.IsNullOrWhiteSpace(sessionId) ? Guid.NewGuid().ToString() : sessionId;

        var session = await store.CreateSessionAsync(id, metadata, cancellationToken)
            .ConfigureAwait(false);
        await store.CreateThreadAsync(
                session.Id,
                "main",
                "main",
                cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        return id;
    }

    /// <summary>
    /// Creates an empty thread in an existing session.
    /// </summary>
    /// <param name="sessionId">Session identifier.</param>
    /// <param name="threadId">Thread identifier. If null, a new GUID is generated.</param>
    /// <param name="name">Optional display name for the thread.</param>
    /// <param name="description">Optional description.</param>
    /// <param name="tags">Optional tags.</param>
    /// <param name="metadata">Optional metadata; entries with a null value are ignored.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The created thread ID.</returns>
    /// <exception cref="SessionNotFoundException">The session does not exist.</exception>
    /// <exception cref="ThreadExistsException">The session already has a thread with this ID.</exception>
    public async Task<string> CreateThreadAsync(
        string sessionId,
        string? threadId = null,
        string? name = null,
        string? description = null,
        IReadOnlyList<string>? tags = null,
        IReadOnlyDictionary<string, object?>? metadata = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);

        var store = Runtime.SessionStore
            ?? throw new InvalidOperationException(
                "No session store configured. Use WithSessionStore() on AgentBuilder to configure persistence.");

        var thread = await store.CreateThreadAsync(
                sessionId,
                threadId,
                name,
                description,
                tags,
                metadata,
                cancellationToken)
            .ConfigureAwait(false);

        return thread.Id;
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
    /// Fork a thread from its latest message (string-based API).
    /// Creates a new thread with the full current source thread history, plus thread-scoped middleware state.
    /// Returns the authoritative durable fork result.
    /// </summary>
    /// <param name="sessionId">Session identifier</param>
    /// <param name="sourceThreadId">Source thread to fork from</param>
    /// <param name="newThreadId">New thread identifier</param>
    /// <param name="metadata">Optional metadata to attach to the new thread.</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The durable operation identity, boundary, target, status, and child outcomes.</returns>
    public async Task<ThreadForkResult> ForkThreadAsync(
        string sessionId,
        string sourceThreadId,
        string newThreadId,
        Dictionary<string, object>? metadata = null,
        CancellationToken cancellationToken = default)
        => await ForkThreadAsync(
            sessionId,
            sourceThreadId,
            newThreadId,
            ThreadForkOptions.FromMetadata(metadata),
            cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// Fork a thread from its latest message (string-based API).
    /// Creates a new thread with the full current source thread history, plus thread-scoped middleware state.
    /// Returns the authoritative durable fork result.
    /// </summary>
    /// <param name="sessionId">Session identifier</param>
    /// <param name="sourceThreadId">Source thread to fork from</param>
    /// <param name="newThreadId">New thread identifier</param>
    /// <param name="forkOptions">Options for the fork operation.</param>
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
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceThreadId);
        ArgumentException.ThrowIfNullOrWhiteSpace(newThreadId);

        var store = Runtime.SessionStore
            ?? throw new InvalidOperationException(
                "No session store configured. Use WithSessionStore() on AgentBuilder to configure persistence.");

        var sourceThread = await store.ProjectThreadAsync(
                sessionId,
                sourceThreadId,
                ThreadProjectionPurpose.ForkConstruction,
                cancellationToken)
            ?? throw new InvalidOperationException($"Thread '{sourceThreadId}' not found in session '{sessionId}'.");

        var latestMessageId = sourceThread.Messages.LastOrDefault()?.MessageId;
        if (string.IsNullOrWhiteSpace(latestMessageId))
        {
            throw new InvalidOperationException(
                $"Thread '{sourceThreadId}' in session '{sessionId}' has no messages to fork from.");
        }

        return await ForkThreadAsync(
            sessionId,
            sourceThreadId,
            newThreadId,
            latestMessageId,
            forkOptions,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Fork a thread at a specific message id (string-based API).
    /// Creates a new thread with messages up to the fork point, plus thread-scoped middleware state.
    /// Returns the authoritative durable fork result.
    /// </summary>
    /// <param name="sessionId">Session identifier</param>
    /// <param name="sourceThreadId">Source thread to fork from</param>
    /// <param name="newThreadId">New thread identifier</param>
    /// <param name="fromMessageId">Message id to fork at (inclusive)</param>
    /// <param name="metadata">Optional metadata to attach to the new thread.</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The durable operation identity, boundary, target, status, and child outcomes.</returns>
    public async Task<ThreadForkResult> ForkThreadAsync(
        string sessionId,
        string sourceThreadId,
        string newThreadId,
        string? fromMessageId,
        Dictionary<string, object>? metadata = null,
        CancellationToken cancellationToken = default)
        => await ForkThreadAsync(
            sessionId,
            sourceThreadId,
            newThreadId,
            fromMessageId,
            ThreadForkOptions.FromMetadata(metadata),
            cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// Fork a thread at a specific message id (string-based API).
    /// Creates a new thread with messages up to the fork point, plus thread-scoped middleware state.
    /// Forks and deletes in one session run one at a time. <see cref="ThreadForkOptions.AgentId"/>
    /// selects the agent whose definition supplies fork defaults.
    /// </summary>
    /// <param name="sessionId">Session identifier</param>
    /// <param name="sourceThreadId">Source thread to fork from</param>
    /// <param name="newThreadId">New thread identifier</param>
    /// <param name="fromMessageId">Message id to fork at (inclusive); null forks the whole thread.</param>
    /// <param name="forkOptions">Options for the fork operation.</param>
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
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        if (forkOptions.AgentId is { Length: > 0 } agentId &&
            !string.Equals(agentId, AgentId, StringComparison.Ordinal) &&
            RuntimeCatalog is { } catalog)
        {
            var target = await catalog.GetOrBuildAsync(agentId, cancellationToken).ConfigureAwait(false);
            if (!ReferenceEquals(target, this))
                return await target.ForkThreadAsync(
                    sessionId, sourceThreadId, newThreadId, fromMessageId,
                    forkOptions with { AgentId = null }, cancellationToken).ConfigureAwait(false);
        }
        return await SessionStoreQueryExtensions.WithSessionLockAsync(
            SessionStore,
            sessionId,
            () => ForkThreadCoreAsync(sessionId, sourceThreadId, newThreadId, fromMessageId, forkOptions, cancellationToken),
            cancellationToken).ConfigureAwait(false);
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

    /// <summary>Deletes the content each thread owns; a deleted thread's uploads go with it.</summary>
    private async Task DeleteThreadContentAsync(
        string sessionId,
        IEnumerable<string> threadIds,
        CancellationToken cancellationToken)
    {
        if (_contentStore is not IContentStoreLifecycle lifecycle)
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

    /// <summary>
    /// Save session metadata manually (advanced use).
    /// </summary>
    /// <param name="session">Session to save</param>
    /// <param name="cancellationToken">Cancellation token</param>
    public async Task SaveSessionAsync(
        Session session,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);

        var store = Runtime.SessionStore
            ?? throw new InvalidOperationException(
                "No session store configured. Use WithSessionStore() on AgentBuilder to configure persistence.");

        await store.SaveSessionAsync(session, cancellationToken);
    }

    /// <summary>
    /// Delete entire session (all threads + content).
    /// </summary>
    /// <param name="sessionId">Session identifier</param>
    /// <param name="cancellationToken">Cancellation token</param>
    public async Task DeleteSessionAsync(
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);

        var store = Runtime.SessionStore
            ?? throw new InvalidOperationException(
                "No session store configured. Use WithSessionStore() on AgentBuilder to configure persistence.");

        var threads = await store.CollectThreadDescriptorsAsync(sessionId, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        await store.DeleteSessionAsync(sessionId, cancellationToken);
        if (_contentStore is IContentStoreLifecycle lifecycle)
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
}
