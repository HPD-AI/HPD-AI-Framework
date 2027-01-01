using HPD.Graph.Abstractions.Journal;

namespace HPD.Graph.Core.Journal;

/// <summary>
/// Keeps journals in memory. Values that can be written as JSON are kept as JSON, so what a resumed execution reads
/// is what was journaled even if the running execution changes the objects later; others are kept as they are.
/// </summary>
public sealed class InMemoryGraphJournalStore : IGraphJournalStore
{
    private readonly object _gate = new();
    private readonly Dictionary<string, List<GraphJournalEntry>> _journals = new(StringComparer.Ordinal);
    private readonly Dictionary<string, GraphJournalClaim> _claims = new(StringComparer.Ordinal);
    private readonly TimeProvider _time;

    public InMemoryGraphJournalStore(TimeProvider? time = null) => _time = time ?? TimeProvider.System;

    public GraphJournalPersistence PersistenceCapability => GraphJournalPersistence.InMemory;

    public Task AppendAsync(
        string executionId,
        long expectedSequence,
        IReadOnlyList<GraphJournalEntry> entries,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executionId);
        ArgumentNullException.ThrowIfNull(entries);
        ct.ThrowIfCancellationRequested();
        var frozen = entries.Select(GraphJournalEntries.Freeze).ToList();
        lock (_gate)
        {
            _journals.TryGetValue(executionId, out var journal);
            var length = journal?.Count ?? 0;
            if (length != expectedSequence)
                throw new GraphJournalConflictException(executionId, expectedSequence, length);
            GraphJournalEntries.ValidateAppend(executionId, expectedSequence, frozen, journal is [.., ExecutionEndedEntry]);
            if (journal is null)
                _journals[executionId] = journal = new List<GraphJournalEntry>();
            journal.AddRange(frozen);
        }

        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<GraphJournalEntry>> ReadAsync(
        string executionId,
        long fromSequence = 0,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executionId);
        ArgumentOutOfRangeException.ThrowIfNegative(fromSequence);
        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<GraphJournalEntry>>(
                _journals.TryGetValue(executionId, out var journal)
                    ? journal.Skip((int)Math.Min(fromSequence, journal.Count)).ToList()
                    : []);
        }
    }

    public Task<GraphJournalClaim?> ClaimAsync(string executionId, string owner, TimeSpan lease, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(lease, TimeSpan.Zero);
        var now = _time.GetUtcNow();
        lock (_gate)
        {
            if (_claims.TryGetValue(executionId, out var held) && held.ExpiresAt > now && held.Owner != owner)
                return Task.FromResult<GraphJournalClaim?>(null);
            var claim = new GraphJournalClaim
            {
                ExecutionId = executionId,
                Owner = owner,
                Token = Guid.NewGuid().ToString("N"),
                ExpiresAt = now + lease
            };
            _claims[executionId] = claim;
            return Task.FromResult<GraphJournalClaim?>(claim);
        }
    }

    public Task<GraphJournalClaim?> RenewAsync(GraphJournalClaim claim, TimeSpan lease, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(claim);
        var now = _time.GetUtcNow();
        lock (_gate)
        {
            if (!_claims.TryGetValue(claim.ExecutionId, out var held) || held.Token != claim.Token)
                return Task.FromResult<GraphJournalClaim?>(null);
            var renewed = held with { ExpiresAt = now + lease };
            _claims[claim.ExecutionId] = renewed;
            return Task.FromResult<GraphJournalClaim?>(renewed);
        }
    }

    public Task ReleaseAsync(GraphJournalClaim claim, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(claim);
        lock (_gate)
        {
            if (_claims.TryGetValue(claim.ExecutionId, out var held) && held.Token == claim.Token)
                _claims.Remove(claim.ExecutionId);
        }

        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<GraphJournalExecution>> ListUnfinishedAsync(string? ownerKey = null, CancellationToken ct = default)
    {
        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<GraphJournalExecution>>(_journals
                .Where(pair => pair.Value.Count > 0 && pair.Value[^1] is not ExecutionEndedEntry)
                .Select(pair => (Id: pair.Key, Journal: pair.Value, Started: pair.Value[0] as ExecutionStartedEntry))
                .Where(item => item.Started is not null && (ownerKey is null || item.Started.OwnerKey == ownerKey))
                .Select(item => new GraphJournalExecution
                {
                    ExecutionId = item.Id, Started = item.Started!, Length = item.Journal.Count
                })
                .OrderBy(execution => execution.StartedAt)
                .ToList());
        }
    }

    public Task DeleteAsync(string executionId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executionId);
        lock (_gate)
        {
            _journals.Remove(executionId);
            _claims.Remove(executionId);
        }

        return Task.CompletedTask;
    }

    public Task DeleteOwnedAsync(string ownerKey, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ownerKey);
        lock (_gate)
        {
            foreach (var id in _journals
                         .Where(pair => pair.Value.Count > 0 && pair.Value[0] is ExecutionStartedEntry started &&
                                        started.OwnerKey == ownerKey)
                         .Select(pair => pair.Key)
                         .ToList())
            {
                _journals.Remove(id);
                _claims.Remove(id);
            }
        }

        return Task.CompletedTask;
    }
}
