using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;

namespace HPD.Agent.Providers;

/// <summary>
/// The model facts one runtime holds for every agent it runs: the models the host declared and the limits the
/// runtime has observed. Model facts must agree across agents, so both are runtime-level.
/// </summary>
public sealed class RuntimeModels
{
    internal RuntimeModels(IEnumerable<ModelDescriptor>? declared = null, TimeProvider? timeProvider = null)
    {
        Declared = new DeclaredModels(declared ?? []);
        Observed = new ObservedModelLimits(timeProvider);
    }

    /// <summary>Gets the models the host declared (<see cref="AgentRuntimeBuilder.WithDeclaredModels"/>).</summary>
    public DeclaredModels Declared { get; }

    /// <summary>Gets the limits learned from the runtime's model calls.</summary>
    public ObservedModelLimits Observed { get; }
}

/// <summary>The models a host declared, by <see cref="ModelKey"/>. Fixed when the runtime is built.</summary>
public sealed class DeclaredModels
{
    private readonly Dictionary<ModelKey, ModelDescriptor> _models = new(ModelKeyComparer.Instance);

    internal DeclaredModels(IEnumerable<ModelDescriptor> models)
    {
        foreach (var model in models)
        {
            ArgumentNullException.ThrowIfNull(model);
            // A declaration that names no sources is the host's for every field.
            _models[model.Key] = model.Sources.Count == 0
                ? model.Attribute(DeclaredSourceId, ModelFieldConfidence.Declared)
                : model;
        }
    }

    /// <summary>The source id of a declared value that names no source of its own, <c>declared</c>.</summary>
    public const string DeclaredSourceId = "declared";

    /// <summary>Gets every declared model.</summary>
    public IReadOnlyCollection<ModelDescriptor> All => _models.Values;

    /// <summary>The declared model for <paramref name="key"/>, or null.</summary>
    public ModelDescriptor? Get(ModelKey key) =>
        _models.TryGetValue(key ?? throw new ArgumentNullException(nameof(key)), out var model) ? model : null;
}

/// <summary>What the runtime has learned about one model's input limit.</summary>
/// <param name="InputTokens">The bound, in input tokens.</param>
/// <param name="Kind">Whether the limit is exactly this (an upper bound a provider stated) or at least this.</param>
/// <param name="SourceId">The provider whose behaviour produced the evidence.</param>
/// <param name="ObservedAt">When the evidence was recorded.</param>
public sealed record ObservedModelLimit(
    long InputTokens,
    ObservedLimitKind Kind,
    string SourceId,
    DateTimeOffset ObservedAt);

/// <summary>The kind of evidence behind an <see cref="ObservedModelLimit"/>.</summary>
public enum ObservedLimitKind
{
    /// <summary>A successful call carried this many input tokens: the limit is at least this.</summary>
    LowerBound,
    /// <summary>A provider rejected a request as too long and stated this limit.</summary>
    UpperBound
}

/// <summary>
/// Input limits learned from model behaviour, held in memory for the runtime's life and keyed by the full
/// <see cref="ModelKey"/>, because one model name can have different limits on different backends.
/// </summary>
/// <remarks>
/// The store records evidence only; it never calls a provider. A stated limit replaces every earlier fact, and a
/// successful call only ever raises a limit.
/// </remarks>
public sealed class ObservedModelLimits
{
    private readonly ConcurrentDictionary<ModelKey, ObservedModelLimit> _limits = new(ModelKeyComparer.Instance);
    private readonly TimeProvider _time;

    internal ObservedModelLimits(TimeProvider? timeProvider = null) => _time = timeProvider ?? TimeProvider.System;

    /// <summary>The observed input limit of <paramref name="key"/>, or null when nothing is known.</summary>
    public ObservedModelLimit? Get(ModelKey key) =>
        _limits.TryGetValue(key ?? throw new ArgumentNullException(nameof(key)), out var limit) ? limit : null;

    /// <summary>
    /// Records a limit a provider stated when it rejected a request as too long. It replaces any earlier fact.
    /// </summary>
    /// <param name="key">The model that rejected the request.</param>
    /// <param name="inputTokens">The input limit the provider stated.</param>
    /// <param name="sourceId">The provider that stated it.</param>
    public void RecordStatedLimit(ModelKey key, long inputTokens, string sourceId)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(inputTokens);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceId);
        _limits[key] = new ObservedModelLimit(inputTokens, ObservedLimitKind.UpperBound, sourceId, _time.GetUtcNow());
    }

    /// <summary>
    /// Records the input tokens of a successful call: the limit is at least that many. It raises the known limit
    /// only, and replaces a stated limit the call has proved too low.
    /// </summary>
    /// <param name="key">The model that served the call.</param>
    /// <param name="inputTokens">The input tokens the provider reported for the call.</param>
    /// <param name="sourceId">The provider that reported them.</param>
    public void RecordSuccessfulCall(ModelKey key, long inputTokens, string sourceId)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceId);
        if (inputTokens <= 0)
            return;
        var observed = new ObservedModelLimit(inputTokens, ObservedLimitKind.LowerBound, sourceId, _time.GetUtcNow());
        _limits.AddOrUpdate(
            key,
            observed,
            (_, current) => current.InputTokens >= inputTokens ? current : observed);
    }
}

/// <summary>
/// Compares model keys: provider and backend keys ignore case, as HPD keys do everywhere; model names are exact.
/// </summary>
public sealed class ModelKeyComparer : IEqualityComparer<ModelKey>
{
    /// <summary>Gets the comparer.</summary>
    public static ModelKeyComparer Instance { get; } = new();

    private ModelKeyComparer() { }

    /// <inheritdoc />
    public bool Equals(ModelKey? x, ModelKey? y) =>
        ReferenceEquals(x, y) ||
        x is not null && y is not null &&
        string.Equals(x.ProviderKey, y.ProviderKey, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(x.BackendKey, y.BackendKey, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(x.ModelName, y.ModelName, StringComparison.Ordinal);

    /// <inheritdoc />
    public int GetHashCode(ModelKey obj) => HashCode.Combine(
        StringComparer.OrdinalIgnoreCase.GetHashCode(obj.ProviderKey),
        StringComparer.OrdinalIgnoreCase.GetHashCode(obj.BackendKey),
        StringComparer.Ordinal.GetHashCode(obj.ModelName));
}
