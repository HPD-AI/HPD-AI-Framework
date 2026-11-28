using System.Text.Json.Serialization;

namespace HPD.Agent;

[JsonPolymorphic(TypeDiscriminatorPropertyName = "$type")]
[JsonDerivedType(typeof(InheritThreadForkCompaction), "inherit")]
[JsonDerivedType(typeof(DisableThreadForkCompaction), "disabled")]
[JsonDerivedType(typeof(ApplyThreadForkCompaction), "enabled")]
/// <summary>Defines compaction behavior applied while constructing a fork target.</summary>
public abstract record ThreadForkCompaction;

/// <summary>Uses the source agent's configured fork-compaction behavior.</summary>
public sealed record InheritThreadForkCompaction : ThreadForkCompaction;

/// <summary>Disables target compaction for this fork.</summary>
public sealed record DisableThreadForkCompaction : ThreadForkCompaction;

/// <summary>Applies an explicit compaction specification to the target.</summary>
public sealed record ApplyThreadForkCompaction(CompactionSpecification Compaction)
    : ThreadForkCompaction;

/// <summary>Controls one idempotent thread-fork operation.</summary>
public sealed record ThreadForkOptions
{
    /// <summary>Gets the target thread's display name. Null leaves it unnamed.</summary>
    public string? Name { get; init; }

    /// <summary>Gets the target thread's description.</summary>
    public string? Description { get; init; }

    /// <summary>Gets the target thread's tags.</summary>
    public IReadOnlyList<string>? Tags { get; init; }

    /// <summary>Gets optional metadata merged into the target thread.</summary>
    public Dictionary<string, object>? Metadata { get; init; }

    /// <summary>Gets target-history compaction behavior.</summary>
    public ThreadForkCompaction Compaction { get; init; } = new InheritThreadForkCompaction();

    /// <summary>Gets the idempotent operation identifier, when supplied by a trusted caller.</summary>
    public string? OperationId { get; init; }

    /// <summary>
    /// Gets the agent whose definition supplies fork defaults, such as its fork compaction.
    /// Null uses the agent the fork is called on. Not recorded with the fork operation.
    /// </summary>
    [JsonIgnore]
    public string? AgentId { get; init; }

    /// <summary>Gets the immutable default fork options.</summary>
    public static ThreadForkOptions Default { get; } = new();

    /// <summary>Creates fork options containing only the supplied target metadata.</summary>
    /// <param name="metadata">Optional target metadata.</param>
    /// <returns>Default options when metadata is absent; otherwise a new options value.</returns>
    public static ThreadForkOptions FromMetadata(Dictionary<string, object>? metadata) =>
        metadata is null
            ? Default
            : new ThreadForkOptions { Metadata = metadata };
}

/// <summary>Identifies the durable lifecycle of one fork operation.</summary>
public enum ThreadForkOperationStatus
{
    /// <summary>The immutable request and source boundary are durable.</summary>
    Prepared,
    /// <summary>The target's events are planned and ready to be written.</summary>
    ReadyToCommit,
    /// <summary>The target thread is visible and authoritative.</summary>
    Committed,
    /// <summary>The operation failed before visibility and will not be resumed automatically.</summary>
    Aborted,
    /// <summary>The target committed but requires lineage or metadata reconciliation.</summary>
    ReconciliationRequired
}

/// <summary>Authoritative result returned by every public thread fork.</summary>
public sealed record ThreadForkResult
{
    /// <summary>Gets the durable fork operation identifier.</summary>
    public required string OperationId { get; init; }
    /// <summary>Gets the source thread.</summary>
    public required ThreadKey Source { get; init; }
    /// <summary>Gets the committed target thread.</summary>
    public required ThreadKey Target { get; init; }
    /// <summary>Gets the exact source boundary.</summary>
    public required ThreadJournalCursor SourceBoundary { get; init; }
    /// <summary>Gets the final operation status.</summary>
    public required ThreadForkOperationStatus Status { get; init; }
}
