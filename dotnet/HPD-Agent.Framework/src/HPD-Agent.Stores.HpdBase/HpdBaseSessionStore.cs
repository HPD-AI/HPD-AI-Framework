using Microsoft.Extensions.Logging;
// Copyright 2026 Einstein Essibu
// SPDX-License-Identifier: FSL-1.1-ALv2

using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HPD.Agent.Serialization;
using HPD.Base;

namespace HPD.Agent.Stores.HpdBase;

/// <summary>Restart-durable HPD Base implementation of the canonical session and thread journal.</summary>
public sealed class HpdBaseSessionStore : ISessionStore, IThreadDeltaStore
{
    private const int PageSize = 250;

    // Records written per session since its receipts were last held to the cap. HPD Base has no count,
    // so the cap is swept every tenth of it rather than on every write.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> _receiptsSinceCapSweep =
        new(StringComparer.Ordinal);
    private const int AppendAttempts = 25;
    private const int ReceiptAttempts = 5;
    // An HPD Base batch also changes the append's block and the thread's own record.
    private int MaximumAppendRecords => Math.Max(1, _session.MaxAtomicOperations - 2);

    // Blocks may take 16 MiB. Smaller ones let other writers have their turn.
    private const int PartitionPayloadBytes = 4 * 1024 * 1024;
    private const int EventIdentityBytes = 1024;

    // A read of few events gets at most this many blocks by ID, one call for each, before it queries for the rest.
    private const int MaximumEventsReadById = 64;
    private const int MaximumBlocksReadById = 4;
    private static readonly TimeSpan ObservationPollInterval = TimeSpan.FromMilliseconds(200);
    private static readonly PrincipalContext StorePrincipal = new()
    {
        AuthenticationState = PrincipalAuthenticationState.System,
        SubjectKind = AccessSubjectKind.System,
        SubjectId = "hpd-agent-stores",
    };

    private readonly BaseSession _session;
    private long _lastDeltaOrdinal = DateTimeOffset.UtcNow.UtcTicks;

    private readonly ILogger<HpdBaseSessionStore>? _logger;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _reportedUnrecognized =
        new(StringComparer.Ordinal);

    /// <summary>Creates an HPD Base-backed session store.</summary>
    public HpdBaseSessionStore(
        IBaseSessionFactory sessions,
        AgentEventCodec eventCodec,
        ILogger<HpdBaseSessionStore>? logger = null)
    {
        _logger = logger;
        ArgumentNullException.ThrowIfNull(sessions);
        EventCodec = eventCodec ?? throw new ArgumentNullException(nameof(eventCodec));
        _session = sessions.For(StorePrincipal);
    }

    /// <inheritdoc />
    public AgentEventCodec EventCodec { get; }

    /// <inheritdoc />
    public StorePersistenceCapability PersistenceCapability =>
        StorePersistenceCapability.RestartDurable;

    /// <inheritdoc />
    public async ValueTask StageThreadDeltaAsync(
        ThreadKey thread,
        AgentEvent delta,
        CancellationToken cancellationToken = default)
    {
        ValidateThreadKey(thread);
        AgentEvent scoped = ThreadEventValidation.PrepareForAppend(
            thread.SessionId,
            thread.ThreadId,
            delta) with
        {
            ThreadSequenceNumber = 0
        };
        EventCodec.RequireDurable(scoped);
        (string messageId, string kind) = DeltaIdentity(scoped);
        long ordinal = NextDeltaOrdinal();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        HpdBaseThreadDelta stored = new()
        {
            SessionId = thread.SessionId,
            ThreadId = thread.ThreadId,
            MessageId = messageId,
            Kind = kind,
            Ordinal = ordinal,
            CreatedAt = now,
            Payload = EventCodec.Serialize(scoped),
        };
        RecordId id = DeltaRecordId(thread, scoped.EventId);
        BaseResult<BaseRecord<HpdBaseThreadDelta>> result = await _session
            .Collection(HpdBaseThreadDelta.Collection)
            .CreateAsync(id, stored, cancellationToken)
            .ConfigureAwait(false);
        if (result.TryGetValue(out _))
            return;
        if (result is not BaseFailure<BaseRecord<HpdBaseThreadDelta>> failure ||
            failure.Status != OperationStatus.Conflict)
        {
            result.RequireValue();
        }

        BaseRecord<HpdBaseThreadDelta>? existing = await GetRecordAsync(
            HpdBaseThreadDelta.Collection,
            id,
            cancellationToken).ConfigureAwait(false);
        if (existing is null ||
            !StringComparer.Ordinal.Equals(
                existing.Value.Payload,
                stored.Payload))
        {
            throw new InvalidOperationException(
                $"Delta event '{scoped.EventId}' conflicts with staged thread data.");
        }
    }

    /// <inheritdoc />
    public async ValueTask<ThreadEventAppendResult> FinalizeThreadDeltasAsync(
        ThreadKey thread,
        AgentEvent messageEnd,
        CancellationToken cancellationToken = default)
    {
        ValidateThreadKey(thread);
        AgentEvent scopedEnd = ThreadEventValidation.PrepareForAppend(
            thread.SessionId,
            thread.ThreadId,
            messageEnd);
        EventCodec.RequireDurable(scopedEnd);
        (string messageId, string kind) = DeltaIdentity(scopedEnd);
        List<BaseRecord<HpdBaseThreadDelta>> pending =
            await ReadPendingDeltasAsync(
                thread,
                messageId,
                kind,
                cancellationToken).ConfigureAwait(false);
        IReadOnlyList<AgentEvent> events = ThreadDeltaCoalescer.Coalesce(
            pending.Select(record => DeserializeDelta(record.Value)).ToArray(),
            scopedEnd);
        ThreadEventAppendResult result = await AppendThreadEventsAsync(
            thread,
            events,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        await DeleteDeltaRecordsAsync(pending, cancellationToken)
            .ConfigureAwait(false);
        return result;
    }

    /// <inheritdoc />
    public async ValueTask RecoverThreadDeltasAsync(
        ThreadKey thread,
        CancellationToken cancellationToken = default)
    {
        ValidateThreadKey(thread);
        var groups = new Dictionary<(string MessageId, string Kind),
            List<BaseRecord<HpdBaseThreadDelta>>>();
        await foreach (BaseRecord<HpdBaseThreadDelta> record in QueryRecordsAsync(
                           HpdBaseThreadDelta.Collection,
                           query => query
                               .Where(HpdBaseThreadDelta.Fields.SessionId, thread.SessionId)
                               .Where(HpdBaseThreadDelta.Fields.ThreadId, thread.ThreadId)
                               .OrderBy(HpdBaseThreadDelta.Fields.Ordinal),
                           cancellationToken).ConfigureAwait(false))
        {
            var key = (record.Value.MessageId, record.Value.Kind);
            if (!groups.TryGetValue(key, out List<BaseRecord<HpdBaseThreadDelta>>? values))
            {
                values = [];
                groups.Add(key, values);
            }
            values.Add(record);
        }

        foreach (List<BaseRecord<HpdBaseThreadDelta>> records in groups.Values
                     .OrderBy(static value => value[0].Value.Ordinal))
        {
            AgentEvent[] deltas = records
                .OrderBy(static value => value.Value.Ordinal)
                .Select(record => DeserializeDelta(record.Value))
                .ToArray();
            if (await FindCommittedEventIdAsync(
                    thread,
                    deltas.Select(static value => value.EventId),
                    cancellationToken).ConfigureAwait(false) is not null)
            {
                await DeleteDeltaRecordsAsync(records, cancellationToken)
                    .ConfigureAwait(false);
                continue;
            }

            AgentEvent recoveredEnd = CreateRecoveredMessageEnd(
                thread,
                deltas[0],
                records[0].Value.MessageId,
                records[0].Value.Kind);
            await AppendThreadEventsAsync(
                thread,
                ThreadDeltaCoalescer.Coalesce(deltas, recoveredEnd),
                cancellationToken: cancellationToken).ConfigureAwait(false);
            await DeleteDeltaRecordsAsync(records, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public async Task<Session?> LoadSessionAsync(
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        BaseRecord<HpdBaseSessionRecord>? record = await GetRecordAsync(
            HpdBaseSessionRecord.Collection,
            SessionRecordId(sessionId),
            cancellationToken).ConfigureAwait(false);
        if (record is null)
            return null;

        return DeserializeSession(record.Value.Payload, sessionId);
    }

    /// <inheritdoc />
    public async Task SaveSessionAsync(
        Session session,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentException.ThrowIfNullOrWhiteSpace(session.Id);
        HpdBaseSessionRecord stored = ToRecord(session);
        (await RetryAsync(() => _session.Collection(HpdBaseSessionRecord.Collection)
            .UpsertAsync(
                SessionRecordId(session.Id),
                stored,
                stored,
                cancellationToken: cancellationToken)).ConfigureAwait(false)).RequireValue();
    }

    /// <inheritdoc />
    public async ValueTask<bool> TryCreateSessionAsync(
        Session session,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentException.ThrowIfNullOrWhiteSpace(session.Id);
        BaseResult<BaseRecord<HpdBaseSessionRecord>> result = await _session
            .Collection(HpdBaseSessionRecord.Collection)
            .CreateAsync(
                SessionRecordId(session.Id),
                ToRecord(session),
                cancellationToken)
            .ConfigureAwait(false);
        if (result.TryGetValue(out _))
            return true;
        if (result is BaseFailure<BaseRecord<HpdBaseSessionRecord>> failure &&
            failure.Status == OperationStatus.Conflict)
        {
            return false;
        }

        result.RequireValue();
        return false;
    }

    /// <inheritdoc />
    public async Task<List<string>> ListSessionIdsAsync(CancellationToken cancellationToken = default)
    {
        var ids = new List<string>();
        await foreach (BaseRecord<HpdBaseSessionRecord> record in QueryRecordsAsync(
                           HpdBaseSessionRecord.Collection,
                           static query => query
                               .OrderBy(HpdBaseSessionRecord.Fields.SessionId),
                           cancellationToken).ConfigureAwait(false))
        {
            ids.Add(record.Value.SessionId);
        }
        return ids;
    }

    /// <inheritdoc />
    public async Task DeleteSessionAsync(
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        await RemoveAsync(_session.Collection(HpdBaseSessionRecord.Collection), SessionRecordId(sessionId), cancellationToken)
            .ConfigureAwait(false);

        var threads = new List<ThreadKey>();
        await foreach (BaseRecord<HpdBaseThreadRecord> record in QueryRecordsAsync(
                           HpdBaseThreadRecord.Collection,
                           query => query
                               .Where(HpdBaseThreadRecord.Fields.SessionId, sessionId)
                               .OrderBy(HpdBaseThreadRecord.Fields.ThreadId),
                           cancellationToken).ConfigureAwait(false))
        {
            threads.Add(new ThreadKey(record.Value.SessionId, record.Value.ThreadId));
        }

        foreach (ThreadKey thread in threads)
            await DeleteThreadAsync(thread.SessionId, thread.ThreadId, cancellationToken)
                .ConfigureAwait(false);

        var receipts = new List<RecordId>();
        await foreach (BaseRecord<HpdBaseInputReceipt> record in QueryRecordsAsync(
                           HpdBaseInputReceipt.Collection,
                           query => query
                               .Where(HpdBaseInputReceipt.Fields.SessionId, sessionId)
                               .OrderBy(HpdBaseInputReceipt.Fields.ReceivedAt),
                           cancellationToken).ConfigureAwait(false))
        {
            receipts.Add(record.Id);
        }
        await DeleteInputReceiptsAsync(receipts, cancellationToken).ConfigureAwait(false);
        _receiptsSinceCapSweep.TryRemove(sessionId, out _);
    }

    /// <inheritdoc />
    /// <remarks>
    /// The window is enforced on every write. The cap is swept every tenth of it in writes, so a session may hold
    /// up to a tenth more receipts than the cap between sweeps.
    /// </remarks>
    public async ValueTask<InputReceiptRecording> RecordInputReceiptAsync(
        string sessionId,
        InputReceipt receipt,
        InputReceiptRetention retention,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentNullException.ThrowIfNull(receipt);
        ArgumentException.ThrowIfNullOrWhiteSpace(receipt.Key);
        ArgumentNullException.ThrowIfNull(retention);
        retention.Validate();
        var id = InputReceiptRecordId(sessionId, receipt.Key);
        var value = new HpdBaseInputReceipt { SessionId = sessionId, Key = receipt.Key, ReceivedAt = receipt.ReceivedAt, Result = receipt.Result };
        var cutoff = receipt.ReceivedAt - retention.Window;
        var collection = _session.Collection(HpdBaseInputReceipt.Collection);

        BaseRecord<HpdBaseInputReceipt>? existing = null;
        var outcomeUnknown = false;
        for (var attempt = 1; ; attempt++)
        {
            // A receipt past the window gives up its place, unless another writer takes it first.
            BaseResult<BaseRecord<HpdBaseInputReceipt>> written = existing is null
                ? await collection.CreateAsync(id, value, cancellationToken).ConfigureAwait(false)
                : await collection.ReplaceAsync(id, value, existing.Revision, cancellationToken).ConfigureAwait(false);
            if (written is not BaseFailure<BaseRecord<HpdBaseInputReceipt>> failure)
                break;
            var unknown = failure.Error.Code == BaseMutationErrorCodes.BatchIndeterminate;
            if (!unknown && failure.Status != OperationStatus.Conflict)
                failure.RequireValue();
            outcomeUnknown |= unknown;

            existing = await GetRecordAsync(HpdBaseInputReceipt.Collection, id, cancellationToken).ConfigureAwait(false);
            if (existing is not null && existing.Value.ReceivedAt >= cutoff)
            {
                // A write whose outcome was unknown may have been stored after all: then this is that receipt, not a first one.
                if (outcomeUnknown && existing.Value.ReceivedAt == value.ReceivedAt && existing.Value.Result == value.Result)
                    break;
                return new InputReceiptRecording(false, new InputReceipt(existing.Value.Key, existing.Value.ReceivedAt, existing.Value.Result));
            }

            // Nobody else recorded the key, so the write failed for another reason, such as a busy database. Reporting a
            // duplicate would lose the input.
            if (attempt == ReceiptAttempts)
            {
                try { failure.RequireValue(); }
                catch (BaseOperationException error) when (outcomeUnknown)
                {
                    throw new InvalidOperationException(
                        $"It is not known whether input receipt '{receipt.Key}' was stored: {ReceiptAttempts} attempts did not " +
                        "settle it. The input was not accepted, but sending it again with this key may be reported as a duplicate.",
                        error);
                }
            }
        }

        try
        {
            await PruneInputReceiptsAsync(sessionId, cutoff, retention, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is BaseOperationException or BaseBatchOutcomeException)
        {
            // The receipt is stored: failing now would make the caller's retry a duplicate. A later write cleans up.
            _logger?.LogWarning(exception, "Old input receipts of session '{SessionId}' could not be removed.", sessionId);
        }

        return new InputReceiptRecording(true, receipt);
    }

    private async ValueTask PruneInputReceiptsAsync(
        string sessionId,
        DateTimeOffset cutoff,
        InputReceiptRetention retention,
        CancellationToken cancellationToken)
    {
        var expired = new List<RecordId>();
        BasePage<BaseRecord<HpdBaseInputReceipt>> page = (await _session.Collection(HpdBaseInputReceipt.Collection).Query()
                .Where(HpdBaseInputReceipt.Fields.SessionId, sessionId)
                .Where(HpdBaseInputReceipt.Fields.ReceivedAt.LessThan(cutoff))
                .OrderBy(HpdBaseInputReceipt.Fields.ReceivedAt)
                .Take(PageSize)
                .PageAsync(cancellationToken).ConfigureAwait(false))
            .RequireValue();
        expired.AddRange(page.Items.Select(static record => record.Id));
        await DeleteInputReceiptsAsync(expired, cancellationToken).ConfigureAwait(false);

        var written = _receiptsSinceCapSweep.AddOrUpdate(sessionId, 1, static (_, count) => count + 1);
        if (written < Math.Max(1, retention.MaxPerSession / 10))
            return;
        _receiptsSinceCapSweep[sessionId] = 0;
        var kept = 0;
        var beyondCap = new List<RecordId>();
        await foreach (BaseRecord<HpdBaseInputReceipt> record in QueryRecordsAsync(
                           HpdBaseInputReceipt.Collection,
                           query => query
                               .Where(HpdBaseInputReceipt.Fields.SessionId, sessionId)
                               .OrderByDescending(HpdBaseInputReceipt.Fields.ReceivedAt),
                           cancellationToken).ConfigureAwait(false))
        {
            if (++kept > retention.MaxPerSession)
                beyondCap.Add(record.Id);
        }
        await DeleteInputReceiptsAsync(beyondCap, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask DeleteInputReceiptsAsync(IEnumerable<RecordId> ids, CancellationToken cancellationToken)
    {
        BaseCollectionSession<HpdBaseInputReceipt> collection = _session.Collection(HpdBaseInputReceipt.Collection);
        foreach (RecordId id in ids)
            await collection.DeleteAsync(id, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<ThreadEventAppendResult> AppendThreadEventsAsync(
        ThreadKey thread,
        IReadOnlyList<AgentEvent> events,
        ThreadAppendCondition condition = default,
        CancellationToken cancellationToken = default)
    {
        ValidateThreadKey(thread);
        ArgumentNullException.ThrowIfNull(events);
        if (events.Count == 0)
            throw new ArgumentException("At least one event is required.", nameof(events));
        AgentEvent[] proposed = events
            .Select(evt => ThreadEventValidation.PrepareForAppend(
                thread.SessionId, thread.ThreadId, evt))
            .ToArray();
        foreach (AgentEvent evt in proposed)
            EventCodec.RequireDurable(evt);
        if (proposed.Select(static evt => evt.EventId)
            .Distinct(StringComparer.Ordinal).Count() != proposed.Length)
        {
            throw new InvalidOperationException(
                "An append batch cannot contain duplicate EventIds.");
        }

        for (var attempt = 0; attempt < AppendAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            BaseRecord<HpdBaseThreadRecord>? existing = await GetRecordAsync(
                HpdBaseThreadRecord.Collection,
                ThreadRecordId(thread),
                cancellationToken).ConfigureAwait(false);
            ThreadJournalState state = existing is null
                ? ThreadJournalState.Empty(thread)
                : DeserializeThreadState(existing.Value, existing.Revision);
            ThreadJournalCursor current = new(state.Head);
            if (condition.ExpectedCursor is ThreadJournalCursor expected && expected != current)
                throw new ThreadAppendConflictException(thread, expected, current);

            AgentEvent[] committed = proposed.Select((evt, index) => evt with
            {
                ThreadSequenceNumber = state.Head + index + 1
            }).ToArray();
            ThreadDescriptor descriptor = state.Descriptor;
            HashSet<string> newMessages = await FindNewMessagesAsync(
                thread, existing is null, committed, cancellationToken).ConfigureAwait(false);
            var counted = new HashSet<string>(StringComparer.Ordinal);
            foreach (AgentEvent evt in committed)
            {
                descriptor = ThreadDescriptorProjection.Apply(
                    thread,
                    descriptor,
                    evt,
                    evt.ThreadSequenceNumber,
                    ThreadDescriptorProjection.MessageId(evt) is { } id && newMessages.Contains(id) && counted.Add(id));
            }

            HpdBaseThreadRecord threadRecord = ToRecord(thread, descriptor);
            HpdBaseThreadEventBlock block = ToBlock(
                thread,
                committed[0].ThreadSequenceNumber,
                committed[^1].ThreadSequenceNumber,
                committed);
            RecordId blockId = BlockRecordId(
                thread,
                committed[0].ThreadSequenceNumber);

            int records = committed.Length + newMessages.Count +
                committed.Count(evt => ThreadExecutionStart.From(thread, evt) is not null);
            if (records > MaximumAppendRecords)
            {
                throw new ArgumentException(
                    $"An atomic thread append writes one record for each event, new message and execution start, and at most {MaximumAppendRecords}; this one needs {records}. {nameof(PartitionForAppend)} divides events into appends that fit.",
                    nameof(events));
            }

            BaseBatchBuilder batch = _session.Atomic();
            batch.Create(HpdBaseThreadEventBlock.Collection, blockId, block);
            foreach (AgentEvent evt in committed)
            {
                HpdBaseThreadEventIdentity identity = new()
                {
                    SessionId = thread.SessionId,
                    ThreadId = thread.ThreadId,
                    EventId = evt.EventId,
                    Sequence = evt.ThreadSequenceNumber,
                };
                batch.Create(
                    HpdBaseThreadEventIdentity.Collection,
                    EventIdentityRecordId(
                        thread,
                        evt.EventId),
                    identity);
                if (ThreadExecutionStart.From(thread, evt) is { } start)
                {
                    batch.Create(
                        HpdBaseThreadExecutionStart.Collection,
                        ExecutionStartRecordId(thread, start.ThreadExecutionId),
                        new HpdBaseThreadExecutionStart
                        {
                            AgentId = start.AgentId,
                            SessionId = thread.SessionId,
                            ThreadId = thread.ThreadId,
                            ThreadExecutionId = start.ThreadExecutionId,
                            StartedAt = start.StartedAt,
                        });
                }
            }
            foreach (string messageId in newMessages)
            {
                batch.Create(
                    HpdBaseThreadMessage.Collection,
                    MessageRecordId(thread, messageId),
                    new HpdBaseThreadMessage
                    {
                        SessionId = thread.SessionId,
                        ThreadId = thread.ThreadId,
                        MessageId = messageId,
                    });
            }
            if (existing is null)
                batch.Create(HpdBaseThreadRecord.Collection, ThreadRecordId(thread), threadRecord);
            else
                batch.Replace(HpdBaseThreadRecord.Collection, ThreadRecordId(thread), threadRecord, existing.Revision);

            try
            {
                (await batch.CommitAsync(cancellationToken).ConfigureAwait(false))
                    .RequireValue()
                    .RequireCommitted();
                return new ThreadEventAppendResult(
                    committed,
                    current,
                    new ThreadJournalCursor(descriptor.Head));
            }
            catch (Exception exception) when (IsRolledBack(exception))
            {
                BaseRecord<HpdBaseThreadRecord>? latest = await GetRecordAsync(
                    HpdBaseThreadRecord.Collection,
                    ThreadRecordId(thread),
                    cancellationToken).ConfigureAwait(false);
                ThreadJournalCursor actual = new(latest?.Value.Head ?? 0);
                // The head tells another writer's append from an event ID that is taken, and from any other failure.
                if (!IsConcurrencyFailure(exception) && actual == current)
                {
                    if (await FindCommittedEventIdAsync(
                            thread, proposed.Select(static evt => evt.EventId), cancellationToken)
                            .ConfigureAwait(false) is { } eventId)
                    {
                        throw new InvalidOperationException(
                            $"Event '{eventId}' is already committed to thread '{thread.ThreadId}'.", exception);
                    }
                    throw;
                }
                if (condition.ExpectedCursor is ThreadJournalCursor committedExpected)
                    throw new ThreadAppendConflictException(thread, committedExpected, actual);
                if (attempt + 1 == AppendAttempts)
                    throw;
            }
        }

        throw new InvalidOperationException(
            $"Thread '{thread.ThreadId}' could not be appended after {AppendAttempts} attempts.");
    }

    /// <inheritdoc />
    public IReadOnlyList<IReadOnlyList<AgentEvent>> PartitionForAppend(
        ThreadKey thread,
        IReadOnlyList<AgentEvent> events)
    {
        ValidateThreadKey(thread);
        ArgumentNullException.ThrowIfNull(events);
        var parts = new List<IReadOnlyList<AgentEvent>>();
        var part = new List<AgentEvent>();
        var records = 0;
        long bytes = 0;
        foreach (AgentEvent evt in events)
        {
            // An event has an identity record, and an execution's start or a message one more.
            int eventRecords = ThreadExecutionStart.From(thread, evt) is null &&
                               ThreadDescriptorProjection.MessageId(evt) is null ? 1 : 2;
            // A block stores its events as JSON strings inside a JSON string, so each is escaped twice.
            long eventBytes = EventIdentityBytes * eventRecords + JsonEncodedText.Encode(
                JsonEncodedText.Encode(EventCodec.Serialize(evt)).Value).EncodedUtf8Bytes.Length;
            if (part.Count > 0 &&
                (records + eventRecords > MaximumAppendRecords || bytes + eventBytes > PartitionPayloadBytes))
            {
                parts.Add(part);
                part = [];
                records = 0;
                bytes = 0;
            }
            part.Add(evt);
            records += eventRecords;
            bytes += eventBytes;
        }
        if (part.Count > 0)
            parts.Add(part);
        return parts;
    }

    /// <inheritdoc />
    public async ValueTask<ThreadDescriptor?> GetThreadAsync(
        ThreadKey thread,
        CancellationToken cancellationToken = default)
    {
        ValidateThreadKey(thread);
        BaseRecord<HpdBaseThreadRecord>? record = await GetRecordAsync(
            HpdBaseThreadRecord.Collection,
            ThreadRecordId(thread),
            cancellationToken).ConfigureAwait(false);
        if (record is null)
            return null;

        ThreadDescriptor descriptor = DeserializeDescriptor(record.Value, thread);
        return await ThreadForkVisibility.IsVisibleAsync(
                   this, descriptor, cancellationToken).ConfigureAwait(false)
            ? descriptor
            : null;
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<ThreadDescriptor> ListThreadsAsync(
        string sessionId,
        ThreadListRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentNullException.ThrowIfNull(request);
        if (request.MaxCount <= 0)
            throw new ArgumentOutOfRangeException(
                nameof(request), "MaxCount must be positive.");

        var count = 0;
        await foreach (BaseRecord<HpdBaseThreadRecord> record in QueryRecordsAsync(
                           HpdBaseThreadRecord.Collection,
                           query => query
                               .Where(HpdBaseThreadRecord.Fields.SessionId, sessionId)
                               .OrderBy(HpdBaseThreadRecord.Fields.UpdatedAt),
                           cancellationToken).ConfigureAwait(false))
        {
            ThreadKey thread = new(record.Value.SessionId, record.Value.ThreadId);
            ThreadDescriptor descriptor = DeserializeDescriptor(record.Value, thread);
            if (!await ThreadForkVisibility.IsVisibleAsync(
                    this, descriptor, cancellationToken).ConfigureAwait(false))
            {
                continue;
            }

            yield return descriptor;
            if (++count >= request.MaxCount)
                yield break;
        }
    }

    /// <inheritdoc />
    public async ValueTask<ThreadEventHead?> GetThreadEventHeadAsync(
        ThreadKey thread,
        CancellationToken cancellationToken = default)
    {
        ValidateThreadKey(thread);
        BaseRecord<HpdBaseThreadRecord>? record = await GetRecordAsync(
            HpdBaseThreadRecord.Collection,
            ThreadRecordId(thread),
            cancellationToken).ConfigureAwait(false);
        return record is null
            ? null
            : new ThreadEventHead(
                record.Value.Head,
                record.Value.UpdatedAt);
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<ThreadEventBatch> ReadThreadEventsAsync(
        ThreadKey thread,
        ThreadEventReadRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ValidateThreadKey(thread);
        ValidateReadRequest(request);
        BaseRecord<HpdBaseThreadRecord>? stateRecord = await GetRecordAsync(
            HpdBaseThreadRecord.Collection,
            ThreadRecordId(thread),
            cancellationToken).ConfigureAwait(false);
        if (stateRecord is null)
            yield break;

        ThreadJournalCursor head = new(stateRecord.Value.Head);
        if (request.After.SequenceNumber > head.SequenceNumber)
        {
            throw new ThreadCursorConflictException(thread, request.After, head);
        }

        long through = Math.Min(
            request.Through ?? head.SequenceNumber,
            head.SequenceNumber);
        if (through <= request.After.SequenceNumber)
            yield break;

        var pending = new List<AgentEvent>(request.MaxBatchEventCount);
        long expectedSequence = request.After.SequenceNumber + 1;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        await foreach (HpdBaseThreadEventBlock block in ReadBlocksAsync(
                           thread, expectedSequence, through, cancellationToken).ConfigureAwait(false))
        {
            foreach (AgentEvent evt in DeserializeEvents(block, thread))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (evt.ThreadSequenceNumber <= request.After.SequenceNumber ||
                    evt.ThreadSequenceNumber > through)
                {
                    continue;
                }
                if (evt.ThreadSequenceNumber != expectedSequence ||
                    !seen.Add(evt.EventId))
                {
                    throw new InvalidDataException(
                        $"Thread '{thread.ThreadId}' journal is non-contiguous or contains duplicate EventIds.");
                }

                expectedSequence++;
                pending.Add(evt);
                if (pending.Count == request.MaxBatchEventCount)
                {
                    yield return ToBatch(pending);
                    pending = new List<AgentEvent>(request.MaxBatchEventCount);
                }
            }
        }

        if (expectedSequence != through + 1)
        {
            throw new InvalidDataException(
                $"Thread '{thread.ThreadId}' journal ended at sequence {expectedSequence - 1}, expected {through}.");
        }
        if (pending.Count > 0)
            yield return ToBatch(pending);
    }

    /// <summary>
    /// The blocks that hold the events from one sequence number through another, in order. HPD Base has no index an
    /// ordinary query uses, so a query visits every block in the store. A block's ID names its first event, and a
    /// reader that follows a thread continues where a block starts: a short read gets its blocks by ID instead.
    /// </summary>
    private async IAsyncEnumerable<HpdBaseThreadEventBlock> ReadBlocksAsync(
        ThreadKey thread,
        long first,
        long through,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (first > 1 && through - first < MaximumEventsReadById)
        {
            for (var read = 0; read < MaximumBlocksReadById && first <= through; read++)
            {
                if (await GetRecordAsync(
                        HpdBaseThreadEventBlock.Collection,
                        BlockRecordId(thread, first),
                        cancellationToken).ConfigureAwait(false) is not { } found)
                {
                    break;
                }
                yield return found.Value;
                first = found.Value.LastSequence + 1;
            }
            if (first > through)
                yield break;
        }

        await foreach (BaseRecord<HpdBaseThreadEventBlock> record in QueryRecordsAsync(
                           HpdBaseThreadEventBlock.Collection,
                           query => query
                               .Where(HpdBaseThreadEventBlock.Fields.SessionId, thread.SessionId)
                               .Where(HpdBaseThreadEventBlock.Fields.ThreadId, thread.ThreadId)
                               .Where(HpdBaseThreadEventBlock.Fields.LastSequence.GreaterThanOrEqual(first))
                               .Where(HpdBaseThreadEventBlock.Fields.FirstSequence.LessThanOrEqual(through))
                               .OrderBy(HpdBaseThreadEventBlock.Fields.FirstSequence),
                           cancellationToken).ConfigureAwait(false))
        {
            yield return record.Value;
        }
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<ThreadEventBatch> ObserveThreadEventsAsync(
        ThreadKey thread,
        ThreadJournalCursor after,
        ThreadObservationOptions options,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ValidateThreadKey(thread);
        ArgumentNullException.ThrowIfNull(options);
        if (after.SequenceNumber < 0)
            throw new ArgumentOutOfRangeException(nameof(after));
        if (options.MaxBatchEventCount <= 0)
            throw new ArgumentOutOfRangeException(nameof(options));

        ThreadEventHead? initial = await GetThreadEventHeadAsync(
            thread, cancellationToken).ConfigureAwait(false);
        if (initial is null)
            yield break;

        var cursor = after;
        while (true)
        {
            ThreadEventHead? head = await GetThreadEventHeadAsync(
                thread, cancellationToken).ConfigureAwait(false);
            if (head is null)
                throw new ThreadDeletedException(thread);
            if (cursor.SequenceNumber > head.Cursor.SequenceNumber)
            {
                throw new ThreadCursorConflictException(
                    thread, cursor, head.Cursor);
            }

            if (head.Cursor.SequenceNumber > cursor.SequenceNumber)
            {
                await foreach (ThreadEventBatch batch in ReadThreadEventsAsync(
                                   thread,
                                   new ThreadEventReadRequest(
                                       cursor,
                                       head.Cursor.SequenceNumber,
                                       options.MaxBatchEventCount),
                                   cancellationToken).ConfigureAwait(false))
                {
                    yield return batch;
                    cursor = new ThreadJournalCursor(batch.LastThreadSequenceNumber);
                }
                continue;
            }

            await Task.Delay(
                ObservationPollInterval,
                cancellationToken).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public async Task DeleteThreadAsync(
        string sessionId,
        string threadId,
        CancellationToken cancellationToken = default)
    {
        var thread = new ThreadKey(sessionId, threadId);
        ValidateThreadKey(thread);
        await RemoveAsync(_session.Collection(HpdBaseThreadRecord.Collection), ThreadRecordId(thread), cancellationToken)
            .ConfigureAwait(false);
        await DeleteEventIdentitiesAsync(thread, cancellationToken)
            .ConfigureAwait(false);
        await DeleteExecutionStartsAsync(thread, cancellationToken).ConfigureAwait(false);
        await DeleteMessagesAsync(thread, cancellationToken).ConfigureAwait(false);
        await DeleteEventBlocksAsync(thread, cancellationToken).ConfigureAwait(false);
        await DeleteThreadDeltasAsync(thread, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<ThreadExecutionStart> ListExecutionStartsAsync(
        ThreadExecutionQuery query,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentException.ThrowIfNullOrWhiteSpace(query.AgentId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(query.MaxCount);
        var starts = new List<ThreadExecutionStart>();
        await foreach (BaseRecord<HpdBaseThreadExecutionStart> record in QueryRecordsAsync(
                           HpdBaseThreadExecutionStart.Collection,
                           builder => (query.SessionId is { } sessionId
                                   ? builder
                                       .Where(HpdBaseThreadExecutionStart.Fields.AgentId, query.AgentId)
                                       .Where(HpdBaseThreadExecutionStart.Fields.SessionId, sessionId)
                                   : builder.Where(HpdBaseThreadExecutionStart.Fields.AgentId, query.AgentId))
                               .OrderBy(HpdBaseThreadExecutionStart.Fields.StartedAt),
                           cancellationToken).ConfigureAwait(false))
        {
            HpdBaseThreadExecutionStart value = record.Value;
            starts.Add(new ThreadExecutionStart(
                value.ThreadExecutionId,
                value.AgentId,
                new ThreadKey(value.SessionId, value.ThreadId),
                value.StartedAt));
        }
        foreach (var start in starts.OrderByDescending(static start => start.StartedAt).Take(query.MaxCount))
            yield return start;
    }

    /// <inheritdoc />
    public async Task<int> DeleteInactiveSessionsAsync(
        TimeSpan inactivityThreshold,
        bool dryRun = false,
        CancellationToken cancellationToken = default)
    {
        if (inactivityThreshold < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(inactivityThreshold));

        DateTimeOffset cutoff = DateTimeOffset.UtcNow - inactivityThreshold;
        var ids = new List<string>();
        await foreach (BaseRecord<HpdBaseSessionRecord> record in QueryRecordsAsync(
                           HpdBaseSessionRecord.Collection,
                           query => query
                               .WhereLessThanOrEqual(
                                   HpdBaseSessionRecord.Fields.LastActivity,
                                   cutoff)
                               .OrderBy(HpdBaseSessionRecord.Fields.LastActivity),
                           cancellationToken).ConfigureAwait(false))
        {
            ids.Add(record.Value.SessionId);
        }

        if (!dryRun)
        {
            foreach (string id in ids)
                await DeleteSessionAsync(id, cancellationToken).ConfigureAwait(false);
        }
        return ids.Count;
    }

    private async Task<List<BaseRecord<HpdBaseThreadDelta>>> ReadPendingDeltasAsync(
        ThreadKey thread,
        string messageId,
        string kind,
        CancellationToken cancellationToken)
    {
        var records = new List<BaseRecord<HpdBaseThreadDelta>>();
        await foreach (BaseRecord<HpdBaseThreadDelta> record in QueryRecordsAsync(
                           HpdBaseThreadDelta.Collection,
                           query => query
                               .Where(HpdBaseThreadDelta.Fields.SessionId, thread.SessionId)
                               .Where(HpdBaseThreadDelta.Fields.ThreadId, thread.ThreadId)
                               .Where(HpdBaseThreadDelta.Fields.MessageId, messageId)
                               .Where(HpdBaseThreadDelta.Fields.Kind, kind)
                               .OrderBy(HpdBaseThreadDelta.Fields.Ordinal),
                           cancellationToken).ConfigureAwait(false))
        {
            records.Add(record);
        }
        return records;
    }

    private async Task DeleteDeltaRecordsAsync(
        IEnumerable<BaseRecord<HpdBaseThreadDelta>> records,
        CancellationToken cancellationToken)
    {
        BaseCollectionSession<HpdBaseThreadDelta> collection =
            _session.Collection(HpdBaseThreadDelta.Collection);
        foreach (BaseRecord<HpdBaseThreadDelta> record in records)
            await RemoveAsync(collection, record.Id, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The messages the events are the first of. The append is refused if the thread has changed since.</summary>
    private async ValueTask<HashSet<string>> FindNewMessagesAsync(
        ThreadKey thread,
        bool threadIsNew,
        IEnumerable<AgentEvent> events,
        CancellationToken cancellationToken)
    {
        var messages = events.Select(ThreadDescriptorProjection.MessageId).OfType<string>().ToHashSet(StringComparer.Ordinal);
        if (threadIsNew)
            return messages;
        foreach (string messageId in messages.ToArray())
        {
            if (await GetRecordAsync(
                    HpdBaseThreadMessage.Collection,
                    MessageRecordId(thread, messageId),
                    cancellationToken).ConfigureAwait(false) is not null)
            {
                messages.Remove(messageId);
            }
        }
        return messages;
    }

    /// <summary>The first of the event IDs that the thread's journal has, or null.</summary>
    private async ValueTask<string?> FindCommittedEventIdAsync(
        ThreadKey thread,
        IEnumerable<string> eventIds,
        CancellationToken cancellationToken)
    {
        foreach (string eventId in eventIds)
        {
            if (await GetRecordAsync(
                    HpdBaseThreadEventIdentity.Collection,
                    EventIdentityRecordId(thread, eventId),
                    cancellationToken).ConfigureAwait(false) is not null)
            {
                return eventId;
            }
        }
        return null;
    }

    private AgentEvent DeserializeDelta(HpdBaseThreadDelta delta) =>
        EventCodec.DeserializeStoredEvent(delta.Payload);

    private static AgentEvent CreateRecoveredMessageEnd(
        ThreadKey thread,
        AgentEvent first,
        string messageId,
        string kind)
    {
        var messageTurnId = first switch
        {
            TextDeltaEvent text => text.MessageTurnId,
            ReasoningDeltaEvent reasoning => reasoning.MessageTurnId,
            _ => null
        };
        AgentEvent messageEnd = kind switch
        {
            "text" => new TextMessageEndEvent(messageId) { MessageTurnId = messageTurnId },
            "reasoning" => new ReasoningMessageEndEvent(messageId) { MessageTurnId = messageTurnId },
            _ => throw new InvalidDataException(
                $"Staged delta kind '{kind}' is not supported."),
        };
        return messageEnd with
        {
            EventId = $"{first.EventId}-recovered-end",
            SessionId = thread.SessionId,
            ThreadId = thread.ThreadId,
            Timestamp = DateTimeOffset.UtcNow,
            Metadata = first.Metadata,
            TraceId = first.TraceId,
            SpanId = first.SpanId,
            ParentSpanId = first.ParentSpanId,
            ThreadExecutionId = first.ThreadExecutionId,
        };
    }

    private static (string MessageId, string Kind) DeltaIdentity(
        AgentEvent value) => value switch
        {
            TextDeltaEvent delta => (delta.MessageId, "text"),
            TextMessageEndEvent end => (end.MessageId, "text"),
            ReasoningDeltaEvent delta => (delta.MessageId, "reasoning"),
            ReasoningMessageEndEvent end => (end.MessageId, "reasoning"),
            _ => throw new ArgumentException(
                "Event is not a supported delta or message boundary.",
                nameof(value)),
        };

    private long NextDeltaOrdinal()
    {
        long candidate = DateTimeOffset.UtcNow.UtcTicks;
        while (true)
        {
            long current = Interlocked.Read(ref _lastDeltaOrdinal);
            long next = Math.Max(candidate, current + 1);
            if (Interlocked.CompareExchange(
                    ref _lastDeltaOrdinal,
                    next,
                    current) == current)
            {
                return next;
            }
        }
    }

    private async Task DeleteEventBlocksAsync(
        ThreadKey thread,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            var ids = new List<RecordId>();
            await foreach (BaseRecord<HpdBaseThreadEventBlock> record in QueryRecordsAsync(
                               HpdBaseThreadEventBlock.Collection,
                               query => query
                                   .Where(HpdBaseThreadEventBlock.Fields.SessionId, thread.SessionId)
                                   .Where(HpdBaseThreadEventBlock.Fields.ThreadId, thread.ThreadId)
                                   .OrderBy(HpdBaseThreadEventBlock.Fields.FirstSequence),
                               cancellationToken).ConfigureAwait(false))
            {
                ids.Add(record.Id);
            }
            if (ids.Count == 0)
                return;

            BaseCollectionSession<HpdBaseThreadEventBlock> collection =
                _session.Collection(HpdBaseThreadEventBlock.Collection);
            foreach (RecordId id in ids)
                await RemoveAsync(collection, id, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task DeleteThreadDeltasAsync(
        ThreadKey thread,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            var records = new List<BaseRecord<HpdBaseThreadDelta>>();
            await foreach (BaseRecord<HpdBaseThreadDelta> record in QueryRecordsAsync(
                               HpdBaseThreadDelta.Collection,
                               query => query
                                   .Where(HpdBaseThreadDelta.Fields.SessionId, thread.SessionId)
                                   .Where(HpdBaseThreadDelta.Fields.ThreadId, thread.ThreadId)
                                   .OrderBy(HpdBaseThreadDelta.Fields.Ordinal),
                               cancellationToken).ConfigureAwait(false))
            {
                records.Add(record);
            }
            if (records.Count == 0)
                return;
            await DeleteDeltaRecordsAsync(records, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task DeleteExecutionStartsAsync(
        ThreadKey thread,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            var ids = new List<RecordId>();
            await foreach (BaseRecord<HpdBaseThreadExecutionStart> record in QueryRecordsAsync(
                               HpdBaseThreadExecutionStart.Collection,
                               query => query
                                   .Where(HpdBaseThreadExecutionStart.Fields.SessionId, thread.SessionId)
                                   .Where(HpdBaseThreadExecutionStart.Fields.ThreadId, thread.ThreadId)
                                   .OrderBy(HpdBaseThreadExecutionStart.Fields.StartedAt),
                               cancellationToken).ConfigureAwait(false))
            {
                ids.Add(record.Id);
            }
            if (ids.Count == 0)
                return;

            BaseCollectionSession<HpdBaseThreadExecutionStart> collection =
                _session.Collection(HpdBaseThreadExecutionStart.Collection);
            foreach (RecordId id in ids)
                await RemoveAsync(collection, id, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task DeleteMessagesAsync(ThreadKey thread, CancellationToken cancellationToken)
    {
        var ids = new List<RecordId>();
        await foreach (BaseRecord<HpdBaseThreadMessage> record in QueryRecordsAsync(
                           HpdBaseThreadMessage.Collection,
                           query => query
                               .Where(HpdBaseThreadMessage.Fields.SessionId, thread.SessionId)
                               .Where(HpdBaseThreadMessage.Fields.ThreadId, thread.ThreadId)
                               .OrderBy(HpdBaseThreadMessage.Fields.MessageId),
                           cancellationToken).ConfigureAwait(false))
        {
            ids.Add(record.Id);
        }

        BaseCollectionSession<HpdBaseThreadMessage> collection = _session.Collection(HpdBaseThreadMessage.Collection);
        foreach (RecordId id in ids)
            await RemoveAsync(collection, id, cancellationToken).ConfigureAwait(false);
    }

    // A record that stayed would be part of a thread that is created again under its ID.
    private static async Task RemoveAsync<T>(BaseCollectionSession<T> collection, RecordId id, CancellationToken cancellationToken)
    {
        BaseResult<DeleteResult> deleted = await RetryAsync(
            () => collection.DeleteAsync(id, cancellationToken: cancellationToken)).ConfigureAwait(false);
        if (deleted is not BaseFailure<DeleteResult> { Status: OperationStatus.NotFound })
            deleted.RequireValue();
    }

    // A write that asks for no revision conflicts only with one that ran at the same moment, of whatever record.
    private static async Task<BaseResult<T>> RetryAsync<T>(Func<ValueTask<BaseResult<T>>> write)
    {
        BaseResult<T> result = await write().ConfigureAwait(false);
        for (var attempt = 1; attempt < AppendAttempts && result is BaseFailure<T> { Status: OperationStatus.Conflict }; attempt++)
            result = await write().ConfigureAwait(false);
        return result;
    }

    private async Task DeleteEventIdentitiesAsync(
        ThreadKey thread,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            var ids = new List<RecordId>();
            await foreach (BaseRecord<HpdBaseThreadEventIdentity> record in
                           QueryRecordsAsync(
                               HpdBaseThreadEventIdentity.Collection,
                               query => query
                                   .Where(
                                       HpdBaseThreadEventIdentity.Fields.SessionId,
                                       thread.SessionId)
                                   .Where(
                                       HpdBaseThreadEventIdentity.Fields.ThreadId,
                                       thread.ThreadId)
                                   .OrderBy(
                                       HpdBaseThreadEventIdentity.Fields.Sequence),
                               cancellationToken).ConfigureAwait(false))
            {
                ids.Add(record.Id);
            }
            if (ids.Count == 0)
                return;

            BaseCollectionSession<HpdBaseThreadEventIdentity> collection =
                _session.Collection(HpdBaseThreadEventIdentity.Collection);
            foreach (RecordId id in ids)
                await RemoveAsync(collection, id, cancellationToken).ConfigureAwait(false);
        }
    }

    private HpdBaseSessionRecord ToRecord(Session session)
    {
        string payload = JsonSerializer.Serialize(
            session,
            SessionJsonContext.Combined.Session);
        return new HpdBaseSessionRecord
        {
            SessionId = session.Id,
            Payload = payload,
            LastActivity = new DateTimeOffset(
                session.LastActivity.ToUniversalTime(),
                TimeSpan.Zero),
        };
    }

    private static Session DeserializeSession(string payload, string sessionId)
    {
        try
        {
            Session session = JsonSerializer.Deserialize(
                    payload,
                    SessionJsonContext.Combined.Session)
                ?? throw new JsonException("Session payload was JSON null.");
            if (!StringComparer.Ordinal.Equals(session.Id, sessionId))
            {
                throw new InvalidDataException(
                    $"Stored session '{sessionId}' contains conflicting payload identity '{session.Id}'.");
            }
            return session;
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException(
                $"Stored session '{sessionId}' contains invalid JSON.",
                exception);
        }
    }

    private static HpdBaseThreadRecord ToRecord(
        ThreadKey thread,
        ThreadDescriptor descriptor)
    {
        return new HpdBaseThreadRecord
        {
            SessionId = thread.SessionId,
            ThreadId = thread.ThreadId,
            Head = descriptor.Head,
            UpdatedAt = descriptor.UpdatedAt,
            DescriptorPayload = JsonSerializer.Serialize(
                descriptor,
                SessionJsonContext.Combined.ThreadDescriptor),
        };
    }

    private static ThreadJournalState DeserializeThreadState(
        HpdBaseThreadRecord record,
        RevisionToken? revision)
    {
        ThreadKey thread = new(record.SessionId, record.ThreadId);
        ThreadDescriptor descriptor = DeserializeDescriptor(record, thread);
        if (descriptor.Head != record.Head)
        {
            throw new InvalidDataException(
                $"Thread '{thread.ThreadId}' descriptor and indexed head disagree.");
        }

        return new ThreadJournalState(
            descriptor.Head,
            descriptor,
            revision);
    }

    private static ThreadDescriptor DeserializeDescriptor(
        HpdBaseThreadRecord record,
        ThreadKey thread)
    {
        try
        {
            ThreadDescriptor descriptor = JsonSerializer.Deserialize(
                    record.DescriptorPayload,
                    SessionJsonContext.Combined.ThreadDescriptor)
                ?? throw new JsonException("Thread descriptor was JSON null.");
            if (descriptor.Key != thread)
            {
                throw new InvalidDataException(
                    $"Thread descriptor '{thread.ThreadId}' contains conflicting scope.");
            }
            return descriptor;
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException(
                $"Thread descriptor '{thread.ThreadId}' contains invalid JSON.",
                exception);
        }
    }

    private HpdBaseThreadEventBlock ToBlock(
        ThreadKey thread,
        long firstSequence,
        long lastSequence,
        IReadOnlyList<AgentEvent> events)
    {
        string[] payload = events.Select(EventCodec.Serialize).ToArray();
        return new HpdBaseThreadEventBlock
        {
            SessionId = thread.SessionId,
            ThreadId = thread.ThreadId,
            FirstSequence = firstSequence,
            LastSequence = lastSequence,
            CreatedAt = DateTimeOffset.UtcNow,
            Payload = JsonSerializer.Serialize(
                payload,
                HpdAgentStoreJsonContext.Default.StringArray),
        };
    }

    private IReadOnlyList<AgentEvent> DeserializeEvents(
        HpdBaseThreadEventBlock block,
        ThreadKey thread)
    {
        string[] payloads;
        try
        {
            payloads = JsonSerializer.Deserialize(
                    block.Payload,
                    HpdAgentStoreJsonContext.Default.StringArray)
                ?? throw new JsonException("Thread event block payload was JSON null.");
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException(
                $"Thread '{thread.ThreadId}' event block contains invalid JSON.",
                exception);
        }

        var events = new AgentEvent[payloads.Length];
        for (var index = 0; index < payloads.Length; index++)
        {
            long expected = block.FirstSequence + index;
            AgentEvent evt = events[index] = EventCodec.DeserializeStoredEvent(payloads[index]);
            if (evt is UnrecognizedAgentEvent unrecognized &&
                _reportedUnrecognized.TryAdd(unrecognized.Discriminator, 0))
            {
                _logger?.LogWarning(
                    "Agent event '{Discriminator}' could not be decoded at session '{SessionId}', thread '{ThreadId}', sequence {Sequence}. " +
                    "It is kept in the journal and has no effect on messages or thread state. {Reason}",
                    unrecognized.Discriminator, thread.SessionId, thread.ThreadId, expected,
                    unrecognized.DecodeError ?? "The discriminator is not registered.");
            }

            if (evt.ThreadSequenceNumber != expected ||
                evt.ThreadSequenceNumber < block.FirstSequence ||
                evt.ThreadSequenceNumber > block.LastSequence)
            {
                throw new InvalidDataException(
                    $"Thread '{thread.ThreadId}' event block has an invalid sequence.");
            }
            ThreadEventValidation.RequirePersistableScope(
                thread.SessionId,
                thread.ThreadId,
                evt);
        }

        if (events.Length == 0 ||
            events[^1].ThreadSequenceNumber != block.LastSequence)
        {
            throw new InvalidDataException(
                $"Thread '{thread.ThreadId}' event block length does not match its indexed range.");
        }
        return events;
    }

    private async ValueTask<BaseRecord<T>?> GetRecordAsync<T>(
        BaseCollection<T> collection,
        RecordId id,
        CancellationToken cancellationToken)
    {
        BaseResult<BaseRecord<T>> result = await _session.Collection(collection)
            .GetAsync(id, cancellationToken).ConfigureAwait(false);
        if (result is BaseFailure<BaseRecord<T>> failure &&
            failure.Status == OperationStatus.NotFound)
        {
            return null;
        }
        return result.RequireValue();
    }

    private async ValueTask<Session?> LoadStoredSessionAsync(
        string sessionId,
        CancellationToken cancellationToken)
    {
        BaseRecord<HpdBaseSessionRecord>? record = await GetRecordAsync(
            HpdBaseSessionRecord.Collection,
            SessionRecordId(sessionId),
            cancellationToken).ConfigureAwait(false);
        return record is null
            ? null
            : DeserializeSession(record.Value.Payload, sessionId);
    }

    /// <summary>
    /// Every record the query matches. HPD Base pages it: SQLite gives a page a cursor only when the host configured
    /// token protection, so a loop of our own over cursors would end after one page without it.
    /// </summary>
    private IAsyncEnumerable<BaseRecord<T>> QueryRecordsAsync<T>(
        BaseCollection<T> collection,
        Func<BaseQuery<T>, BaseQuery<T>> configure,
        CancellationToken cancellationToken) =>
        configure(_session.Collection(collection).Query()).StreamAsync(int.MaxValue, cancellationToken);

    private static ThreadEventBatch ToBatch(
        IReadOnlyList<AgentEvent> events) =>
        new(
            events,
            events[0].ThreadSequenceNumber,
            events[^1].ThreadSequenceNumber);

    /// <summary>
    /// Whether nothing of a batch was written. Its error is the first record's, which may not be the one that failed.
    /// </summary>
    private static bool IsRolledBack(Exception exception) =>
        IsConcurrencyFailure(exception) ||
        exception is BaseBatchOutcomeException { Outcome: BaseRecordBatchOutcome.RolledBack };

    private static bool IsConcurrencyFailure(Exception exception) =>
        exception switch
        {
            BaseBatchOutcomeException batch =>
                batch.Error?.Code is BaseMutationErrorCodes.TransactionConflict
                    or BaseMutationErrorCodes.RevisionConflict
                    or BaseMutationErrorCodes.UpsertPreconditionFailed,
            BaseOperationException operation =>
                operation.Error.Code is BaseMutationErrorCodes.TransactionConflict
                    or BaseMutationErrorCodes.RevisionConflict
                    or BaseMutationErrorCodes.UpsertPreconditionFailed,
            _ => false,
        };

    private static RecordId SessionRecordId(string sessionId) =>
        RecordId.Create(HashKey("session", sessionId));

    private static RecordId ThreadRecordId(ThreadKey thread) =>
        RecordId.Create(HashKey(
            "thread",
            thread.SessionId + "\0" + thread.ThreadId));

    private static RecordId BlockRecordId(
        ThreadKey thread,
        long firstSequence) =>
        RecordId.Create(HashKey(
            "event-block",
            $"{thread.SessionId}\0{thread.ThreadId}\0{firstSequence}"));

    private static RecordId DeltaRecordId(
        ThreadKey thread,
        string eventId) =>
        RecordId.Create(HashKey(
            "thread-delta",
            $"{thread.SessionId}\0{thread.ThreadId}\0{eventId}"));

    private static RecordId EventIdentityRecordId(
        ThreadKey thread,
        string eventId) =>
        RecordId.Create(HashKey(
            "thread-event-identity",
            $"{thread.SessionId}\0{thread.ThreadId}\0{eventId}"));

    private static RecordId MessageRecordId(
        ThreadKey thread,
        string messageId) =>
        RecordId.Create(HashKey(
            "thread-message",
            $"{thread.SessionId}\0{thread.ThreadId}\0{messageId}"));

    private static RecordId ExecutionStartRecordId(
        ThreadKey thread,
        string threadExecutionId) =>
        RecordId.Create(HashKey(
            "thread-execution-start",
            $"{thread.SessionId}\0{thread.ThreadId}\0{threadExecutionId}"));

    private static RecordId InputReceiptRecordId(string sessionId, string key) =>
        RecordId.Create(HashKey("input-receipt", $"{sessionId}\0{key}"));

    private static string HashKey(string kind, string value) =>
        kind + "_" + Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(value)))
            .ToLowerInvariant();

    private static void ValidateThreadKey(ThreadKey thread)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(thread.SessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(thread.ThreadId);
    }

    private static void ValidateReadRequest(ThreadEventReadRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.After.SequenceNumber < 0 ||
            request.MaxBatchEventCount <= 0 ||
            request.Through is long through &&
            through < request.After.SequenceNumber)
        {
            throw new ArgumentOutOfRangeException(nameof(request));
        }
    }

    private sealed record ThreadJournalState(
        long Head,
        ThreadDescriptor Descriptor,
        RevisionToken? Revision)
    {
        public static ThreadJournalState Empty(ThreadKey thread) =>
            new(
                0,
                new ThreadDescriptor(
                    thread,
                    null,
                    null,
                    [],
                    DateTimeOffset.UtcNow,
                    DateTimeOffset.UtcNow,
                    0,
                    0,
                    null,
                    null,
                    new Dictionary<string, object>(StringComparer.Ordinal)),
                null);
    }
}
