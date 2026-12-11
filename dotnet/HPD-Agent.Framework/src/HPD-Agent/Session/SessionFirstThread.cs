namespace HPD.Agent;

/// <summary>Resolves the thread a session runs on when the caller names none: the session's first thread.</summary>
internal static class SessionFirstThread
{
    /// <summary>
    /// Returns the session's first thread. A session created without a thread gets its first thread here, on first
    /// use. A session whose first thread was deleted, or that was stored without one and already has threads, has
    /// none to use.
    /// </summary>
    /// <exception cref="SessionNotFoundException">The session does not exist.</exception>
    /// <exception cref="AmbiguousThreadException">The session has no first thread to use.</exception>
    public static async Task<string> ResolveAsync(
        ISessionStore store,
        string sessionId,
        CancellationToken cancellationToken)
    {
        var session = await store.LoadSessionAsync(sessionId, cancellationToken).ConfigureAwait(false)
            ?? throw new SessionNotFoundException(sessionId);
        if (session.FirstThreadId is { } recorded &&
            await store.GetThreadAsync(new ThreadKey(sessionId, recorded), cancellationToken).ConfigureAwait(false) is not null)
            return recorded;

        return await SessionStoreQueryExtensions.WithSessionLockAsync(store, sessionId, async () =>
        {
            var current = await store.LoadSessionAsync(sessionId, cancellationToken).ConfigureAwait(false)
                ?? throw new SessionNotFoundException(sessionId);
            var threads = (await store.CollectThreadDescriptorsAsync(sessionId, cancellationToken: cancellationToken)
                    .ConfigureAwait(false))
                .Select(static descriptor => descriptor.Key.ThreadId)
                .ToList();
            if (current.FirstThreadId is { } first)
            {
                if (threads.Contains(first, StringComparer.Ordinal))
                    return first;
                throw new AmbiguousThreadException(sessionId, threads);
            }
            if (threads.Count > 0)
                throw new AmbiguousThreadException(sessionId, threads);

            // A session created without a thread gets its first thread on first use.
            var created = await store.CreateThreadAsync(sessionId, Guid.NewGuid().ToString("N"),
                    cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            current.FirstThreadId = created.Id;
            current.LastActivity = created.LastActivity;
            await store.SaveSessionAsync(current, cancellationToken).ConfigureAwait(false);
            return created.Id;
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Returns the thread an input that names its session but no thread would run on, without creating one, or null
    /// when it has none yet.
    /// </summary>
    public static async ValueTask<string?> PeekAsync(
        ISessionStore store,
        string sessionId,
        CancellationToken cancellationToken) =>
        (await store.LoadSessionAsync(sessionId, cancellationToken).ConfigureAwait(false))?.FirstThreadId;
}
