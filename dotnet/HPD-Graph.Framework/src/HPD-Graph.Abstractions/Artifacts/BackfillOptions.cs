namespace HPD.Graph.Abstractions.Artifacts;

/// <summary>
/// Options for backfilling artifacts across multiple partitions (Phase 3: Demand-Driven Execution).
/// Controls parallel processing, skip behavior, and progress reporting.
/// </summary>
public record BackfillOptions
{
    /// <summary>
    /// Maximum number of partitions to materialize in parallel.
    /// Default: 10.
    /// </summary>
    public int MaxParallelPartitions { get; init; } = 10;

    /// <summary>
    /// Leave partitions that are up to date as they are; false makes every partition again.
    /// With a node cache and fingerprints, a partition is up to date while the settings, inputs and data behind it are
    /// the same. Without them there is nothing to compare, and a partition that exists counts as up to date.
    /// Default: true.
    /// </summary>
    public bool SkipExisting { get; init; } = true;

    /// <summary>
    /// Stop backfill on first partition failure.
    /// Default: false (continue processing remaining partitions).
    /// </summary>
    public bool FailFast { get; init; } = false;

    /// <summary>
    /// Emit progress events during backfill.
    /// Default: true (emit BackfillProgressEvent).
    /// </summary>
    public bool EmitProgressEvents { get; init; } = true;
}
