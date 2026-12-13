using HPD.Graph.Abstractions.Context;
using HPD.Graph.Abstractions.Execution;
using HPD.Graph.Abstractions.Expressions;
using HPD.Graph.Abstractions.Graph;
using HPD.Graph.Core.Expressions;

namespace HPD.Graph.Core.Orchestration;

/// <summary>
/// Decides which edges leaving a node's port are followed:
/// <list type="bullet">
/// <item>Edges of a case group are ordered by priority, then declaration; the first that holds is followed, and the
/// group's default only when none does.</item>
/// <item>Other edges are each followed when they hold. A default edge among them is followed only when no
/// conditional one of them holds.</item>
/// <item>An edge that has been followed <see cref="Edge.MaxTraversals"/> times no longer holds.</item>
/// <item>An edge holds when its <see cref="Edge.Upstream"/> rule, its <see cref="Edge.When"/> expression and its
/// predicate all hold. An expression that fails is an error, which stops the graph; it is never taken as false.</item>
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
        var isDefault = edge.IsDefault;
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
                !candidate.IsDefault &&
                (candidate.When is not null || candidate.Upstream is not null || candidate.Predicate is not null) &&
                Holds(context, candidate, outputs));
            return !otherHolds && Holds(context, edge, outputs);
        }

        return ReferenceEquals(
            group.FirstOrDefault(candidate => !candidate.IsDefault && Holds(context, candidate, outputs)),
            edge);
    }

    private static bool Holds(IGraphContext context, Edge edge, Dictionary<string, object>? outputs) =>
        !IsExhausted(context, edge) &&
        (edge.Upstream is not { } upstream || UpstreamHolds(context, edge, upstream)) &&
        (edge.When is not { } when || WhenHolds(context, edge, when, outputs)) &&
        (edge.Predicate?.Invoke(new EdgePredicateContext(context, edge, outputs)) ?? true);

    /// <summary>Whether an edge's condition holds for the outputs of its source.</summary>
    internal static bool WhenHolds(IGraphContext context, Edge edge, Expression when, IReadOnlyDictionary<string, object>? outputs)
    {
        try
        {
            return ExpressionEvaluator.Test(when, new ExpressionScope
            {
                Outputs = outputs,
                Graph = context,
                Edge = edge,
                Limits = context.Graph.ExpressionLimits,
                Registry = ExpressionRegistry.For(context.Services)
            });
        }
        catch (ExpressionException exception)
        {
            throw new ExpressionException(exception.Code,
                $"The condition of the edge '{edge.From}' -> '{edge.To}' ({when.GetDescription()}) failed: {exception.Detail}",
                exception.Operator, exception.Limit, exception);
        }
    }

    /// <summary>How the upstream nodes of the edge's target have settled, against the edge's rule.</summary>
    internal static bool UpstreamHolds(IGraphContext context, Edge edge, UpstreamRule rule)
    {
        var upstream = context.Graph.Edges
            .Where(candidate => candidate.To == edge.To)
            .Select(candidate => candidate.From)
            .Distinct(StringComparer.Ordinal)
            .Where(id => context.Graph.GetNode(id) is not null)
            .ToList();
        var allDone = upstream.All(context.IsNodeComplete);
        var oneSuccess = upstream.Any(id => context.IsNodeComplete(id) && Succeeded(context, id));
        return rule switch
        {
            UpstreamRule.OneSuccess => oneSuccess,
            UpstreamRule.AllDone => allDone,
            UpstreamRule.AllDoneOneSuccess => allDone && oneSuccess,
            _ => throw new ArgumentOutOfRangeException(nameof(rule), rule, null)
        };
    }

    private static bool Succeeded(IGraphContext context, string nodeId) =>
        context.Channels.Contains($"node_result:{nodeId}") &&
        context.Channels[$"node_result:{nodeId}"].Get<NodeExecutionResult>() is NodeExecutionResult.Success;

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
