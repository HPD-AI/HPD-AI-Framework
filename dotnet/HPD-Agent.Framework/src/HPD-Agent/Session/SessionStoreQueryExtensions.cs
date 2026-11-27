using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace HPD.Agent;

/// <summary>Filters and pages a session search.</summary>
public sealed record SessionSearch
{
    /// <summary>Metadata entries a session must contain; values compare by their string form.</summary>
    public Dictionary<string, object> Metadata { get; init; } = new(StringComparer.Ordinal);

    /// <summary>Sessions to skip after ordering by most recent activity.</summary>
    public int Skip { get; init; }

    /// <summary>Maximum sessions to return.</summary>
    public int Take { get; init; } = 50;
}

/// <summary>Reads and updates session and thread data in a session store.</summary>
public static class SessionStoreQueryExtensions
{
    private static readonly ConditionalWeakTable<ISessionStore, ConcurrentDictionary<string, SemaphoreSlim>> Locks = new();

    /// <summary>Returns sessions matching <paramref name="search"/>, most recently active first.</summary>
    public static async Task<IReadOnlyList<Session>> SearchSessionsAsync(
        this ISessionStore store,
        SessionSearch? search = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        search ??= new SessionSearch();
        ArgumentOutOfRangeException.ThrowIfNegative(search.Skip);
        ArgumentOutOfRangeException.ThrowIfNegative(search.Take);

        var sessions = new List<Session>();
        foreach (var sessionId in await store.ListSessionIdsAsync(cancellationToken).ConfigureAwait(false))
        {
            var session = await store.LoadSessionAsync(sessionId, cancellationToken).ConfigureAwait(false);
            if (session is not null && MatchesMetadata(session.Metadata, search.Metadata))
                sessions.Add(session);
        }

        return sessions
            .OrderByDescending(session => session.LastActivity)
            .Skip(search.Skip)
            .Take(search.Take)
            .ToList();
    }

    /// <summary>
    /// Merges <paramref name="metadata"/> into the session's metadata. A null value removes the key.
    /// Returns the updated session, or null when the session does not exist.
    /// </summary>
    public static Task<Session?> UpdateSessionAsync(
        this ISessionStore store,
        string sessionId,
        IReadOnlyDictionary<string, object?> metadata,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentNullException.ThrowIfNull(metadata);

        return WithSessionLockAsync(store, sessionId, async () =>
        {
            var session = await store.LoadSessionAsync(sessionId, cancellationToken).ConfigureAwait(false);
            if (session is null)
                return null;

            foreach (var (key, value) in metadata)
            {
                if (IsNull(value))
                    session.Metadata.Remove(key);
                else
                    session.Metadata[key] = value!;
            }

            session.LastActivity = DateTime.UtcNow;
            await store.SaveSessionAsync(session, cancellationToken).ConfigureAwait(false);
            return session;
        }, cancellationToken);
    }

    /// <summary>
    /// Updates a thread's name, description, tags, or metadata. Omitted values are unchanged; a null
    /// metadata value removes the key. Returns the updated thread, or null when it does not exist.
    /// </summary>
    public static Task<Thread?> UpdateThreadAsync(
        this ISessionStore store,
        string sessionId,
        string threadId,
        string? name = null,
        string? description = null,
        IEnumerable<string>? tags = null,
        IReadOnlyDictionary<string, object?>? metadata = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(threadId);

        return WithSessionLockAsync(store, sessionId, async () =>
        {
            var thread = await store.ProjectThreadAsync(
                sessionId,
                threadId,
                ThreadProjectionPurpose.ThreadHistory,
                cancellationToken).ConfigureAwait(false);
            if (thread is null)
                return null;

            if (name is not null) thread.Name = name;
            if (description is not null) thread.Description = description;
            if (tags is not null) thread.Tags = tags.ToList();
            if (metadata is not null)
            {
                var set = metadata
                    .Where(entry => !IsNull(entry.Value))
                    .ToDictionary(entry => entry.Key, entry => entry.Value!, StringComparer.Ordinal);
                thread.ApplyRuntimeMetadata(set);
                foreach (var (key, value) in metadata)
                {
                    if (IsNull(value))
                        thread.Metadata.Remove(key);
                }
                foreach (var (key, value) in set)
                    thread.Metadata[key] = value;
            }

            thread.LastActivity = DateTime.UtcNow;
            await store.AppendThreadUpdatedAsync(thread, cancellationToken).ConfigureAwait(false);
            return thread;
        }, cancellationToken);
    }

    /// <summary>
    /// The agent that ran the thread's most recent execution, or null when nothing has run on it.
    /// Agents are independent of threads; this is where to find which agent last answered.
    /// </summary>
    public static async Task<string?> GetLastExecutingAgentIdAsync(
        this ISessionStore store,
        string sessionId,
        string threadId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        var events = await store.CollectThreadEventsAsync(new ThreadKey(sessionId, threadId), cancellationToken)
            .ConfigureAwait(false);
        return events?.OfType<ThreadExecutionStartedEvent>().LastOrDefault()?.AgentId;
    }

    /// <summary>
    /// Returns the subagents a thread created, ordered by their parent-local id: available children
    /// with their child thread and agent, and tombstones for children that were detached, deleted, or
    /// are unavailable. Returns null when the thread does not exist.
    /// </summary>
    /// <param name="store">The session store that owns the thread.</param>
    /// <param name="parent">The parent thread.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    public static async Task<IReadOnlyList<SubAgentRegistryEntry>?> GetSubAgentsAsync(
        this ISessionStore store,
        ThreadKey parent,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentException.ThrowIfNullOrWhiteSpace(parent.SessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(parent.ThreadId);
        if (await store.GetThreadEventHeadAsync(parent, cancellationToken).ConfigureAwait(false) is null)
            return null;
        var registry = await new SubAgentChildRegistry(store)
            .ProjectAsync(parent, cancellationToken: cancellationToken).ConfigureAwait(false);
        return registry.Entries.Values
            .OrderBy(static entry => entry.LocalId.Value, StringComparer.Ordinal)
            .ToArray();
    }

    internal static async Task<T> WithSessionLockAsync<T>(
        ISessionStore store,
        string sessionId,
        Func<Task<T>> action,
        CancellationToken cancellationToken)
    {
        var gate = Locks.GetValue(store, static _ => new(StringComparer.Ordinal))
            .GetOrAdd(sessionId, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { return await action().ConfigureAwait(false); }
        finally { gate.Release(); }
    }

    /// <summary>
    /// Reads a thread's committed events with the route each was published on: the thread it came from
    /// and the path from the root thread to it. Replay yields the same <see cref="AgentEventDelivery"/>
    /// a live <see cref="Agent.Subscribe(ThreadKey, AgentEventHierarchy, HPD.Events.EventInboxOptions?)"/>
    /// inbox does, so a reader can replay history and then switch to live events.
    /// </summary>
    /// <param name="store">The session store.</param>
    /// <param name="thread">The thread to read.</param>
    /// <param name="request">The journal range to read.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    public static async IAsyncEnumerable<ThreadDeliveryBatch> ReadThreadDeliveriesAsync(
        this ISessionStore store,
        ThreadKey thread,
        ThreadEventReadRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(request);
        await foreach (var batch in store.ReadThreadEventsAsync(thread, request, cancellationToken).ConfigureAwait(false))
        {
            var deliveries = new List<AgentEventDelivery>(batch.Events.Count);
            foreach (var evt in batch.Events)
            {
                var route = await AgentEventRoutes.CreateFromStoreAsync(store, evt, cancellationToken).ConfigureAwait(false);
                deliveries.Add(new AgentEventDelivery(evt, route.ToPublic()));
            }
            yield return new ThreadDeliveryBatch(deliveries, batch.Generation);
        }
    }

    private static bool MatchesMetadata(Dictionary<string, object> metadata, Dictionary<string, object> filter)
    {
        foreach (var (key, expected) in filter)
        {
            if (!metadata.TryGetValue(key, out var actual) ||
                !string.Equals(actual?.ToString() ?? string.Empty, expected?.ToString() ?? string.Empty, StringComparison.Ordinal))
                return false;
        }
        return true;
    }

    private static bool IsNull(object? value) =>
        value is null or JsonElement { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined };
}

/// <summary>Committed events of one journal generation, each with its route.</summary>
/// <param name="Deliveries">The events in journal order, each paired with its route.</param>
/// <param name="Generation">The journal generation the events belong to.</param>
public sealed record ThreadDeliveryBatch(IReadOnlyList<AgentEventDelivery> Deliveries, long Generation);
