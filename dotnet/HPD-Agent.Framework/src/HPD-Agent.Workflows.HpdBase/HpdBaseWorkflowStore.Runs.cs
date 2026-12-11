using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HPD.Base;
using HPD.Graph.Abstractions.Journal;

namespace HPD.Agent.Workflows.HpdBase;

// One record for each run: its journal and its claim, changed only against the revision that was read.
public sealed partial class HpdBaseWorkflowStore : IGraphJournalStore
{
    private static readonly DateTimeOffset Unclaimed = DateTimeOffset.UnixEpoch;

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
        long? conflict = null;
        await ChangeAsync(executionId, run =>
        {
            if (run.Length != expectedSequence)
            {
                conflict = run.Length;
                return null;
            }

            var journal = ReadJournal(run);
            GraphJournalEntries.ValidateAppend(executionId, expectedSequence, frozen, journal.Count == 0 ? null : journal);
            journal.AddRange(frozen);
            var started = journal[0] as ExecutionStartedEntry;
            return run with
            {
                OwnerKey = started?.OwnerKey ?? string.Empty,
                Journal = JsonSerializer.Serialize(journal, GraphJournalJsonSerializerContext.Default.ListGraphJournalEntry),
                Length = journal.Count,
                Ended = journal[^1] is ExecutionEndedEntry
            };
        }, create: expectedSequence == 0, ct).ConfigureAwait(false);
        if (conflict is { } actual)
            throw new GraphJournalConflictException(executionId, expectedSequence, actual);
    }

    async Task<IReadOnlyList<GraphJournalEntry>> IGraphJournalStore.ReadAsync(
        string executionId,
        long fromSequence,
        CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(fromSequence);
        return await FindRunAsync(executionId, ct).ConfigureAwait(false) is { } record
            ? ReadJournal(record.Value).Skip((int)Math.Min(fromSequence, record.Value.Length)).ToList()
            : [];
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
                ReadJournal(run) is [ExecutionStartedEntry started, ..])
            {
                executions.Add(new GraphJournalExecution { ExecutionId = run.RunId, Started = started, Length = run.Length });
            }
        }

        return executions.OrderBy(execution => execution.StartedAt).ToList();
    }

    async Task IGraphJournalStore.DeleteAsync(string executionId, CancellationToken ct)
    {
        if (await FindRunAsync(executionId, ct).ConfigureAwait(false) is not null)
            await Runs.DeleteAsync(RunKey(executionId), cancellationToken: ct).ConfigureAwait(false);
    }

    async Task IGraphJournalStore.DeleteOwnedAsync(string ownerKey, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ownerKey);
        foreach (var run in await ListRunsAsync(ct).ConfigureAwait(false))
        {
            if (run.OwnerKey == ownerKey)
                await Runs.DeleteAsync(RunKey(run.RunId), cancellationToken: ct).ConfigureAwait(false);
        }
    }

    private async Task<List<HpdBaseWorkflowRun>> ListRunsAsync(CancellationToken ct)
    {
        var runs = new List<HpdBaseWorkflowRun>();
        var query = Runs.Query().OrderBy(HpdBaseWorkflowRun.Fields.RunId).Take(PageSize);
        while (true)
        {
            var page = (await query.PageAsync(ct).ConfigureAwait(false)).RequireValue();
            runs.AddRange(page.Items.Select(item => item.Value));
            if (!page.Page.HasMore || string.IsNullOrWhiteSpace(page.Page.NextCursor))
                return runs;
            query = query.ContinueFrom(page.Page.NextCursor);
        }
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
                RunId = runId, OwnerKey = string.Empty, Journal = string.Empty, Length = 0, Ended = false,
                ClaimedBy = string.Empty, ClaimToken = string.Empty, ClaimedUntil = Unclaimed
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
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        var result = await Runs.GetAsync(RunKey(runId), ct).ConfigureAwait(false);
        return result is BaseFailure<BaseRecord<HpdBaseWorkflowRun>> failure && failure.Status == OperationStatus.NotFound
            ? null
            : result.RequireValue();
    }

    private static List<GraphJournalEntry> ReadJournal(HpdBaseWorkflowRun run) => run.Journal.Length == 0
        ? []
        : JsonSerializer.Deserialize(run.Journal, GraphJournalJsonSerializerContext.Default.ListGraphJournalEntry) ?? [];

    private static RecordId RunKey(string runId) => RecordId.Create(
        "run_" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(runId))));
}
