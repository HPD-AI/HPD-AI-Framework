using HPD.Graph.Abstractions.Checkpointing;

namespace HPD.Graph.Abstractions.Storage;

/// <summary>An execution that has not finished, with what it takes to run it again.</summary>
public sealed record GraphExecutionRecord
{
    public required string ExecutionId { get; init; }

    public required string GraphId { get; init; }

    /// <summary>What the execution belongs to, which only its owner reads.</summary>
    public string? OwnerKey { get; init; }

    /// <summary>What the host needs to carry the execution on, which only the host reads.</summary>
    public required string Payload { get; init; }

    public DateTimeOffset StartedAt { get; init; }
}

/// <summary>
/// Keeps unfinished executions and their checkpoints, so that one that stopped part way can be carried on.
/// </summary>
public interface IGraphExecutionStore : IGraphCheckpointBuffer
{
    Task SaveExecutionAsync(GraphExecutionRecord execution, CancellationToken ct = default);

    Task<GraphExecutionRecord?> LoadExecutionAsync(string executionId, CancellationToken ct = default);

    /// <summary>Lists unfinished executions, oldest first; those of one owner when a key is given.</summary>
    Task<IReadOnlyList<GraphExecutionRecord>> ListExecutionsAsync(
        string? ownerKey = null,
        CancellationToken ct = default);

    /// <summary>Removes an execution and its checkpoints.</summary>
    Task DeleteExecutionAsync(string executionId, CancellationToken ct = default);

    /// <summary>
    /// Claims an execution, so that only the holder runs it. Null while someone else holds it. Disposing releases the
    /// claim; a claim whose holder died is released by the store.
    /// </summary>
    Task<IAsyncDisposable?> TryClaimExecutionAsync(string executionId, CancellationToken ct = default);
}
