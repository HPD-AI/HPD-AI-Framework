using System.Text.Json;

namespace HPD.Graph.Abstractions.Serialization;

/// <summary>
/// A node written by its own keys in a graph document, such as <c>{ agentId: writer }</c>. A package registers one to
/// give its handler a short form; the graph itself stores an ordinary handler node whose configuration holds those
/// keys.
/// </summary>
public interface IGraphNodeKind
{
    /// <summary>The handler that runs nodes of this kind.</summary>
    string HandlerName { get; }

    /// <summary>
    /// The keys a node of this kind may write. A node using any of them is of this kind, and all of them go into its
    /// configuration.
    /// </summary>
    IReadOnlyList<string> Keys { get; }

    /// <summary>What is wrong with a node's configuration; empty when nothing is.</summary>
    IEnumerable<string> Validate(string nodeId, JsonElement config) => [];
}

/// <summary>What reading and writing a graph document needs beyond the graph itself.</summary>
public sealed record GraphDocumentOptions
{
    public IReadOnlyList<IGraphNodeKind> NodeKinds { get; init; } = [];
}
