using System.Text.Json;
using HPD.Graph.Abstractions.Context;
using HPD.Graph.Abstractions.Graph;

namespace HPD.Graph.Abstractions.Expressions;

/// <summary>
/// A function a host registers, called in expressions like an operator: <c>{"riskAbove": ["${score}", 7]}</c>.
/// A function that returns a boolean is a condition. Register implementations in the graph's services.
/// </summary>
/// <remarks>
/// A function may be called more than once for the same edge, so it must answer without side effects, and, unless it
/// declares <see cref="IsDeterministic"/> false, give the same answer for the same arguments.
/// </remarks>
public interface IGraphFunction
{
    /// <summary>
    /// The function's contract: its <see cref="OperatorDescriptor.Name"/> (matched case-sensitively; it may not be a
    /// built-in operator's), the number and types of its arguments, and its result type. Arguments are checked against
    /// it before <see cref="Invoke"/> is called, under the same error codes as built-in operators.
    /// </summary>
    OperatorDescriptor Descriptor { get; }

    /// <summary>
    /// Whether the same arguments always give the same result. A function that reads the wall clock or a random source
    /// declares false: a running graph then records each result in its execution journal, and a resumed run reads
    /// the recorded result instead of calling the function again.
    /// </summary>
    bool IsDeterministic => true;

    /// <summary>
    /// Computes the function's value from its arguments, each written as JSON (numbers exactly, date-times and dates
    /// in ISO 8601). Fail with an <see cref="ExpressionException"/> for an argument outside the function's domain.
    /// </summary>
    JsonElement Invoke(GraphFunctionContext context);
}

/// <summary>What a function is called with.</summary>
/// <param name="Arguments">The values of the arguments, in order.</param>
/// <param name="Graph">The running graph, when the function is called by one.</param>
/// <param name="Edge">The edge whose condition calls the function, when one does.</param>
public sealed record GraphFunctionContext(
    IReadOnlyList<JsonElement> Arguments,
    IGraphContext? Graph,
    Edge? Edge);
