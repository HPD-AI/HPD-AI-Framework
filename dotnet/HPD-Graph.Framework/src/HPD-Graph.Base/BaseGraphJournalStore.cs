using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using HPD.Base;
using HPD.Graph.Abstractions.Journal;

namespace HPD.Graph.Base;

/// <summary>The journal of one graph execution, what it belongs to, and who is running it.</summary>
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

    /// <summary>Gets the journal entries as a JSON array; empty until the execution is journaled.</summary>
    [BaseField("hpd.graph.journal.entries")]
    public required string Journal { get; init; }

    /// <summary>Gets the number of entries.</summary>
    [BaseField("hpd.graph.journal.length")]
    public required long Length { get; init; }

    /// <summary>Gets whether the journal holds the execution's end.</summary>
    [BaseField("hpd.graph.journal.ended")]
    public required bool Ended { get; init; }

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

/// <summary>
/// Keeps graph execution journals in HPD.Base: one <see cref="BaseGraphJournalRecord"/> per execution, holding its
/// journal and its claim. Every change is written against the revision that was read, so an append lands only on the
/// journal it was checked against, and a claim is taken only from the claim that was seen.
/// </summary>
public sealed class BaseGraphJournalStore : IGraphJournalStore
{
    private const int PageSize = 250;
    private const int MaximumAttempts = 20;
    private static readonly DateTimeOffset Unclaimed = DateTimeOffset.UnixEpoch;

    /// <summary>The principal a store opened from a session factory acts as.</summary>
    public static PrincipalContext StorePrincipal { get; } = new()
    {
        AuthenticationState = PrincipalAuthenticationState.System,
        SubjectKind = AccessSubjectKind.System,
        SubjectId = "hpd-graph-journals",
    };

    private readonly BaseCollectionSession<BaseGraphJournalRecord> _journals;
    private readonly TimeProvider _time;

    /// <summary>Keeps journals through a collection session, such as an activation's.</summary>
    public BaseGraphJournalStore(BaseCollectionSession<BaseGraphJournalRecord> journals, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(journals);
        _journals = journals;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>Keeps journals through a session of <see cref="StorePrincipal"/>.</summary>
    public BaseGraphJournalStore(IBaseSessionFactory sessions, TimeProvider? time = null)
        : this((sessions ?? throw new ArgumentNullException(nameof(sessions)))
            .For(StorePrincipal).Collection(BaseGraphJournalRecord.Collection), time)
    {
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
        long? conflict = null;
        await ChangeAsync(executionId, record =>
        {
            conflict = null;
            if (record.Length != expectedSequence)
            {
                conflict = record.Length;
                return null;
            }

            var journal = ReadJournal(record);
            GraphJournalEntries.ValidateAppend(executionId, expectedSequence, frozen, journal.Count == 0 ? null : journal);
            if (frozen.Count == 0)
                return null;
            journal.AddRange(frozen);
            return record with
            {
                OwnerKey = (journal[0] as ExecutionStartedEntry)?.OwnerKey ?? string.Empty,
                Journal = JsonSerializer.Serialize(journal, GraphJournalJsonSerializerContext.Default.ListGraphJournalEntry),
                Length = journal.Count,
                Ended = journal[^1] is ExecutionEndedEntry,
            };
        }, create: true, ct).ConfigureAwait(false);
        if (conflict is { } actual)
            throw new GraphJournalConflictException(executionId, expectedSequence, actual);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<GraphJournalEntry>> ReadAsync(
        string executionId,
        long fromSequence = 0,
        CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(fromSequence);
        return await FindAsync(executionId, ct).ConfigureAwait(false) is { } record
            ? ReadJournal(record.Value).Where(entry => entry.Sequence >= fromSequence).ToList()
            : [];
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
            if (record is { Length: > 0, Ended: false } && (ownerKey is null || record.OwnerKey == ownerKey) &&
                ReadJournal(record) is [ExecutionStartedEntry started, ..])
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
        if (await FindAsync(executionId, ct).ConfigureAwait(false) is not null)
            (await _journals.DeleteAsync(Key(executionId), cancellationToken: ct).ConfigureAwait(false)).RequireValue();
    }

    /// <inheritdoc />
    public async Task DeleteOwnedAsync(string ownerKey, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ownerKey);
        foreach (var record in await ListAsync(ct).ConfigureAwait(false))
        {
            if (record.OwnerKey == ownerKey)
                (await _journals.DeleteAsync(Key(record.ExecutionId), cancellationToken: ct).ConfigureAwait(false)).RequireValue();
        }
    }

    /// <summary>The record id an execution's journal is kept under.</summary>
    public static RecordId Key(string executionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executionId);
        return RecordId.Create("graph_" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(executionId))));
    }

    private async Task<List<BaseGraphJournalRecord>> ListAsync(CancellationToken ct)
    {
        var records = new List<BaseGraphJournalRecord>();
        var query = _journals.Query().OrderBy(BaseGraphJournalRecord.Fields.ExecutionId).Take(PageSize);
        while (true)
        {
            var page = (await query.PageAsync(ct).ConfigureAwait(false)).RequireValue();
            records.AddRange(page.Items.Select(item => item.Value));
            if (!page.Page.HasMore || string.IsNullOrWhiteSpace(page.Page.NextCursor))
                return records;
            query = query.ContinueFrom(page.Page.NextCursor);
        }
    }

    // Reads the record, changes it, and writes it only if nobody else has since; reads again when somebody has.
    // A change that returns null writes nothing.
    private async Task<bool> ChangeAsync(
        string executionId,
        Func<BaseGraphJournalRecord, BaseGraphJournalRecord?> change,
        bool create,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executionId);
        for (var attempt = 0; attempt < MaximumAttempts; attempt++)
        {
            var existing = await FindAsync(executionId, ct).ConfigureAwait(false);
            if (existing is null && !create)
                return false;
            var next = change(existing?.Value ?? new BaseGraphJournalRecord
            {
                ExecutionId = executionId, OwnerKey = string.Empty, Journal = string.Empty, Length = 0, Ended = false,
                ClaimedBy = string.Empty, ClaimToken = string.Empty, ClaimedUntil = Unclaimed,
            });
            if (next is null)
                return false;
            var saved = existing is null
                ? await _journals.UpsertAsync(
                    Key(executionId), next, next, RecordUpsertExistenceCondition.CreateOnly, cancellationToken: ct)
                    .ConfigureAwait(false)
                : await _journals.UpsertAsync(
                    Key(executionId), next, next, RecordUpsertExistenceCondition.UpdateOnly,
                    existing.Revision ?? throw new InvalidOperationException(
                        $"The journal of execution '{executionId}' has no Base revision."), ct)
                    .ConfigureAwait(false);
            if (saved is BaseFailure<BaseUpsertResult<BaseGraphJournalRecord>> failure &&
                failure.Status is OperationStatus.Conflict or OperationStatus.NotFound)
                continue;
            saved.RequireValue();
            return true;
        }

        throw new InvalidOperationException($"The journal of execution '{executionId}' kept changing while it was being written.");
    }

    private async Task<BaseRecord<BaseGraphJournalRecord>?> FindAsync(string executionId, CancellationToken ct)
    {
        var result = await _journals.GetAsync(Key(executionId), ct).ConfigureAwait(false);
        if (result is BaseFailure<BaseRecord<BaseGraphJournalRecord>> failure && failure.Status == OperationStatus.NotFound)
            return null;
        var record = result.RequireValue();
        return record.Redacted
            ? throw new InvalidOperationException($"The journal of execution '{executionId}' was redacted by Base policy.")
            : record;
    }

    private static List<GraphJournalEntry> ReadJournal(BaseGraphJournalRecord record) => record.Journal.Length == 0
        ? []
        : JsonSerializer.Deserialize(record.Journal, GraphJournalJsonSerializerContext.Default.ListGraphJournalEntry) ?? [];
}
