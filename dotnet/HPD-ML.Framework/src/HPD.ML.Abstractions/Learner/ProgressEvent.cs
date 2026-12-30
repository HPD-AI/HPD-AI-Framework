namespace HPD.ML.Abstractions;

public sealed record ProgressEvent
{
    public int? Epoch { get; init; }
    /// <summary>How many updates there have been, for what is told during an epoch. Null for what is told of a whole one.</summary>
    public long? Step { get; init; }
    public double? MetricValue { get; init; }
    public string? MetricName { get; init; }
    public IModel? Checkpoint { get; init; }
}
