using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HPD.Graph.Abstractions.Expressions;

/// <summary>
/// A value computed from literals, the graph's data and operators. A condition is an expression that returns a
/// boolean. Written as JSON: a literal is a number, string, boolean or null (an object or list is
/// <c>{"literal": ...}</c>), a reference is <c>{"path": "..."}</c> or <c>{"item": "..."}</c>, and an operator is a
/// one-key object whose value is its argument list: <c>{"gt": [{"path": "score"}, 10]}</c>.
/// </summary>
[JsonConverter(typeof(ExpressionJsonConverter))]
public abstract record Expression
{
    private protected Expression()
    {
    }

    /// <summary>A literal value.</summary>
    public static LiteralExpression Literal(JsonElement value) => new(value);

    /// <summary>A path into the graph's data.</summary>
    public static PathExpression Path(string path) => new(path);

    /// <summary>The current item of a list operator, or a field of it.</summary>
    public static ItemExpression Item(string? path = null) => new(path);

    /// <summary>An operator applied to arguments.</summary>
    public static OperatorExpression Operator(string name, params Expression[] arguments) => new(name, arguments);

    /// <summary>A readable form of the expression, for logs, events and diagrams.</summary>
    public string GetDescription()
    {
        var builder = new StringBuilder();
        ExpressionDescription.Write(builder, this, nested: false);
        return builder.ToString();
    }

    /// <summary>The expression's JSON form.</summary>
    public sealed override string ToString() => ExpressionJsonConverter.ToJson(this);
}

/// <summary>A literal value. Numbers keep their exact JSON text.</summary>
public sealed record LiteralExpression : Expression
{
    public LiteralExpression(JsonElement value)
    {
        Value = value.ValueKind == JsonValueKind.Undefined
            ? throw new ArgumentException("A literal needs a value.", nameof(value))
            : value.Clone();
    }

    public JsonElement Value { get; }

    public bool Equals(LiteralExpression? other) =>
        other is not null && JsonElement.DeepEquals(Value, other.Value) &&
        (Value.ValueKind != JsonValueKind.Number || Value.GetRawText() == other.Value.GetRawText());

    // Consistent with deep equality, which ignores formatting inside lists and objects.
    public override int GetHashCode() => Value.ValueKind switch
    {
        JsonValueKind.Number => HashCode.Combine(Value.ValueKind, Value.GetRawText()),
        JsonValueKind.String => HashCode.Combine(Value.ValueKind, Value.GetString()),
        JsonValueKind.Array => HashCode.Combine(Value.ValueKind, Value.GetArrayLength()),
        _ => Value.ValueKind.GetHashCode()
    };

}

/// <summary>
/// A path into the graph's data: a field of the source node's outputs (nested fields separated by dots),
/// <c>$nodes.{node}.{field}</c> for another node's outputs, or <c>$input.{name}</c> for the graph's input.
/// </summary>
public sealed record PathExpression : Expression
{
    public PathExpression(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        Path = path;
    }

    public new string Path { get; }

}

/// <summary>The current item inside a list operator, or a field of it when <see cref="Path"/> is given.</summary>
public sealed record ItemExpression : Expression
{
    public ItemExpression(string? path)
    {
        if (path is not null && string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("An item path cannot be blank; leave it out to read the item itself.", nameof(path));
        Path = path;
    }

    public new string? Path { get; }

}

/// <summary>
/// An operator applied to arguments. When the operator declares options, an options object may follow its operands
/// as the last argument, a <see cref="LiteralExpression"/> holding a JSON object.
/// </summary>
public sealed record OperatorExpression : Expression
{
    public OperatorExpression(string @operator, IReadOnlyList<Expression> arguments)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(@operator);
        ArgumentNullException.ThrowIfNull(arguments);
        if (arguments.Any(argument => argument is null))
            throw new ArgumentException("An argument cannot be null; use a null literal.", nameof(arguments));
        Operator = @operator;
        Arguments = [.. arguments];
    }

    public new string Operator { get; }

    public IReadOnlyList<Expression> Arguments { get; }

    public bool Equals(OperatorExpression? other) =>
        other is not null && Operator == other.Operator && Arguments.SequenceEqual(other.Arguments);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Operator);
        foreach (var argument in Arguments)
            hash.Add(argument);
        return hash.ToHashCode();
    }

}
