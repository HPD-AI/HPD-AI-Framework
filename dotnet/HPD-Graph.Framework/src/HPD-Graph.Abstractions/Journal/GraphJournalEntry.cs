using System.Text.Json.Serialization;

namespace HPD.Graph.Abstractions.Journal;

/// <summary>
/// One entry of an execution journal: the ordered, append-only record of what an execution started and how each
/// piece of it settled. The journal is the only checkpoint and the only resume authority.
/// </summary>
/// <remarks>
/// Sequence numbers start at 0 and have no gaps. The writer assigns them; a store refuses an append whose first entry
/// is not the next sequence number.
/// </remarks>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind", UnknownDerivedTypeHandling = JsonUnknownDerivedTypeHandling.FailSerialization)]
[JsonDerivedType(typeof(ExecutionStartedEntry), "execution_started")]
[JsonDerivedType(typeof(NodeStartedEntry), "node_started")]
[JsonDerivedType(typeof(NodeSettledEntry), "node_settled")]
[JsonDerivedType(typeof(NodeSuspendedEntry), "node_suspended")]
[JsonDerivedType(typeof(SuspensionAnsweredEntry), "suspension_answered")]
[JsonDerivedType(typeof(PollAttemptedEntry), "poll_attempted")]
[JsonDerivedType(typeof(EdgeTraversedEntry), "edge_traversed")]
[JsonDerivedType(typeof(ExpressionValueRecordedEntry), "expression_value_recorded")]
[JsonDerivedType(typeof(ExecutionEndedEntry), "execution_ended")]
public abstract record GraphJournalEntry
{
    /// <summary>The entry's position in its journal, from 0.</summary>
    public long Sequence { get; init; }

    /// <summary>When the entry was written.</summary>
    public DateTimeOffset At { get; init; }
}

/// <summary>Written before the first node runs.</summary>
public sealed record ExecutionStartedEntry : GraphJournalEntry
{
    public required string GraphId { get; init; }

    public required string GraphVersion { get; init; }

    /// <summary>SHA-256 of the graph's structure, lower-case hex. Resume refuses a graph whose checksum differs.</summary>
    public required string GraphChecksum { get; init; }

    /// <summary>The version of every node, nested ones under their paths. Resume refuses a graph where one differs.</summary>
    public IReadOnlyDictionary<string, string> NodeVersions { get; init; } = new Dictionary<string, string>();

    /// <summary>The execution's input channels (<c>input:*</c>) by name.</summary>
    public IReadOnlyDictionary<string, GraphJournalValue> Input { get; init; } = new Dictionary<string, GraphJournalValue>();

    /// <summary>What the execution belongs to, such as a session; <see cref="IGraphJournalStore.DeleteOwnedAsync"/> removes them together.</summary>
    public string? OwnerKey { get; init; }

    /// <summary>What the host needs to carry the execution on, which only the host reads.</summary>
    public IReadOnlyDictionary<string, string>? Metadata { get; init; }

    /// <summary>Nodes incremental execution found unchanged, which the execution did not run.</summary>
    public IReadOnlyList<string>? UnchangedNodes { get; init; }
}

/// <summary>Written before a node's body runs, once per attempt.</summary>
public sealed record NodeStartedEntry : GraphJournalEntry
{
    /// <summary>
    /// The node's path: <c>review</c> for a top-level node, <c>review/3/summarize</c> for a node inside the fourth item
    /// of map <c>review</c>, <c>inner/step</c> inside sub-graph <c>inner</c>.
    /// </summary>
    public required string NodePath { get; init; }

    public int Attempt { get; init; } = 1;

    /// <summary>The loop pass of the graph that holds the node, from 0.</summary>
    public int Iteration { get; init; }
}

/// <summary>How a node settled.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<GraphNodeOutcome>))]
public enum GraphNodeOutcome
{
    Succeeded,
    Failed,
    Skipped,
    Cancelled
}

/// <summary>Written when a node settles, before its outputs are applied to the execution's state.</summary>
public sealed record NodeSettledEntry : GraphJournalEntry
{
    public required string NodePath { get; init; }

    public int Attempt { get; init; } = 1;

    public int Iteration { get; init; }

    public required GraphNodeOutcome Outcome { get; init; }

    /// <summary>
    /// Everything the node changed, applied in this form when it settled and again when the execution is resumed.
    /// Its outputs are the <c>node_output:</c> writes; see <see cref="GraphNodeCommit.Outputs"/>.
    /// </summary>
    public required GraphNodeCommit Commit { get; init; }

    public GraphJournalError? Error { get; init; }
}

/// <summary>Written when a node suspends: it waits for an answer from outside the graph.</summary>
public sealed record NodeSuspendedEntry : GraphJournalEntry
{
    public required string NodePath { get; init; }

    public int Attempt { get; init; } = 1;

    public int Iteration { get; init; }

    /// <summary>The token an answer names.</summary>
    public required string Token { get; init; }

    /// <summary>Why it waits: <see cref="GraphSuspensionReasons"/>.</summary>
    public required string Reason { get; init; }

    public string? Message { get; init; }

    /// <summary>When the wait ends by itself, if it does.</summary>
    public DateTimeOffset? Deadline { get; init; }

    /// <summary>Outputs the node produced before it suspended, by port: what an approval is asked about.</summary>
    public IReadOnlyDictionary<int, GraphJournalValue>? Outputs { get; init; }

    /// <summary>A value the node left for whoever answers.</summary>
    public GraphJournalValue? ResumeValue { get; init; }
}

/// <summary>Why a node waits.</summary>
public static class GraphSuspensionReasons
{
    /// <summary>The node ran and its outputs wait for approval.</summary>
    public const string Approval = "approval";

    /// <summary>The node waits for an external task, webhook or person.</summary>
    public const string External = "external";

    /// <summary>An edge into the node delays it past what the execution waits for in process.</summary>
    public const string EdgeDelay = "edge_delay";

    /// <summary>An edge into the node has a retry condition that is not met yet.</summary>
    public const string EdgeRetry = "edge_retry";
}

/// <summary>Written when the answer to a suspension arrives.</summary>
public sealed record SuspensionAnsweredEntry : GraphJournalEntry
{
    public required string NodePath { get; init; }

    public required string Token { get; init; }

    public required GraphSuspensionAnswer Answer { get; init; }
}

/// <summary>
/// The answer to a suspension. For an approval: whether the outputs are approved, and changes to them. For an
/// external wait: the node's outputs, or a refusal that skips it.
/// </summary>
public sealed record GraphSuspensionAnswer
{
    public bool Approved { get; init; } = true;

    public string? Reason { get; init; }

    public IReadOnlyDictionary<string, GraphJournalValue>? Outputs { get; init; }
}

/// <summary>Written for each poll of a polling node.</summary>
public sealed record PollAttemptedEntry : GraphJournalEntry
{
    public required string NodePath { get; init; }

    public int Iteration { get; init; }

    public required string Token { get; init; }

    /// <summary>The poll's number, from 0 for the first check.</summary>
    public int PollAttempt { get; init; }

    /// <summary>When polling started, from which its maximum wait is measured.</summary>
    public required DateTimeOffset PollingStartedAt { get; init; }

    /// <summary>When the next poll is due.</summary>
    public required DateTimeOffset NextRetryAt { get; init; }
}

/// <summary>Written for a loop edge that was taken.</summary>
public sealed record EdgeTraversedEntry : GraphJournalEntry
{
    /// <summary>The path of the graph that holds the edge: empty for the top-level graph.</summary>
    public string GraphPath { get; init; } = string.Empty;

    public required string From { get; init; }

    public required string To { get; init; }

    /// <summary>How many times the edge has been taken, this time included.</summary>
    public int Count { get; init; }

    /// <summary>The pass that ended by taking it.</summary>
    public int Iteration { get; init; }
}

/// <summary>
/// The result of a non-deterministic function an expression called, so that a resumed run reads it instead of calling
/// the function again.
/// </summary>
public sealed record ExpressionValueRecordedEntry : GraphJournalEntry
{
    /// <summary>Where the call was made: the graph path, the edge or approval, the source's execution and the call's order.</summary>
    public required string Key { get; init; }

    /// <summary>The function's name.</summary>
    public required string Function { get; init; }

    public required System.Text.Json.JsonElement Value { get; init; }
}

/// <summary>How an execution ended.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<GraphExecutionStatus>))]
public enum GraphExecutionStatus
{
    Succeeded,
    Failed,
    Cancelled
}

/// <summary>Written last. An execution without it is unfinished and can be resumed.</summary>
public sealed record ExecutionEndedEntry : GraphJournalEntry
{
    public required GraphExecutionStatus Status { get; init; }

    public GraphJournalError? Error { get; init; }
}

/// <summary>An error as the journal keeps it.</summary>
public sealed record GraphJournalError
{
    public required string Message { get; init; }

    public string? Code { get; init; }

    public string? Type { get; init; }
}
