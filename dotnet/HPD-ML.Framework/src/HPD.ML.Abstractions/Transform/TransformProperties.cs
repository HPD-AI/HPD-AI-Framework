namespace HPD.ML.Abstractions;

public sealed record TransformProperties
{
    public bool IsStateful { get; init; }
    public bool RequiresOrdering { get; init; }
    public bool PreservesRowCount { get; init; } = true;

    /// <summary>
    /// True if each row's output depends on that row alone and rows keep their order, so that rows of different callers
    /// may run together. False unless a step says so.
    /// </summary>
    public bool RowsIndependent { get; init; }
    public DevicePreference? DevicePreference { get; init; }
    public ResourceRequirements? Resources { get; init; }
}

public sealed record DevicePreference(string? DeviceId, bool FallbackToCpu = true);

public sealed record ResourceRequirements(
    long? EstimatedMemoryBytes = null,
    int? MaxDegreeOfParallelism = null);
