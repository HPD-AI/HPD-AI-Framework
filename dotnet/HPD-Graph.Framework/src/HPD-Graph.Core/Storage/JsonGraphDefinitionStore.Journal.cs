using HPD.Graph.Abstractions.Journal;
using HPD.Graph.Core.Journal;

namespace HPD.Graph.Core.Storage;

// Run journals are kept beside the definitions, in the journals directory. A store that keeps both serves an application, such as a workflow runtime, whose
// executions are resumed with the definitions they ran.
public sealed partial class JsonGraphDefinitionStore : IGraphJournalStore
{
    private JsonGraphJournalStore? _journalStore;

    private JsonGraphJournalStore Journal => _journalStore ??= new JsonGraphJournalStore(Path.Combine(Path.GetDirectoryName(_definitionsDirectory)!, "journals"));

    GraphJournalPersistence IGraphJournalStore.PersistenceCapability => Journal.PersistenceCapability;

    Task IGraphJournalStore.AppendAsync(string executionId, long expectedSequence, IReadOnlyList<GraphJournalEntry> entries, CancellationToken ct) =>
        Journal.AppendAsync(executionId, expectedSequence, entries, ct);

    Task<IReadOnlyList<GraphJournalEntry>> IGraphJournalStore.ReadAsync(string executionId, long fromSequence, CancellationToken ct) =>
        Journal.ReadAsync(executionId, fromSequence, ct);

    Task<GraphJournalClaim?> IGraphJournalStore.ClaimAsync(string executionId, string owner, TimeSpan lease, CancellationToken ct) =>
        Journal.ClaimAsync(executionId, owner, lease, ct);

    Task<GraphJournalClaim?> IGraphJournalStore.RenewAsync(GraphJournalClaim claim, TimeSpan lease, CancellationToken ct) =>
        Journal.RenewAsync(claim, lease, ct);

    Task IGraphJournalStore.ReleaseAsync(GraphJournalClaim claim, CancellationToken ct) => Journal.ReleaseAsync(claim, ct);

    Task<IReadOnlyList<GraphJournalExecution>> IGraphJournalStore.ListUnfinishedAsync(string? ownerKey, CancellationToken ct) =>
        Journal.ListUnfinishedAsync(ownerKey, ct);

    Task IGraphJournalStore.DeleteAsync(string executionId, CancellationToken ct) => Journal.DeleteAsync(executionId, ct);

    Task IGraphJournalStore.DeleteOwnedAsync(string ownerKey, CancellationToken ct) => Journal.DeleteOwnedAsync(ownerKey, ct);
}
