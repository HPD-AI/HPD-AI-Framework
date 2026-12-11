namespace HPD.Graph.Abstractions.Serialization;

/// <summary>
/// Polling state a polling node publishes in its <c>polling_info:{nodeId}</c> context tag while it waits.
/// Resume does not read it: the execution journal's <see cref="Journal.PollAttemptedEntry"/> records where polling got to.
/// Native AOT compatible record type.
/// Moved from GraphOrchestrator internal record to enable source-generated JSON serialization.
/// </summary>
public sealed record PollingState
{
    /// <summary>
    /// When polling started.
    /// </summary>
    public required DateTimeOffset StartTime { get; init; }

    /// <summary>
    /// Current attempt number (1-indexed).
    /// </summary>
    public required int AttemptNumber { get; init; }

    /// <summary>
    /// Suspend token for resume correlation.
    /// </summary>
    public required string SuspendToken { get; init; }

    /// <summary>
    /// Time to wait before next retry.
    /// </summary>
    public required TimeSpan RetryAfter { get; init; }

    /// <summary>
    /// Maximum total wait time before timeout.
    /// </summary>
    public required TimeSpan MaxWaitTime { get; init; }
}
