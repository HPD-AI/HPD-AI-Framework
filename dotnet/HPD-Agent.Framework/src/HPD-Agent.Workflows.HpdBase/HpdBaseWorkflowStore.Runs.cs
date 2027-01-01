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
    // What one HPD Base batch may read of what it removes.
    private const int MaximumCharactersPerDelete = 4 * 1024 * 1024;

    // A batch also changes the run's own record.
    private int BlocksPerDelete => Math.Max(1, _session.MaxAtomicOperations - 1);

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
            if (existing is { Value.Deleting: true })
            {
                await FinishDeletionAsync(existing.Value, ct).ConfigureAwait(false);
                continue;
            }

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
            batch.Create(HpdBaseWorkflowRunBlock.Collection, BlockKey(next, expectedSequence), new HpdBaseWorkflowRunBlock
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
        while (await FindRunAsync(executionId, ct).ConfigureAwait(false) is { Value.Deleting: false } journal)
        {
            if (await ReadBlocksAsync(journal.Value, fromSequence, ct).ConfigureAwait(false) is { } entries)
                return entries;
            // Removed while it was being read, and perhaps started anew; or damaged.
            if (await FindRunAsync(executionId, ct).ConfigureAwait(false) is { Value.Deleting: false } now &&
                now.Value.Incarnation == journal.Value.Incarnation)
                throw new InvalidDataException($"The journal of run '{executionId}' has entries missing.");
        }

        return [];
    }

    private async Task<List<GraphJournalEntry>?> ReadBlocksAsync(HpdBaseWorkflowRun journal, long fromSequence, CancellationToken ct)
    {
        var entries = new List<GraphJournalEntry>();
        for (long next = 0; next < journal.Length;)
        {
            if (await FindBlockAsync(journal, next, ct).ConfigureAwait(false) is not { } block)
                return null;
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
        if (await FindRunAsync(executionId, ct).ConfigureAwait(false) is { Value.Deleting: true } deleted)
            await FinishDeletionAsync(deleted.Value, ct).ConfigureAwait(false);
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
            if (run is { Length: > 0, Ended: false, Deleting: false } && (ownerKey is null || run.OwnerKey == ownerKey) &&
                await FindBlockAsync(run, 0, ct).ConfigureAwait(false) is { } block &&
                ReadEntries(block) is [ExecutionStartedEntry started, ..])
            {
                executions.Add(new GraphJournalExecution { ExecutionId = run.RunId, Started = started, Length = run.Length });
            }
        }

        return executions.OrderBy(execution => execution.StartedAt).ToList();
    }

    async Task IGraphJournalStore.DeleteAsync(string executionId, CancellationToken ct)
    {
        if (await FindRunAsync(executionId, ct).ConfigureAwait(false) is { } existing)
            await DeleteAsync(existing, ct).ConfigureAwait(false);
    }

    // Removes this journal, and not one that is started under its ID meanwhile. It is marked before anything of it is
    // removed, so that no append, claim or reader sees part of it; each step after that changes its own record too. One
    // whose deletion was interrupted stays marked, and is finished by whoever next deletes, claims or starts it.
    private async Task DeleteAsync(BaseRecord<HpdBaseWorkflowRun> existing, CancellationToken ct)
    {
        var journal = existing.Value;
        if (!journal.Deleting)
        {
            var parts = await PlanDeleteAsync(journal, ct).ConfigureAwait(false);
            if (parts.Count <= 1 && await RemoveAsync(existing, parts, ct).ConfigureAwait(false))
                return;
            await ChangeAsync(
                journal.RunId,
                run => run.Incarnation == journal.Incarnation
                    ? run with { Deleting = true, ClaimedBy = string.Empty, ClaimToken = string.Empty, ClaimedUntil = Unclaimed }
                    : null,
                create: false,
                ct).ConfigureAwait(false);
        }

        await FinishDeletionAsync(journal, ct).ConfigureAwait(false);
    }

    private async Task FinishDeletionAsync(HpdBaseWorkflowRun journal, CancellationToken ct)
    {
        // The blocks are read once, unless another deletion takes a turn.
        List<(long First, List<RecordId> Blocks)>? remaining = null;
        long length = 0;
        var failures = 0;
        while (await FindRunAsync(journal.RunId, ct).ConfigureAwait(false) is { Value.Deleting: true } marked &&
               marked.Value.Incarnation == journal.Incarnation)
        {
            if (remaining is null || marked.Value.Length != length)
                remaining = await PlanDeleteAsync(marked.Value, ct).ConfigureAwait(false);
            if (await RemoveAsync(marked, remaining, ct).ConfigureAwait(false))
            {
                failures = 0;
                if (remaining.Count == 0)
                    continue;
                length = remaining[^1].First;
                remaining.RemoveAt(remaining.Count - 1);
            }
            else
            {
                remaining = null;
                if (++failures == ChangeAttempts)
                    throw KeptChanging(journal.RunId);
            }
        }
    }

    // The journal's blocks, cut into what one batch may remove: the sequence each part starts at, and its blocks.
    private async Task<List<(long First, List<RecordId> Blocks)>> PlanDeleteAsync(HpdBaseWorkflowRun journal, CancellationToken ct)
    {
        var parts = new List<(long First, List<RecordId> Blocks)>();
        long characters = 0;
        for (long next = 0; next < journal.Length;)
        {
            if (await FindBlockAsync(journal, next, ct).ConfigureAwait(false) is not { } block)
                break;
            if (parts.Count == 0 || parts[^1].Blocks.Count >= BlocksPerDelete ||
                characters + block.Entries.Length > MaximumCharactersPerDelete)
            {
                parts.Add((next, []));
                characters = 0;
            }

            parts[^1].Blocks.Add(BlockKey(journal, next));
            characters += block.Entries.Length;
            next = block.NextSequence;
        }

        return parts;
    }

    // Removes the last part, and the record with the first; false when another writer came first.
    private Task<bool> RemoveAsync(
        BaseRecord<HpdBaseWorkflowRun> existing,
        List<(long First, List<RecordId> Blocks)> parts,
        CancellationToken ct)
    {
        var id = existing.Value.RunId;
        var batch = _session.Atomic();
        if (parts.Count <= 1)
            batch.Delete(HpdBaseWorkflowRun.Collection, RunKey(id), Revision(existing));
        else
            batch.Replace(HpdBaseWorkflowRun.Collection, RunKey(id), existing.Value with { Length = parts[^1].First }, Revision(existing));
        foreach (var block in parts.Count == 0 ? [] : parts[^1].Blocks)
            batch.Delete(HpdBaseWorkflowRunBlock.Collection, block);
        return CommitAsync(batch, id, existing, ct);
    }

    async Task IGraphJournalStore.DeleteOwnedAsync(string ownerKey, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ownerKey);
        foreach (var run in await ListRunsAsync(ct).ConfigureAwait(false))
        {
            if (run.OwnerKey == ownerKey &&
                await FindRunAsync(run.RunId, ct).ConfigureAwait(false) is { } existing && existing.Value.Incarnation == run.Incarnation)
                await DeleteAsync(existing, ct).ConfigureAwait(false);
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
            if (existing is null ? !create : existing.Value.Deleting)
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

    // Commits; false when nothing was written because of another writer, so that it can be tried on what is there now.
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

        try
        {
            result.RequireValue().RequireCommitted();
            return true;
        }
        catch (BaseOperationException exception) when (exception.Error.Code == BaseMutationErrorCodes.TransactionConflict)
        {
            return false;
        }
        catch (BaseBatchOutcomeException exception) when (exception.Error?.Code == BaseMutationErrorCodes.TransactionConflict)
        {
            return false;
        }
    }

    private static InvalidOperationException KeptChanging(string runId) =>
        new($"Run '{runId}' kept changing while it was being saved.");

    private static HpdBaseWorkflowRun NewRun(string runId) => new()
    {
        RunId = runId, Incarnation = Guid.NewGuid().ToString("N"), OwnerKey = string.Empty, Length = 0, Ended = false, Deleting = false,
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

    private async Task<HpdBaseWorkflowRunBlock?> FindBlockAsync(HpdBaseWorkflowRun run, long firstSequence, CancellationToken ct)
    {
        var result = await _session.Collection(HpdBaseWorkflowRunBlock.Collection)
            .GetAsync(BlockKey(run, firstSequence), ct).ConfigureAwait(false);
        return result is BaseFailure<BaseRecord<HpdBaseWorkflowRunBlock>> { Status: OperationStatus.NotFound }
            ? null
            : result.RequireValue().Value;
    }

    private static List<GraphJournalEntry> ReadEntries(HpdBaseWorkflowRunBlock block) =>
        JsonSerializer.Deserialize(block.Entries, GraphJournalJsonSerializerContext.Default.ListGraphJournalEntry) ?? [];

    private static RecordId BlockKey(HpdBaseWorkflowRun run, long firstSequence) => RecordId.Create(
        "block_" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{run.RunId}\0{run.Incarnation}\0{firstSequence}"))));

    private static RecordId RunKey(string runId) => RecordId.Create(
        "run_" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(runId))));
}
