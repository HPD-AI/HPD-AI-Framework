using HPD.Graph.Abstractions.Context;
using HPD.Graph.Abstractions.Graph;

namespace HPD.Graph.Core.Orchestration;

/// <summary>
/// Decides which edges leaving a node's port are followed:
/// <list type="bullet">
/// <item>Edges of a case group are ordered by priority, then declaration; the first that holds is followed, and the
/// group's default only when none does.</item>
/// <item>Other edges are each followed when they hold. A default edge among them is followed only when no
/// conditional one of them holds.</item>
/// <item>An edge that has been followed <see cref="Edge.MaxTraversals"/> times no longer holds.</item>
/// </list>
/// </summary>
internal static class EdgeRouting
{
    private const string TraversalPrefix = "edge_traversals:";

    internal static bool IsFollowed(IGraphContext context, Edge edge, Dictionary<string, object>? outputs)
    {
        if (!Decide(context, edge, outputs))
            return false;
        Record(context, edge);
        return true;
    }

    private static bool Decide(IGraphContext context, Edge edge, Dictionary<string, object>? outputs)
    {
        var isDefault = IsDefault(edge);
        if (edge.CaseGroup is null && !isDefault)
            return Holds(context, edge, outputs);

        var group = context.Graph.Edges
            .Select((candidate, index) => (Edge: candidate, Index: index))
            .Where(item => item.Edge.From == edge.From &&
                           (item.Edge.FromPort ?? 0) == (edge.FromPort ?? 0) &&
                           item.Edge.CaseGroup == edge.CaseGroup)
            .OrderBy(item => item.Edge.Priority ?? int.MaxValue)
            .ThenBy(item => item.Index)
            .Select(item => item.Edge)
            .ToList();

        if (isDefault)
        {
            var otherHolds = group.Any(candidate =>
                !IsDefault(candidate) &&
                (candidate.Condition is not null || candidate.Predicate is not null) &&
                Holds(context, candidate, outputs));
            return !otherHolds && Holds(context, edge, outputs);
        }

        return ReferenceEquals(
            group.FirstOrDefault(candidate => !IsDefault(candidate) && Holds(context, candidate, outputs)),
            edge);
    }

    private static bool IsDefault(Edge edge) => edge.Condition?.Type == ConditionType.Default;

    private static bool Holds(IGraphContext context, Edge edge, Dictionary<string, object>? outputs) =>
        !IsExhausted(context, edge) && ConditionEvaluator.Evaluate(edge, outputs, context);

    // A traversal is counted per execution of the source node, so asking again about the same execution changes nothing.
    private static bool IsExhausted(IGraphContext context, Edge edge)
    {
        if (edge.MaxTraversals is not { } limit)
            return false;
        var execution = context.GetNodeExecutionCount(edge.From);
        return Traversals(context, edge).Count(taken => taken != execution) >= limit;
    }

    private static void Record(IGraphContext context, Edge edge)
    {
        if (edge.MaxTraversals is null)
            return;
        var execution = context.GetNodeExecutionCount(edge.From);
        var taken = Traversals(context, edge);
        if (!taken.Contains(execution))
            context.Channels[Channel(edge)].Set(new List<int>(taken) { execution });
    }

    private static IReadOnlyList<int> Traversals(IGraphContext context, Edge edge) =>
        context.Channels.Contains(Channel(edge))
            ? context.Channels[Channel(edge)].Get<List<int>>() ?? []
            : [];

    private static string Channel(Edge edge) =>
        $"{TraversalPrefix}{edge.From}:{edge.FromPort ?? 0}->{edge.To}:{edge.ToPort ?? 0}";
}
