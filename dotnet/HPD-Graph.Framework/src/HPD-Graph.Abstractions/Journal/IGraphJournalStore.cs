namespace HPD.Graph.Abstractions.Journal;

/// <summary>
/// Keeps execution journals. A journal is written as the execution runs, so what it holds is durable as soon as an
/// append returns (for a <see cref="GraphJournalPersistence.Durable"/> store).
/// </summary>
public interface IGraphJournalStore
{
    /// <summary>Whether journals survive the process.</summary>
    GraphJournalPersistence PersistenceCapability { get; }

    /// <summary>
    /// Appends entries atomically: all or none. <paramref name="expectedSequence"/> is the number of entries the
    /// journal holds, which is the sequence number of the first entry appended; the entries are numbered on from it.
    /// </summary>
    /// <exception cref="GraphJournalConflictException">The journal does not hold <paramref name="expectedSequence"/> entries.</exception>
    Task AppendAsync(
        string executionId,
        long expectedSequence,
        IReadOnlyList<GraphJournalEntry> entries,
        CancellationToken ct = default);

    /// <summary>Reads a journal from <paramref name="fromSequence"/> on, in order. Empty for an unknown execution.</summary>
    Task<IReadOnlyList<GraphJournalEntry>> ReadAsync(
        string executionId,
        long fromSequence = 0,
        CancellationToken ct = default);

    /// <summary>
    /// Claims an execution for <paramref name="owner"/> for <paramref name="lease"/>, so that one process runs or
    /// resumes it at a time. Null while someone else holds an unexpired claim. The owner that holds it gets it again,
    /// renewed.
    /// </summary>
    Task<GraphJournalClaim?> ClaimAsync(string executionId, string owner, TimeSpan lease, CancellationToken ct = default);

    /// <summary>Extends a claim. Null when it is no longer held: it expired and someone else claimed the execution.</summary>
    Task<GraphJournalClaim?> RenewAsync(GraphJournalClaim claim, TimeSpan lease, CancellationToken ct = default);

    /// <summary>Gives a claim up. Nothing happens when it is no longer held.</summary>
    Task ReleaseAsync(GraphJournalClaim claim, CancellationToken ct = default);

    /// <summary>Lists executions without <see cref="ExecutionEndedEntry"/>, oldest first; those of one owner when it is given.</summary>
    Task<IReadOnlyList<GraphJournalExecution>> ListUnfinishedAsync(string? ownerKey = null, CancellationToken ct = default);

    /// <summary>Removes an execution's journal and claim.</summary>
    Task DeleteAsync(string executionId, CancellationToken ct = default);

    /// <summary>Removes the journals of every execution of an owner, finished or not.</summary>
    Task DeleteOwnedAsync(string ownerKey, CancellationToken ct = default);
}

/// <summary>Whether a journal store's journals survive the process.</summary>
public enum GraphJournalPersistence
{
    InMemory,
    Durable
}

/// <summary>The right to run or resume an execution, until <see cref="ExpiresAt"/> unless renewed.</summary>
public sealed record GraphJournalClaim
{
    public required string ExecutionId { get; init; }

    public required string Owner { get; init; }

    /// <summary>Tells this claim from an earlier or later one of the same owner.</summary>
    public required string Token { get; init; }

    public required DateTimeOffset ExpiresAt { get; init; }
}

/// <summary>An execution a store holds.</summary>
public sealed record GraphJournalExecution
{
    public required string ExecutionId { get; init; }

    public required ExecutionStartedEntry Started { get; init; }

    /// <summary>The number of entries.</summary>
    public required long Length { get; init; }

    public string GraphId => Started.GraphId;

    public string? OwnerKey => Started.OwnerKey;

    public DateTimeOffset StartedAt => Started.At;
}

/// <summary>An append did not find the journal at the sequence it expected: someone else wrote to it.</summary>
public sealed class GraphJournalConflictException(string executionId, long expectedSequence, long actualSequence)
    : InvalidOperationException(
        $"Journal of execution '{executionId}' holds {actualSequence} entries; the append expected {expectedSequence}.")
{
    public string ExecutionId { get; } = executionId;

    public long ExpectedSequence { get; } = expectedSequence;

    public long ActualSequence { get; } = actualSequence;
}

/// <summary>How an orchestrator claims the executions it runs.</summary>
public sealed record GraphJournalOptions
{
    /// <summary>Who claims executions: unique per process by default.</summary>
    public string Owner { get; init; } = $"{Environment.MachineName}:{Environment.ProcessId}:{Guid.NewGuid():N}";

    /// <summary>How long a claim lasts unrenewed. A running execution renews its claim well before then.</summary>
    public TimeSpan Lease { get; init; } = TimeSpan.FromSeconds(30);
}
