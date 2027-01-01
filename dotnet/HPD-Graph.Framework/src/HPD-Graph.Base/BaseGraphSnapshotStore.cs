using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using HPD.Base;
using HPD.Graph.Abstractions.Caching;

namespace HPD.Graph.Base;

/// <summary>What one run of a graph left behind, for the next run to compare with.</summary>
[BaseCollection("hpd.graph.snapshots", typeof(BaseGraphActivationJsonContext), Name = "HPD Graph snapshots", MaximumPayloadBytes = 16_777_216)]
public sealed partial record BaseGraphSnapshotRecord
{
    /// <summary>Gets a hash of the graph's id.</summary>
    [BaseField(
        "hpd.graph.snapshot.graph-key",
        Operators = BaseFieldOperator.Equal | BaseFieldOperator.Order,
        Presence = BaseFieldPresence.Required,
        Nullability = BaseFieldNullability.NonNullable,
        MinimumUtf8Bytes = 1,
        MaximumUtf8Bytes = 64)]
    public required string GraphKey { get; init; }

    /// <summary>Gets the snapshot's place in time, as text that sorts by it.</summary>
    [BaseField(
        "hpd.graph.snapshot.position",
        Operators = BaseFieldOperator.Equal | BaseFieldOperator.Order,
        Presence = BaseFieldPresence.Required,
        Nullability = BaseFieldNullability.NonNullable,
        MinimumUtf8Bytes = 1,
        MaximumUtf8Bytes = 64)]
    public required string Position { get; init; }

    /// <summary>Gets the graph's id.</summary>
    [BaseField("hpd.graph.snapshot.graph-id")]
    public required string GraphId { get; init; }

    /// <summary>Gets the snapshot as JSON.</summary>
    [BaseField("hpd.graph.snapshot.payload")]
    public required string Payload { get; init; }
}

/// <summary>
/// Keeps the snapshots of incremental runs in HPD.Base, so that a run after a restart skips what did not change since
/// the last one. Saving a snapshot removes all but a graph's newest <see cref="Kept"/>.
/// </summary>
public sealed class BaseGraphSnapshotStore : IGraphSnapshotStore
{
    /// <summary>How many snapshots of a graph are kept.</summary>
    public const int Kept = 10;

    private readonly BaseGraphRecords<BaseGraphSnapshotRecord> _snapshots;

    /// <summary>Keeps snapshots through a collection session, such as an activation's.</summary>
    public BaseGraphSnapshotStore(BaseCollectionSession<BaseGraphSnapshotRecord> snapshots)
    {
        ArgumentNullException.ThrowIfNull(snapshots);
        _snapshots = new(snapshots, "A graph snapshot");
    }

    /// <summary>Keeps snapshots through a session of <see cref="BaseGraphResults.StorePrincipal"/>.</summary>
    public BaseGraphSnapshotStore(IBaseSessionFactory sessions)
        : this((sessions ?? throw new ArgumentNullException(nameof(sessions)))
            .For(BaseGraphResults.StorePrincipal).Collection(BaseGraphSnapshotRecord.Collection))
    {
    }

    /// <inheritdoc />
    public async Task<GraphSnapshot?> GetLatestSnapshotAsync(string graphId, CancellationToken ct = default) =>
        (await ListAsync(graphId, ct).ConfigureAwait(false)) is [var latest, ..] ? Read(latest.Value) : null;

    /// <inheritdoc />
    public async Task SaveSnapshotAsync(string graphId, GraphSnapshot snapshot, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(graphId);
        ArgumentNullException.ThrowIfNull(snapshot);
        var position = string.Create(CultureInfo.InvariantCulture, $"{snapshot.Timestamp.UtcTicks:D19}-{Guid.NewGuid():N}");
        await _snapshots.PutAsync(Key(graphId, position), new BaseGraphSnapshotRecord
        {
            GraphKey = GraphKey(graphId),
            Position = position,
            GraphId = graphId,
            Payload = JsonSerializer.Serialize(snapshot, StoredSnapshotJsonContext.Default.GraphSnapshot),
        }, ct).ConfigureAwait(false);
        await PruneOldSnapshotsAsync(graphId, Kept, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<GraphSnapshot> ListSnapshotsAsync(
        string graphId, [EnumeratorCancellation] CancellationToken ct = default)
    {
        foreach (var record in await ListAsync(graphId, ct).ConfigureAwait(false))
            yield return Read(record.Value);
    }

    /// <inheritdoc />
    public async Task PruneOldSnapshotsAsync(string graphId, int keepLastN = Kept, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(keepLastN);
        foreach (var record in (await ListAsync(graphId, ct).ConfigureAwait(false)).Skip(keepLastN))
            await _snapshots.DeleteAsync(Key(graphId, record.Value.Position), revision: null, ct).ConfigureAwait(false);
    }

    // Newest first.
    private Task<List<BaseRecord<BaseGraphSnapshotRecord>>> ListAsync(string graphId, CancellationToken ct) =>
        _snapshots.ListAsync(query => query
            .Where(BaseGraphSnapshotRecord.Fields.GraphKey, GraphKey(graphId))
            .OrderByDescending(BaseGraphSnapshotRecord.Fields.Position), ct);

    private static GraphSnapshot Read(BaseGraphSnapshotRecord record) =>
        JsonSerializer.Deserialize(record.Payload, StoredSnapshotJsonContext.Default.GraphSnapshot)
        ?? throw new JsonException($"A snapshot of graph '{record.GraphId}' is empty.");

    private static string GraphKey(string graphId) => BaseGraphRecords<BaseGraphSnapshotRecord>.Hash(graphId);

    private static RecordId Key(string graphId, string position) => BaseGraphRecords<BaseGraphSnapshotRecord>.Key(graphId, position);
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(GraphSnapshot))]
internal sealed partial class StoredSnapshotJsonContext : JsonSerializerContext;
