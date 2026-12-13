using HPD.Graph.Abstractions.Context;
using HPD.Graph.Abstractions.Expressions;
using HPD.Graph.Abstractions.Graph;
using HPD.Graph.Core.Expressions;

namespace HPD.Graph.Tests.Helpers;

/// <summary>Short ways to write expressions in tests.</summary>
internal static class Expr
{
    public static Expression Op(string name, params Expression[] arguments) => Expression.Operator(name, arguments);

    public static Expression P(string path) => Expression.Path(path);

    public static Expression V(object? value) => Expression.Constant(value);

    public static Expression IgnoreCase { get; } = Expression.Constant(new Dictionary<string, object?> { ["ignoreCase"] = true });

    public static Expression Options(string options) =>
        Expression.Constant(new Dictionary<string, object?> { ["options"] = options });

    public static Expression Parse(string json) => ExpressionJson.Parse(json);

    /// <summary>Whether a condition holds for some outputs, as an edge's condition would.</summary>
    public static bool Holds(
        Expression? condition,
        IReadOnlyDictionary<string, object>? outputs,
        IGraphContext? context = null,
        Edge? edge = null) =>
        condition is null || ExpressionEvaluator.Test(condition, new ExpressionScope
        {
            Outputs = outputs,
            Graph = context,
            Edge = edge,
            Registry = context is null ? ExpressionRegistry.BuiltIn : ExpressionRegistry.For(context.Services)
        });
}
