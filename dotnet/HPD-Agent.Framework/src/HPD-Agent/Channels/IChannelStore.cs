namespace HPD.Agent.Channels;

/// <summary>
/// The only data a channel stores, outside the session: which scope each platform key's conversation lives in, the
/// keys that alias it, and a checkpoint per key.
/// </summary>
/// <remarks>
/// <para>Rules every implementation keeps:</para>
/// <list type="bullet">
/// <item><see cref="GetAsync"/>, <see cref="GetKeyAsync"/>, <see cref="GetCheckpointAsync"/> and <see cref="SetCheckpointAsync"/> follow an alias to its key.</item>
/// <item><see cref="SetAsync"/> sets a key once. Setting the same scope again does nothing; a different scope is refused.
/// A scope held by another key is refused with <see cref="ChannelScopeInUseException"/>: a session or thread belongs
/// to at most one channel.</item>
/// <item>A session holds one session-scope key or thread-scope keys, never both: <see cref="SetAsync"/> refuses the
/// other kind with <see cref="ChannelScopeInUseException"/>. A session channel reads every thread of its session, so it
/// would repeat a thread channel's output. <see cref="RemoveAsync"/> frees the session for either kind.</item>
/// <item><see cref="AddAliasAsync"/> needs the key to exist, and an alias cannot be a key.</item>
/// <item><see cref="RemoveAsync"/> on a key removes it, its aliases and its checkpoint; on an alias, only the alias.</item>
/// </list>
/// </remarks>
public interface IChannelStore
{
    /// <summary>The scope stored for <paramref name="key"/> or the key it aliases; null when there is none.</summary>
    ValueTask<ChannelScope?> GetAsync(ChannelKey key, CancellationToken cancellationToken = default);

    /// <summary>
    /// The stored key <paramref name="key"/> stands for: itself when it is a key, the key it aliases when it is an
    /// alias, or null when neither is stored.
    /// </summary>
    ValueTask<ChannelKey?> GetKeyAsync(ChannelKey key, CancellationToken cancellationToken = default);

    /// <summary>Stores <paramref name="key"/>'s scope, on its first open.</summary>
    /// <exception cref="ChannelScopeInUseException">
    /// Another key holds <paramref name="scope"/>, or holds a scope of the other kind in the same session.
    /// </exception>
    /// <exception cref="InvalidOperationException"><paramref name="key"/> holds another scope, or is an alias.</exception>
    ValueTask SetAsync(ChannelKey key, ChannelScope scope, CancellationToken cancellationToken = default);

    /// <summary>Makes <paramref name="alias"/> find <paramref name="key"/>'s conversation, as when a platform renames a thread.</summary>
    /// <exception cref="InvalidOperationException"><paramref name="key"/> is not stored, or <paramref name="alias"/> is a key or another key's alias.</exception>
    ValueTask AddAliasAsync(ChannelKey alias, ChannelKey key, CancellationToken cancellationToken = default);

    /// <summary>Removes a key with its aliases and checkpoint, or removes one alias. Nothing stored: nothing happens.</summary>
    ValueTask RemoveAsync(ChannelKey key, CancellationToken cancellationToken = default);

    /// <summary>The checkpoint of <paramref name="key"/> or the key it aliases; null when none was set.</summary>
    ValueTask<ChannelCheckpoint?> GetCheckpointAsync(ChannelKey key, CancellationToken cancellationToken = default);

    /// <summary>Replaces the checkpoint of <paramref name="key"/> or the key it aliases.</summary>
    /// <exception cref="InvalidOperationException"><paramref name="key"/> is not stored.</exception>
    ValueTask SetCheckpointAsync(ChannelKey key, ChannelCheckpoint checkpoint, CancellationToken cancellationToken = default);

    /// <summary>Every key with a checkpoint, for an adapter that resumes its conversations on startup.</summary>
    IAsyncEnumerable<(ChannelKey Key, ChannelCheckpoint Checkpoint)> ListCheckpointsAsync(
        CancellationToken cancellationToken = default);
}

/// <summary>
/// A session or thread already belongs to another channel, or the session already has a channel of the other kind:
/// a session channel and thread channels never share a session.
/// </summary>
public sealed class ChannelScopeInUseException : InvalidOperationException
{
    /// <summary>Creates the exception.</summary>
    public ChannelScopeInUseException(ChannelKey key, ChannelScope scope, ChannelKey holder, ChannelScope holderScope)
        : base($"Channel '{key}' cannot use {Describe(scope)}: channel '{holder}' already uses {Describe(holderScope)}. " +
               "Give each channel its own session, or attach every channel of a shared session to its own thread; " +
               "to take the scope over, remove the other channel's key from the channel store first.")
    {
        Key = key;
        Scope = scope;
        Holder = holder;
        HolderScope = holderScope;
    }

    /// <summary>The key that was refused.</summary>
    public ChannelKey Key { get; }

    /// <summary>The scope it asked for.</summary>
    public ChannelScope Scope { get; }

    /// <summary>A key in the way: it holds <see cref="Scope"/>, or a scope of the other kind in the same session.</summary>
    public ChannelKey Holder { get; }

    /// <summary>The scope <see cref="Holder"/> holds.</summary>
    public ChannelScope HolderScope { get; }

    /// <summary>The stable error code, <c>channel_session_in_use</c>.</summary>
    public string Code => "channel_session_in_use";

    private static string Describe(ChannelScope scope) => scope switch
    {
        ChannelScope.Session session => $"session '{session.SessionId}'",
        ChannelScope.Thread thread => $"thread '{thread.Key.ThreadId}' of session '{thread.Key.SessionId}'",
        _ => "that scope"
    };
}
