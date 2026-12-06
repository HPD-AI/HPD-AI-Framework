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
    private readonly Dictionary<ChannelKey, ChannelKey> _aliases = [];
    private readonly Dictionary<ChannelKey, ChannelCheckpoint> _checkpoints = [];

    /// <inheritdoc />
    public ValueTask<ChannelScope?> GetAsync(ChannelKey key, CancellationToken cancellationToken = default)
    {
        lock (_gate)
            return ValueTask.FromResult(_scopes.GetValueOrDefault(Resolve(key)));
    }

    /// <inheritdoc />
    public ValueTask SetAsync(ChannelKey key, ChannelScope scope, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        lock (_gate)
        {
            if (_aliases.ContainsKey(key))
                throw new InvalidOperationException($"Channel key '{key}' is an alias; set the key it aliases.");
            if (_scopes.TryGetValue(key, out var stored))
            {
                if (stored == scope)
                    return ValueTask.CompletedTask;
                throw new InvalidOperationException(
                    $"Channel key '{key}' already uses another scope. Remove the key from the channel store to choose again.");
            }
            if (_holders.TryGetValue(scope, out var holder))
                throw new ChannelScopeInUseException(key, scope, holder);
            _scopes[key] = scope;
            _holders[scope] = key;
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
                throw new InvalidOperationException($"Channel key '{key}' is not stored; open it before adding an alias.");
            if (_scopes.ContainsKey(alias))
                throw new InvalidOperationException($"Channel key '{alias}' is a key of its own and cannot be an alias.");
            if (_aliases.TryGetValue(alias, out var existing) && existing != target)
                throw new InvalidOperationException($"Channel key '{alias}' already aliases '{existing}'.");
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
                throw new InvalidOperationException($"Channel key '{key}' is not stored; open it before saving a checkpoint.");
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
}
