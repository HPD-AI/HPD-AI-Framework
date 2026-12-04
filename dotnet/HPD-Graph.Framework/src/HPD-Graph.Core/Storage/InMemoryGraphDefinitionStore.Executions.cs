using System.Collections.Concurrent;
using HPD.Graph.Abstractions.Checkpointing;
using HPD.Graph.Abstractions.Storage;
using HPD.Graph.Core.Checkpointing;

namespace HPD.Graph.Core.Storage;

public sealed partial class InMemoryGraphDefinitionStore
{
    private readonly InMemoryCheckpointStore _checkpoints = new();
    private readonly ConcurrentDictionary<string, GraphExecutionRecord> _executions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, object> _claims = new(StringComparer.Ordinal);

    public CheckpointRetentionMode RetentionMode => _checkpoints.RetentionMode;

    public Task SaveCheckpointAsync(GraphCheckpoint checkpoint, CancellationToken ct = default) =>
        _checkpoints.SaveCheckpointAsync(checkpoint, ct);

    public Task<GraphCheckpoint?> LoadLatestCheckpointAsync(string executionId, CancellationToken ct = default) =>
        _checkpoints.LoadLatestCheckpointAsync(executionId, ct);

    public Task<GraphCheckpoint?> LoadCheckpointAsync(string checkpointId, CancellationToken ct = default) =>
        _checkpoints.LoadCheckpointAsync(checkpointId, ct);

    public Task DeleteCheckpointsAsync(string executionId, CancellationToken ct = default) =>
        _checkpoints.DeleteCheckpointsAsync(executionId, ct);

    public Task<IReadOnlyList<GraphCheckpoint>> ListCheckpointsAsync(string executionId, CancellationToken ct = default) =>
        _checkpoints.ListCheckpointsAsync(executionId, ct);

    public Task SaveExecutionAsync(GraphExecutionRecord execution, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(execution);
        _executions[execution.ExecutionId] = execution;
        return Task.CompletedTask;
    }

    public Task<GraphExecutionRecord?> LoadExecutionAsync(string executionId, CancellationToken ct = default) =>
        Task.FromResult(_executions.GetValueOrDefault(executionId));

    public Task<IReadOnlyList<GraphExecutionRecord>> ListExecutionsAsync(
        string? ownerKey = null,
        CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<GraphExecutionRecord>>(_executions.Values
            .Where(execution => ownerKey is null || execution.OwnerKey == ownerKey)
            .OrderBy(execution => execution.StartedAt)
            .ToList());

    public async Task DeleteExecutionAsync(string executionId, CancellationToken ct = default)
    {
        _executions.TryRemove(executionId, out _);
        await _checkpoints.DeleteCheckpointsAsync(executionId, ct);
    }

    public Task<IAsyncDisposable?> TryClaimExecutionAsync(string executionId, CancellationToken ct = default)
    {
        var claim = new object();
        return Task.FromResult<IAsyncDisposable?>(_claims.TryAdd(executionId, claim)
            ? new Claim(() => _claims.TryRemove(KeyValuePair.Create(executionId, claim)))
            : null);
    }

    private sealed class Claim(Action release) : IAsyncDisposable
    {
        private Action? _release = release;

        public ValueTask DisposeAsync()
        {
            Interlocked.Exchange(ref _release, null)?.Invoke();
            return ValueTask.CompletedTask;
        }
    }
}
