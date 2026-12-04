using System.Text.Json;
using HPD.Graph.Abstractions.Checkpointing;
using HPD.Graph.Abstractions.Storage;

namespace HPD.Graph.Core.Storage;

public sealed partial class JsonGraphDefinitionStore
{
    private readonly JsonCheckpointStore _checkpoints;
    private readonly string _executionsDirectory;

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

    public async Task SaveExecutionAsync(GraphExecutionRecord execution, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(execution);
        Directory.CreateDirectory(_executionsDirectory);
        var path = ExecutionPath(execution.ExecutionId, "json");
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        await File.WriteAllTextAsync(
            temporary,
            JsonSerializer.Serialize(execution, StorageJsonSerializerContext.Default.GraphExecutionRecord),
            ct);
        File.Move(temporary, path, overwrite: true);
    }

    public async Task<GraphExecutionRecord?> LoadExecutionAsync(string executionId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executionId);
        return await ReadExecutionAsync(ExecutionPath(executionId, "json"), ct);
    }

    public async Task<IReadOnlyList<GraphExecutionRecord>> ListExecutionsAsync(
        string? ownerKey = null,
        CancellationToken ct = default)
    {
        var executions = new List<GraphExecutionRecord>();
        if (Directory.Exists(_executionsDirectory))
        {
            foreach (var path in Directory.EnumerateFiles(_executionsDirectory, "*.json"))
            {
                if (await ReadExecutionAsync(path, ct) is { } execution &&
                    (ownerKey is null || execution.OwnerKey == ownerKey))
                    executions.Add(execution);
            }
        }

        return executions.OrderBy(execution => execution.StartedAt).ToList();
    }

    public async Task DeleteExecutionAsync(string executionId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executionId);
        await _checkpoints.DeleteCheckpointsAsync(executionId, ct);
        var path = ExecutionPath(executionId, "json");
        if (File.Exists(path))
            File.Delete(path);
        // Nothing is left to claim. Where an open file cannot be removed, it stays.
        try
        {
            File.Delete(ExecutionPath(executionId, "claim"));
        }
        catch (Exception exception) when (exception is IOException or DirectoryNotFoundException)
        {
        }
    }

    // Holding the file open is the claim, so the operating system releases that of a process that died.
    public Task<IAsyncDisposable?> TryClaimExecutionAsync(string executionId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executionId);
        Directory.CreateDirectory(_executionsDirectory);
        try
        {
            return Task.FromResult<IAsyncDisposable?>(new FileStream(
                ExecutionPath(executionId, "claim"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None));
        }
        catch (IOException)
        {
            return Task.FromResult<IAsyncDisposable?>(null);
        }
    }

    private string ExecutionPath(string executionId, string extension) =>
        Path.Combine(_executionsDirectory, $"{EncodeFileName(executionId)}.{extension}");

    private static async Task<GraphExecutionRecord?> ReadExecutionAsync(string path, CancellationToken ct)
    {
        try
        {
            return JsonSerializer.Deserialize(
                await File.ReadAllTextAsync(path, ct), StorageJsonSerializerContext.Default.GraphExecutionRecord);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }
}
