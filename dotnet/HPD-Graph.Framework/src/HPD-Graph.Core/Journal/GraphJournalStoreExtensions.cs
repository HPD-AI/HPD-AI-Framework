using HPD.Graph.Abstractions.Journal;

namespace HPD.Graph.Core.Journal;

/// <summary>Answers to suspensions, recorded in an execution's journal.</summary>
public static class GraphJournalStoreExtensions
{
    /// <summary>
    /// Records the answer to a suspended node of an execution that is not running, so that resuming it uses the
    /// answer: the node neither runs again nor asks again.
    /// </summary>
    /// <returns>The sequence number of the answer.</returns>
    /// <exception cref="InvalidOperationException">No open suspension has the token.</exception>
    /// <exception cref="GraphExecutionClaimedException">The execution is running.</exception>
    public static async Task<long> AnswerSuspensionAsync(
        this IGraphJournalStore store,
        string executionId,
        string token,
        GraphSuspensionAnswer answer,
        string? owner = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentException.ThrowIfNullOrWhiteSpace(executionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(token);
        ArgumentNullException.ThrowIfNull(answer);

        var claim = await store.ClaimAsync(
                executionId, owner ?? $"answer:{Guid.NewGuid():N}", TimeSpan.FromSeconds(30), cancellationToken)
            .ConfigureAwait(false) ?? throw new GraphExecutionClaimedException(executionId);
        try
        {
            var entries = await store.ReadAsync(executionId, 0, cancellationToken).ConfigureAwait(false);
            if (entries.Count > 0 && entries[^1] is ExecutionEndedEntry)
                throw new InvalidOperationException($"Execution '{executionId}' has ended.");
            var suspension = entries.OfType<NodeSuspendedEntry>().LastOrDefault(entry => entry.Token == token)
                ?? throw new InvalidOperationException($"Execution '{executionId}' has no suspension '{token}'.");
            var closed = entries.Any(entry => entry.Sequence > suspension.Sequence && entry switch
            {
                SuspensionAnsweredEntry answered => answered.Token == token,
                NodeSettledEntry settled => settled.NodePath == suspension.NodePath && settled.Iteration == suspension.Iteration,
                _ => false
            });
            if (closed)
                throw new InvalidOperationException($"Suspension '{token}' of execution '{executionId}' is answered already.");

            var sequence = entries.Count;
            await store.AppendAsync(executionId, sequence,
            [
                new SuspensionAnsweredEntry
                {
                    Sequence = sequence,
                    At = DateTimeOffset.UtcNow,
                    NodePath = suspension.NodePath,
                    Token = token,
                    Answer = answer
                }
            ], cancellationToken).ConfigureAwait(false);
            return sequence;
        }
        finally
        {
            await store.ReleaseAsync(claim, CancellationToken.None).ConfigureAwait(false);
        }
    }
}
