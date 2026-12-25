using System.Globalization;
using System.IO.Hashing;
using System.Text;
using HPD.Graph.Abstractions.Graph;
using HPD.Graph.Abstractions.Handlers;
using GraphDefinition = HPD.Graph.Abstractions.Graph.Graph;

namespace HPD.Graph.Core.Caching;

/// <summary>What a graph and its nodes are set up to do, as text to compare and to build fingerprints from.</summary>
public static class GraphDefinitionHash
{
    /// <summary>
    /// The graph's id and version: the <c>globalHash</c> of its nodes' fingerprints, so a new version starts afresh.
    /// </summary>
    public static string Scope(GraphDefinition graph)
    {
        ArgumentNullException.ThrowIfNull(graph);
        return $"{graph.Id}@{graph.Version}";
    }

    /// <summary>A hash of everything the graph is made of: its nodes with their settings, nested graphs, and edges.</summary>
    public static string Of(GraphDefinition graph)
    {
        ArgumentNullException.ThrowIfNull(graph);
        var text = new StringBuilder();
        Append(text, graph);
        return Hash(text);
    }

    /// <summary>A hash of the inputs a graph is given.</summary>
    public static string OfInputs(HandlerInputs inputs)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        return Hash(new StringBuilder(CanonicalValue.Of(inputs.GetAll())));
    }

    // 128 bits: a store may keep fingerprints for years, and two that met by chance would swap their results.
    internal static string Hash(StringBuilder text) =>
        XxHash128.HashToUInt128(Encoding.UTF8.GetBytes(text.ToString())).ToString("x32", CultureInfo.InvariantCulture);

    /// <summary>
    /// Everything of a node that can change what it returns. How it is run (timeouts, retries, parallelism) is not in
    /// it, nor what is done with its result.
    /// </summary>
    internal static void Append(StringBuilder text, Node node)
    {
        Field(text, "node", node.Id);
        Field(text, "type", node.Type.ToString());
        Field(text, "handler", node.HandlerName);
        Field(text, "version", node.Version);
        Field(text, "config", node.Config is { } config ? CanonicalValue.Of(config) : null);
        Field(text, "template", node.InputTemplate);
        Field(text, "ports", node.OutputPortCount.ToString(CultureInfo.InvariantCulture));
        // An approver may change what a node returns, and a result nobody approved is not one that was.
        Field(text, "approval", node.Approval is null ? null : "yes");
        foreach (var (key, value) in node.Metadata.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            Field(text, "metadata:" + key, value);
        if (node.OutputContract is { } contract)
        {
            Field(text, "contract", contract.AllowAdditionalOutputs ? "open" : "closed");
            foreach (var value in contract.Values)
                Field(text, "output",
                    $"{value.Port}|{value.Key}|{value.Required}|{value.Nullable}|{value.TypeName}|{value.SchemaIdentity}|{value.SchemaVersion}");
        }
    }

    private static void Append(StringBuilder text, GraphDefinition graph)
    {
        Field(text, "graph", Scope(graph));
        foreach (var node in graph.Nodes.OrderBy(node => node.Id, StringComparer.Ordinal))
        {
            Append(text, node);
            Field(text, "graphs", $"{node.SubGraphRef}|{node.MapProcessorGraphRef}|{node.MapOver}|{node.MapInputChannel}|{node.MapRouterName}");
            foreach (var inner in NestedGraphs(node))
                Append(text, inner);
        }

        foreach (var edge in graph.Edges
                     .Select(edge => $"{edge.From}:{edge.FromPort}->{edge.To}:{edge.ToPort} {edge.IsDefault} {edge.Upstream} {edge.When}")
                     .Order(StringComparer.Ordinal))
            Field(text, "edge", edge);
    }

    internal static IEnumerable<GraphDefinition> NestedGraphs(Node node) =>
        new[] { node.SubGraph, node.MapProcessorGraph, node.MapDefaultGraph }
            .Concat(node.MapProcessorGraphs?.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => pair.Value) ?? [])
            .OfType<GraphDefinition>();

    // Each value is written with its length, so that no value can be mistaken for the start of the next field.
    internal static void Field(StringBuilder text, string name, string? value)
    {
        text.Append(name);
        if (value is null)
            text.Append("-;");
        else
            text.Append('=').Append(value.Length).Append(':').Append(value).Append(';');
    }
}
