using HPD.Graph.Abstractions.Context;

namespace HPD.Graph.Abstractions.Graph;

/// <summary>
/// A condition written in code and referred to by name, so a graph that uses it stays data. Register implementations
/// in the graph's services. Used by edges whose condition is <see cref="ConditionType.Custom"/>.
/// </summary>
/// <remarks>
/// A condition may be evaluated more than once for the same edge, so it must answer without side effects.
/// </remarks>
public interface IGraphCondition
{
    /// <summary>The name edges use. Matched case-sensitively.</summary>
    string Name { get; }

    bool Evaluate(GraphConditionContext context);
}

/// <summary>What a named condition is given.</summary>
/// <param name="NodeOutputs">The outputs of the edge's source node, when it has any.</param>
/// <param name="Args">The arguments written on the edge's condition.</param>
public sealed record GraphConditionContext(
    IGraphContext Graph,
    Edge Edge,
    IReadOnlyDictionary<string, object>? NodeOutputs,
    object? Args);
