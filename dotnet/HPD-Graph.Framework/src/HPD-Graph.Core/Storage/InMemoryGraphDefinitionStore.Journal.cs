using HPD.Graph.Abstractions.Journal;
using HPD.Graph.Core.Journal;

namespace HPD.Graph.Core.Storage;

// Run journals are kept in memory with the definitions. A store that keeps both serves an application, such as a workflow runtime, whose
// executions are resumed with the definitions they ran.
public sealed partial class InMemoryGraphDefinitionStore : IGraphJournalStore
{
    private readonly InMemoryGraphJournalStore _journal = new();

    GraphJournalPersistence IGraphJournalStore.PersistenceCapability => _journal.PersistenceCapability;

    Task IGraphJournalStore.AppendAsync(string executionId, long expectedSequence, IReadOnlyList<GraphJournalEntry> entries, CancellationToken ct) =>
        _journal.AppendAsync(executionId, expectedSequence, entries, ct);

    Task<IReadOnlyList<GraphJournalEntry>> IGraphJournalStore.ReadAsync(string executionId, long fromSequence, CancellationToken ct) =>
        _journal.ReadAsync(executionId, fromSequence, ct);

    Task<GraphJournalClaim?> IGraphJournalStore.ClaimAsync(string executionId, string owner, TimeSpan lease, CancellationToken ct) =>
        _journal.ClaimAsync(executionId, owner, lease, ct);

    Task<GraphJournalClaim?> IGraphJournalStore.RenewAsync(GraphJournalClaim claim, TimeSpan lease, CancellationToken ct) =>
        _journal.RenewAsync(claim, lease, ct);

    Task IGraphJournalStore.ReleaseAsync(GraphJournalClaim claim, CancellationToken ct) => _journal.ReleaseAsync(claim, ct);

    Task<IReadOnlyList<GraphJournalExecution>> IGraphJournalStore.ListUnfinishedAsync(string? ownerKey, CancellationToken ct) =>
        _journal.ListUnfinishedAsync(ownerKey, ct);

    Task IGraphJournalStore.DeleteAsync(string executionId, CancellationToken ct) => _journal.DeleteAsync(executionId, ct);

    Task IGraphJournalStore.DeleteOwnedAsync(string ownerKey, CancellationToken ct) => _journal.DeleteOwnedAsync(ownerKey, ct);
}
