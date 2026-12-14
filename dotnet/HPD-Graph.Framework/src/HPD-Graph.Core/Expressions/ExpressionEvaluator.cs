using System.Diagnostics;
using System.Text.Json;
using HPD.Graph.Abstractions.Context;
using HPD.Graph.Abstractions.Expressions;
using HPD.Graph.Abstractions.Graph;

namespace HPD.Graph.Core.Expressions;

/// <summary>What an expression reads, and the bounds it runs within.</summary>
public sealed record ExpressionScope
{
    /// <summary>The outputs paths without a <c>$</c> prefix read: the source node's, for an edge.</summary>
    public IReadOnlyDictionary<string, object>? Outputs { get; init; }

    /// <summary>The running graph, for <c>$nodes.</c> and <c>$input.</c> paths and registered functions.</summary>
    public IGraphContext? Graph { get; init; }

    /// <summary>The edge whose condition is evaluated, when it is one.</summary>
    public Edge? Edge { get; init; }

    public ExpressionLimits Limits { get; init; } = ExpressionLimits.Default;

    public ExpressionRegistry Registry { get; init; } = ExpressionRegistry.BuiltIn;

    /// <summary>
    /// What <c>now</c> is: the execution's start time recorded in its journal, so that a resumed run sees the same
    /// value. Without it, <c>now</c> and <c>today</c> are <c>invalid_argument</c>.
    /// </summary>
    public DateTimeOffset? Now { get; init; }

    /// <summary>The prefix of the channels that carry what expressions read of the execution into nested graphs.</summary>
    internal const string ChannelPrefix = "expression:";

    /// <summary>The channel the orchestrator puts the execution's journaled start time in, for <see cref="Now"/>.</summary>
    internal const string NowChannel = "expression:now";

    /// <summary>The key of the top-level run, whose journal records function results: its execution id and a run token.</summary>
    internal const string ExecutionChannel = "expression:execution";

    /// <summary>The channel holding the path of a nested graph, which prefixes where its expressions are evaluated.</summary>
    internal const string SiteChannel = "expression:site";

    /// <summary>Where the expression is evaluated, for recording non-deterministic function results; null outside a run.</summary>
    internal string? Site { get; init; }

    internal ExpressionRecorder? Recorder { get; init; }

    /// <summary>The scope of an edge's condition in a running graph.</summary>
    internal static ExpressionScope For(IGraphContext context, IReadOnlyDictionary<string, object>? outputs, Edge edge) =>
        For(context, outputs, edge,
            $"{edge.From}:{edge.FromPort ?? 0}->{edge.To}:{edge.ToPort ?? 0}@{context.GetNodeExecutionCount(edge.From)}");

    /// <summary>The scope of one check of an edge's retry condition: each check is its own call site.</summary>
    internal static ExpressionScope ForRetry(IGraphContext context, IReadOnlyDictionary<string, object>? outputs, Edge edge, int check) =>
        For(context, outputs, edge,
            $"retry:{edge.From}:{edge.FromPort ?? 0}->{edge.To}:{edge.ToPort ?? 0}@{context.GetNodeExecutionCount(edge.From)}#{check}");

    /// <summary>The scope of a node's approval condition in a running graph.</summary>
    internal static ExpressionScope ForApproval(IGraphContext context, IReadOnlyDictionary<string, object>? outputs, string nodeId) =>
        For(context, outputs, edge: null, $"approval:{nodeId}@{context.GetNodeExecutionCount(nodeId)}");

    private static ExpressionScope For(IGraphContext context, IReadOnlyDictionary<string, object>? outputs, Edge? edge, string site) => new()
    {
        Outputs = outputs,
        Graph = context,
        Edge = edge,
        Limits = context.Graph.ExpressionLimits,
        Registry = ExpressionRegistry.For(context.Services),
        Now = context.Channels.Contains(NowChannel) ? context.Channels[NowChannel].Get<DateTimeOffset>() : null,
        Site = (context.Channels.Contains(SiteChannel) ? context.Channels[SiteChannel].Get<string>() : "") + site,
        Recorder = context.Channels.Contains(ExecutionChannel)
            ? ExpressionRecorder.Of(context.Channels[ExecutionChannel].Get<string>()!)
            : null
    };
}

/// <summary>
/// Evaluates expressions. Every operator is pure; an expression produces a value or fails with an
/// <see cref="ExpressionException"/> naming one error code.
/// </summary>
public static class ExpressionEvaluator
{
    /// <summary>
    /// The value of an expression: null, a boolean, an <see cref="ExactNumber"/> or another number read from the
    /// graph's data, text, a date-time, date or duration, a list or an object.
    /// </summary>
    public static object? Evaluate(Expression expression, ExpressionScope scope)
    {
        ArgumentNullException.ThrowIfNull(expression);
        ArgumentNullException.ThrowIfNull(scope);
        var value = new Evaluation(scope).Evaluate(expression, depth: 0);
        return value switch
        {
            Missing => throw new ExpressionException(ExpressionErrorCode.MissingValue,
                expression is PathExpression or ItemExpression
                    ? $"'{ExpressionJson.Reference(expression)}' does not exist."
                    : $"'{expression.GetDescription()}' reads a value that does not exist."),
            // Scalars come back as .NET values; lists and objects as they were read.
            JsonElement { ValueKind: JsonValueKind.String } text => text.GetString(),
            JsonElement { ValueKind: JsonValueKind.Number } number => ExpressionValues.Number(number),
            JsonElement { ValueKind: JsonValueKind.True or JsonValueKind.False } flag => flag.GetBoolean(),
            JsonElement { ValueKind: JsonValueKind.Null } => null,
            _ => value
        };
    }

    /// <summary>Whether a condition holds. A condition that does not compute a boolean is <c>type_mismatch</c>.</summary>
    public static bool Test(Expression expression, ExpressionScope scope)
    {
        var value = Evaluate(expression, scope);
        return ExpressionValues.KindOf(value) == ExpressionValues.Kind.Boolean
            ? ExpressionValues.Boolean(value!)
            : throw new ExpressionException(ExpressionErrorCode.TypeMismatch,
                $"A condition computes a boolean; '{expression.GetDescription()}' computes " +
                $"{ExpressionValues.Describe(ExpressionValues.KindOf(value))}.");
    }
}

/// <summary>The value of a path that does not exist.</summary>
internal sealed class Missing
{
    internal static readonly Missing Value = new();

    private Missing()
    {
    }
}

/// <summary>One evaluation of one expression: its bounds and the items of the list operators it is inside.</summary>
internal sealed class Evaluation
{
    private readonly long _started = Stopwatch.GetTimestamp();
    private readonly Stack<object?> _items = new();
    private int _nodes;
    private int _calls;

    internal Evaluation(ExpressionScope scope)
    {
        Scope = scope;
    }

    internal ExpressionScope Scope { get; }

    internal ExpressionLimits Limits => Scope.Limits;

    /// <summary>The value of an expression, or <see cref="Missing.Value"/> for a path that does not exist.</summary>
    internal object? Evaluate(Expression expression, int depth)
    {
        switch (expression)
        {
            case LiteralExpression literal:
                return literal.Value;
            case PathExpression path:
                return ExpressionValues.TryRead(path.Parsed, Scope.Outputs, Scope.Graph, out var read) ? read : Missing.Value;
            case ItemExpression item:
                if (_items.Count == 0)
                    throw new ExpressionException(ExpressionErrorCode.InvalidArgument,
                        "An item is read only inside a list operator.");
                var current = _items.Peek();
                if (item.Path is null)
                    return current;
                return ExpressionValues.TryReadFrom(current, item.Parsed!.Segments, 0, out var field) ? field : Missing.Value;
            case TextExpression text:
                var builder = new System.Text.StringBuilder();
                foreach (var part in text.Parts)
                {
                    if (part is LiteralExpression literal)
                    {
                        builder.Append(literal.Value.GetString());
                        continue;
                    }
                    var value = Evaluate(part, depth);
                    builder.Append(value is Missing
                        ? throw new ExpressionException(ExpressionErrorCode.MissingValue,
                            $"'{ExpressionJson.Reference(part)}' does not exist.")
                        : ExpressionValues.ToText(value, ExpressionJson.Reference(part)));
                    if (builder.Length > Limits.ListLength)
                        throw Exceeded(ExpressionLimits.ListLengthName,
                            $"Text is built to at most {Limits.ListLength} characters.");
                }
                return builder.ToString();
            case OperatorExpression op:
                if (depth >= Limits.Depth)
                    throw Exceeded(ExpressionLimits.DepthName, $"Expressions nest at most {Limits.Depth} deep.");
                if (++_nodes > Limits.Nodes)
                    throw Exceeded(ExpressionLimits.NodesName, $"An expression has at most {Limits.Nodes} operators.");
                CheckTime();
                return Apply(op, depth);
            default:
                throw new ArgumentException($"Unknown expression {expression.GetType().Name}.", nameof(expression));
        }
    }

    private object? Apply(OperatorExpression op, int depth)
    {
        if (!Scope.Registry.TryResolve(op.Operator, out var descriptor, out var implementation))
            throw new ExpressionException(ExpressionErrorCode.UnknownOperator,
                $"No operator or registered function is named '{op.Operator}'.", op.Operator);
        var operands = op.Arguments;
        if (operands.Count < descriptor.MinArity || (descriptor.MaxArity is { } max && operands.Count > max))
            throw new ExpressionException(ExpressionErrorCode.Arity,
                $"'{op.Operator}' takes {ExpressionRegistry.DescribeArity(descriptor)}, not {operands.Count}.", op.Operator);
        if (op.Options is not null && !descriptor.HasOptions)
            throw new ExpressionException(ExpressionErrorCode.Arity, $"'{op.Operator}' takes no options.", op.Operator);
        var call = new OperatorCall(this, descriptor, operands, op.Options, depth + 1);
        try
        {
            return implementation(call);
        }
        catch (ExpressionException)
        {
            throw;
        }
        catch (DivideByZeroException)
        {
            throw new ExpressionException(ExpressionErrorCode.DivisionByZero, $"'{op.Operator}' divides by zero.", op.Operator);
        }
        catch (OverflowException)
        {
            throw new ExpressionException(ExpressionErrorCode.NumberOutOfRange,
                $"'{op.Operator}' computes a number out of range.", op.Operator);
        }
    }

    /// <summary>The key of the next function call, for recording its result; null outside a running graph.</summary>
    internal string? NextCallKey() => Scope.Site is { } site ? $"{site}#{++_calls}" : null;

    /// <summary>Evaluates <paramref name="expression"/> with <paramref name="item"/> as the current item.</summary>
    internal object? WithItem(object? item, Expression expression, int depth)
    {
        _items.Push(item);
        try
        {
            return Evaluate(expression, depth);
        }
        finally
        {
            _items.Pop();
        }
    }

    /// <summary>The time left to evaluate, failing when there is none.</summary>
    internal TimeSpan CheckTime()
    {
        var left = Limits.EvaluationTime - Stopwatch.GetElapsedTime(_started);
        return left > TimeSpan.Zero
            ? left
            : throw Exceeded(ExpressionLimits.EvaluationTimeName,
                $"An expression is evaluated in at most {Limits.EvaluationTime.TotalMilliseconds} ms.");
    }

    internal ExpressionException Exceeded(string limit, string message) =>
        new(ExpressionErrorCode.LimitExceeded, message, limit: limit);
}

/// <summary>One application of an operator: its operands, options and the checks every operator shares.</summary>
internal sealed class OperatorCall
{
    private readonly Evaluation _evaluation;
    private readonly int _depth;
    private readonly object?[] _values;
    private readonly bool[] _evaluated;

    internal OperatorCall(
        Evaluation evaluation,
        OperatorDescriptor descriptor,
        IReadOnlyList<Expression> operands,
        JsonElement? options,
        int depth)
    {
        _evaluation = evaluation;
        _depth = depth;
        Descriptor = descriptor;
        Operands = operands;
        Options = options;
        _values = new object?[operands.Count];
        _evaluated = new bool[operands.Count];
    }

    internal OperatorDescriptor Descriptor { get; }

    internal string Name => Descriptor.Name;

    internal IReadOnlyList<Expression> Operands { get; }

    internal JsonElement? Options { get; }

    internal int Count => Operands.Count;

    internal ExpressionLimits Limits => _evaluation.Limits;

    internal ExpressionScope Scope => _evaluation.Scope;

    internal TimeSpan TimeLeft() => _evaluation.CheckTime();

    /// <summary>
    /// The value of an operand, checked: a missing path or null is <c>missing_value</c> unless the operator accepts it,
    /// and a value of a type the operand does not take is <c>type_mismatch</c>. Missing values come back as
    /// <see cref="Missing.Value"/> to an operator that accepts them.
    /// </summary>
    internal object? Value(int index)
    {
        if (_evaluated[index])
            return _values[index];
        var value = _evaluation.Evaluate(Operands[index], _depth);
        var type = Descriptor.OperandType(index);
        if (value is Missing)
        {
            if (!Descriptor.AcceptsMissing)
                throw Error(ExpressionErrorCode.MissingValue, $"{Describe(index)} does not exist.");
        }
        else
        {
            var kind = ExpressionValues.KindOf(value);
            if (kind == ExpressionValues.Kind.Null)
            {
                if (!Descriptor.AcceptsMissing && !type.HasFlag(ExpressionTypes.Null))
                    throw Error(ExpressionErrorCode.MissingValue, $"{Describe(index)} is null.");
            }
            else if ((type & ExpressionValues.TypeOf(kind)) == 0)
            {
                throw Error(ExpressionErrorCode.TypeMismatch,
                    $"{Describe(index)} is {ExpressionValues.Describe(kind)}; '{Name}' takes {DescribeTypes(type)} there.");
            }
            if (kind == ExpressionValues.Kind.List)
                CheckLength(ExpressionValues.Items(value).Count);
        }
        _values[index] = value;
        _evaluated[index] = true;
        return value;
    }

    internal ExpressionValues.Kind Kind(int index) => ExpressionValues.KindOf(Value(index));

    internal bool Boolean(int index) => ExpressionValues.Boolean(Value(index)!);

    internal string Text(int index) => ExpressionValues.Text(Value(index))!;

    internal ExactNumber Number(int index) => ExpressionValues.Number(Value(index)!);

    internal IReadOnlyList<object?> List(int index) => ExpressionValues.Items(Value(index));

    /// <summary>An operand that must be a whole number within <see cref="int"/> range and at least <paramref name="minimum"/>.</summary>
    internal int Integer(int index, int minimum = 0)
    {
        var number = Number(index);
        return number.TryGetInt32(out var value) && value >= minimum
            ? value
            : throw Error(ExpressionErrorCode.InvalidArgument,
                $"{Describe(index)} is {number}; '{Name}' takes a whole number of at least {minimum} there.");
    }

    /// <summary>Evaluates an expression with a current item, for list operators.</summary>
    internal object? EvaluateFor(Expression expression, object? item) => _evaluation.WithItem(item, expression, _depth);

    /// <summary>
    /// The key of an item: a field of it when <paramref name="key"/> is plain text where the operator takes a field
    /// name, otherwise the value of <paramref name="key"/> with the item current. A missing or null key is
    /// <c>missing_value</c>.
    /// </summary>
    internal object? KeyFor(Expression key, object? item, bool field)
    {
        object? value;
        if (field && key is LiteralExpression { Value.ValueKind: JsonValueKind.String } name)
        {
            var path = name.Value.GetString()!;
            if (!ExpressionValues.TryReadFrom(item, path, out value))
                throw Error(ExpressionErrorCode.MissingValue, $"An item has no field '{path}'.");
        }
        else
        {
            value = EvaluateFor(key, item);
            if (value is Missing)
                throw Error(ExpressionErrorCode.MissingValue, $"'{key.GetDescription()}' does not exist for an item.");
        }
        return ExpressionValues.KindOf(value) == ExpressionValues.Kind.Null
            ? throw Error(ExpressionErrorCode.MissingValue, $"'{key.GetDescription()}' is null for an item.")
            : value;
    }

    /// <summary>Whether a condition holds for an item; a condition that is not a boolean is <c>type_mismatch</c>.</summary>
    internal bool HoldsFor(int index, object? item)
    {
        var value = EvaluateFor(Operands[index], item);
        return value is Missing
            ? throw Error(ExpressionErrorCode.MissingValue, $"'{Operands[index].GetDescription()}' does not exist for an item.")
            : ExpressionValues.KindOf(value) == ExpressionValues.Kind.Boolean
                ? ExpressionValues.Boolean(value!)
                : throw Error(ExpressionErrorCode.TypeMismatch,
                    $"'{Operands[index].GetDescription()}' is {ExpressionValues.Describe(ExpressionValues.KindOf(value))}, not a condition.");
    }

    /// <summary>A list the operator computed, checked against the list-length limit.</summary>
    internal List<object?> ResultList(List<object?> list)
    {
        CheckLength(list.Count);
        return list;
    }

    internal bool IgnoreCase =>
        Options is { } options && options.TryGetProperty("ignoreCase", out var value) && value.ValueKind == JsonValueKind.True;

    /// <summary>
    /// The values of a comma-list option, written as comma-separated text or as a list of text; empty when absent.
    /// </summary>
    internal IReadOnlyList<string> ListOption(string name)
    {
        if (Options is not { } options || !options.TryGetProperty(name, out var value))
            return [];
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString()!.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            JsonValueKind.Array => [.. value.EnumerateArray().Select(element => element.ValueKind == JsonValueKind.String
                ? element.GetString()!
                : throw Error(ExpressionErrorCode.TypeMismatch, $"The option '{name}' of '{Name}' lists text."))],
            _ => throw Error(ExpressionErrorCode.TypeMismatch, $"The option '{name}' of '{Name}' takes text or a list of text.")
        };
    }

    internal StringComparison Comparison => IgnoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>
    /// A number an operator computed, checked: beyond the largest finite double is <c>number_out_of_range</c>, and more
    /// significant digits than the limit is <c>limit_exceeded</c>.
    /// </summary>
    internal ExactNumber Result(ExactNumber number)
    {
        if (!number.IsInRange)
            throw Error(ExpressionErrorCode.NumberOutOfRange,
                $"'{Name}' computes {number.Describe()}, beyond the largest finite double.");
        if (number.SignificantDigits > Limits.SignificantDigits)
            throw new ExpressionException(ExpressionErrorCode.LimitExceeded,
                $"'{Name}' computes a number of {number.SignificantDigits} significant digits; the limit is {Limits.SignificantDigits}.",
                Name, ExpressionLimits.SignificantDigitsName);
        return number;
    }

    internal string? NextCallKey() => _evaluation.NextCallKey();

    /// <summary>Evaluates an expression inside this operator, such as a part of an operand evaluated lazily.</summary>
    internal object? Evaluate(Expression expression) => _evaluation.Evaluate(expression, _depth);

    /// <summary>A rounding mode named by the operand at <paramref name="index"/>.</summary>
    internal NumberRounding Rounding(int index)
    {
        var name = Text(index);
        return name switch
        {
            "halfAwayFromZero" => NumberRounding.HalfAwayFromZero,
            "halfEven" => NumberRounding.HalfEven,
            "halfUp" => NumberRounding.HalfUp,
            "halfDown" => NumberRounding.HalfDown,
            "up" => NumberRounding.Up,
            "down" => NumberRounding.Down,
            "ceiling" => NumberRounding.Ceiling,
            "floor" => NumberRounding.Floor,
            _ => throw Error(ExpressionErrorCode.InvalidArgument,
                $"'{name}' is not a rounding mode: halfAwayFromZero, halfEven, halfUp, halfDown, up, down, ceiling or floor.")
        };
    }

    /// <summary>A number of decimal places, between -1000 and 1000.</summary>
    internal int Places(int index)
    {
        var number = Number(index);
        return number.TryGetInt32(out var places) && places is >= -1000 and <= 1000
            ? places
            : throw Error(ExpressionErrorCode.InvalidArgument, $"{number} is not a number of decimal places between -1000 and 1000.");
    }

    internal void CheckLength(int length)
    {
        if (length > Limits.ListLength)
            throw new ExpressionException(ExpressionErrorCode.LimitExceeded,
                $"'{Name}' meets a list or text of {length} items; the limit is {Limits.ListLength}.", Name,
                ExpressionLimits.ListLengthName);
    }

    /// <summary>Operands of one type: comparing values of different types is <c>type_mismatch</c>.</summary>
    internal void SameKind(params int[] indexes)
    {
        var first = Kind(indexes[0]);
        foreach (var index in indexes.Skip(1))
        {
            var kind = Kind(index);
            if (kind != first)
                throw Error(ExpressionErrorCode.TypeMismatch,
                    $"'{Name}' compares {ExpressionValues.Describe(first)} with {ExpressionValues.Describe(kind)}.");
        }
    }

    internal ExpressionException Error(ExpressionErrorCode code, string message) => new(code, message, Name);

    private string Describe(int index) =>
        Operands[index] is PathExpression or ItemExpression
            ? $"'{ExpressionJson.Reference(Operands[index])}'"
            : $"Operand {index + 1} of '{Name}'";

    internal static string DescribeTypes(ExpressionTypes types)
    {
        if (types == ExpressionTypes.Any)
            return "any value";
        if (types == ExpressionTypes.Value)
            return "any value but null";
        return string.Join(" or ", Enum.GetValues<ExpressionTypes>()
            .Where(flag => flag is not (ExpressionTypes.None or ExpressionTypes.Any or ExpressionTypes.Value or ExpressionTypes.Ordered) &&
                           types.HasFlag(flag))
            .Select(flag => flag == ExpressionTypes.DateTime ? "date-time" : flag.ToString().ToLowerInvariant()));
    }
}
