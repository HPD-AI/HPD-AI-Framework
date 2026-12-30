using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HPD.Base;
using HPD.Graph.Abstractions.Journal;

namespace HPD.Agent.Workflows.HpdBase;

// One record for each run, with its claim and its journal's length, and one for each append to its journal. The run's
// record is changed only against the revision that was read.
public sealed partial class HpdBaseWorkflowStore : IGraphJournalStore
{
    private static readonly DateTimeOffset Unclaimed = DateTimeOffset.UnixEpoch;

    private const int ChangeAttempts = 20;
    // A delete reads what it removes, which counts against what one HPD Base batch may read.
    private const int MaximumBlocksPerDelete = 200;
    private const int MaximumCharactersPerDelete = 4 * 1024 * 1024;

    private BaseCollectionSession<HpdBaseWorkflowRun> Runs => _session.Collection(HpdBaseWorkflowRun.Collection);

    GraphJournalPersistence IGraphJournalStore.PersistenceCapability => GraphJournalPersistence.Durable;

    async Task IGraphJournalStore.AppendAsync(
        string executionId,
        long expectedSequence,
        IReadOnlyList<GraphJournalEntry> entries,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var frozen = entries.Select(GraphJournalEntries.Freeze).ToList();
        for (var attempt = 0; attempt < ChangeAttempts; attempt++)
        {
            var existing = await FindRunAsync(executionId, ct).ConfigureAwait(false);
            var run = existing?.Value ?? NewRun(executionId);
            if (run.Length != expectedSequence)
                throw new GraphJournalConflictException(executionId, expectedSequence, run.Length);
            GraphJournalEntries.ValidateAppend(executionId, expectedSequence, frozen, run.Ended);
            if (frozen.Count == 0)
                return;

            var next = run with
            {
                OwnerKey = frozen[0] is ExecutionStartedEntry started ? started.OwnerKey ?? string.Empty : run.OwnerKey,
                Length = expectedSequence + frozen.Count,
                Ended = frozen[^1] is ExecutionEndedEntry
            };
            var batch = _session.Atomic();
            if (existing is null)
                batch.Create(HpdBaseWorkflowRun.Collection, RunKey(executionId), next);
            else
                batch.Replace(HpdBaseWorkflowRun.Collection, RunKey(executionId), next, Revision(existing));
            batch.Create(HpdBaseWorkflowRunBlock.Collection, BlockKey(executionId, expectedSequence), new HpdBaseWorkflowRunBlock
            {
                RunId = executionId, FirstSequence = expectedSequence, NextSequence = next.Length,
                Entries = JsonSerializer.Serialize(frozen, GraphJournalJsonSerializerContext.Default.ListGraphJournalEntry)
            });
            if (await CommitAsync(batch, executionId, existing, ct).ConfigureAwait(false))
                return;
        }

        throw KeptChanging(executionId);
    }

    async Task<IReadOnlyList<GraphJournalEntry>> IGraphJournalStore.ReadAsync(
        string executionId,
        long fromSequence,
        CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(fromSequence);
        if (await FindRunAsync(executionId, ct).ConfigureAwait(false) is not { } run)
            return [];
        var entries = new List<GraphJournalEntry>();
        for (long next = 0; next < run.Value.Length;)
        {
            if (await FindBlockAsync(executionId, next, ct).ConfigureAwait(false) is not { } block)
            {
                // Removed while it was being read, or damaged.
                return await FindRunAsync(executionId, ct).ConfigureAwait(false) is null
                    ? []
                    : throw new InvalidDataException($"The journal of run '{executionId}' has no entry {next}.");
            }

            if (block.NextSequence > fromSequence)
                entries.AddRange(ReadEntries(block).Where(entry => entry.Sequence >= fromSequence));
            next = block.NextSequence;
        }

        return entries;
    }

    async Task<GraphJournalClaim?> IGraphJournalStore.ClaimAsync(
        string executionId,
        string owner,
        TimeSpan lease,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(lease, TimeSpan.Zero);
        var token = Guid.NewGuid().ToString("N");
        var until = DateTimeOffset.UtcNow + lease;
        var claimed = await ChangeAsync(
            executionId,
            run => run.ClaimedBy.Length == 0 || run.ClaimedUntil <= DateTimeOffset.UtcNow || run.ClaimedBy == owner
                ? run with { ClaimedBy = owner, ClaimToken = token, ClaimedUntil = until }
                : null,
            create: true,
            ct).ConfigureAwait(false);
        return claimed
            ? new GraphJournalClaim { ExecutionId = executionId, Owner = owner, Token = token, ExpiresAt = until }
            : null;
    }

    async Task<GraphJournalClaim?> IGraphJournalStore.RenewAsync(GraphJournalClaim claim, TimeSpan lease, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(claim);
        var until = DateTimeOffset.UtcNow + lease;
        var renewed = await ChangeAsync(
            claim.ExecutionId,
            run => run.ClaimToken == claim.Token && run.ClaimedUntil > DateTimeOffset.UtcNow
                ? run with { ClaimedUntil = until }
                : null,
            create: false,
            ct).ConfigureAwait(false);
        return renewed ? claim with { ExpiresAt = until } : null;
    }

    Task IGraphJournalStore.ReleaseAsync(GraphJournalClaim claim, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(claim);
        return ChangeAsync(
            claim.ExecutionId,
            run => run.ClaimToken == claim.Token
                ? run with { ClaimedBy = string.Empty, ClaimToken = string.Empty, ClaimedUntil = Unclaimed }
                : null,
            create: false,
            ct);
    }

    async Task<IReadOnlyList<GraphJournalExecution>> IGraphJournalStore.ListUnfinishedAsync(string? ownerKey, CancellationToken ct)
    {
        var executions = new List<GraphJournalExecution>();
        foreach (var run in await ListRunsAsync(ct).ConfigureAwait(false))
        {
            if (run is { Length: > 0, Ended: false } && (ownerKey is null || run.OwnerKey == ownerKey) &&
                await FindBlockAsync(run.RunId, 0, ct).ConfigureAwait(false) is { } block &&
                ReadEntries(block) is [ExecutionStartedEntry started, ..])
            {
                executions.Add(new GraphJournalExecution { ExecutionId = run.RunId, Started = started, Length = run.Length });
            }
        }

        return executions.OrderBy(execution => execution.StartedAt).ToList();
    }

    async Task IGraphJournalStore.DeleteAsync(string executionId, CancellationToken ct)
    {
        for (var attempt = 0; attempt < ChangeAttempts; attempt++)
        {
            if (await FindRunAsync(executionId, ct).ConfigureAwait(false) is not { } existing)
                return;
            var parts = new List<List<RecordId>>();
            var characters = 0;
            for (long next = 0; next < existing.Value.Length;)
            {
                if (await FindBlockAsync(executionId, next, ct).ConfigureAwait(false) is not { } block)
                    break;
                if (parts.Count == 0 || parts[^1].Count == MaximumBlocksPerDelete ||
                    characters + block.Entries.Length > MaximumCharactersPerDelete)
                {
                    parts.Add([]);
                    characters = 0;
                }

                parts[^1].Add(BlockKey(executionId, next));
                characters += block.Entries.Length;
                next = block.NextSequence;
            }

            // The last blocks go first and the run's own record with the first ones, so that a delete that stopped
            // halfway is finished by another.
            var unchanged = true;
            for (var index = parts.Count - 1; index > 0 && unchanged; index--)
            {
                var part = _session.Atomic();
                foreach (var id in parts[index])
                    part.Delete(HpdBaseWorkflowRunBlock.Collection, id);
                unchanged = await CommitAsync(part, executionId, existing, ct).ConfigureAwait(false);
            }

            if (!unchanged)
                continue;
            var batch = _session.Atomic();
            batch.Delete(HpdBaseWorkflowRun.Collection, RunKey(executionId), Revision(existing));
            foreach (var id in parts.FirstOrDefault() ?? [])
                batch.Delete(HpdBaseWorkflowRunBlock.Collection, id);
            if (await CommitAsync(batch, executionId, existing, ct).ConfigureAwait(false))
                return;
        }

        throw KeptChanging(executionId);
    }

    async Task IGraphJournalStore.DeleteOwnedAsync(string ownerKey, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ownerKey);
        foreach (var run in await ListRunsAsync(ct).ConfigureAwait(false))
        {
            if (run.OwnerKey == ownerKey)
                await ((IGraphJournalStore)this).DeleteAsync(run.RunId, ct).ConfigureAwait(false);
        }
    }

    private async Task<List<HpdBaseWorkflowRun>> ListRunsAsync(CancellationToken ct)
    {
        var runs = new List<HpdBaseWorkflowRun>();
        await foreach (var item in Runs.Query().OrderBy(HpdBaseWorkflowRun.Fields.RunId)
                           .StreamAsync(int.MaxValue, ct).ConfigureAwait(false))
            runs.Add(item.Value);
        return runs;
    }

    // Reads the record, changes it, and writes it only if nobody else has since; tries again when somebody has.
    private async Task<bool> ChangeAsync(
        string runId,
        Func<HpdBaseWorkflowRun, HpdBaseWorkflowRun?> change,
        bool create,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        for (var attempt = 0; attempt < ChangeAttempts; attempt++)
        {
            var existing = await FindRunAsync(runId, ct).ConfigureAwait(false);
            if (existing is null && !create)
                return false;
            var next = change(existing?.Value ?? NewRun(runId));
            if (next is null)
                return false;
            var saved = existing is null
                ? await Runs.CreateAsync(RunKey(runId), next, ct).ConfigureAwait(false)
                : await Runs.ReplaceAsync(RunKey(runId), next, Revision(existing), ct).ConfigureAwait(false);
            if (saved is BaseFailure<BaseRecord<HpdBaseWorkflowRun>> failure &&
                failure.Status is OperationStatus.Conflict or OperationStatus.NotFound)
                continue;
            saved.RequireValue();
            return true;
        }

        throw KeptChanging(runId);
    }

    // Commits; false when the run's record is no longer as it was read, and nothing was written.
    private async Task<bool> CommitAsync(
        BaseBatchBuilder batch,
        string runId,
        BaseRecord<HpdBaseWorkflowRun>? read,
        CancellationToken ct)
    {
        var result = await batch.CommitAsync(ct).ConfigureAwait(false);
        if (result is BaseSuccess<BaseBatchResult> { Value.Outcome: BaseRecordBatchOutcome.Committed })
            return true;
        if (result is BaseSuccess<BaseBatchResult> { Value.Outcome: BaseRecordBatchOutcome.RolledBack }
            or BaseFailure<BaseBatchResult> { Status: OperationStatus.Conflict or OperationStatus.NotFound })
        {
            var now = await FindRunAsync(runId, ct).ConfigureAwait(false);
            if (now?.Revision != read?.Revision)
                return false;
        }

        result.RequireValue().RequireCommitted();
        return true;
    }

    private static InvalidOperationException KeptChanging(string runId) =>
        new($"Run '{runId}' kept changing while it was being saved.");

    private static HpdBaseWorkflowRun NewRun(string runId) => new()
    {
        RunId = runId, OwnerKey = string.Empty, Length = 0, Ended = false,
        ClaimedBy = string.Empty, ClaimToken = string.Empty, ClaimedUntil = Unclaimed
    };

    private static RevisionToken Revision(BaseRecord<HpdBaseWorkflowRun> run) =>
        run.Revision ?? throw new InvalidOperationException($"Run '{run.Value.RunId}' has no Base revision.");

    private async Task<BaseRecord<HpdBaseWorkflowRun>?> FindRunAsync(string runId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        var result = await Runs.GetAsync(RunKey(runId), ct).ConfigureAwait(false);
        return result is BaseFailure<BaseRecord<HpdBaseWorkflowRun>> failure && failure.Status == OperationStatus.NotFound
            ? null
            : result.RequireValue();
    }

    private async Task<HpdBaseWorkflowRunBlock?> FindBlockAsync(string runId, long firstSequence, CancellationToken ct)
    {
        var result = await _session.Collection(HpdBaseWorkflowRunBlock.Collection)
            .GetAsync(BlockKey(runId, firstSequence), ct).ConfigureAwait(false);
        return result is BaseFailure<BaseRecord<HpdBaseWorkflowRunBlock>> { Status: OperationStatus.NotFound }
            ? null
            : result.RequireValue().Value;
    }

    private static List<GraphJournalEntry> ReadEntries(HpdBaseWorkflowRunBlock block) =>
        JsonSerializer.Deserialize(block.Entries, GraphJournalJsonSerializerContext.Default.ListGraphJournalEntry) ?? [];

    private static RecordId BlockKey(string runId, long firstSequence) => RecordId.Create(
        "block_" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{runId}\0{firstSequence}"))));

    private static RecordId RunKey(string runId) => RecordId.Create(
        "run_" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(runId))));
}
