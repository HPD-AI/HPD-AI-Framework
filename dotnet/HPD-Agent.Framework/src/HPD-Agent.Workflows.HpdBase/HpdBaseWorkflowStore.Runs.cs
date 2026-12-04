using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HPD.Base;
using HPD.Graph.Abstractions.Checkpointing;
using HPD.Graph.Abstractions.Storage;
using HPD.Graph.Core.Checkpointing;

namespace HPD.Agent.Workflows.HpdBase;

// One record for each unfinished run, changed only against the revision that was read.
public sealed partial class HpdBaseWorkflowStore
{
    private static readonly DateTimeOffset Unclaimed = DateTimeOffset.UnixEpoch;

    /// <summary>
    /// How long a claim lasts without being renewed. The holder renews it; the claim of a process that died runs out.
    /// </summary>
    public TimeSpan ClaimDuration { get; init; } = TimeSpan.FromMinutes(1);

    public CheckpointRetentionMode RetentionMode => CheckpointRetentionMode.LatestOnly;

    private BaseCollectionSession<HpdBaseWorkflowRun> Runs => _session.Collection(HpdBaseWorkflowRun.Collection);

    public Task SaveExecutionAsync(GraphExecutionRecord execution, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(execution);
        var json = JsonSerializer.Serialize(execution, HpdWorkflowStoreJsonContext.Default.GraphExecutionRecord);
        return ChangeAsync(execution.ExecutionId, run => run with { Execution = json }, create: true, ct);
    }

    public async Task<GraphExecutionRecord?> LoadExecutionAsync(string executionId, CancellationToken ct = default) =>
        await FindRunAsync(executionId, ct).ConfigureAwait(false) is { } record
            ? ReadExecution(record.Value)
            : null;

    public async Task<IReadOnlyList<GraphExecutionRecord>> ListExecutionsAsync(
        string? ownerKey = null,
        CancellationToken ct = default)
    {
        var executions = new List<GraphExecutionRecord>();
        var query = Runs.Query().OrderBy(HpdBaseWorkflowRun.Fields.RunId).Take(PageSize);
        while (true)
        {
            var page = (await query.PageAsync(ct).ConfigureAwait(false)).RequireValue();
            executions.AddRange(page.Items
                .Select(item => ReadExecution(item.Value))
                .OfType<GraphExecutionRecord>()
                .Where(execution => ownerKey is null || execution.OwnerKey == ownerKey));
            if (!page.Page.HasMore || string.IsNullOrWhiteSpace(page.Page.NextCursor))
                return executions.OrderBy(execution => execution.StartedAt).ToList();
            query = query.ContinueFrom(page.Page.NextCursor);
        }
    }

    public async Task DeleteExecutionAsync(string executionId, CancellationToken ct = default)
    {
        if (await FindRunAsync(executionId, ct).ConfigureAwait(false) is not null)
            await Runs.DeleteAsync(RunKey(executionId), cancellationToken: ct).ConfigureAwait(false);
    }

    public Task SaveCheckpointAsync(GraphCheckpoint checkpoint, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(checkpoint);
        var json = GraphCheckpointCodec.Serialize(checkpoint);
        return ChangeAsync(checkpoint.ExecutionId, run => run with { Checkpoint = json }, create: true, ct);
    }

    public async Task<GraphCheckpoint?> LoadLatestCheckpointAsync(string executionId, CancellationToken ct = default) =>
        await FindRunAsync(executionId, ct).ConfigureAwait(false) is { Value.Checkpoint.Length: > 0 } record
            ? GraphCheckpointCodec.Deserialize(record.Value.Checkpoint)
            : null;

    // Only the latest checkpoint of each run is kept, so one is found by id among those.
    public async Task<GraphCheckpoint?> LoadCheckpointAsync(string checkpointId, CancellationToken ct = default)
    {
        foreach (var execution in await ListExecutionsAsync(ct: ct).ConfigureAwait(false))
        {
            if (await LoadLatestCheckpointAsync(execution.ExecutionId, ct).ConfigureAwait(false) is { } checkpoint &&
                checkpoint.CheckpointId == checkpointId)
                return checkpoint;
        }

        return null;
    }

    public Task DeleteCheckpointsAsync(string executionId, CancellationToken ct = default) =>
        ChangeAsync(executionId, run => run with { Checkpoint = string.Empty }, create: false, ct);

    public async Task<IReadOnlyList<GraphCheckpoint>> ListCheckpointsAsync(
        string executionId,
        CancellationToken ct = default) =>
        await LoadLatestCheckpointAsync(executionId, ct).ConfigureAwait(false) is { } checkpoint ? [checkpoint] : [];

    public async Task<IAsyncDisposable?> TryClaimExecutionAsync(string executionId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executionId);
        var holder = Guid.NewGuid().ToString("N");
        bool Free(HpdBaseWorkflowRun run) => run.ClaimedBy.Length == 0 || run.ClaimedUntil <= DateTimeOffset.UtcNow;
        var claimed = await ChangeAsync(
            executionId,
            run => Free(run)
                ? run with { ClaimedBy = holder, ClaimedUntil = DateTimeOffset.UtcNow + ClaimDuration }
                : null,
            create: true,
            ct).ConfigureAwait(false);
        return claimed ? new Claim(this, executionId, holder) : null;
    }

    // Reads the record, changes it, and writes it only if nobody else has since; tries again when somebody has.
    private async Task<bool> ChangeAsync(
        string runId,
        Func<HpdBaseWorkflowRun, HpdBaseWorkflowRun?> change,
        bool create,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        for (var attempt = 0; attempt < 20; attempt++)
        {
            var existing = await FindRunAsync(runId, ct).ConfigureAwait(false);
            if (existing is null && !create)
                return false;
            var next = change(existing?.Value ?? new HpdBaseWorkflowRun
            {
                RunId = runId, Execution = string.Empty, Checkpoint = string.Empty, ClaimedBy = string.Empty,
                ClaimedUntil = Unclaimed
            });
            if (next is null)
                return false;
            var saved = existing is null
                ? await Runs.UpsertAsync(
                    RunKey(runId), next, next, RecordUpsertExistenceCondition.CreateOnly, cancellationToken: ct)
                    .ConfigureAwait(false)
                : await Runs.UpsertAsync(
                    RunKey(runId), next, next, RecordUpsertExistenceCondition.UpdateOnly,
                    existing.Revision ?? throw new InvalidOperationException($"Run '{runId}' has no Base revision."), ct)
                    .ConfigureAwait(false);
            if (saved is BaseFailure<BaseUpsertResult<HpdBaseWorkflowRun>> failure &&
                failure.Status is OperationStatus.Conflict or OperationStatus.NotFound)
                continue;
            saved.RequireValue();
            return true;
        }

        throw new InvalidOperationException($"Run '{runId}' kept changing while it was being saved.");
    }

    private async Task<BaseRecord<HpdBaseWorkflowRun>?> FindRunAsync(string runId, CancellationToken ct)
    {
        var result = await Runs.GetAsync(RunKey(runId), ct).ConfigureAwait(false);
        return result is BaseFailure<BaseRecord<HpdBaseWorkflowRun>> failure && failure.Status == OperationStatus.NotFound
            ? null
            : result.RequireValue();
    }

    private static GraphExecutionRecord? ReadExecution(HpdBaseWorkflowRun run) => run.Execution.Length == 0
        ? null
        : JsonSerializer.Deserialize(run.Execution, HpdWorkflowStoreJsonContext.Default.GraphExecutionRecord);

    private static RecordId RunKey(string runId) => RecordId.Create(
        "run_" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(runId))));

    // Renews itself while held.
    private sealed class Claim : IAsyncDisposable
    {
        private readonly HpdBaseWorkflowStore _store;
        private readonly string _runId;
        private readonly string _holder;
        private readonly CancellationTokenSource _released = new();
        private readonly Task _renewing;
        private int _disposed;

        public Claim(HpdBaseWorkflowStore store, string runId, string holder)
        {
            (_store, _runId, _holder) = (store, runId, holder);
            _renewing = RenewAsync();
        }

        private async Task RenewAsync()
        {
            try
            {
                using var timer = new PeriodicTimer(_store.ClaimDuration / 3);
                while (await timer.WaitForNextTickAsync(_released.Token).ConfigureAwait(false))
                {
                    await _store.ChangeAsync(
                        _runId,
                        run => run.ClaimedBy == _holder
                            ? run with { ClaimedUntil = DateTimeOffset.UtcNow + _store.ClaimDuration }
                            : null,
                        create: false,
                        _released.Token).ConfigureAwait(false);
                }
            }
            catch (Exception) when (_released.IsCancellationRequested)
            {
                // Base reports a cancelled operation with an exception of its own.
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            await _released.CancelAsync().ConfigureAwait(false);
            try
            {
                await _renewing.ConfigureAwait(false);
                await _store.ChangeAsync(
                    _runId,
                    run => run.ClaimedBy == _holder
                        ? run with { ClaimedBy = string.Empty, ClaimedUntil = Unclaimed }
                        : null,
                    create: false,
                    CancellationToken.None).ConfigureAwait(false);
            }
            finally
            {
                _released.Dispose();
            }
        }
    }
}
