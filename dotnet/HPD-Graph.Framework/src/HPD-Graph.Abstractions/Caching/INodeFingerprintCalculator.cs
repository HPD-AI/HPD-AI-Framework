using HPD.Graph.Abstractions.Artifacts;
using HPD.Graph.Abstractions.Graph;
using HPD.Graph.Abstractions.Handlers;

namespace HPD.Graph.Abstractions.Caching;

/// <summary>
/// Computes content-addressable fingerprints for node executions: equal fingerprints mean that the node would do the
/// same work on the same data, so an earlier result can stand in for it.
/// </summary>
public interface INodeFingerprintCalculator
{
    /// <summary>
    /// Computes the fingerprint of a node execution. A change upstream changes every fingerprint below it.
    /// </summary>
    /// <param name="node">The node: its handler, version and settings are part of the fingerprint.</param>
    /// <param name="inputs">Input data for this node.</param>
    /// <param name="upstreamHashes">Fingerprints of the upstream nodes.</param>
    /// <param name="globalHash">The graph the node belongs to and its version.</param>
    /// <param name="partitionSnapshotHash">The partitions a partitioned node is run for, when it is run for all of them.</param>
    /// <param name="partition">The partition the node is run for, when it is run for one.</param>
    /// <param name="dataVersion">What the handler's <see cref="IGraphNodeDataVersion{TContext}"/> reported, if it has one.</param>
    string Compute(
        Node node,
        HandlerInputs inputs,
        IReadOnlyDictionary<string, string> upstreamHashes,
        string globalHash,
        string? partitionSnapshotHash = null,
        PartitionKey? partition = null,
        string? dataVersion = null);
}
