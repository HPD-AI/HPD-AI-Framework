namespace HPD.Graph.Abstractions.Expressions;

/// <summary>What a reference reads.</summary>
public enum ExpressionReferenceKind
{
    /// <summary>A plain path: a field of the outputs of the node the edge leaves (its upstream node).</summary>
    Output,

    /// <summary><c>$nodes.{node}.{field}</c>: a field of another node's outputs.</summary>
    Node,

    /// <summary><c>$input.{name}</c>: a graph input.</summary>
    Input,

    /// <summary><c>item</c>: the current item of a list operator, or a part of it.</summary>
    Item
}

/// <summary>A reference an expression uses.</summary>
/// <param name="Kind">What it reads.</param>
/// <param name="Reference">The <see cref="PathExpression"/> or <see cref="ItemExpression"/>.</param>
/// <param name="Name">The node id for <see cref="ExpressionReferenceKind.Node"/>, the input name for
/// <see cref="ExpressionReferenceKind.Input"/>, otherwise null.</param>
/// <param name="Path">The rest of the path: after the node id or input name, after <c>item</c>, or the whole path of an
/// <see cref="ExpressionReferenceKind.Output"/>.</param>
public sealed record ExpressionReference(
    ExpressionReferenceKind Kind,
    Expression Reference,
    string? Name,
    IReadOnlyList<PathSegment> Path)
{
    /// <summary>The prefix of a path that reads another node's outputs.</summary>
    public const string NodesRoot = "$nodes";

    /// <summary>The prefix of a path that reads a graph input.</summary>
    public const string InputRoot = "$input";

    /// <summary>Every reference in an expression, in the order written, repeats included.</summary>
    public static IReadOnlyList<ExpressionReference> Collect(Expression expression)
    {
        ArgumentNullException.ThrowIfNull(expression);
        var references = new List<ExpressionReference>();
        Visit(expression);
        return references;

        void Visit(Expression current)
        {
            switch (current)
            {
                case PathExpression path:
                    references.Add(Of(path));
                    break;
                case ItemExpression item:
                    references.Add(new ExpressionReference(ExpressionReferenceKind.Item, item, null,
                        item.Parsed?.Segments ?? []));
                    break;
                case TextExpression text:
                    foreach (var part in text.Parts)
                        Visit(part);
                    break;
                case OperatorExpression op:
                    foreach (var argument in op.Arguments)
                        Visit(argument);
                    break;
            }
        }
    }

    private static ExpressionReference Of(PathExpression path)
    {
        var segments = path.Parsed.Segments;
        var kind = segments[0] switch
        {
            { Quoted: false, Name: NodesRoot } => ExpressionReferenceKind.Node,
            { Quoted: false, Name: InputRoot } => ExpressionReferenceKind.Input,
            _ => ExpressionReferenceKind.Output
        };
        return kind == ExpressionReferenceKind.Output
            ? new ExpressionReference(kind, path, null, segments)
            : new ExpressionReference(kind, path, segments.Count > 1 ? segments[1].Name : null, [.. segments.Skip(2)]);
    }
}
