using Microsoft.Extensions.AI;

namespace HPD.Agent;

/// <summary>
/// A thread of a runtime: its address and the runtime that runs it. Every member calls the runtime with this thread's
/// session and thread ids, so it behaves exactly as that call does.
/// </summary>
/// <remarks>
/// A handle holds no thread state and reads nothing when it is made, so it is safe to keep, share across tasks and
/// recreate. Two handles on the same thread of the same runtime are equal. It is not serializable: to come back to a
/// thread later, store <see cref="Key"/> and call <see cref="AgentRuntime.Thread(ThreadKey)"/>, or store the session id
/// and call <see cref="AgentRuntime.OpenSessionAsync"/>.
/// </remarks>
public sealed class ThreadHandle : IEquatable<ThreadHandle>
{
    internal ThreadHandle(AgentRuntime runtime, ThreadKey key)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentException.ThrowIfNullOrWhiteSpace(key.SessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(key.ThreadId);
        Runtime = runtime;
        Key = key;
    }

    /// <summary>The thread's address.</summary>
    public ThreadKey Key { get; }

    /// <summary>The session the thread belongs to.</summary>
    public string SessionId => Key.SessionId;

    /// <summary>The thread's id within its session.</summary>
    public string ThreadId => Key.ThreadId;

    /// <summary>The runtime that runs the thread.</summary>
    public AgentRuntime Runtime { get; }

    /// <summary>Sends user text to the thread and returns the completed turn.</summary>
    /// <param name="userMessage">The user message.</param>
    /// <param name="agentId">The agent that answers; omitted, the default agent answers.</param>
    /// <param name="runConfig">Per-invocation configuration for the agent.</param>
    /// <param name="subAgentRunConfigs">Configurations for direct children invoked by this input.</param>
    /// <param name="cancellationToken">Cancels admission or execution.</param>
    /// <returns>The completed turn. Its <see cref="AgentTurnResult.Thread"/> is this thread.</returns>
    public Task<AgentTurnResult> RunAsync(
        string userMessage,
        string? agentId = null,
        AgentRunConfig? runConfig = null,
        IReadOnlyList<SubAgentRunConfig>? subAgentRunConfigs = null,
        CancellationToken cancellationToken = default) =>
        Runtime.RunAsync(userMessage, SessionId, ThreadId, agentId, runConfig, subAgentRunConfigs, cancellationToken);

    /// <summary>
    /// Runs an input on the thread. The input's session and thread are set to this thread's; an input that already
    /// names another session or thread is refused.
    /// </summary>
    /// <exception cref="ArgumentException">The input names a different session or thread (<c>ThreadHandleMismatch</c>).</exception>
    public AgentRun RunAsync(
        AgentInputEvent input,
        AgentRunOptions? options = null,
        CancellationToken cancellationToken = default) =>
        Runtime.RunAsync(Bind(input), options, cancellationToken);

    /// <summary>Runs structured output on the thread and returns the typed value.</summary>
    public Task<T> RunStructuredAsync<T>(
        string userMessage,
        string? agentId = null,
        AgentRunConfig? runConfig = null,
        CancellationToken cancellationToken = default) where T : class =>
        Runtime.RunStructuredAsync<T>(userMessage, SessionId, ThreadId, agentId, runConfig, cancellationToken);

    /// <summary>
    /// Answers a request. The response is routed by its <c>RequestId</c> to the thread that asked, so a request a
    /// subagent raised on its own thread can be answered through its caller's handle. The response carries no
    /// address of its own, so it reaches the asking thread whichever handle sends it.
    /// </summary>
    /// <param name="response">The response event, such as <c>request.Answer(approved: true)</c>.</param>
    /// <param name="cancellationToken">Cancels delivery.</param>
    public async ValueTask<AgentInputResult> RespondAsync(
        AgentEvent response,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(response);
        return await Runtime.RunAsync(
                new RespondInputEvent { Response = response },
                cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Pushes this thread's live events to <paramref name="handler"/>. Other threads' events are excluded.</summary>
    public IDisposable Subscribe<TEvent>(Action<TEvent> handler) where TEvent : AgentEvent =>
        Runtime.Subscribe(Key, handler);

    /// <summary>Pushes this thread's live events to <paramref name="handler"/>. Other threads' events are excluded.</summary>
    public IDisposable Subscribe<TEvent>(Func<TEvent, ValueTask> handler) where TEvent : AgentEvent =>
        Runtime.Subscribe(Key, handler);

    /// <summary>Pushes the live events of the selected hierarchy rooted at this thread to <paramref name="handler"/>.</summary>
    public IDisposable Subscribe<TEvent>(AgentEventHierarchy hierarchy, Action<TEvent> handler) where TEvent : AgentEvent =>
        Runtime.Subscribe(Key, hierarchy, handler);

    /// <summary>Pushes the live events of the selected hierarchy rooted at this thread to <paramref name="handler"/>.</summary>
    public IDisposable Subscribe<TEvent>(AgentEventHierarchy hierarchy, Func<TEvent, ValueTask> handler)
        where TEvent : AgentEvent =>
        Runtime.Subscribe(Key, hierarchy, handler);

    /// <summary>
    /// Forks the thread and returns the fork. To read the fork's <c>ForkId</c>, status or boundary, call
    /// <see cref="AgentRuntime.ForkThreadAsync(string, string, string, string?, ThreadForkOptions, CancellationToken)"/>.
    /// </summary>
    /// <param name="newThreadId">The fork's id; omitted, a new id is generated.</param>
    /// <param name="fromMessageId">The message to fork at (inclusive); omitted, the whole thread.</param>
    /// <param name="options">Fork options.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task<ThreadHandle> ForkAsync(
        string? newThreadId = null,
        string? fromMessageId = null,
        ThreadForkOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var result = await Runtime.ForkThreadAsync(
                SessionId,
                ThreadId,
                string.IsNullOrWhiteSpace(newThreadId) ? Guid.NewGuid().ToString("N") : newThreadId,
                fromMessageId,
                options ?? new ThreadForkOptions(),
                cancellationToken)
            .ConfigureAwait(false);
        return new ThreadHandle(Runtime, result.Target);
    }

    /// <summary>Creates an empty thread beneath this one, in the same session, and returns it.</summary>
    /// <param name="threadId">The new thread's id; omitted, a new id is generated.</param>
    /// <param name="name">Optional display name.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public Task<ThreadHandle> CreateChildAsync(
        string? threadId = null,
        string? name = null,
        CancellationToken cancellationToken = default) =>
        Runtime.CreateThreadAsync(SessionId, threadId, name, parent: Key, cancellationToken: cancellationToken);

    /// <summary>Returns a handle on another thread of the same session, without reading the store.</summary>
    public ThreadHandle Sibling(string threadId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(threadId);
        return new ThreadHandle(Runtime, new ThreadKey(SessionId, threadId));
    }

    /// <summary>Deletes the thread; with <paramref name="recursive"/>, its forked descendants too.</summary>
    public Task DeleteAsync(bool recursive = false, CancellationToken cancellationToken = default) =>
        Runtime.DeleteThreadAsync(SessionId, ThreadId, recursive, cancellationToken);

    /// <summary>Reads the thread from the store, or null when it does not exist.</summary>
    public Task<Thread?> ProjectAsync(
        ThreadProjectionPurpose purpose = ThreadProjectionPurpose.ThreadHistory,
        CancellationToken cancellationToken = default) =>
        Runtime.SessionStore.ProjectThreadAsync(SessionId, ThreadId, purpose, cancellationToken).AsTask();

    /// <inheritdoc />
    public bool Equals(ThreadHandle? other) =>
        other is not null && ReferenceEquals(Runtime, other.Runtime) && Key == other.Key;

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is ThreadHandle other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => HashCode.Combine(Runtime, Key);

    /// <summary>Returns <c>sessionId/threadId</c>.</summary>
    public override string ToString() => $"{SessionId}/{ThreadId}";

    private AgentInputEvent Bind(AgentInputEvent input)
    {
        ArgumentNullException.ThrowIfNull(input);
        if ((input.SessionId is { Length: > 0 } sessionId && !string.Equals(sessionId, SessionId, StringComparison.Ordinal)) ||
            (input.ThreadId is { Length: > 0 } threadId && !string.Equals(threadId, ThreadId, StringComparison.Ordinal)))
        {
            throw new ArgumentException(
                $"ThreadHandleMismatch: the input names '{input.SessionId}/{input.ThreadId}', not this thread '{this}'.",
                nameof(input));
        }
        return input with { SessionId = SessionId, ThreadId = ThreadId };
    }
}
