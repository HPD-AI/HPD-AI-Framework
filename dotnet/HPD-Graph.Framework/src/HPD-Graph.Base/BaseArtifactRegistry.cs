using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using HPD.Base;
using HPD.Graph.Abstractions.Artifacts;

namespace HPD.Graph.Base;

/// <summary>One artifact, or one partition of it: which version is the latest, and who is making it.</summary>
[BaseCollection("hpd.graph.artifacts", typeof(BaseGraphActivationJsonContext), Name = "HPD Graph artifacts")]
public sealed partial record BaseArtifactRecord
{
    /// <summary>Gets a hash of the artifact's path, the same for all its partitions.</summary>
    [BaseField(
        "hpd.graph.artifact.path-key",
        Operators = BaseFieldOperator.Equal | BaseFieldOperator.Order,
        Presence = BaseFieldPresence.Required,
        Nullability = BaseFieldNullability.NonNullable,
        MinimumUtf8Bytes = 1,
        MaximumUtf8Bytes = 64)]
    public required string PathKey { get; init; }

    /// <summary>Gets a hash of the artifact's path and partition.</summary>
    [BaseField(
        "hpd.graph.artifact.key",
        Operators = BaseFieldOperator.Equal | BaseFieldOperator.Order,
        Presence = BaseFieldPresence.Required,
        Nullability = BaseFieldNullability.NonNullable,
        MinimumUtf8Bytes = 1,
        MaximumUtf8Bytes = 64)]
    public required string ArtifactKey { get; init; }

    /// <summary>Gets the artifact's path and partition as text, to read by eye.</summary>
    [BaseField("hpd.graph.artifact.name")]
    public required string Name { get; init; }

    /// <summary>Gets the artifact's path.</summary>
    [BaseField("hpd.graph.artifact.path")]
    public required string Path { get; init; }

    /// <summary>Gets the latest version; empty until there is one.</summary>
    [BaseField("hpd.graph.artifact.latest")]
    public required string Latest { get; init; }

    /// <summary>Gets the ids of the nodes that made versions of it.</summary>
    [BaseField("hpd.graph.artifact.producers")]
    public required string Producers { get; init; }

    /// <summary>Gets the token of who is making it now; empty when nobody is.</summary>
    [BaseField("hpd.graph.artifact.lock-token")]
    public required string LockToken { get; init; }

    /// <summary>Gets when that lock ends unrenewed.</summary>
    [BaseField("hpd.graph.artifact.locked-until")]
    [JsonConverter(typeof(BaseUtcDateTimeJsonConverter))]
    public required DateTimeOffset LockedUntil { get; init; }
}

/// <summary>One version of an artifact, or of one partition of it.</summary>
[BaseCollection("hpd.graph.artifact-versions", typeof(BaseGraphActivationJsonContext), Name = "HPD Graph artifact versions")]
public sealed partial record BaseArtifactVersionRecord
{
    /// <summary>Gets the <see cref="BaseArtifactRecord.ArtifactKey"/> of what it is a version of.</summary>
    [BaseField(
        "hpd.graph.artifact-version.artifact-key",
        Operators = BaseFieldOperator.Equal | BaseFieldOperator.Order,
        Presence = BaseFieldPresence.Required,
        Nullability = BaseFieldNullability.NonNullable,
        MinimumUtf8Bytes = 1,
        MaximumUtf8Bytes = 64)]
    public required string ArtifactKey { get; init; }

    /// <summary>Gets the version.</summary>
    [BaseField(
        "hpd.graph.artifact-version.version",
        Operators = BaseFieldOperator.Equal | BaseFieldOperator.Order,
        Presence = BaseFieldPresence.Required,
        Nullability = BaseFieldNullability.NonNullable,
        MinimumUtf8Bytes = 1,
        MaximumUtf8Bytes = 512)]
    public required string Version { get; init; }

    /// <summary>Gets when it was made.</summary>
    [BaseField("hpd.graph.artifact-version.created-at")]
    [JsonConverter(typeof(BaseUtcDateTimeJsonConverter))]
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>Gets the node that made it; empty when not known.</summary>
    [BaseField("hpd.graph.artifact-version.node-id")]
    public required string NodeId { get; init; }

    /// <summary>Gets the execution that made it; empty when not known.</summary>
    [BaseField("hpd.graph.artifact-version.execution-id")]
    public required string ExecutionId { get; init; }

    /// <summary>Gets the versions of the artifacts it was made from.</summary>
    [BaseField("hpd.graph.artifact-version.inputs")]
    public required string Inputs { get; init; }

    /// <summary>Gets what else was recorded of it, such as scores, as JSON that says the types; empty when nothing.</summary>
    [BaseField("hpd.graph.artifact-version.metadata")]
    public required string Metadata { get; init; }
}

/// <summary>
/// Keeps artifact versions in HPD.Base: what was made, from what, when, and which version is the latest, across
/// restarts and between processes. What was made is not in it; that is where the node put it, or in the node cache.
/// </summary>
/// <remarks>
/// Its lock is held for a minute at a time and renewed while the work goes on, so the lock of a process that died lets
/// go by itself.
/// </remarks>
public sealed class BaseArtifactRegistry : IArtifactRegistry
{
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan LongestWait = TimeSpan.FromSeconds(1);

    private readonly BaseGraphRecords<BaseArtifactRecord> _artifacts;
    private readonly BaseGraphRecords<BaseArtifactVersionRecord> _versions;
    private readonly TimeProvider _time;

    /// <summary>Keeps artifacts through collection sessions, such as an activation's.</summary>
    public BaseArtifactRegistry(
        BaseCollectionSession<BaseArtifactRecord> artifacts,
        BaseCollectionSession<BaseArtifactVersionRecord> versions,
        TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(artifacts);
        ArgumentNullException.ThrowIfNull(versions);
        _artifacts = new(artifacts, "A graph artifact");
        _versions = new(versions, "A graph artifact version");
        _time = time ?? TimeProvider.System;
    }

    /// <summary>Keeps artifacts through a session of <see cref="BaseGraphResults.StorePrincipal"/>.</summary>
    public BaseArtifactRegistry(IBaseSessionFactory sessions, TimeProvider? time = null)
        : this(
            (sessions ?? throw new ArgumentNullException(nameof(sessions)))
                .For(BaseGraphResults.StorePrincipal).Collection(BaseArtifactRecord.Collection),
            sessions.For(BaseGraphResults.StorePrincipal).Collection(BaseArtifactVersionRecord.Collection),
            time)
    {
    }

    /// <inheritdoc />
    public async Task<string?> GetLatestVersionAsync(
        ArtifactKey key, PartitionKey? partition = null, CancellationToken ct = default) =>
        await FindAsync(key with { Partition = partition ?? key.Partition }, ct).ConfigureAwait(false) is { Latest.Length: > 0 } artifact
            ? artifact.Latest
            : null;

    /// <inheritdoc />
    public async Task<ArtifactMetadata?> GetMetadataAsync(ArtifactKey key, string version, CancellationToken ct = default) =>
        await _versions.FindAsync(VersionId(key, version), ct).ConfigureAwait(false) is { } record ? Read(record.Value) : null;

    /// <inheritdoc />
    /// <exception cref="NotSupportedException">The metadata holds a value that could not be read back as it was.</exception>
    public async Task RegisterAsync(ArtifactKey key, string version, ArtifactMetadata metadata, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(version))
            throw new ArgumentException("Version cannot be empty", nameof(version));
        ArgumentNullException.ThrowIfNull(metadata);

        // The version first, so that the latest version is always one that can be read.
        await _versions.PutAsync(VersionId(key, version), new BaseArtifactVersionRecord
        {
            ArtifactKey = Hash(key),
            Version = version,
            CreatedAt = metadata.CreatedAt.ToUniversalTime(),
            NodeId = metadata.ProducedByNodeId ?? string.Empty,
            ExecutionId = metadata.ExecutionId ?? string.Empty,
            Inputs = StoredValue.ToJson(metadata.InputVersions),
            Metadata = metadata.CustomMetadata is null ? string.Empty : StoredValue.ToJson(metadata.CustomMetadata),
        }, ct).ConfigureAwait(false);
        await _artifacts.ChangeAsync(ArtifactId(key), existing =>
        {
            var artifact = existing ?? New(key);
            var producers = Producers(artifact);
            return metadata.ProducedByNodeId is { Length: > 0 } producer && !producers.Contains(producer)
                ? artifact with { Latest = version, Producers = Join([.. producers, producer]) }
                : artifact with { Latest = version };
        }, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>> GetProducingNodeIdsAsync(
        ArtifactKey key, PartitionKey? partition = null, CancellationToken ct = default)
    {
        var path = PathHash(key);
        var records = await _artifacts.ListAsync(query => query
            .Where(BaseArtifactRecord.Fields.PathKey, path)
            .OrderBy(BaseArtifactRecord.Fields.ArtifactKey), ct).ConfigureAwait(false);
        return ArtifactProducers.Single(key, records
            .SelectMany(record => Producers(record.Value))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList());
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<ArtifactKey> ListArtifactsAsync([EnumeratorCancellation] CancellationToken ct = default)
    {
        // By path, so that the partitions of one artifact follow each other.
        string? previous = null;
        foreach (var record in await _artifacts.ListAsync(query => query
                     .OrderBy(BaseArtifactRecord.Fields.PathKey)
                     .ThenBy(BaseArtifactRecord.Fields.ArtifactKey), ct).ConfigureAwait(false))
        {
            if (record.Value.Latest.Length == 0 || record.Value.PathKey == previous)
                continue;
            previous = record.Value.PathKey;
            yield return new ArtifactKey { Path = Split(record.Value.Path) };
        }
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
        key = key with { Partition = partition ?? key.Partition };
        var token = Guid.NewGuid().ToString("N");
        var started = _time.GetTimestamp();
        var wait = TimeSpan.FromMilliseconds(50);
        while (true)
        {
            var locked = await _artifacts.ChangeAsync(ArtifactId(key), existing =>
            {
                var artifact = existing ?? New(key);
                var now = _time.GetUtcNow();
                return artifact.LockToken.Length > 0 && artifact.LockedUntil > now
                    ? null
                    : artifact with { LockToken = token, LockedUntil = now + Lease };
            }, ct).ConfigureAwait(false);
            if (locked)
                return new HeldLock(this, ArtifactId(key), token);
            var left = timeout == Timeout.InfiniteTimeSpan ? LongestWait : timeout - _time.GetElapsedTime(started);
            if (left <= TimeSpan.Zero)
                return null;
            await Task.Delay(left < wait ? left : wait, _time, ct).ConfigureAwait(false);
            wait = wait * 2 < LongestWait ? wait * 2 : LongestWait;
        }
    }

    /// <inheritdoc />
    public async Task<int> PruneOldVersionsAsync(ArtifactKey key, RetentionPolicy policy, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(policy);
        var artifact = Hash(key);
        var records = (await _versions.ListAsync(query => query
                .Where(BaseArtifactVersionRecord.Fields.ArtifactKey, artifact)
                .OrderBy(BaseArtifactVersionRecord.Fields.Version), ct).ConfigureAwait(false))
            .ToDictionary(record => record.Value.Version, StringComparer.Ordinal);
        var expired = policy.SelectExpired(
            records.ToDictionary(pair => pair.Key, pair => Read(pair.Value.Value), StringComparer.Ordinal),
            await GetLatestVersionAsync(key, ct: ct).ConfigureAwait(false),
            _time.GetUtcNow());
        var pruned = 0;
        foreach (var version in expired)
        {
            // One that was registered again since it was read stays.
            if (await _versions.DeleteAsync(VersionId(key, version), records[version].Revision, ct).ConfigureAwait(false))
                pruned++;
        }

        return pruned;
    }

    /// <summary>The artifacts whose latest version has no record of its own.</summary>
    public async Task<IReadOnlyList<ArtifactKey>> ValidateConsistencyAsync(CancellationToken ct = default)
    {
        var orphans = new HashSet<ArtifactKey>();
        foreach (var record in await _artifacts.ListAsync(
                     query => query.OrderBy(BaseArtifactRecord.Fields.ArtifactKey), ct).ConfigureAwait(false))
        {
            var artifact = record.Value;
            if (artifact.Latest.Length > 0 && await _versions.FindAsync(
                    VersionId(artifact.ArtifactKey, artifact.Latest), ct).ConfigureAwait(false) is null)
                orphans.Add(new ArtifactKey { Path = Split(artifact.Path) });
        }

        return orphans.ToList();
    }

    private async Task<BaseArtifactRecord?> FindAsync(ArtifactKey key, CancellationToken ct) =>
        (await _artifacts.FindAsync(ArtifactId(key), ct).ConfigureAwait(false))?.Value;

    private static ArtifactMetadata Read(BaseArtifactVersionRecord record) => new()
    {
        CreatedAt = record.CreatedAt,
        InputVersions = StoredValue.ToVersions(record.Inputs),
        ProducedByNodeId = record.NodeId.Length == 0 ? null : record.NodeId,
        ExecutionId = record.ExecutionId.Length == 0 ? null : record.ExecutionId,
        CustomMetadata = record.Metadata.Length == 0 ? null : StoredValue.FromJson(record.Metadata),
    };

    private static BaseArtifactRecord New(ArtifactKey key) => new()
    {
        PathKey = PathHash(key), ArtifactKey = Hash(key), Name = key.ToString(), Path = Join(key.Path),
        Latest = string.Empty, Producers = Join([]), LockToken = string.Empty, LockedUntil = DateTimeOffset.UnixEpoch,
    };

    private static string[] Producers(BaseArtifactRecord artifact) => Split(artifact.Producers);

    private static string Join(IEnumerable<string> parts) =>
        StoredValue.ToJson(new Dictionary<string, object> { ["parts"] = parts.ToArray() });

    private static string[] Split(string json) => (string[])StoredValue.FromJson(json)["parts"];

    private static string PathHash(ArtifactKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return BaseGraphRecords<BaseArtifactRecord>.Hash(Join(key.Path));
    }

    private static string Hash(ArtifactKey key) => key.Partition is { } partition
        ? BaseGraphRecords<BaseArtifactRecord>.Hash(PathHash(key), Join(partition.Dimensions))
        : PathHash(key);

    private static RecordId ArtifactId(ArtifactKey key) => BaseGraphRecords<BaseArtifactRecord>.Key(Hash(key));

    private static RecordId VersionId(ArtifactKey key, string version) => VersionId(Hash(key), version);

    private static RecordId VersionId(string artifact, string version) =>
        BaseGraphRecords<BaseArtifactVersionRecord>.Key(artifact, version);

    private sealed class HeldLock : IAsyncDisposable
    {
        private readonly BaseArtifactRegistry _registry;
        private readonly RecordId _id;
        private readonly string _token;
        private readonly CancellationTokenSource _released = new();
        private readonly Task _renewing;
        private int _disposed;

        internal HeldLock(BaseArtifactRegistry registry, RecordId id, string token)
        {
            (_registry, _id, _token) = (registry, id, token);
            _renewing = RenewAsync();
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            await _released.CancelAsync().ConfigureAwait(false);
            await _renewing.ConfigureAwait(false);
            _released.Dispose();
            await _registry._artifacts.ChangeAsync(_id, artifact => artifact?.LockToken == _token
                ? artifact with { LockToken = string.Empty, LockedUntil = DateTimeOffset.UnixEpoch }
                : null, CancellationToken.None).ConfigureAwait(false);
        }

        // Until it is released, or another has taken it because it could not be renewed in time. Two that make the
        // same artifact at once waste work, but register the same version.
        private async Task RenewAsync()
        {
            while (true)
            {
                try
                {
                    await Task.Delay(Lease / 3, _registry._time, _released.Token).ConfigureAwait(false);
                    if (!await _registry._artifacts.ChangeAsync(_id, artifact => artifact?.LockToken == _token
                            ? artifact with { LockedUntil = _registry._time.GetUtcNow() + Lease }
                            : null, _released.Token).ConfigureAwait(false))
                        return;
                }
                catch (OperationCanceledException) when (_released.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    // Base could not be reached; there are two more tries before the lock lapses.
                }
            }
        }
    }
}
