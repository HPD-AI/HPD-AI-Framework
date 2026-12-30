using System.Text.Json;
using System.Text.Json.Serialization;
using HPD.Base;
using HPD.Graph.Abstractions.Journal;

namespace HPD.Graph.Base;

/// <summary>
/// One graph execution: how long its journal is, what it belongs to, and who is running it. The entries are in
/// <see cref="BaseGraphJournalBlockRecord"/>s, so that an append writes only what it adds.
/// </summary>
[BaseCollection("hpd.graph.journals", typeof(BaseGraphActivationJsonContext), Name = "HPD Graph execution journals")]
public sealed partial record BaseGraphJournalRecord
{
    /// <summary>Gets the execution's id.</summary>
    [BaseField(
        "hpd.graph.journal.execution-id",
        Operators = BaseFieldOperator.Equal | BaseFieldOperator.Order,
        Presence = BaseFieldPresence.Required,
        Nullability = BaseFieldNullability.NonNullable,
        MinimumUtf8Bytes = 1,
        MaximumUtf8Bytes = 512)]
    public required string ExecutionId { get; init; }

    /// <summary>Gets what the execution belongs to, such as a session; empty when nothing, or until it is journaled.</summary>
    [BaseField("hpd.graph.journal.owner-key")]
    public required string OwnerKey { get; init; }

    /// <summary>Gets the number of entries.</summary>
    [BaseField("hpd.graph.journal.length")]
    public required long Length { get; init; }

    /// <summary>Gets whether the journal holds the execution's end.</summary>
    [BaseField("hpd.graph.journal.ended")]
    public required bool Ended { get; init; }

    /// <summary>
    /// Gets the journal's own token, which its blocks' ids have too: a journal started under the id of a deleted one shares
    /// nothing with it.
    /// </summary>
    [BaseField("hpd.graph.journal.incarnation")]
    public required string Incarnation { get; init; }

    /// <summary>
    /// Gets whether the journal is being deleted. Nothing is read from or added to it any more, and its blocks may be
    /// partly gone; deleting it again, or starting it anew, finishes the deletion.
    /// </summary>
    [BaseField("hpd.graph.journal.deleting")]
    public required bool Deleting { get; init; }

    /// <summary>Gets who holds the claim on the execution; empty when nobody does.</summary>
    [BaseField("hpd.graph.journal.claimed-by")]
    public required string ClaimedBy { get; init; }

    /// <summary>Gets the token of the current claim.</summary>
    [BaseField("hpd.graph.journal.claim-token")]
    public required string ClaimToken { get; init; }

    /// <summary>Gets when the current claim expires unrenewed.</summary>
    [BaseField("hpd.graph.journal.claimed-until")]
    [JsonConverter(typeof(BaseUtcDateTimeJsonConverter))]
    public required DateTimeOffset ClaimedUntil { get; init; }
}

/// <summary>The entries of one append to a graph execution's journal. Its id names the execution and the first entry.</summary>
[BaseCollection(
    "hpd.graph.journal-blocks",
    typeof(BaseGraphActivationJsonContext),
    Name = "HPD Graph execution journal blocks",
    MaximumPayloadBytes = 16_777_216)]
public sealed partial record BaseGraphJournalBlockRecord
{
    /// <summary>Gets the execution's id.</summary>
    [BaseField(
        "hpd.graph.journal-block.execution-id",
        Operators = BaseFieldOperator.Equal | BaseFieldOperator.Order,
        Presence = BaseFieldPresence.Required,
        Nullability = BaseFieldNullability.NonNullable,
        MinimumUtf8Bytes = 1,
        MaximumUtf8Bytes = 512)]
    public required string ExecutionId { get; init; }

    /// <summary>Gets the sequence number of the first entry.</summary>
    [BaseField("hpd.graph.journal-block.first-sequence")]
    public required long FirstSequence { get; init; }

    /// <summary>Gets the sequence number after the last entry, which is where the next block starts.</summary>
    [BaseField("hpd.graph.journal-block.next-sequence")]
    public required long NextSequence { get; init; }

    /// <summary>Gets the entries as a JSON array.</summary>
    [BaseField("hpd.graph.journal-block.entries")]
    public required string Entries { get; init; }
}

/// <summary>
/// Keeps graph execution journals in HPD.Base: one <see cref="BaseGraphJournalRecord"/> per execution, holding its
/// claim and its journal's length, and one <see cref="BaseGraphJournalBlockRecord"/> per append. Every change is
/// written against the revision that was read, so an append lands only on the journal it was checked against, and a
/// claim is taken only from the claim that was seen.
/// </summary>
public sealed class BaseGraphJournalStore : IGraphJournalStore
{
    private static readonly DateTimeOffset Unclaimed = DateTimeOffset.UnixEpoch;

    /// <summary>The principal a store opened from a session factory acts as.</summary>
    public static PrincipalContext StorePrincipal { get; } = new()
    {
        AuthenticationState = PrincipalAuthenticationState.System,
        SubjectKind = AccessSubjectKind.System,
        SubjectId = "hpd-graph-journals",
    };

    private const int MaximumAttempts = 20;
    // What one HPD Base batch may read of what it removes.
    private const int MaximumCharactersPerDelete = 4 * 1024 * 1024;

    private readonly BaseGraphRecords<BaseGraphJournalRecord> _journals;
    private readonly BaseGraphRecords<BaseGraphJournalBlockRecord> _blocks;
    private readonly Func<BaseBatchBuilder> _atomic;
    private readonly TimeProvider _time;
    private readonly int _blocksPerDelete;

    /// <summary>Keeps journals through an activation's session.</summary>
    public BaseGraphJournalStore(BaseActivationContext activation, TimeProvider? time = null)
        : this(
            (activation ?? throw new ArgumentNullException(nameof(activation))).Collection(BaseGraphJournalRecord.Collection),
            activation.Collection(BaseGraphJournalBlockRecord.Collection),
            activation.Atomic,
            activation.MaxAtomicOperations,
            time)
    {
    }

    /// <summary>Keeps journals through a session of <see cref="StorePrincipal"/>.</summary>
    public BaseGraphJournalStore(IBaseSessionFactory sessions, TimeProvider? time = null)
        : this((sessions ?? throw new ArgumentNullException(nameof(sessions))).For(StorePrincipal), time)
    {
    }

    private BaseGraphJournalStore(BaseSession session, TimeProvider? time)
        : this(
            session.Collection(BaseGraphJournalRecord.Collection),
            session.Collection(BaseGraphJournalBlockRecord.Collection),
            session.Atomic,
            session.MaxAtomicOperations,
            time)
    {
    }

    private BaseGraphJournalStore(
        BaseCollectionSession<BaseGraphJournalRecord> journals,
        BaseCollectionSession<BaseGraphJournalBlockRecord> blocks,
        Func<BaseBatchBuilder> atomic,
        int maxAtomicOperations,
        TimeProvider? time)
    {
        _journals = new(journals, "A graph execution journal");
        _blocks = new(blocks, "A graph execution journal block");
        _atomic = atomic;
        _time = time ?? TimeProvider.System;
        // A batch also changes the execution's own record.
        _blocksPerDelete = Math.Max(1, maxAtomicOperations - 1);
    }

    /// <inheritdoc />
    public GraphJournalPersistence PersistenceCapability => GraphJournalPersistence.Durable;

    /// <inheritdoc />
    public async Task AppendAsync(
        string executionId,
        long expectedSequence,
        IReadOnlyList<GraphJournalEntry> entries,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentOutOfRangeException.ThrowIfNegative(expectedSequence);
        var frozen = entries.Select(GraphJournalEntries.Freeze).ToList();
        for (var attempt = 0; attempt < MaximumAttempts; attempt++)
        {
            var existing = await FindAsync(executionId, ct).ConfigureAwait(false);
            if (existing is { Value.Deleting: true })
            {
                await FinishDeletionAsync(existing.Value, ct).ConfigureAwait(false);
                continue;
            }

            var record = existing?.Value ?? New(executionId);
            if (record.Length != expectedSequence)
                throw new GraphJournalConflictException(executionId, expectedSequence, record.Length);
            GraphJournalEntries.ValidateAppend(executionId, expectedSequence, frozen, record.Ended);
            if (frozen.Count == 0)
                return;

            var next = record with
            {
                OwnerKey = frozen[0] is ExecutionStartedEntry started ? started.OwnerKey ?? string.Empty : record.OwnerKey,
                Length = expectedSequence + frozen.Count,
                Ended = frozen[^1] is ExecutionEndedEntry,
            };
            var batch = _atomic();
            if (existing is null)
                batch.Create(BaseGraphJournalRecord.Collection, Key(executionId), next);
            else
                batch.Replace(BaseGraphJournalRecord.Collection, Key(executionId), next, Revision(existing));
            batch.Create(BaseGraphJournalBlockRecord.Collection, BlockKey(next, expectedSequence), new BaseGraphJournalBlockRecord
            {
                ExecutionId = executionId, FirstSequence = expectedSequence, NextSequence = next.Length,
                Entries = JsonSerializer.Serialize(frozen, GraphJournalJsonSerializerContext.Default.ListGraphJournalEntry),
            });
            if (await CommitAsync(batch, executionId, existing, ct).ConfigureAwait(false))
                return;
        }

        throw KeptChanging();
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<GraphJournalEntry>> ReadAsync(
        string executionId,
        long fromSequence = 0,
        CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(fromSequence);
        while (await FindAsync(executionId, ct).ConfigureAwait(false) is { Value.Deleting: false } journal)
        {
            if (await ReadBlocksAsync(journal.Value, fromSequence, ct).ConfigureAwait(false) is { } entries)
                return entries;
            // Removed while it was being read, and perhaps started anew; or damaged.
            if (await FindAsync(executionId, ct).ConfigureAwait(false) is { Value.Deleting: false } now &&
                now.Value.Incarnation == journal.Value.Incarnation)
                throw new InvalidDataException($"The journal of '{executionId}' has entries missing.");
        }

        return [];
    }

    private async Task<List<GraphJournalEntry>?> ReadBlocksAsync(BaseGraphJournalRecord journal, long fromSequence, CancellationToken ct)
    {
        var entries = new List<GraphJournalEntry>();
        for (long next = 0; next < journal.Length;)
        {
            if (await _blocks.FindAsync(BlockKey(journal, next), ct).ConfigureAwait(false) is not { } block)
                return null;
            if (block.Value.NextSequence > fromSequence)
                entries.AddRange(ReadEntries(block.Value).Where(entry => entry.Sequence >= fromSequence));
            next = block.Value.NextSequence;
        }

        return entries;
    }

    /// <inheritdoc />
    public async Task<GraphJournalClaim?> ClaimAsync(
        string executionId,
        string owner,
        TimeSpan lease,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(lease, TimeSpan.Zero);
        if (await FindAsync(executionId, ct).ConfigureAwait(false) is { Value.Deleting: true } deleted)
            await FinishDeletionAsync(deleted.Value, ct).ConfigureAwait(false);
        var token = Guid.NewGuid().ToString("N");
        DateTimeOffset until = default;
        var claimed = await ChangeAsync(executionId, record =>
        {
            var now = _time.GetUtcNow();
            if (record.ClaimedBy.Length > 0 && record.ClaimedUntil > now && record.ClaimedBy != owner)
                return null;
            until = now + lease;
            return record with { ClaimedBy = owner, ClaimToken = token, ClaimedUntil = until };
        }, create: true, ct).ConfigureAwait(false);
        return claimed
            ? new GraphJournalClaim { ExecutionId = executionId, Owner = owner, Token = token, ExpiresAt = until }
            : null;
    }

    /// <inheritdoc />
    public async Task<GraphJournalClaim?> RenewAsync(GraphJournalClaim claim, TimeSpan lease, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(claim);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(lease, TimeSpan.Zero);
        DateTimeOffset until = default;
        var renewed = await ChangeAsync(claim.ExecutionId, record =>
        {
            if (record.ClaimToken != claim.Token || record.ClaimedBy.Length == 0)
                return null;
            until = _time.GetUtcNow() + lease;
            return record with { ClaimedUntil = until };
        }, create: false, ct).ConfigureAwait(false);
        return renewed ? claim with { ExpiresAt = until } : null;
    }

    /// <inheritdoc />
    public Task ReleaseAsync(GraphJournalClaim claim, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(claim);
        return ChangeAsync(
            claim.ExecutionId,
            record => record.ClaimToken == claim.Token && record.ClaimedBy.Length > 0
                ? record with { ClaimedBy = string.Empty, ClaimToken = string.Empty, ClaimedUntil = Unclaimed }
                : null,
            create: false,
            ct);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<GraphJournalExecution>> ListUnfinishedAsync(string? ownerKey = null, CancellationToken ct = default)
    {
        var executions = new List<GraphJournalExecution>();
        foreach (var record in await ListAsync(ct).ConfigureAwait(false))
        {
            if (record is { Length: > 0, Ended: false, Deleting: false } && (ownerKey is null || record.OwnerKey == ownerKey) &&
                await _blocks.FindAsync(BlockKey(record, 0), ct).ConfigureAwait(false) is { } block &&
                ReadEntries(block.Value) is [ExecutionStartedEntry started, ..])
            {
                executions.Add(new GraphJournalExecution
                {
                    ExecutionId = record.ExecutionId, Started = started, Length = record.Length,
                });
            }
        }

        return executions.OrderBy(execution => execution.StartedAt).ToList();
    }

    /// <inheritdoc />
    public async Task DeleteAsync(string executionId, CancellationToken ct = default)
    {
        if (await FindAsync(executionId, ct).ConfigureAwait(false) is { } existing)
            await DeleteAsync(existing, ct).ConfigureAwait(false);
    }

    // Removes this journal, and not one that is started under its ID meanwhile. It is marked before anything of it is
    // removed, so that no append, claim or reader sees part of it; each step after that changes its own record too. One
    // whose deletion was interrupted stays marked, and is finished by whoever next deletes, claims or starts it.
    private async Task DeleteAsync(BaseRecord<BaseGraphJournalRecord> existing, CancellationToken ct)
    {
        var journal = existing.Value;
        if (!journal.Deleting)
        {
            var parts = await PlanDeleteAsync(journal, ct).ConfigureAwait(false);
            if (parts.Count <= 1 && await RemoveAsync(existing, parts, ct).ConfigureAwait(false))
                return;
            await ChangeAsync(
                journal.ExecutionId,
                record => record.Incarnation == journal.Incarnation
                    ? record with { Deleting = true, ClaimedBy = string.Empty, ClaimToken = string.Empty, ClaimedUntil = Unclaimed }
                    : null,
                create: false,
                ct).ConfigureAwait(false);
        }

        await FinishDeletionAsync(journal, ct).ConfigureAwait(false);
    }

    private async Task FinishDeletionAsync(BaseGraphJournalRecord journal, CancellationToken ct)
    {
        // The blocks are read once, unless another deletion takes a turn.
        List<(long First, List<RecordId> Blocks)>? remaining = null;
        long length = 0;
        var failures = 0;
        while (await FindAsync(journal.ExecutionId, ct).ConfigureAwait(false) is { Value.Deleting: true } marked &&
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
                if (++failures == MaximumAttempts)
                    throw KeptChanging();
            }
        }
    }

    // The journal's blocks, cut into what one batch may remove: the sequence each part starts at, and its blocks.
    private async Task<List<(long First, List<RecordId> Blocks)>> PlanDeleteAsync(BaseGraphJournalRecord journal, CancellationToken ct)
    {
        var parts = new List<(long First, List<RecordId> Blocks)>();
        long characters = 0;
        for (long next = 0; next < journal.Length;)
        {
            if (await _blocks.FindAsync(BlockKey(journal, next), ct).ConfigureAwait(false) is not { } block)
                break;
            if (parts.Count == 0 || parts[^1].Blocks.Count >= _blocksPerDelete ||
                characters + block.Value.Entries.Length > MaximumCharactersPerDelete)
            {
                parts.Add((next, []));
                characters = 0;
            }

            parts[^1].Blocks.Add(BlockKey(journal, next));
            characters += block.Value.Entries.Length;
            next = block.Value.NextSequence;
        }

        return parts;
    }

    // Removes the last part, and the record with the first; false when another writer came first.
    private Task<bool> RemoveAsync(
        BaseRecord<BaseGraphJournalRecord> existing,
        List<(long First, List<RecordId> Blocks)> parts,
        CancellationToken ct)
    {
        var id = existing.Value.ExecutionId;
        var batch = _atomic();
        if (parts.Count <= 1)
            batch.Delete(BaseGraphJournalRecord.Collection, Key(id), Revision(existing));
        else
            batch.Replace(BaseGraphJournalRecord.Collection, Key(id), existing.Value with { Length = parts[^1].First }, Revision(existing));
        foreach (var block in parts.Count == 0 ? [] : parts[^1].Blocks)
            batch.Delete(BaseGraphJournalBlockRecord.Collection, block);
        return CommitAsync(batch, id, existing, ct);
    }

    /// <inheritdoc />
    public async Task DeleteOwnedAsync(string ownerKey, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ownerKey);
        foreach (var record in await ListAsync(ct).ConfigureAwait(false))
        {
            if (record.OwnerKey == ownerKey &&
                await FindAsync(record.ExecutionId, ct).ConfigureAwait(false) is { } existing && existing.Value.Incarnation == record.Incarnation)
                await DeleteAsync(existing, ct).ConfigureAwait(false);
        }
    }

    /// <summary>The record id an execution's journal is kept under.</summary>
    public static RecordId Key(string executionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executionId);
        return BaseGraphRecords<BaseGraphJournalRecord>.Key(executionId);
    }

    private async Task<List<BaseGraphJournalRecord>> ListAsync(CancellationToken ct) =>
        (await _journals.ListAsync(query => query.OrderBy(BaseGraphJournalRecord.Fields.ExecutionId), ct).ConfigureAwait(false))
            .ConvertAll(record => record.Value);

    private Task<bool> ChangeAsync(
        string executionId,
        Func<BaseGraphJournalRecord, BaseGraphJournalRecord?> change,
        bool create,
        CancellationToken ct) =>
        _journals.ChangeAsync(Key(executionId), record => record is null ? create ? change(New(executionId)) : null
            : record.Deleting ? null
            : change(record), ct);

    // Commits; false when nothing was written because of another writer, so that it can be tried on what is there now.
    private async Task<bool> CommitAsync(
        BaseBatchBuilder batch,
        string executionId,
        BaseRecord<BaseGraphJournalRecord>? read,
        CancellationToken ct)
    {
        var result = await batch.CommitAsync(ct).ConfigureAwait(false);
        if (result is BaseSuccess<BaseBatchResult> { Value.Outcome: BaseRecordBatchOutcome.Committed })
            return true;
        if (result is BaseSuccess<BaseBatchResult> { Value.Outcome: BaseRecordBatchOutcome.RolledBack }
            or BaseFailure<BaseBatchResult> { Status: OperationStatus.Conflict or OperationStatus.NotFound })
        {
            var now = await FindAsync(executionId, ct).ConfigureAwait(false);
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

    private static BaseGraphJournalRecord New(string executionId) => new()
    {
        ExecutionId = executionId, Incarnation = Guid.NewGuid().ToString("N"), OwnerKey = string.Empty, Length = 0, Ended = false, Deleting = false,
        ClaimedBy = string.Empty, ClaimToken = string.Empty, ClaimedUntil = Unclaimed,
    };

    private static RevisionToken Revision(BaseRecord<BaseGraphJournalRecord> record) =>
        record.Revision ?? throw new InvalidOperationException("A graph execution journal has no Base revision.");

    private static InvalidOperationException KeptChanging() =>
        new("A graph execution journal kept changing while it was being written.");

    private static RecordId BlockKey(BaseGraphJournalRecord journal, long firstSequence) =>
        BaseGraphRecords<BaseGraphJournalBlockRecord>.Key(
            journal.ExecutionId, journal.Incarnation, firstSequence.ToString(System.Globalization.CultureInfo.InvariantCulture));

    private Task<BaseRecord<BaseGraphJournalRecord>?> FindAsync(string executionId, CancellationToken ct) =>
        _journals.FindAsync(Key(executionId), ct);

    private static List<GraphJournalEntry> ReadEntries(BaseGraphJournalBlockRecord block) =>
        JsonSerializer.Deserialize(block.Entries, GraphJournalJsonSerializerContext.Default.ListGraphJournalEntry) ?? [];
}
