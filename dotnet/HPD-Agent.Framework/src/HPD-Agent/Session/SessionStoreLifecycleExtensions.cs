namespace HPD.Agent;

/// <summary>Creates and persists sessions and threads without requiring an <see cref="Agent"/>.</summary>
public static class SessionStoreLifecycleExtensions
{
    /// <summary>
    /// Creates a session with a new or caller-selected ID.
    /// </summary>
    /// <exception cref="InvalidOperationException">A session with the same ID already exists.</exception>
    public static async ValueTask<Session> CreateSessionAsync(
        this ISessionStore store,
        string? sessionId = null,
        Dictionary<string, object>? metadata = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(store);

        var id = string.IsNullOrWhiteSpace(sessionId)
            ? Guid.NewGuid().ToString()
            : sessionId;
        var session = new Session(id)
        {
            Store = store
        };

        if (metadata is not null)
        {
            foreach (var (key, value) in metadata)
                session.AddMetadata(key, value);
        }

        if (!await store.TryCreateSessionAsync(session, cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException(
                $"Session '{id}' already exists. Session IDs must be unique; " +
                "use a different ID or load the existing session.");
        }

        return session;
    }

    /// <summary>
    /// Creates an empty thread in an existing session.
    /// </summary>
    /// <param name="store">The session store that owns the session.</param>
    /// <param name="sessionId">The existing session identifier.</param>
    /// <param name="threadId">Optional thread identifier. When omitted, a GUID is generated.</param>
    /// <param name="name">Optional display name.</param>
    /// <param name="description">Optional description.</param>
    /// <param name="tags">Optional tags.</param>
    /// <param name="metadata">Optional metadata; entries with a null value are ignored.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <exception cref="SessionNotFoundException">The session does not exist.</exception>
    /// <exception cref="InvalidOperationException">A thread with the same ID already exists.</exception>
    public static async ValueTask<Thread> CreateThreadAsync(
        this ISessionStore store,
        string sessionId,
        string? threadId = null,
        string? name = null,
        string? description = null,
        IEnumerable<string>? tags = null,
        IReadOnlyDictionary<string, object?>? metadata = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        var session = await store.LoadSessionAsync(sessionId, cancellationToken).ConfigureAwait(false)
            ?? throw new SessionNotFoundException(sessionId);
        session.Store = store;

        var thread = session.CreateThread(threadId);
        if (!string.IsNullOrWhiteSpace(name))
            thread.Name = name;
        if (description is not null)
            thread.Description = description;
        if (tags is not null)
            thread.Tags = tags.ToList();
        if (metadata is not null)
        {
            var set = metadata
                .Where(static entry => entry.Value is not null)
                .ToDictionary(static entry => entry.Key, static entry => entry.Value!, StringComparer.Ordinal);
            thread.ApplyRuntimeMetadata(set);
            foreach (var (key, value) in set)
                thread.Metadata[key] = value;
        }

        try
        {
            await store.SaveInitialThreadAsync(sessionId, thread, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (ThreadAppendConflictException)
        {
            throw new InvalidOperationException(
                $"Thread '{thread.Id}' already exists in session '{sessionId}'.");
        }

        session.LastActivity = thread.LastActivity;
        await store.SaveSessionAsync(session, cancellationToken).ConfigureAwait(false);
        return thread;
    }
}
