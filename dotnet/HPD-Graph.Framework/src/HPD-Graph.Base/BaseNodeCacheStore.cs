using System.Text.Json.Serialization;
using HPD.Base;
using HPD.Graph.Abstractions.Caching;

namespace HPD.Graph.Base;

/// <summary>One cached node result.</summary>
[BaseCollection("hpd.graph.node-results", typeof(BaseGraphActivationJsonContext), Name = "HPD Graph cached node results", MaximumPayloadBytes = 16_777_216)]
public sealed partial record BaseNodeResultRecord
{
    /// <summary>Gets the fingerprint of the work the result is of.</summary>
    [BaseField(
        "hpd.graph.node-result.fingerprint",
        Operators = BaseFieldOperator.Equal | BaseFieldOperator.Order,
        Presence = BaseFieldPresence.Required,
        Nullability = BaseFieldNullability.NonNullable,
        MinimumUtf8Bytes = 1,
        MaximumUtf8Bytes = 512)]
    public required string Fingerprint { get; init; }

    /// <summary>Gets the outputs as JSON that says their types.</summary>
    [BaseField("hpd.graph.node-result.outputs")]
    public required string Outputs { get; init; }

    /// <summary>Gets the metrics the node reported, written as the outputs are; empty when none.</summary>
    [BaseField("hpd.graph.node-result.metrics")]
    public required string Metrics { get; init; }

    /// <summary>Gets when the result was cached.</summary>
    [BaseField("hpd.graph.node-result.cached-at")]
    [JsonConverter(typeof(BaseUtcDateTimeJsonConverter))]
    public required DateTimeOffset CachedAt { get; init; }

    /// <summary>Gets how long the node ran, in ticks.</summary>
    [BaseField("hpd.graph.node-result.duration")]
    public required long DurationTicks { get; init; }

    /// <summary>Gets how long the result may be used, in ticks; 0 when it does not expire.</summary>
    [BaseField("hpd.graph.node-result.ttl")]
    public required long TtlTicks { get; init; }
}

/// <summary>
/// Keeps cached node results in HPD.Base, so that a graph run after a restart, or by another process, reuses them.
/// </summary>
/// <remarks>
/// It is for small values: text, numbers, dates, and arrays, lists and dictionaries of them. A result with anything
/// else in it, or too large for a Base record, is not kept, and its node runs again each time. A node that makes
/// something large writes it to a file and returns where it is.
/// </remarks>
public sealed class BaseNodeCacheStore : INodeCacheStore
{
    private readonly BaseGraphRecords<BaseNodeResultRecord> _results;

    /// <summary>Keeps results through a collection session, such as an activation's.</summary>
    public BaseNodeCacheStore(BaseCollectionSession<BaseNodeResultRecord> results)
    {
        ArgumentNullException.ThrowIfNull(results);
        _results = new(results, "A cached node result");
    }

    /// <summary>Keeps results through a session of <see cref="BaseGraphResults.StorePrincipal"/>.</summary>
    public BaseNodeCacheStore(IBaseSessionFactory sessions)
        : this((sessions ?? throw new ArgumentNullException(nameof(sessions)))
            .For(BaseGraphResults.StorePrincipal).Collection(BaseNodeResultRecord.Collection))
    {
    }

    /// <inheritdoc />
    public async Task<CachedNodeResult?> GetAsync(string fingerprint, CancellationToken ct = default)
    {
        var id = Key(fingerprint);
        if (await _results.FindAsync(id, ct).ConfigureAwait(false) is not { } record)
            return null;
        var result = new CachedNodeResult
        {
            Outputs = StoredValue.FromJson(record.Value.Outputs),
            Metadata = record.Value.Metrics.Length == 0 ? null : StoredValue.FromJson(record.Value.Metrics),
            CachedAt = record.Value.CachedAt,
            Duration = TimeSpan.FromTicks(record.Value.DurationTicks),
            Ttl = record.Value.TtlTicks == 0 ? null : TimeSpan.FromTicks(record.Value.TtlTicks),
        };
        if (!result.IsExpired)
            return result;
        await _results.DeleteAsync(id, record.Revision, ct).ConfigureAwait(false);
        return null;
    }

    /// <inheritdoc />
    /// <exception cref="NotSupportedException">An output or metric is of a type that could not be read back as it was.</exception>
    public Task SetAsync(string fingerprint, CachedNodeResult result, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(result);
        return _results.PutAsync(Key(fingerprint), new BaseNodeResultRecord
        {
            Fingerprint = fingerprint,
            Outputs = StoredValue.ToJson(result.Outputs),
            Metrics = result.Metadata is null ? string.Empty : StoredValue.ToJson(result.Metadata),
            CachedAt = result.CachedAt.ToUniversalTime(),
            DurationTicks = result.Duration.Ticks,
            TtlTicks = result.Ttl?.Ticks ?? 0,
        }, ct);
    }

    /// <inheritdoc />
    public async Task<bool> ExistsAsync(string fingerprint, CancellationToken ct = default) =>
        await GetAsync(fingerprint, ct).ConfigureAwait(false) is not null;

    /// <inheritdoc />
    public Task DeleteAsync(string fingerprint, CancellationToken ct = default) =>
        _results.DeleteAsync(Key(fingerprint), revision: null, ct);

    /// <inheritdoc />
    public async Task ClearAllAsync(CancellationToken ct = default)
    {
        foreach (var record in await _results.ListAsync(
                     query => query.OrderBy(BaseNodeResultRecord.Fields.Fingerprint), ct).ConfigureAwait(false))
            await DeleteAsync(record.Value.Fingerprint, ct).ConfigureAwait(false);
    }

    private static RecordId Key(string fingerprint)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fingerprint);
        return BaseGraphRecords<BaseNodeResultRecord>.Key(fingerprint);
    }
}
