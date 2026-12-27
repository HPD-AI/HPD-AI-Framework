using System.Text;
using HPD.Graph.Abstractions.Artifacts;
using HPD.Graph.Abstractions.Caching;
using HPD.Graph.Abstractions.Graph;
using HPD.Graph.Abstractions.Handlers;

namespace HPD.Graph.Core.Caching;

/// <summary>
/// The default fingerprints: a hash of the graph and its version, the node with its settings, its inputs, the
/// fingerprints of the nodes before it, its partition, and the version of the data its handler reads.
/// </summary>
public class HierarchicalFingerprintCalculator : INodeFingerprintCalculator
{
    /// <inheritdoc />
    public string Compute(
        Node node,
        HandlerInputs inputs,
        IReadOnlyDictionary<string, string> upstreamHashes,
        string globalHash,
        string? partitionSnapshotHash = null,
        PartitionKey? partition = null,
        string? dataVersion = null)
    {
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(inputs);
        ArgumentNullException.ThrowIfNull(upstreamHashes);

        var text = new StringBuilder();
        GraphDefinitionHash.Field(text, "global", globalHash);
        GraphDefinitionHash.Append(text, node);
        foreach (var (name, value) in inputs.GetAll().OrderBy(pair => pair.Key, StringComparer.Ordinal))
            GraphDefinitionHash.Field(text, "input:" + name, CanonicalValue.Of(value));
        GraphDefinitionHash.Field(text, "rendered", inputs.RenderedTemplate);
        foreach (var (id, hash) in upstreamHashes.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            GraphDefinitionHash.Field(text, "upstream:" + id, hash);
        GraphDefinitionHash.Field(text, "partitions", partitionSnapshotHash);
        GraphDefinitionHash.Field(text, "partition", partition is null ? null : CanonicalValue.Of(partition.Dimensions));
        GraphDefinitionHash.Field(text, "data", dataVersion);

        return GraphDefinitionHash.Hash(text);
    }
}
