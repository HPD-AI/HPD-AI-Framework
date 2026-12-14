using HPD.Graph.Abstractions.Graph;

namespace HPD.Graph.Abstractions.Artifacts;

/// <summary>
/// The implicit dependencies of a graph's artifacts: a node that requires an artifact runs after the nodes of the
/// same graph that produce it, as if an edge led from each producer to it. A required key is looked up in the
/// requiring node's artifact namespace first, then as written; the partition is not part of the match.
/// </summary>
public static class ArtifactDependencies
{
    /// <summary>One implicit dependency: <paramref name="Producer"/> produces the <paramref name="Artifact"/> that <paramref name="Requirer"/> requires.</summary>
    public sealed record Dependency(string Producer, string Requirer, ArtifactKey Artifact);

    /// <summary>The implicit dependencies between the nodes of <paramref name="graph"/> (not of its nested graphs).</summary>
    public static IReadOnlyList<Dependency> Of(Graph.Graph graph)
    {
        ArgumentNullException.ThrowIfNull(graph);
        var produced = graph.Nodes
            .Where(node => node.ProducesArtifact is not null)
            .Select(node => (Node: node.Id, Path: Qualify(node.ArtifactNamespace, node.ProducesArtifact!.Path)))
            .ToList();
        if (produced.Count == 0)
            return [];

        var dependencies = new List<Dependency>();
        foreach (var node in graph.Nodes.Where(node => node.RequiresArtifacts is { Count: > 0 }))
        {
            foreach (var required in node.RequiresArtifacts!)
            {
                IReadOnlyList<string>[] candidates = node.ArtifactNamespace is { Count: > 0 } space
                    ? [Qualify(space, required.Path), required.Path]
                    : [required.Path];
                foreach (var candidate in candidates)
                {
                    var producers = produced
                        .Where(producer => producer.Node != node.Id && producer.Path.SequenceEqual(candidate, StringComparer.Ordinal))
                        .Select(producer => producer.Node)
                        .ToList();
                    if (producers.Count == 0)
                        continue;
                    dependencies.AddRange(producers.Select(producer => new Dependency(producer, node.Id, required)));
                    break;
                }
            }
        }
        return dependencies;
    }

    /// <summary>
    /// A cycle the graph's forward edges and its artifact dependencies make together, as the node ids around it, or
    /// null. The graph's own loops (edges back to an earlier node) are not counted.
    /// </summary>
    public static IReadOnlyList<string>? FindCycle(Graph.Graph graph)
    {
        ArgumentNullException.ThrowIfNull(graph);
        var implicitEdges = Of(graph);
        if (implicitEdges.Count == 0)
            return null;
        var back = graph.GetBackEdges().Select(edge => (edge.SourceNodeId, edge.TargetNodeId)).ToHashSet();
        var targets = graph.Nodes.ToDictionary(node => node.Id, _ => new List<string>(), StringComparer.Ordinal);
        foreach (var edge in graph.Edges.Where(edge => !back.Contains((edge.From, edge.To)) && targets.ContainsKey(edge.From) && targets.ContainsKey(edge.To)))
            targets[edge.From].Add(edge.To);
        foreach (var dependency in implicitEdges)
            targets[dependency.Producer].Add(dependency.Requirer);

        var state = new Dictionary<string, int>(StringComparer.Ordinal); // 1 visiting, 2 done
        var path = new List<string>();
        foreach (var start in targets.Keys)
        {
            if (Visit(start) is { } cycle)
                return cycle;
        }
        return null;

        IReadOnlyList<string>? Visit(string id)
        {
            if (state.TryGetValue(id, out var seen))
                return seen == 1 ? [.. path.Skip(path.IndexOf(id)), id] : null;
            state[id] = 1;
            path.Add(id);
            foreach (var next in targets[id])
            {
                if (Visit(next) is { } cycle)
                    return cycle;
            }
            path.RemoveAt(path.Count - 1);
            state[id] = 2;
            return null;
        }
    }

    private static IReadOnlyList<string> Qualify(IReadOnlyList<string>? space, IReadOnlyList<string> path) =>
        space is { Count: > 0 } ? [.. space, .. path] : path;
}
