using System.Text.Json;
using System.Text.Json.Serialization;

namespace HPD.Graph.Abstractions.Journal;

/// <summary>Another process holds the claim on the execution.</summary>
public sealed class GraphExecutionClaimedException(string executionId)
    : InvalidOperationException($"Execution '{executionId}' is claimed by another process.")
{
    public string ExecutionId { get; } = executionId;
}

/// <summary>An execution cannot be resumed. <see cref="Code"/> is stable.</summary>
public sealed class GraphResumeException(string code, string message, Exception? inner = null)
    : InvalidOperationException(message, inner)
{
    /// <summary>The graph's checksum differs from the one the execution started with.</summary>
    public const string GraphChanged = "hpd.graph.resume.graphChanged";

    /// <summary>A node's version differs from the one the execution started with.</summary>
    public const string NodeVersionChanged = "hpd.graph.resume.nodeVersionChanged";

    /// <summary>The journal names a node the graph does not have.</summary>
    public const string NodeMissing = "hpd.graph.resume.nodeMissing";

    /// <summary>The execution has ended.</summary>
    public const string Ended = "hpd.graph.resume.ended";

    /// <summary>The journal cannot be read as an execution of the graph.</summary>
    public const string JournalInvalid = "hpd.graph.resume.journalInvalid";

    public string Code { get; } = code;
}

/// <summary>An entry could not be appended, so the execution failed: nothing is applied that is not in the journal.</summary>
public sealed class GraphJournalAppendException(string executionId, Exception inner)
    : Exception($"Execution '{executionId}' failed: its journal could not be written. {inner.Message}", inner)
{
    public string ExecutionId { get; } = executionId;
}

/// <summary>The claim on a running execution was lost, so the execution stopped.</summary>
public sealed class GraphExecutionClaimLostException(string executionId)
    : InvalidOperationException($"Execution '{executionId}' lost its claim and stopped.")
{
    public string ExecutionId { get; } = executionId;
}

/// <summary>
/// Two nodes that can run at the same time both wrote a last-value channel, so what it holds would depend on which
/// settled last. Such a channel must declare an order-independent update (append, or a reducer).
/// </summary>
public sealed class GraphChannelConflictException(string channel, string firstNode, string secondNode)
    : InvalidOperationException(
        $"Channel '{channel}' is a last-value channel written by '{firstNode}' and '{secondNode}', which can run at " +
        "the same time. Declare an order-independent update (append, or a reducer) for it.")
{
    public const string ErrorCode = "hpd.graph.channel.concurrentWriters";

    public string Channel { get; } = channel;

    public string FirstNode { get; } = firstNode;

    public string SecondNode { get; } = secondNode;
}

/// <summary>
/// A resumed execution found the node started but not settled, so whether its effect happened is unknown, and the
/// node's replay policy does not allow running it again.
/// </summary>
public sealed class GraphEffectUnknownException(string nodePath)
    : InvalidOperationException($"Node '{nodePath}' was running when the execution stopped, and may not run again.")
{
    /// <summary>The reason a node settles failed when its effect is unknown.</summary>
    public const string Reason = "effect_unknown";

    public string NodePath { get; } = nodePath;
}

/// <summary>Source-generated JSON for journal entries, as durable stores write them.</summary>
[JsonSourceGenerationOptions(
    GenerationMode = JsonSourceGenerationMode.Default,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UseStringEnumConverter = true,
    WriteIndented = false)]
[JsonSerializable(typeof(GraphJournalEntry))]
[JsonSerializable(typeof(List<GraphJournalEntry>))]
[JsonSerializable(typeof(GraphJournalClaim))]
[JsonSerializable(typeof(GraphJournalValue))]
[JsonSerializable(typeof(JsonElement))]
public partial class GraphJournalJsonSerializerContext : JsonSerializerContext;
