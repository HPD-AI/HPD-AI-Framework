using System.Runtime.CompilerServices;
using HPD.Graph.Abstractions.Artifacts;

namespace HPD.Graph.Core.Artifacts;

/// <summary>
/// Keeps artifact versions in this process's memory: for tests, and for work whose history need not outlive it.
/// </summary>
/// <remarks>
/// Each partition of an artifact has versions of its own. Its locks hold off other work in this process only.
/// </remarks>
public class InMemoryArtifactRegistry : IArtifactRegistry
{
    private readonly object _gate = new();
    private readonly Dictionary<ArtifactKey, Entry> _entries = [];
    private readonly Dictionary<(ArtifactKey Key, PartitionKey? Partition), SemaphoreSlim> _locks = [];

    /// <inheritdoc />
    public Task<string?> GetLatestVersionAsync(
        ArtifactKey key, PartitionKey? partition = null, CancellationToken ct = default)
    {
        lock (_gate)
            return Task.FromResult(Find(key with { Partition = partition ?? key.Partition })?.Latest);
    }

    /// <inheritdoc />
    public Task<ArtifactMetadata?> GetMetadataAsync(ArtifactKey key, string version, CancellationToken ct = default)
    {
        lock (_gate)
            return Task.FromResult(Find(key)?.Versions.GetValueOrDefault(version));
    }

    /// <inheritdoc />
    public Task RegisterAsync(ArtifactKey key, string version, ArtifactMetadata metadata, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(version))
            throw new ArgumentException("Version cannot be empty", nameof(version));
        ArgumentNullException.ThrowIfNull(metadata);
        lock (_gate)
        {
            if (Find(key) is not { } entry)
                _entries[key] = entry = new Entry();
            entry.Versions[version] = metadata;
            entry.Latest = version;
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<string>> GetProducingNodeIdsAsync(
        ArtifactKey key, PartitionKey? partition = null, CancellationToken ct = default)
    {
        List<string> producers;
        lock (_gate)
        {
            producers = _entries.Where(pair => pair.Key.Path.SequenceEqual(key.Path, StringComparer.Ordinal))
                .SelectMany(pair => pair.Value.Versions.Values)
                .Select(metadata => metadata.ProducedByNodeId)
                .Where(id => !string.IsNullOrEmpty(id))
                .Select(id => id!)
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)
                .ToList();
        }

        return Task.FromResult(ArtifactProducers.Single(key, producers));
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<ArtifactKey> ListArtifactsAsync([EnumeratorCancellation] CancellationToken ct = default)
    {
        List<ArtifactKey> keys;
        lock (_gate)
            keys = _entries.Keys.Select(key => key with { Partition = null }).Distinct().ToList();
        foreach (var key in keys)
        {
            ct.ThrowIfCancellationRequested();
            yield return key;
        }

        await Task.CompletedTask;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<ArtifactKey, string>> GetLineageAsync(
        ArtifactKey key, string version, CancellationToken ct = default) =>
        (await GetMetadataAsync(key, version, ct).ConfigureAwait(false))?.InputVersions
        ?? new Dictionary<ArtifactKey, string>();

    /// <inheritdoc />
    public async Task<IAsyncDisposable?> TryAcquireMaterializationLockAsync(
        ArtifactKey key, PartitionKey? partition, TimeSpan timeout, CancellationToken ct = default)
    {
        SemaphoreSlim? semaphore;
        lock (_gate)
        {
            var name = (key with { Partition = null }, partition ?? key.Partition);
            if (!_locks.TryGetValue(name, out semaphore))
                _locks[name] = semaphore = new SemaphoreSlim(1, 1);
        }

        return await semaphore.WaitAsync(timeout, ct).ConfigureAwait(false) ? new HeldLock(semaphore) : null;
    }

    /// <inheritdoc />
    public Task<int> PruneOldVersionsAsync(ArtifactKey key, RetentionPolicy policy, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(policy);
        lock (_gate)
        {
            if (Find(key) is not { } entry)
                return Task.FromResult(0);
            var pruned = policy.SelectExpired(entry.Versions, entry.Latest, DateTimeOffset.UtcNow);
            foreach (var version in pruned)
                entry.Versions.Remove(version);
            return Task.FromResult(pruned.Count);
        }
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<ArtifactKey>> ValidateConsistencyAsync(CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<ArtifactKey>>([]);

    private Entry? Find(ArtifactKey key) => _entries.GetValueOrDefault(key);

    private sealed class Entry
    {
        internal string? Latest { get; set; }

        internal Dictionary<string, ArtifactMetadata> Versions { get; } = new(StringComparer.Ordinal);
    }

    private sealed class HeldLock(SemaphoreSlim semaphore) : IAsyncDisposable
    {
        private int _released;

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
                semaphore.Release();
            return ValueTask.CompletedTask;
        }
    }
}
