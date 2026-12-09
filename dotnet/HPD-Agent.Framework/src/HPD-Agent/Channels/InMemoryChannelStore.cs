using System.Runtime.CompilerServices;

namespace HPD.Agent.Channels;

/// <summary>
/// An <see cref="IChannelStore"/> kept in memory, the default. Keys are lost on restart, so a bot's next message
/// starts a new session; use a file or HPD Base store to keep conversations across restarts.
/// </summary>
public sealed class InMemoryChannelStore : IChannelStore
{
    private readonly object _gate = new();
    private readonly Dictionary<ChannelKey, ChannelScope> _scopes = [];
    private readonly Dictionary<ChannelScope, ChannelKey> _holders = [];
    // The held thread scopes of each session, to find one without scanning every holder.
    private readonly Dictionary<string, HashSet<ChannelScope.Thread>> _threads = [];
    private readonly Dictionary<ChannelKey, ChannelKey> _aliases = [];
    private readonly Dictionary<ChannelKey, ChannelCheckpoint> _checkpoints = [];

    /// <inheritdoc />
    public ValueTask<ChannelScope?> GetAsync(ChannelKey key, CancellationToken cancellationToken = default)
    {
        lock (_gate)
            return ValueTask.FromResult(_scopes.GetValueOrDefault(Resolve(key)));
    }

    /// <inheritdoc />
    public ValueTask<ChannelKey?> GetKeyAsync(ChannelKey key, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            var target = Resolve(key);
            return ValueTask.FromResult<ChannelKey?>(_scopes.ContainsKey(target) ? target : null);
        }
    }

    /// <inheritdoc />
    public ValueTask SetAsync(ChannelKey key, ChannelScope scope, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        lock (_gate)
        {
            if (_aliases.ContainsKey(key))
                throw new InvalidOperationException(
                    $"Channel key '{key}' is an alias of '{_aliases[key]}'. Set the scope on '{_aliases[key]}', or " +
                    "remove the alias with RemoveAsync first.");
            if (_scopes.TryGetValue(key, out var stored))
            {
                if (stored == scope)
                    return ValueTask.CompletedTask;
                throw new InvalidOperationException(
                    $"Channel key '{key}' already uses another scope. Remove the key with RemoveAsync to choose again.");
            }
            if (FindHolder(scope) is { } holder)
                throw new ChannelScopeInUseException(key, scope, holder.Key, holder.Scope);
            _scopes[key] = scope;
            _holders[scope] = key;
            if (scope is ChannelScope.Thread thread)
            {
                if (!_threads.TryGetValue(thread.SessionId, out var threads))
                    _threads[thread.SessionId] = threads = [];
                threads.Add(thread);
            }
        }
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask AddAliasAsync(ChannelKey alias, ChannelKey key, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            var target = Resolve(key);
            if (!_scopes.ContainsKey(target))
                throw new InvalidOperationException(
                    $"Channel key '{key}' is not stored. Open it with AgentRuntime.Channels.GetOrOpenAsync or " +
                    "AttachAsync before adding an alias.");
            if (_scopes.ContainsKey(alias))
                throw new InvalidOperationException(
                    $"Channel key '{alias}' is a key of its own and cannot be an alias. Use another alias key, or " +
                    $"remove '{alias}' with RemoveAsync first.");
            if (_aliases.TryGetValue(alias, out var existing) && existing != target)
                throw new InvalidOperationException(
                    $"Channel key '{alias}' already aliases '{existing}'. Remove the alias with RemoveAsync first to " +
                    $"point it at '{target}'.");
            _aliases[alias] = target;
        }
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask RemoveAsync(ChannelKey key, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            if (_aliases.Remove(key))
                return ValueTask.CompletedTask;
            if (!_scopes.Remove(key, out var scope))
                return ValueTask.CompletedTask;
            _holders.Remove(scope);
            if (scope is ChannelScope.Thread thread && _threads.TryGetValue(thread.SessionId, out var threads) &&
                threads.Remove(thread) && threads.Count == 0)
                _threads.Remove(thread.SessionId);
            _checkpoints.Remove(key);
            foreach (var alias in _aliases.Where(pair => pair.Value == key).Select(pair => pair.Key).ToList())
                _aliases.Remove(alias);
        }
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask<ChannelCheckpoint?> GetCheckpointAsync(ChannelKey key, CancellationToken cancellationToken = default)
    {
        lock (_gate)
            return ValueTask.FromResult(_checkpoints.GetValueOrDefault(Resolve(key)));
    }

    /// <inheritdoc />
    public ValueTask SetCheckpointAsync(ChannelKey key, ChannelCheckpoint checkpoint, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(checkpoint);
        lock (_gate)
        {
            var target = Resolve(key);
            if (!_scopes.ContainsKey(target))
                throw new InvalidOperationException(
                    $"Channel key '{key}' is not stored. Open it with AgentRuntime.Channels.GetOrOpenAsync or " +
                    "AttachAsync before saving a checkpoint.");
            _checkpoints[target] = checkpoint;
        }
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<(ChannelKey Key, ChannelCheckpoint Checkpoint)> ListCheckpointsAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        List<(ChannelKey, ChannelCheckpoint)> snapshot;
        lock (_gate)
            snapshot = _checkpoints.Select(pair => (pair.Key, pair.Value)).ToList();
        foreach (var entry in snapshot)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return entry;
        }
        await Task.CompletedTask.ConfigureAwait(false);
    }

    private ChannelKey Resolve(ChannelKey key) => _aliases.GetValueOrDefault(key, key);

    // The key holding the scope, or a scope of the other kind in its session; null when the scope is free.
    private (ChannelKey Key, ChannelScope Scope)? FindHolder(ChannelScope scope)
    {
        if (_holders.TryGetValue(scope, out var holder))
            return (holder, scope);
        if (scope is ChannelScope.Thread)
        {
            var session = new ChannelScope.Session(scope.SessionId);
            return _holders.TryGetValue(session, out var sessionHolder) ? (sessionHolder, session) : null;
        }
        if (_threads.TryGetValue(scope.SessionId, out var threads))
        {
            var thread = threads.First();
            return (_holders[thread], thread);
        }
        return null;
    }
}
